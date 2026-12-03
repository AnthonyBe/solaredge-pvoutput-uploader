using System.Globalization;
using System.Text.Json;
using SolarEdgeUploader.Core.Data;

namespace SolarEdgeUploader.Core.SolarEdge;

/// <summary>
/// Turns <c>/sites/{id}/inverters/telemetry</c> and <c>/sites/{id}/meters/telemetry</c> (QUARTER_HOUR) responses into
/// 15-minute <see cref="Bucket"/>s.
/// </summary>
/// <remarks>
/// Per SolarEdge: power and energy timestamps mark the <em>start</em> of the window, voltage timestamps mark the
/// <em>end</em>. Voltage is shifted back 15 minutes so all values line up on the window start.
/// A response that isn't the documented shape throws <see cref="SolarEdgeApiException"/> rather than returning
/// nothing, so the poll fails (and is retried) instead of marking the range as fetched with no data.
/// </remarks>
public static class TelemetryParser
{
    /// <summary>Generation buckets from an inverter telemetry response.</summary>
    /// <param name="serials">Only these inverters (case-insensitive); empty = all.</param>
    public static IReadOnlyList<Bucket> ParseInverters(string json, IReadOnlyCollection<string> serials)
    {
        using var doc = Parse(json);
        var inverters = DeviceMap(doc.RootElement, "inverters");

        var wanted = new HashSet<string>(serials, StringComparer.OrdinalIgnoreCase);
        var energy = new Dictionary<DateTimeOffset, double>();
        var power = new Dictionary<DateTimeOffset, double>();
        var voltage = new Dictionary<DateTimeOffset, (double Sum, int Count)>();

        foreach (var inverter in inverters.EnumerateObject())
        {
            if (wanted.Count > 0 && !wanted.Contains(inverter.Name)) continue;
            RequireObject(inverter.Value, $"inverters.{inverter.Name}");
            Accumulate(inverter.Value, "energy", TimeSpan.Zero, EnergyScale, energy);
            Accumulate(inverter.Value, "power", TimeSpan.Zero, PowerScale, power);
            foreach (var (t, v) in Series(inverter.Value, "voltage", -Bucket.Length, _ => 1))
                voltage[t] = voltage.TryGetValue(t, out var a) ? (a.Sum + v, a.Count + 1) : (v, 1);
        }

        return energy.Keys.Union(power.Keys).Union(voltage.Keys).Order()
            .Select(t => new Bucket
            {
                StartUtc = t,
                EnergyWh = energy.TryGetValue(t, out var e) ? e : null,
                PowerW = power.TryGetValue(t, out var p) ? p : null,
                VoltageV = voltage.TryGetValue(t, out var v) ? v.Sum / v.Count : null,
            })
            .ToList();
    }

    /// <summary>Consumption buckets from a meter telemetry response (summed across meters that report consumption).</summary>
    public static IReadOnlyList<Bucket> ParseMeters(string json)
    {
        using var doc = Parse(json);
        var meters = DeviceMap(doc.RootElement, "meters");

        var energy = new Dictionary<DateTimeOffset, double>();
        var power = new Dictionary<DateTimeOffset, double>();
        foreach (var meter in meters.EnumerateObject())
        {
            RequireObject(meter.Value, $"meters.{meter.Name}");
            Accumulate(meter.Value, "consumptionEnergy", TimeSpan.Zero, EnergyScale, energy);
            Accumulate(meter.Value, "consumptionPower", TimeSpan.Zero, PowerScale, power);
        }

        return energy.Keys.Union(power.Keys).Order()
            .Select(t => new Bucket
            {
                StartUtc = t,
                ConsumptionEnergyWh = energy.TryGetValue(t, out var e) ? e : null,
                ConsumptionPowerW = power.TryGetValue(t, out var p) ? p : null,
            })
            .ToList();
    }

    private static void Accumulate(JsonElement device, string metric, TimeSpan shift, Func<string?, double> scale, Dictionary<DateTimeOffset, double> into)
    {
        foreach (var (t, v) in Series(device, metric, shift, scale))
            into[t] = into.TryGetValue(t, out var existing) ? existing + v : v;
    }

    private static IEnumerable<(DateTimeOffset Time, double Value)> Series(JsonElement device, string metric, TimeSpan shift, Func<string?, double> scale)
    {
        if (!device.TryGetProperty(metric, out var series) || series.ValueKind == JsonValueKind.Null) yield break;
        RequireObject(series, metric);
        if (!series.TryGetProperty("values", out var values) || values.ValueKind == JsonValueKind.Null) yield break;
        if (values.ValueKind != JsonValueKind.Array) throw Malformed($"{metric}.values is not an array");
        var factor = scale(series.TryGetProperty("unit", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null);

        foreach (var item in values.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty("timestamp", out var ts) || ts.ValueKind != JsonValueKind.String) continue;
            if (!item.TryGetProperty("value", out var val) || val.ValueKind != JsonValueKind.Number) continue;
            if (!DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)) continue;
            yield return (AlignToQuarterHour(time.ToUniversalTime() + shift), val.GetDouble() * factor);
        }
    }

    private static JsonDocument Parse(string json)
    {
        try
        {
            var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
            doc.Dispose();
            throw Malformed("the response is not a JSON object");
        }
        catch (JsonException e)
        {
            throw Malformed(e.Message);
        }
    }

    /// <summary>The serial → device map. Missing or not an object = not a telemetry response.</summary>
    private static JsonElement DeviceMap(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var map) || map.ValueKind != JsonValueKind.Object)
            throw Malformed($"no '{name}' object");
        return map;
    }

    private static void RequireObject(JsonElement e, string what)
    {
        if (e.ValueKind != JsonValueKind.Object) throw Malformed($"{what} is {e.ValueKind}, not an object");
    }

    private static SolarEdgeApiException Malformed(string why) => new(null, $"Unexpected SolarEdge telemetry response: {why}");

    /// <summary>Wh multiplier for an energy unit. Unknown or missing units are treated as Wh (the documented default).</summary>
    private static double EnergyScale(string? unit) => unit?.ToUpperInvariant() switch
    {
        "KWH" => 1_000,
        "MWH" => 1_000_000,
        _ => 1,
    };

    private static double PowerScale(string? unit) => unit?.ToUpperInvariant() switch
    {
        "KW" => 1_000,
        "MW" => 1_000_000,
        _ => 1,
    };

    /// <summary>The end of the 15-minute window containing <paramref name="utc"/> (unchanged if already on a boundary).</summary>
    public static DateTimeOffset CeilToQuarterHour(DateTimeOffset utc)
    {
        var floor = AlignToQuarterHour(utc);
        return floor == utc ? floor : floor + Bucket.Length;
    }

    /// <summary>The start of the 15-minute window containing <paramref name="utc"/>.</summary>
    public static DateTimeOffset AlignToQuarterHour(DateTimeOffset utc)
    {
        var ticks = utc.UtcTicks - utc.UtcTicks % Bucket.Length.Ticks;
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }
}
