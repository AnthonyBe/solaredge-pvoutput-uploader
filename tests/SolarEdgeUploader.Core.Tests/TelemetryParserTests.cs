using SolarEdgeUploader.Core.SolarEdge;
using static SolarEdgeUploader.Core.Tests.TestSupport;

namespace SolarEdgeUploader.Core.Tests;

public class TelemetryParserTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 23, 0, 0, TimeSpan.Zero); // 10:00 AEDT

    [Fact]
    public void Inverters_are_summed_with_units_converted()
    {
        var b = TelemetryParser.ParseInverters(Fixture("inverters-telemetry.json"), []);

        Assert.Equal(3, b.Count);
        Assert.Equal([T0, T0.AddMinutes(15), T0.AddMinutes(30)], b.Select(x => x.StartUtc));
        Assert.Equal(1500, b[0].EnergyWh);   // 1000 Wh + 0.5 kWh
        Assert.Equal(6000, b[0].PowerW);     // 4000 W + 2 kW
        Assert.Equal(1100, b[1].EnergyWh);   // second inverter has no energy value here
        Assert.Equal(4400, b[1].PowerW);     // null power ignored
        Assert.Equal(1800, b[2].EnergyWh);
        Assert.Equal(7200, b[2].PowerW);
    }

    [Fact]
    public void Voltage_end_of_window_timestamps_are_moved_to_the_window_start_and_averaged()
    {
        var b = TelemetryParser.ParseInverters(Fixture("inverters-telemetry.json"), []);

        Assert.Equal(239, b[0].VoltageV);    // (240 + 238) / 2, both stamped 23:15 = end of the 23:00 window
        Assert.Equal(242, b[1].VoltageV);
        Assert.Equal(244, b[2].VoltageV);
    }

    [Fact]
    public void Serial_filter_keeps_only_listed_inverters_case_insensitively()
    {
        var b = TelemetryParser.ParseInverters(Fixture("inverters-telemetry.json"), ["7e1234b5-67"]);

        Assert.Equal(1000, b[0].EnergyWh);
        Assert.Equal(4000, b[0].PowerW);
        Assert.Equal(240, b[0].VoltageV);
    }

    [Theory]
    [InlineData("{\"inverters\": {}}")]
    [InlineData("{\"inverters\": {\"X\": {}}}")]
    [InlineData("{\"inverters\": {\"X\": {\"energy\": null}}}")]
    [InlineData("{\"inverters\": {\"X\": {\"energy\": {\"values\": [{\"timestamp\": \"bad\", \"value\": 1}, null, 5]}}}}")]
    public void A_valid_response_without_usable_values_gives_no_buckets(string json) =>
        Assert.Empty(TelemetryParser.ParseInverters(json, []));

    [Theory]
    [InlineData("")]
    [InlineData("{\"inverters\": {\"X\": {\"energy\": {\"values\": [")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"inverters\": null}")]
    [InlineData("{\"inverters\": {\"X\": null}}")]
    [InlineData("{\"inverters\": {\"X\": {\"energy\": 5}}}")]
    [InlineData("{\"inverters\": {\"X\": {\"energy\": {\"values\": {}}}}}")]
    public void Malformed_responses_fail_the_poll_instead_of_looking_empty(string json)
    {
        var e = Assert.Throws<SolarEdgeApiException>(() => TelemetryParser.ParseInverters(json, []));
        Assert.Contains("Unexpected SolarEdge telemetry response", e.Message, StringComparison.Ordinal);
        Assert.Equal(System.Net.HttpStatusCode.OK, e.Status);   // an answer, not a network failure: an update may fix it
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"meters\": {\"M\": null}}")]
    public void Malformed_meter_responses_also_fail(string json) =>
        Assert.Throws<SolarEdgeApiException>(() => TelemetryParser.ParseMeters(json));

    [Fact]
    public void Off_grid_timestamps_are_aligned_to_the_quarter_hour()
    {
        const string json = """{"inverters":{"A":{"energy":{"unit":"WH","values":[{"timestamp":"2026-12-02T23:07:30Z","value":5}]}}}}""";
        Assert.Equal(T0, TelemetryParser.ParseInverters(json, []).Single().StartUtc);
    }

    [Fact]
    public void Meters_give_consumption_only_with_offset_timestamps_converted_to_utc()
    {
        var b = TelemetryParser.ParseMeters(Fixture("meters-telemetry.json"));

        Assert.Equal(2, b.Count);
        Assert.Equal(T0, b[0].StartUtc);
        Assert.Equal(300, b[0].ConsumptionEnergyWh);
        Assert.Equal(1200, b[0].ConsumptionPowerW);
        Assert.Null(b[0].EnergyWh);
        Assert.Equal(450, b[1].ConsumptionEnergyWh);
    }
}
