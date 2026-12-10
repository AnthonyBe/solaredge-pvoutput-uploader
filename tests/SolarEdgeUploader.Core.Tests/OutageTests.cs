using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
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

/// <summary>
/// No data from SolarEdge for a while in daylight (inverter off, lost connection, platform behind): warn, back off,
/// and fetch the gap again once data is back. Modelled on 7–10 December 2026, when the inverter's breaker tripped at
/// about 14:15 and the service spent ~57 credits a day on empty answers without saying anything.
/// </summary>
public class OutageTests
{
    /// <summary>A SolarEdge that only "has" data for the blocks in <see cref="Available"/>, like the real API.</summary>
    private sealed class ScriptedSolarEdge : ISolarEdgeApi
    {
        public HashSet<DateTimeOffset> Available { get; } = [];
        public List<TimeWindow> InverterCalls { get; } = [];

        public void AddDaylight(DaylightWindows days, DateTimeOffset fromUtc, DateTimeOffset toUtc)
        {
            for (var t = QuarterHour.Floor(fromUtc); t < toUtc; t += QuarterHour.Length)
                if (days.SunUpTimeBetween(t, t + QuarterHour.Length) > TimeSpan.Zero) Available.Add(t);
        }

        public Task<string> GetInverterTelemetryAsync(TimeWindow range, IReadOnlyCollection<string> serials, CancellationToken ct)
        {
            InverterCalls.Add(range);
            var blocks = Available.Where(t => t >= range.Start && t < range.End).Order().ToList();
            if (blocks.Count == 0) return Task.FromResult("{\"inverters\":{}}");

            object Series(string unit, double value) => new
            {
                period = new { from = range.Start.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), to = range.End.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) },
                unit,
                resolution = "QUARTER_HOUR",
                values = blocks.Select(t => new { timestamp = t.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), value }).ToList(),
            };
            var json = JsonSerializer.Serialize(new { inverters = new Dictionary<string, object> { ["7E1234B5-67"] = new { power = Series("W", 2000), energy = Series("WH", 500) } } });
            return Task.FromResult(json);
        }

        public bool MetersFail { get; set; }

        public Task<string> GetMeterTelemetryAsync(TimeWindow range, CancellationToken ct) =>
            MetersFail ? throw new HttpRequestException("meters down") : Task.FromResult("{}");
    }

    private sealed class NullPvOutput : IPvOutputApi
    {
        public Task<BatchResult> AddBatchStatusAsync(IReadOnlyList<string> entries, CancellationToken ct) =>
            Task.FromResult(new BatchResult(BatchOutcome.Success, entries.ToDictionary(e => e[..14], _ => true)));
        public Task<string> GetSystemAsync(CancellationToken ct) => Task.FromResult("Test,5000");
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
        public IEnumerable<string> Warnings => Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message);
    }

    private sealed record Rig(UploaderEngine Engine, ScriptedSolarEdge SolarEdge, CreditLedger Ledger, CoverageState Coverage,
        FakeTimeProvider Time, ListLogger Log, PollPlanner Planner, DaylightWindows Days, UploaderOptions Options, BucketStore Buckets)
    {
        public async Task PollAt(DateTimeOffset at)
        {
            Time.SetUtcNow(at);
            await Engine.PollAsync(CancellationToken.None);
        }
    }

    private static Rig Make(TempDir dir, DateTimeOffset now, bool consumption = false)
    {
        var o = ValidOptions(dir.Path);
        o.SolarEdge.UploadConsumption = consumption;
        var time = new FakeTimeProvider(now);
        var days = new DaylightWindows(o.Location, o.ResolveTimeZone());
        var se = new ScriptedSolarEdge();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, days.LocalDate(now));
        var coverage = new CoverageState(dir.File("coverage.json"));
        var sent = new SentLog(dir.File("sent.json"));
        var log = new ListLogger();
        var store = new BucketStore(dir.File("buckets"), days);
        var engine = new UploaderEngine(o, se, store, coverage,
            new CoveragePlanner(days, o.Budget, o.PvOutput),
            new SlotBuilder(days, o.PvOutput.StatusIntervalMinutes, o.SolarEdge.UploadVoltage, o.SolarEdge.UploadConsumption),
            new StatusUploader(new NullPvOutput(), sent, o.PvOutput, time, log), sent, ledger, days, time, log);
        return new Rig(engine, se, ledger, coverage, time, log, new PollPlanner(o.Budget, o.SolarEdge, days), days, o, store);
    }

    private static readonly DateTimeOffset BreakerTrips = Local(2026, 12, 7, 14, 15);

    [Fact]
    public void Sun_up_time_ignores_the_night()
    {
        var days = SydneyDays;
        var overnight = days.SunUpTimeBetween(Local(2026, 12, 7, 20, 0), Local(2026, 12, 8, 5, 0));
        var wholeDay = days.SunUpTimeBetween(Local(2026, 12, 8, 0), Local(2026, 12, 9, 0));

        Assert.Equal(TimeSpan.Zero, overnight);
        Assert.InRange(wholeDay.TotalHours, 14, 14.5);   // Sydney, December
    }

    [Fact]
    public void An_evening_then_a_normal_dawn_is_not_an_outage()
    {
        // Last block 19:45-20:00 (sunset ~19:55); first poll next morning at 06:00 has no data yet: normal.
        var lastData = Local(2026, 12, 6, 20, 0);
        Assert.False(DataOutage.IsOutage(SydneyDays, new BudgetOptions(), lastData, Local(2026, 12, 7, 6, 0)));
        Assert.False(DataOutage.IsOutage(SydneyDays, new BudgetOptions(), lastData, Local(2026, 12, 7, 8, 0)));
        Assert.True(DataOutage.IsOutage(SydneyDays, new BudgetOptions(), lastData, Local(2026, 12, 7, 9, 0)));   // ~3.3 h of daylight
    }

    [Fact]
    public async Task Three_hours_of_daylight_without_data_logs_one_warning_a_day_naming_when_data_stopped()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 7, 10));
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 7, 5), BreakerTrips);

        for (var t = Local(2026, 12, 7, 10); t <= Local(2026, 12, 7, 19, 45); t += TimeSpan.FromMinutes(15))
            await rig.PollAt(t);

        var warning = Assert.Single(rig.Log.Warnings);
        Assert.Contains("SolarEdge has had no data since 2026-12-07 14:15", warning, StringComparison.Ordinal);
        Assert.Contains("\"Site not communicating\"", warning, StringComparison.Ordinal);
        Assert.Contains("check your inverter and its connection to SolarEdge", warning, StringComparison.Ordinal);
        Assert.Contains("check your internet connection", warning, StringComparison.Ordinal);
        Assert.Equal(BreakerTrips, rig.Coverage.LastGenerationDataUtc);

        // Next day, still nothing: one reminder.
        for (var t = Local(2026, 12, 8, 6); t <= Local(2026, 12, 8, 19, 45); t += TimeSpan.FromHours(1))
            await rig.PollAt(t);
        Assert.Equal(2, rig.Log.Warnings.Count());
    }

    [Fact]
    public async Task No_warning_before_three_hours_of_daylight()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 7, 10));
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 7, 5), BreakerTrips);

        for (var t = Local(2026, 12, 7, 10); t <= Local(2026, 12, 7, 17, 0); t += TimeSpan.FromMinutes(15))
            await rig.PollAt(t);

        Assert.Empty(rig.Log.Warnings);   // 14:15 → 17:00 is under 3 hours
    }

    [Fact]
    public void Polling_backs_off_during_an_outage_and_says_why()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 8, 10));
        rig.Ledger.RecordPoll(Local(2026, 12, 8, 9, 0));

        var normal = rig.Planner.Plan(Local(2026, 12, 8, 10), rig.Ledger, Local(2026, 12, 8, 9, 30));
        var outage = rig.Planner.Plan(Local(2026, 12, 8, 10), rig.Ledger, BreakerTrips);

        Assert.Equal(TimeSpan.FromMinutes(15), normal.Interval);
        Assert.Equal(TimeSpan.FromMinutes(60), outage.Interval);
        Assert.Contains("no inverter data from SolarEdge since 2026-12-07 14:15", outage.Reason, StringComparison.Ordinal);
        Assert.Equal(Local(2026, 12, 8, 10), outage.NextPollUtc);   // an hour after the last poll
    }

    [Fact]
    public async Task When_data_comes_back_the_gap_is_fetched_again_and_late_readings_are_kept()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 7, 12));
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 7, 5), BreakerTrips);
        for (var t = Local(2026, 12, 7, 12); t <= Local(2026, 12, 7, 19, 45); t += TimeSpan.FromMinutes(15))
            await rig.PollAt(t);

        // An internet outage, not a breaker: the inverter kept its readings. It reconnects at 10:00 the next day and
        // sends live data first; the stored readings reach SolarEdge a little later.
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 8, 10), Local(2026, 12, 8, 10, 15));
        await rig.PollAt(Local(2026, 12, 8, 10, 15));

        var gap = Assert.Single(rig.Coverage.Gaps);
        Assert.Equal(BreakerTrips, gap.FromUtc);
        Assert.Equal(Local(2026, 12, 8, 10), gap.ToUtc);
        Assert.Equal(Local(2026, 12, 8, 11, 15), gap.NextAttemptUtc);
        Assert.Contains(rig.Log.Entries, e => e.Message.StartsWith("SolarEdge data is back", StringComparison.Ordinal));

        rig.SolarEdge.AddDaylight(rig.Days, BreakerTrips, Local(2026, 12, 8, 11, 30));   // the backlog arrives
        rig.SolarEdge.InverterCalls.Clear();
        await rig.PollAt(Local(2026, 12, 8, 11, 30));

        Assert.Contains(rig.SolarEdge.InverterCalls, c => c.Start <= BreakerTrips);   // the gap was requested again
        var recovered = rig.Buckets.Load(new DateOnly(2026, 12, 7)).Single(b => b.StartUtc == Local(2026, 12, 7, 16, 0));
        Assert.Equal(500, recovered.EnergyWh);                                          // and the late readings were kept
        Assert.Equal(Local(2026, 12, 8, 11, 30), rig.Coverage.LastGenerationDataUtc);
        var retry = Assert.Single(rig.Coverage.Gaps);                                 // one more try tomorrow
        Assert.Equal(1, retry.AttemptsLeft);
        Assert.Equal(Local(2026, 12, 9, 11, 30), retry.NextAttemptUtc);
        Assert.Single(rig.Coverage.Gaps);                                              // re-fetched data didn't create a new gap

        await rig.PollAt(Local(2026, 12, 9, 11, 30));
        Assert.Empty(rig.Coverage.Gaps);
    }

    [Fact]
    public async Task A_gap_inside_one_response_is_found_too()
    {
        // The PC was off over the outage: the first poll afterwards gets data from before and after it in one response.
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 8, 9, 0));
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 8, 6), Local(2026, 12, 8, 9, 0));
        await rig.PollAt(Local(2026, 12, 8, 9, 0));

        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 8, 9, 0), Local(2026, 12, 8, 10, 0));    // then nothing 10:00-14:00
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 8, 14, 0), Local(2026, 12, 8, 14, 15));
        await rig.PollAt(Local(2026, 12, 8, 14, 15));

        var gap = Assert.Single(rig.Coverage.Gaps);
        Assert.Equal((Local(2026, 12, 8, 10, 0), Local(2026, 12, 8, 14, 0)), (gap.FromUtc, gap.ToUtc));
        Assert.Equal(Local(2026, 12, 8, 14, 15), rig.Coverage.LastGenerationDataUtc);
    }

    [Fact]
    public async Task Generation_data_is_tracked_even_when_the_meter_request_after_it_fails()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 8, 13), consumption: true);
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 8, 6), Local(2026, 12, 8, 13));
        rig.SolarEdge.MetersFail = true;

        await Assert.ThrowsAsync<HttpRequestException>(() => rig.PollAt(Local(2026, 12, 8, 13)));

        Assert.Equal(Local(2026, 12, 8, 13), rig.Coverage.LastGenerationDataUtc);
    }

    [Fact]
    public async Task An_ordinary_night_is_not_recorded_as_a_gap()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 6, 18));
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 6, 5), Local(2026, 12, 7, 23, 59));

        foreach (var t in new[] { Local(2026, 12, 6, 18), Local(2026, 12, 6, 19, 45), Local(2026, 12, 6, 20, 30), Local(2026, 12, 7, 6), Local(2026, 12, 7, 6, 15) })
            await rig.PollAt(t);

        Assert.Empty(rig.Coverage.Gaps);
        Assert.Empty(rig.Log.Warnings);
    }

    [Fact]
    public async Task Gaps_older_than_PVOutput_accepts_are_dropped()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 25, 12));
        rig.Coverage.Gaps = [new DataGap(Local(2026, 12, 7, 14), Local(2026, 12, 8, 10), Local(2026, 12, 8, 11), 1)];

        await rig.PollAt(Local(2026, 12, 25, 12));

        Assert.Empty(rig.Coverage.Gaps);
    }

    [Fact]
    public void Outage_settings_are_validated()
    {
        using var dir = new TempDir();
        var o = ValidOptions(dir.Path);
        o.Budget.NoDataWarningHours = 0;
        o.Budget.OutagePollMinutes = 0;

        var errors = o.Validate().ToList();

        Assert.Contains(errors, e => e.Contains("NoDataWarningHours", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("OutagePollMinutes", StringComparison.Ordinal));
    }
}
