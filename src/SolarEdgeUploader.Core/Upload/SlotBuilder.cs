using System.Globalization;
using SolarEdgeUploader.Core.Data;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Core.Upload;

/// <summary>One PVOutput status (local date and time = end of the interval it describes).</summary>
public sealed record Status(DateOnly Date, TimeOnly Time, int? EnergyWh, int? PowerW, int? ConsumptionEnergyWh, int? ConsumptionPowerW, double? VoltageV)
{
    /// <summary>"yyyyMMdd,HH:mm" — the key PVOutput uses for a status. Always Gregorian, whatever the PC's culture.</summary>
    public string Key => string.Create(CultureInfo.InvariantCulture, $"{Date:yyyyMMdd},{Time:HH\\:mm}");

    /// <summary>
    /// One <c>addbatchstatus</c> entry: date,time,v1,v2[,v3,v4][,v5,v6]. Fields this service doesn't own are left out
    /// (or sent as -1 / blank when a later field follows) so another uploader's values at the same time are kept.
    /// </summary>
    public string ToBatchEntry()
    {
        var f = new List<string> { Key, Num(EnergyWh), Num(PowerW) };
        var hasConsumption = ConsumptionEnergyWh is not null || ConsumptionPowerW is not null;
        if (hasConsumption || VoltageV is not null)
        {
            f.Add(Num(ConsumptionEnergyWh));
            f.Add(Num(ConsumptionPowerW));
        }
        if (VoltageV is { } v)
        {
            f.Add("");  // v5 temperature: not ours
            f.Add(v.ToString("0.0", CultureInfo.InvariantCulture));
        }
        return string.Join(',', f);
    }

    private static string Num(int? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "-1";
}

/// <summary>
/// Converts a day's 15-minute SolarEdge buckets into PVOutput statuses at the system's status interval.
/// </summary>
/// <remarks>
/// A 15-minute bucket starting at 10:00 becomes statuses at 10:05, 10:10 and 10:15 (5-minute interval) or 10:15
/// (15-minute interval). Each carries the bucket's average power, and the day's cumulative energy is interpolated
/// linearly through the bucket, so PVOutput's 5-minute chart and daily total are right and line up with other
/// uploaders reporting every 5 minutes.
/// </remarks>
public sealed class SlotBuilder(DaylightWindows days, int statusIntervalMinutes, bool includeVoltage, bool includeConsumption)
{
    public IReadOnlyList<Status> Build(DateOnly date, IReadOnlyList<Bucket> buckets, DateTimeOffset nowUtc)
    {
        var interval = TimeSpan.FromMinutes(statusIntervalMinutes);
        var slotsPerBucket = (int)(Bucket.Length / interval);
        var result = new List<Status>();
        TimeOnly? lastTime = null;
        double cumulative = 0, cumulativeConsumption = 0;

        foreach (var b in buckets.Where(b => days.LocalDate(b.StartUtc) == date).OrderBy(b => b.StartUtc))
        {
            // Generation can't be negative (inverters report small negative standby values at night).
            var e = Math.Max(0, b.EnergyWh ?? (b.PowerW is { } p ? p * Bucket.Length.TotalHours : 0));
            var ce = Math.Max(0, b.ConsumptionEnergyWh ?? (b.ConsumptionPowerW is { } cp ? cp * Bucket.Length.TotalHours : 0));
            var hasGeneration = b.EnergyWh is not null || b.PowerW is not null;
            var hasConsumption = includeConsumption && (b.ConsumptionEnergyWh is not null || b.ConsumptionPowerW is not null);

            for (var k = 1; k <= slotsPerBucket; k++)
            {
                var slotUtc = b.StartUtc + interval * k;
                if (slotUtc > nowUtc) break;
                var local = TimeZoneInfo.ConvertTime(slotUtc, days.Zone);
                var localDate = DateOnly.FromDateTime(local.DateTime);
                var localTime = TimeOnly.FromDateTime(local.DateTime);

                // 00:00 belongs to the next day (PVOutput would start a new day with it). When clocks go back an hour,
                // local times repeat; keep them strictly increasing so PVOutput never sees energy go backwards.
                if (localDate != date || localTime <= lastTime) continue;
                if (!hasGeneration && !hasConsumption) continue;
                lastTime = localTime;

                var fraction = (double)k / slotsPerBucket;
                result.Add(new Status(
                    date,
                    localTime,
                    hasGeneration ? (int)Math.Round(cumulative + e * fraction, MidpointRounding.AwayFromZero) : null,
                    hasGeneration ? (int)Math.Round(Math.Max(0, b.PowerW ?? e / Bucket.Length.TotalHours), MidpointRounding.AwayFromZero) : null,
                    hasConsumption ? (int)Math.Round(cumulativeConsumption + ce * fraction, MidpointRounding.AwayFromZero) : null,
                    hasConsumption ? (int)Math.Round(Math.Max(0, b.ConsumptionPowerW ?? ce / Bucket.Length.TotalHours), MidpointRounding.AwayFromZero) : null,
                    includeVoltage && hasGeneration ? b.VoltageV : null));
            }

            cumulative += e;
            cumulativeConsumption += ce;
        }

        return result;
    }
}
