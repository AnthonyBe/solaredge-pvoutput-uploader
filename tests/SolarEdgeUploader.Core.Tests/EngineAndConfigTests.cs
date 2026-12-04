using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SolarEdgeUploader.Core.Budget;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Data;
using SolarEdgeUploader.Core.Engine;
using SolarEdgeUploader.Core.SolarEdge;
using SolarEdgeUploader.Core.Time;
using SolarEdgeUploader.Core.Upload;
using static SolarEdgeUploader.Core.Tests.TestSupport;

namespace SolarEdgeUploader.Core.Tests;

public class UploaderEngineTests
{
    private sealed class FakeSolarEdge(string inverterJson, string meterJson = "{}") : ISolarEdgeApi
    {
        public List<TimeWindow> InverterCalls { get; } = [];
        public List<TimeWindow> MeterCalls { get; } = [];

        public Task<string> GetInverterTelemetryAsync(TimeWindow range, IReadOnlyCollection<string> serials, CancellationToken ct)
        {
            InverterCalls.Add(range);
            return Task.FromResult(inverterJson);
        }

        public Task<string> GetMeterTelemetryAsync(TimeWindow range, CancellationToken ct)
        {
            MeterCalls.Add(range);
            return Task.FromResult(meterJson);
        }
    }

    private sealed class FakePvOutput : IPvOutputApi
    {
        public List<string> Entries { get; } = [];
        public Task<BatchResult> AddBatchStatusAsync(IReadOnlyList<string> entries, CancellationToken ct)
        {
            Entries.AddRange(entries);
            return Task.FromResult(new BatchResult(BatchOutcome.Success, entries.ToDictionary(e => e[..14], _ => true)));
        }
        public Task<string> GetSystemAsync(CancellationToken ct) => Task.FromResult("Test,5000");
    }

    private sealed record Rig(UploaderEngine Engine, FakeSolarEdge SolarEdge, FakePvOutput PvOutput, CreditLedger Ledger, CoverageState Coverage, FakeTimeProvider Time);

    private static Rig Make(TempDir dir, DateTimeOffset now, Action<UploaderOptions>? configure = null, string? meterJson = null)
    {
        var o = ValidOptions(dir.Path);
        configure?.Invoke(o);
        var time = new FakeTimeProvider(now);
        var days = new DaylightWindows(o.Location, o.ResolveTimeZone());
        var se = new FakeSolarEdge(Fixture("inverters-telemetry.json"), meterJson ?? "{}");
        var pvo = new FakePvOutput();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, days.LocalDate(now));
        var coverage = new CoverageState(dir.File("coverage.json"));
        var sent = new SentLog(dir.File("sent.json"));
        var engine = new UploaderEngine(o, se, new BucketStore(dir.File("buckets"), days), coverage,
            new CoveragePlanner(days, o.Budget, o.PvOutput),
            new SlotBuilder(days, o.PvOutput.StatusIntervalMinutes, o.SolarEdge.UploadVoltage, o.SolarEdge.UploadConsumption),
            new StatusUploader(pvo, sent, o.PvOutput, time, NullLogger.Instance), sent, ledger, days, time, NullLogger.Instance);
        return new Rig(engine, se, pvo, ledger, coverage, time);
    }

    [Fact]
    public async Task A_poll_fetches_todays_daylight_once_and_uploads_5_minute_generation_statuses()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 3, 11));

        var poll = await rig.Engine.PollAsync(CancellationToken.None);
        await rig.Engine.UploadPendingAsync(CancellationToken.None);

        Assert.Equal(1, poll.Calls);
        Assert.Equal(3, poll.Buckets);
        Assert.Equal(
            ["20261203,10:05,500,6000", "20261203,10:10,1000,6000", "20261203,10:15,1500,6000",
             "20261203,10:20,1867,4400", "20261203,10:25,2233,4400", "20261203,10:30,2600,4400",
             "20261203,10:35,3200,7200", "20261203,10:40,3800,7200", "20261203,10:45,4400,7200"],
            rig.PvOutput.Entries);
        Assert.Equal(Local(2026, 12, 3, 11), rig.Coverage.GenerationCoveredUntilUtc);
        Assert.Equal(Local(2026, 12, 3, 11), rig.Ledger.LastPollUtc);
    }

    [Fact]
    public async Task The_next_poll_rereads_only_the_overlap_and_unchanged_statuses_are_not_resent()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 3, 11));
        await rig.Engine.PollAsync(CancellationToken.None);
        await rig.Engine.UploadPendingAsync(CancellationToken.None);
        var uploaded = rig.PvOutput.Entries.Count;

        rig.Time.Advance(TimeSpan.FromMinutes(20));
        await rig.Engine.PollAsync(CancellationToken.None);
        await rig.Engine.UploadPendingAsync(CancellationToken.None);

        Assert.Equal(new TimeWindow(Local(2026, 12, 3, 10, 30), Local(2026, 12, 3, 11, 20)), rig.SolarEdge.InverterCalls[1]);
        Assert.Equal(uploaded, rig.PvOutput.Entries.Count);
    }

    [Fact]
    public async Task Consumption_adds_a_meter_call_and_v3_v4()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 3, 11), o => o.SolarEdge.UploadConsumption = true, Fixture("meters-telemetry.json"));

        var poll = await rig.Engine.PollAsync(CancellationToken.None);
        await rig.Engine.UploadPendingAsync(CancellationToken.None);

        Assert.Equal(2, poll.Calls);
        Assert.Single(rig.SolarEdge.MeterCalls);
        Assert.Equal("20261203,10:05,500,6000,100,1200", rig.PvOutput.Entries[0]);
    }

    [Fact]
    public async Task A_large_backlog_is_spread_over_several_polls()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 3, 11), o => o.Budget.MaxCallsPerPoll = 2);
        rig.Coverage.GenerationCoveredUntilUtc = Local(2026, 11, 29, 12);

        var first = await rig.Engine.PollAsync(CancellationToken.None);

        Assert.Equal(2, first.Calls);
        Assert.True(first.MoreToFetch);
        Assert.True(rig.Coverage.GenerationCoveredUntilUtc > Local(2026, 11, 29, 12));
        Assert.True(rig.Coverage.GenerationCoveredUntilUtc < Local(2026, 12, 3, 0));
    }

    [Fact]
    public async Task A_poll_spends_no_more_than_the_planner_allows()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 3, 11));
        rig.Coverage.GenerationCoveredUntilUtc = Local(2026, 11, 29, 12);

        var poll = await rig.Engine.PollAsync(CancellationToken.None, maxCalls: 1);   // the rest is reserved

        Assert.Equal(1, poll.Calls);
        Assert.True(poll.MoreToFetch);
    }

    [Fact]
    public async Task Polling_stops_before_exceeding_the_monthly_allowance()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 3, 11));
        rig.Ledger.RecordCall(2000);

        var poll = await rig.Engine.PollAsync(CancellationToken.None);

        Assert.Equal(0, poll.Calls);
        Assert.Empty(rig.SolarEdge.InverterCalls);
    }
}

