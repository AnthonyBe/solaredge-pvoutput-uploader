using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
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

        public Exception? MeterError { get; set; }

        /// <summary>Overrides the answer to some requests (or throws); null for the normal one.</summary>
        public Func<TimeWindow, string?>? Answer { get; set; }

        public void AddDaylight(DaylightWindows days, DateTimeOffset fromUtc, DateTimeOffset toUtc)
        {
            for (var t = QuarterHour.Floor(fromUtc); t < toUtc; t += QuarterHour.Length)
                if (days.SunUpTimeBetween(t, t + QuarterHour.Length) > TimeSpan.Zero) Available.Add(t);
        }

        public Task<string> GetInverterTelemetryAsync(TimeWindow range, IReadOnlyCollection<string> serials, CancellationToken ct)
        {
            InverterCalls.Add(range);
            if (Answer?.Invoke(range) is { } answer) return Task.FromResult(answer);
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
            MeterError is not null ? throw MeterError : MetersFail ? throw new HttpRequestException("meters down") : Task.FromResult("{\"meters\":{}}");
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
        Assert.Empty(rig.Coverage.Gaps);                                                // filled: no second try, no new gap
        Assert.Contains(rig.Log.Entries, e => e.Message == "Gap filled: SolarEdge now has the data for 2026-12-07 14:15 to 2026-12-08 10:00");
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

    /// <summary>The service was off from 14 December, 17:45, to 23 December, 11:00, while SolarEdge kept getting data.</summary>
    private static Rig OffForNineDays(TempDir dir, bool consumption = false)
    {
        var now = Local(2026, 12, 23, 11, 0);
        var rig = Make(dir, now, consumption);
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 14, 0, 0), now);
        rig.Coverage.GenerationCoveredUntilUtc = rig.Coverage.LastGenerationDataUtc = Local(2026, 12, 14, 17, 45);
        if (consumption) rig.Coverage.ConsumptionCoveredUntilUtc = Local(2026, 12, 14, 17, 45);
        return rig;
    }

    [Fact]
    public async Task A_catch_up_reports_what_it_fetched_what_is_next_and_when_it_is_done()
    {
        using var dir = new TempDir();
        var rig = OffForNineDays(dir);
        var start = rig.Engine.GetCatchUp();
        Assert.NotNull(start);
        Assert.Equal(Local(2026, 12, 14, 17, 45), start.FetchedUntilUtc);
        Assert.Equal((start.RequestsLeft + 5) / 6, start.PollsLeft);

        var polls = 0;
        for (var c = start; c is not null; c = rig.Engine.GetCatchUp(), polls++)
        {
            Assert.True(polls < 10);
            rig.SolarEdge.InverterCalls.Clear();
            await rig.PollAt(rig.Time.GetUtcNow().AddMinutes(20));
            Assert.Equal(c.NextFromUtc, rig.SolarEdge.InverterCalls[0].Start);   // it did what it said
            if (rig.Engine.GetCatchUp() is not null) Assert.Equal(c.NextToUtc, rig.SolarEdge.InverterCalls[^1].End);
        }

        Assert.Equal(start.PollsLeft, polls);
        Assert.Contains(rig.Log.Entries, e => e.Message.StartsWith("Fetched generation data from SolarEdge for 2026-12-14 17:15 to ", StringComparison.Ordinal));
        Assert.Empty(rig.Log.Warnings);
    }

    [Fact]
    public async Task A_catch_up_is_not_mistaken_for_an_outage()
    {
        using var dir = new TempDir();
        var rig = OffForNineDays(dir);

        await rig.PollAt(rig.Time.GetUtcNow());

        Assert.NotNull(rig.Engine.GetCatchUp());
        var now = rig.Time.GetUtcNow();
        Assert.Contains("no inverter data", rig.Planner.Plan(now, rig.Ledger, rig.Coverage.LastGenerationDataUtc).Reason, StringComparison.Ordinal);   // the 0.1.5 mistake
        var plan = rig.Planner.Plan(now, rig.Ledger, rig.Engine.LastDataForOutageCheck());
        Assert.DoesNotContain("no inverter data", plan.Reason, StringComparison.Ordinal);
        Assert.True(plan.Interval < TimeSpan.FromMinutes(rig.Options.Budget.OutagePollMinutes));
    }

    [Fact]
    public async Task A_real_outage_is_still_noticed_and_is_not_called_a_catch_up()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 7, 12, 0));
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 7, 0, 0), BreakerTrips);
        for (var t = Local(2026, 12, 7, 12, 0); t <= Local(2026, 12, 7, 19, 0); t = t.AddHours(1)) await rig.PollAt(t);

        Assert.Null(rig.Engine.GetCatchUp());
        Assert.Equal(BreakerTrips, rig.Engine.LastDataForOutageCheck());
        Assert.Single(rig.Log.Warnings);
    }

    [Fact]
    public async Task Normal_polling_and_the_first_poll_of_the_day_are_not_a_catch_up()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 7, 18, 0));
        await rig.PollAt(Local(2026, 12, 7, 20, 30));
        rig.Time.SetUtcNow(Local(2026, 12, 8, 6, 0));
        Assert.Null(rig.Engine.GetCatchUp());
    }

    [Fact]
    public async Task With_consumption_the_catch_up_covers_both()
    {
        using var dir = new TempDir();
        var rig = OffForNineDays(dir, consumption: true);
        var sawConsumption = false;
        for (var i = 0; i < 15 && rig.Engine.GetCatchUp() is { } c; i++)
        {
            sawConsumption |= c.Consumption;
            await rig.PollAt(rig.Time.GetUtcNow().AddMinutes(20));
        }
        Assert.True(sawConsumption);
        Assert.Null(rig.Engine.GetCatchUp());
    }

    [Fact]
    public async Task The_upload_summary_gives_the_first_and_last_status_times()
    {
        using var dir = new TempDir();
        var rig = OffForNineDays(dir);
        await rig.PollAt(rig.Time.GetUtcNow());

        var summary = await rig.Engine.UploadPendingAsync(CancellationToken.None);

        Assert.StartsWith("2026-12-14 17:", summary.FirstSent, StringComparison.Ordinal);
        Assert.Contains(rig.Log.Entries, e => e.Message.Contains($", {summary.FirstSent} to {summary.LastSent} (0 rejected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task At_the_hourly_cap_uploads_pause_once_until_the_time_given()
    {
        using var dir = new TempDir();
        var rig = OffForNineDays(dir);
        rig.Options.PvOutput.MaxRequestsPerHour = 5;
        await rig.PollAt(rig.Time.GetUtcNow());
        var start = rig.Time.GetUtcNow();

        var first = await rig.Engine.UploadPendingAsync(CancellationToken.None);

        Assert.Equal(5 * rig.Options.PvOutput.BatchSize, first.Sent);
        Assert.Equal(start.AddHours(1).AddSeconds(1), first.RetryAtUtc);
        Assert.True(first.DoneByUtc > first.RetryAtUtc);   // more than another hour's worth
        Assert.True(string.CompareOrdinal(first.FirstPending, first.LastSent) > 0);
        Assert.Contains(rig.Log.Entries, e => e.Message.Contains("Continuing at 2026-12-23 12:00; these should all be uploaded by about", StringComparison.Ordinal));
        Assert.Empty(rig.Log.Warnings);   // expected, so not a warning

        // Trying at the times given finishes when it said it would.
        var summary = first;
        while (summary.RetryAtUtc is { } at)
        {
            rig.Time.SetUtcNow(at);
            summary = await rig.Engine.UploadPendingAsync(CancellationToken.None);
            Assert.True(summary.Sent > 0);
        }
        Assert.InRange(rig.Time.GetUtcNow() - first.DoneByUtc!.Value, TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task The_outage_warning_says_when_the_next_check_is()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 7, 12, 0));
        rig.Engine.NextPollAfter = now => rig.Planner.Plan(now, rig.Ledger, rig.Engine.LastDataForOutageCheck()).NextPollUtc;
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 7, 0, 0), BreakerTrips);
        for (var t = Local(2026, 12, 7, 12, 0); t <= Local(2026, 12, 7, 18, 0); t = t.AddHours(1)) await rig.PollAt(t);

        Assert.Contains("checked every 60 minutes (next at 2026-12-07 19:00) to save credits", Assert.Single(rig.Log.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void The_last_catch_up_poll_estimate_uses_todays_final_poll()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 23, 12, 0));
        var window = rig.Days.PollingWindows(new DateOnly(2026, 12, 23), daylightOnly: true)[^1];
        var quarter = TimeSpan.FromMinutes(15);

        Assert.Equal(rig.Planner.FinalPollFor(window), rig.Planner.EstimatePoll(window.End.AddMinutes(-5), quarter, 1));
        Assert.Equal(Local(2026, 12, 23, 12, 30), rig.Planner.EstimatePoll(Local(2026, 12, 23, 12, 0), quarter, 2));
        Assert.Equal(new DateOnly(2026, 12, 24), rig.Days.LocalDate(rig.Planner.EstimatePoll(window.End.AddMinutes(-5), quarter, 2)));
    }

    [Fact]
    public async Task The_next_step_for_consumption_allows_for_the_generation_request_before_it()
    {
        using var dir = new TempDir();
        var rig = OffForNineDays(dir, consumption: true);
        rig.Options.Budget.MaxCallsPerPoll = 2;
        rig.Coverage.GenerationCoveredUntilUtc = Local(2026, 12, 23, 10, 45);

        var next = rig.Engine.GetCatchUp();
        Assert.True(next is { Consumption: true });
        await rig.PollAt(rig.Time.GetUtcNow());

        Assert.Equal(CoveragePlanner.CoveredAfterFetch(next.NextToUtc), rig.Coverage.ConsumptionCoveredUntilUtc);
    }

    /// <summary>Confirms only the first status of its first batch, then everything.</summary>
    private sealed class ForgetfulPvOutput : IPvOutputApi
    {
        private bool _forgot;
        public Task<BatchResult> AddBatchStatusAsync(IReadOnlyList<string> entries, CancellationToken ct)
        {
            var confirmed = _forgot ? entries : entries.Take(1);
            _forgot = true;
            return Task.FromResult(new BatchResult(BatchOutcome.Success, confirmed.ToDictionary(e => e[..14], _ => true)));
        }
        public Task<string> GetSystemAsync(CancellationToken ct) => Task.FromResult("Test,5000");
    }

    [Fact]
    public async Task Unconfirmed_statuses_count_in_what_is_waiting_and_when_it_finishes()
    {
        using var dir = new TempDir();
        var time = new FakeTimeProvider(Local(2026, 12, 23, 12, 0));
        var options = new PvOutputOptions { MaxRequestsPerHour = 1 };
        var uploader = new StatusUploader(new ForgetfulPvOutput(), new SentLog(dir.File("sent.json")), options, time, NullLogger.Instance);
        var statuses = Enumerable.Range(1, 40).Select(i => new Status(new DateOnly(2026, 12, 23), new TimeOnly(8, 0).AddMinutes(5 * i), i, i, null, null, null)).ToList();

        var summary = await uploader.UploadAsync(statuses, CancellationToken.None);
        Assert.Equal(39, summary.Pending);
        Assert.Equal("2026-12-23 08:10", summary.FirstPending);
        var doneBy = summary.DoneByUtc;
        Assert.True(doneBy > summary.RetryAtUtc);

        while (summary.RetryAtUtc is { } at)
        {
            time.SetUtcNow(at);
            summary = await uploader.UploadAsync(statuses, CancellationToken.None);
        }
        Assert.InRange(time.GetUtcNow() - doneBy!.Value, TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Uploads_dont_wait_much_past_the_first_free_request()
    {
        using var dir = new TempDir();
        var start = Local(2026, 12, 23, 12, 0);
        var time = new FakeTimeProvider(start);
        var options = new PvOutputOptions { MaxRequestsPerHour = 2 };
        var uploader = new StatusUploader(new NullPvOutput(), new SentLog(dir.File("sent.json")), options, time, NullLogger.Instance);
        List<Status> Statuses(int n) => Enumerable.Range(1, n).Select(i => new Status(new DateOnly(2026, 12, 23), new TimeOnly(0, 0).AddMinutes(5 * i), i, i, null, null, null)).ToList();

        await uploader.UploadAsync(Statuses(1), CancellationToken.None);
        time.SetUtcNow(start.AddMinutes(50));
        await uploader.UploadAsync(Statuses(2), CancellationToken.None);
        var summary = await uploader.UploadAsync(Statuses(100), CancellationToken.None);

        Assert.InRange(summary.RetryAtUtc!.Value, start.AddMinutes(60), start.AddMinutes(66));
    }

    /// <summary>Up to date at 14:15 on 23 December, with a gap from 14 to 15 December due to be fetched again.</summary>
    private static Rig UpToDateWithAnOldGap(TempDir dir)
    {
        var now = Local(2026, 12, 23, 14, 15);
        var rig = Make(dir, now);
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 23, 0, 0), now);
        rig.Coverage.GenerationCoveredUntilUtc = rig.Coverage.LastGenerationDataUtc = Local(2026, 12, 23, 14, 0);
        rig.Coverage.Gaps = [new DataGap(Local(2026, 12, 14, 17, 0), Local(2026, 12, 15, 14, 45), now, 2)];
        return rig;
    }

    [Fact]
    public async Task Only_the_gap_is_fetched_again_not_everything_after_it()
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);

        await rig.PollAt(rig.Time.GetUtcNow());

        Assert.Equal(3, rig.SolarEdge.InverterCalls.Count);   // the regular one, then 14 December's evening and the 15th
        Assert.All(rig.SolarEdge.InverterCalls.Skip(1), c => Assert.InRange(c.End, Local(2026, 12, 14, 17, 0), Local(2026, 12, 15, 14, 45)));
        Assert.Equal(Local(2026, 12, 23, 14, 15), rig.Coverage.GenerationCoveredUntilUtc);   // the main cursor didn't move back
        Assert.Null(rig.Engine.GetCatchUp());
    }

    [Fact]
    public async Task A_gap_still_empty_is_tried_once_more_and_then_dropped()
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);

        await rig.PollAt(rig.Time.GetUtcNow());
        var gap = Assert.Single(rig.Coverage.Gaps);
        Assert.Equal((1, Local(2026, 12, 24, 14, 15), null), (gap.AttemptsLeft, gap.NextAttemptUtc, gap.FetchedUntilUtc));
        Assert.Contains(rig.Log.Entries, e => e.Message.EndsWith("Trying once more at the first poll after 2026-12-24 14:15", StringComparison.Ordinal));

        await rig.PollAt(Local(2026, 12, 24, 14, 15));
        Assert.Empty(rig.Coverage.Gaps);
        Assert.Contains(rig.Log.Entries, e => e.Message.Contains("won't be tried again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_partly_filled_gap_is_tried_again()
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 14, 17, 0), Local(2026, 12, 15, 9, 0));   // still nothing 09:00-14:45

        await rig.PollAt(rig.Time.GetUtcNow());

        Assert.Equal(1, Assert.Single(rig.Coverage.Gaps).AttemptsLeft);
    }

    [Fact]
    public async Task A_gap_cut_short_by_the_cap_carries_on_at_the_next_poll()
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);
        rig.Options.Budget.MaxCallsPerPoll = 2;

        var first = await rig.Engine.PollAsync(CancellationToken.None);
        Assert.True(first.MoreToFetch);
        Assert.Equal((2, rig.SolarEdge.InverterCalls[1].End), (Assert.Single(rig.Coverage.Gaps).AttemptsLeft, rig.Coverage.Gaps[0].FetchedUntilUtc));

        await rig.PollAt(rig.Time.GetUtcNow().AddMinutes(15));
        Assert.True(rig.SolarEdge.InverterCalls[3].Start >= rig.SolarEdge.InverterCalls[1].End);   // nothing fetched twice
        Assert.Equal(1, Assert.Single(rig.Coverage.Gaps).AttemptsLeft);
        Assert.Single(rig.Log.Entries, e => e.Message.Contains("from SolarEdge again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_catch_up_comes_before_an_old_gap()
    {
        using var dir = new TempDir();
        var rig = OffForNineDays(dir);
        rig.Coverage.Gaps = [new DataGap(Local(2026, 12, 11, 6, 30), Local(2026, 12, 12, 5, 30), rig.Time.GetUtcNow(), 2)];
        var next = rig.Engine.GetCatchUp()!;

        await rig.PollAt(rig.Time.GetUtcNow());

        Assert.Equal(next.NextFromUtc, rig.SolarEdge.InverterCalls[0].Start);
        Assert.Equal(next.NextToUtc, rig.SolarEdge.InverterCalls[^1].End);
    }

    [Fact]
    public async Task The_outage_warning_is_logged_even_if_the_next_poll_time_cant_be_worked_out()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 7, 12, 0));
        rig.Engine.NextPollAfter = _ => throw new IOException("locked");
        rig.Engine.NewerVersionHint = () => " Version 9.9.9 is available";
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 7, 0, 0), BreakerTrips);
        for (var t = Local(2026, 12, 7, 12, 0); t <= Local(2026, 12, 7, 18, 0); t = t.AddHours(1)) await rig.PollAt(t);

        Assert.EndsWith("Version 9.9.9 is available", Assert.Single(rig.Log.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Staggered_uploads_finish_when_the_estimate_says()
    {
        using var dir = new TempDir();
        var start = Local(2026, 12, 23, 12, 0);
        var time = new FakeTimeProvider(start);
        var uploader = new StatusUploader(new NullPvOutput(), new SentLog(dir.File("sent.json")), new PvOutputOptions { MaxRequestsPerHour = 2 }, time, NullLogger.Instance);
        List<Status> Statuses(int n) => Enumerable.Range(1, n).Select(i => new Status(new DateOnly(2026, 12, 22), new TimeOnly(0, 0).AddMinutes(5 * i), i, i, null, null, null)).ToList();

        await uploader.UploadAsync(Statuses(1), CancellationToken.None);
        time.SetUtcNow(start.AddMinutes(50));
        await uploader.UploadAsync(Statuses(2), CancellationToken.None);
        var summary = await uploader.UploadAsync(Statuses(200), CancellationToken.None);
        var doneBy = summary.DoneByUtc;
        while (summary.RetryAtUtc is { } at)
        {
            time.SetUtcNow(at);
            summary = await uploader.UploadAsync(Statuses(200), CancellationToken.None);
        }

        Assert.Equal(doneBy, time.GetUtcNow());
    }

    [Fact]
    public void When_the_next_poll_only_does_generation_its_whole_range_is_shown()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 23, 6, 30), consumption: true);
        rig.Options.Budget.MaxCallsPerPoll = 2;
        rig.Coverage.GenerationCoveredUntilUtc = Local(2026, 12, 22, 19, 45);
        rig.Coverage.ConsumptionCoveredUntilUtc = Local(2026, 12, 20, 12, 0);

        var next = rig.Engine.GetCatchUp();

        Assert.True(next is { Consumption: true });
        Assert.Equal(Local(2026, 12, 23, 6, 30), next.NextToUtc);
    }

    private static bool IsOld(TimeWindow w) => w.End < Local(2026, 12, 20, 0, 0);

    [Fact]
    public async Task An_unreadable_answer_for_a_gap_counts_as_a_try_and_doesnt_fail_the_poll()
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);
        rig.SolarEdge.Answer = w => IsOld(w) ? "[]" : null;

        for (var i = 0; i < 20; i++) await rig.PollAt(Local(2026, 12, 23, 14, 15).AddMinutes(15 * i));
        Assert.Single(rig.SolarEdge.InverterCalls, IsOld);   // it costs a credit, so not at every poll
        Assert.Equal(1, Assert.Single(rig.Coverage.Gaps).AttemptsLeft);

        await rig.PollAt(Local(2026, 12, 24, 14, 15));
        Assert.Empty(rig.Coverage.Gaps);
        Assert.Equal(2, rig.SolarEdge.InverterCalls.Count(IsOld));
    }

    [Fact]
    public async Task A_refused_gap_request_is_put_off_for_an_hour_without_losing_a_try()
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);
        rig.SolarEdge.Answer = w => IsOld(w) ? throw new SolarEdgeApiException(System.Net.HttpStatusCode.BadGateway, "502") : null;

        await rig.PollAt(Local(2026, 12, 23, 14, 15));
        await rig.PollAt(Local(2026, 12, 23, 14, 30));
        Assert.Single(rig.SolarEdge.InverterCalls, IsOld);
        var gap = Assert.Single(rig.Coverage.Gaps);
        Assert.Equal((2, Local(2026, 12, 23, 15, 15)), (gap.AttemptsLeft, gap.NextAttemptUtc));

        rig.SolarEdge.Answer = null;
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 14, 17, 0), Local(2026, 12, 15, 14, 45));
        await rig.PollAt(Local(2026, 12, 23, 15, 15));
        Assert.Empty(rig.Coverage.Gaps);
    }

    [Fact]
    public async Task One_bad_gap_doesnt_stop_the_next_from_being_fetched()
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);
        var later = new DataGap(Local(2026, 12, 21, 9, 0), Local(2026, 12, 21, 12, 0), rig.Time.GetUtcNow(), 2);
        rig.Coverage.Gaps = [.. rig.Coverage.Gaps, later];
        rig.SolarEdge.AddDaylight(rig.Days, later.FromUtc, later.ToUtc);
        rig.SolarEdge.Answer = w => IsOld(w) ? "[]" : null;

        await rig.PollAt(rig.Time.GetUtcNow());

        Assert.Equal(Local(2026, 12, 14, 17, 0), Assert.Single(rig.Coverage.Gaps).FromUtc);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task At_the_lowest_MaxCallsPerPoll_a_gap_is_still_filled(int cap, bool consumption)
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 23, 14, 15), consumption);
        rig.Options.Budget.MaxCallsPerPoll = cap;
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 14, 0, 0), Local(2026, 12, 23, 18, 0));
        rig.Coverage.GenerationCoveredUntilUtc = rig.Coverage.LastGenerationDataUtc = Local(2026, 12, 23, 14, 0);
        if (consumption) rig.Coverage.ConsumptionCoveredUntilUtc = Local(2026, 12, 23, 14, 0);
        rig.Coverage.Gaps = [new DataGap(Local(2026, 12, 14, 17, 0), Local(2026, 12, 15, 14, 45), Local(2026, 12, 23, 14, 15), 2)];

        await rig.PollAt(Local(2026, 12, 23, 14, 15));
        Assert.Equal(2, rig.SolarEdge.InverterCalls.Count);   // never more than one extra
        await rig.PollAt(Local(2026, 12, 23, 14, 30));

        Assert.Empty(rig.Coverage.Gaps);
    }

    [Fact]
    public async Task The_extra_gap_request_still_respects_the_planners_limit()
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);

        await rig.Engine.PollAsync(CancellationToken.None, maxCalls: 1);

        Assert.Single(rig.SolarEdge.InverterCalls);
    }

    [Fact]
    public async Task A_gap_from_before_PVOutputs_limit_is_filled_once_the_useful_part_is()
    {
        using var dir = new TempDir();
        var now = Local(2026, 12, 23, 14, 15);
        var rig = UpToDateWithAnOldGap(dir);
        rig.Options.Budget.MaxCallsPerPoll = 40;
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 3, 0, 0), now);
        rig.Coverage.Gaps = [new DataGap(Local(2026, 12, 3, 9, 0), Local(2026, 12, 22, 9, 0), now, 2)];

        await rig.PollAt(now);

        Assert.Empty(rig.Coverage.Gaps);
        Assert.All(rig.SolarEdge.InverterCalls, c => Assert.True(c.Start >= Local(2026, 12, 10, 0, 0)));   // 14 days with today
    }

    [Fact]
    public async Task A_dry_run_never_says_it_uploaded_anything()
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);
        rig.Options.PvOutput.DryRun = true;
        await rig.PollAt(rig.Time.GetUtcNow());

        await rig.Engine.UploadPendingAsync(CancellationToken.None);

        Assert.Contains(rig.Log.Entries, e => e.Message.StartsWith("DRY RUN: would have uploaded ", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Log.Entries, e => e.Message.StartsWith("Uploaded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_gap_the_normal_requests_already_filled_costs_nothing()
    {
        using var dir = new TempDir();
        var now = Local(2026, 12, 23, 14, 15);
        var rig = Make(dir, now);
        rig.Options.Budget.OverlapMinutes = 120;
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 23, 0, 0), now);
        rig.Coverage.GenerationCoveredUntilUtc = rig.Coverage.LastGenerationDataUtc = Local(2026, 12, 23, 14, 0);
        rig.Coverage.Gaps = [new DataGap(Local(2026, 12, 23, 12, 0), Local(2026, 12, 23, 13, 0), now, 2)];

        await rig.PollAt(now);

        Assert.Single(rig.SolarEdge.InverterCalls);
        Assert.Empty(rig.Coverage.Gaps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failing_meter_request_doesnt_stop_a_gap_being_filled(bool renewingTheTokenFailed)
    {
        using var dir = new TempDir();
        var now = Local(2026, 12, 23, 14, 15);
        var rig = Make(dir, now, consumption: true);
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 14, 0, 0), now);
        rig.SolarEdge.MeterError = renewingTheTokenFailed
            ? new HttpRequestException("meters failed")
            : new SolarEdgeApiException(System.Net.HttpStatusCode.BadGateway, "meters failed");
        rig.Coverage.GenerationCoveredUntilUtc = rig.Coverage.LastGenerationDataUtc = Local(2026, 12, 23, 14, 0);
        rig.Coverage.ConsumptionCoveredUntilUtc = Local(2026, 12, 23, 14, 0);
        rig.Coverage.Gaps = [new DataGap(Local(2026, 12, 14, 17, 0), Local(2026, 12, 15, 14, 45), now, 2)];

        var e = await Assert.ThrowsAnyAsync<Exception>(() => rig.PollAt(now));

        Assert.Equal("meters failed", e.Message);   // still reported
        Assert.Empty(rig.Coverage.Gaps);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.BadRequest, true)]
    [InlineData(null, false)]
    public async Task A_refused_gap_request_mentions_a_newer_version_but_a_network_problem_doesnt(System.Net.HttpStatusCode? status, bool mentioned)
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);
        rig.Engine.NewerVersionHint = () => " Version 9.9.9 is available";
        rig.SolarEdge.Answer = w => IsOld(w) ? throw new SolarEdgeApiException(status, "failed") : null;

        await rig.PollAt(rig.Time.GetUtcNow());

        Assert.Equal(mentioned, Assert.Single(rig.Log.Warnings).Contains("9.9.9", StringComparison.Ordinal));
    }

    [Fact]
    public void Gaps_still_to_fill_are_described_with_their_times()
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);
        Assert.Equal(". SolarEdge had no data for 2026-12-14 17:00 to 2026-12-15 14:45 (tried again at the next poll)", rig.Engine.PendingGapsNote());

        rig.Coverage.Gaps = [rig.Coverage.Gaps[0] with { NextAttemptUtc = Local(2026, 12, 24, 14, 15) }];
        Assert.EndsWith("(tried again at the first poll after 2026-12-24 14:15)", rig.Engine.PendingGapsNote(), StringComparison.Ordinal);

        rig.Coverage.Gaps = [];
        Assert.Equal("", rig.Engine.PendingGapsNote());
    }

    [Fact]
    public async Task If_renewing_the_token_fails_a_gap_is_put_off_for_an_hour()
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);
        rig.SolarEdge.Answer = w => IsOld(w) ? throw new HttpRequestException("sign-in server unreachable") : null;

        await rig.PollAt(Local(2026, 12, 23, 14, 15));

        var gap = Assert.Single(rig.Coverage.Gaps);
        Assert.Equal((2, Local(2026, 12, 23, 15, 15)), (gap.AttemptsLeft, gap.NextAttemptUtc));
    }

    [Fact]
    public async Task A_block_still_in_progress_is_never_kept_from_a_gap_request()
    {
        using var dir = new TempDir();
        var now = Local(2026, 12, 23, 14, 20);
        var rig = UpToDateWithAnOldGap(dir);
        var inProgress = Local(2026, 12, 23, 14, 15).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        rig.SolarEdge.Answer = w => IsOld(w)
            ? """{"inverters":{"7E1":{"energy":{"unit":"WH","values":[{"timestamp":"TIME","value":100}]}}}}""".Replace("TIME", inProgress, StringComparison.Ordinal)
            : null;

        await rig.PollAt(now);

        Assert.DoesNotContain(rig.Buckets.Load(new DateOnly(2026, 12, 23)), b => b.EndUtc > now);
    }

    [Fact]
    public async Task An_unreadable_answer_for_today_doesnt_stop_an_old_gap_being_filled()
    {
        using var dir = new TempDir();
        var now = Local(2026, 12, 23, 14, 15);
        var rig = UpToDateWithAnOldGap(dir);
        rig.SolarEdge.AddDaylight(rig.Days, Local(2026, 12, 14, 0, 0), Local(2026, 12, 16, 0, 0));
        rig.SolarEdge.Answer = w => IsOld(w) ? null : "[]";

        await Assert.ThrowsAsync<SolarEdgeApiException>(() => rig.PollAt(now));   // still reported

        Assert.Empty(rig.Coverage.Gaps);
        Assert.Equal(Local(2026, 12, 23, 14, 0), rig.Coverage.GenerationCoveredUntilUtc);   // today is asked for again
    }

    [Fact]
    public async Task If_SolarEdge_cant_be_reached_the_gap_isnt_tried_either()
    {
        using var dir = new TempDir();
        var rig = UpToDateWithAnOldGap(dir);
        rig.SolarEdge.Answer = _ => throw new SolarEdgeApiException(null, "no network");

        await Assert.ThrowsAsync<SolarEdgeApiException>(() => rig.PollAt(rig.Time.GetUtcNow()));

        Assert.Single(rig.SolarEdge.InverterCalls);
        Assert.Equal(rig.Time.GetUtcNow(), Assert.Single(rig.Coverage.Gaps).NextAttemptUtc);   // still due at the next poll
    }

    [Fact]
    public async Task A_failed_first_request_doesnt_mark_anything_as_fetched()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Local(2026, 12, 23, 14, 15), consumption: true);
        rig.SolarEdge.Answer = _ => "[]";

        await Assert.ThrowsAsync<SolarEdgeApiException>(() => rig.PollAt(rig.Time.GetUtcNow()));

        Assert.Null(rig.Coverage.GenerationCoveredUntilUtc);
        Assert.Null(rig.Coverage.ConsumptionCoveredUntilUtc);
    }
}