public class ConfigTests
{
    [Fact]
    public void The_sample_config_binds_and_validates()
    {
        var o = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "uploader.sample.json"))
            .Build()
            .Get<UploaderOptions>()!;
        if (!OperatingSystem.IsWindows()) o.DataDirectory = "/var/lib/solaredge-uploader";   // the sample's C:\ path isn't absolute on Linux

        Assert.Empty(o.Validate());
        Assert.Equal(ApiTier.Free, o.Budget.Tier);
        Assert.Equal(5, o.PvOutput.StatusIntervalMinutes);
        Assert.Equal("Australia/Sydney", o.TimeZone);
        Assert.True(o.Budget.EffectiveDaylightOnly);
    }

    [Theory]
    [InlineData(10, "StatusIntervalMinutes")]
    [InlineData(5, null)]
    [InlineData(15, null)]
    public void Status_interval_must_divide_15_minutes(int interval, string? error)
    {
        using var dir = new TempDir();
        var o = ValidOptions(dir.Path);
        o.PvOutput.StatusIntervalMinutes = interval;
        var errors = o.Validate().ToList();
        if (error is null) Assert.Empty(errors);
        else Assert.Contains(errors, e => e.Contains(error, StringComparison.Ordinal));
    }

    [Fact]
    public void Missing_and_inconsistent_settings_are_reported()
    {
        var o = new UploaderOptions
        {
            Budget = new BudgetOptions { Tier = ApiTier.Custom, MinPollMinutes = 5, BudgetFraction = 1.5 },
            TimeZone = "Not/AZone",
        };
        var errors = string.Join('\n', o.Validate());

        foreach (var expected in new[] { "ClientId", "ClientSecret", "ApiKey", "SystemId", "Custom", "MinPollMinutes", "BudgetFraction", "Latitude", "Not/AZone" })
            Assert.Contains(expected, errors, StringComparison.Ordinal);
    }

    [Fact]
    public void Paid_tiers_default_to_polling_around_the_clock()
    {
        Assert.False(new BudgetOptions { Tier = ApiTier.BusinessGrowth }.EffectiveDaylightOnly);
        Assert.True(new BudgetOptions { Tier = ApiTier.BusinessGrowth, DaylightOnly = true }.EffectiveDaylightOnly);
    }
}
