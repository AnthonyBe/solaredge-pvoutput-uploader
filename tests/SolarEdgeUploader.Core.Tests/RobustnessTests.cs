using System.Globalization;
using System.Net;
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

/// <summary>Failure handling, concurrency and edge cases (from the review of 0.1.0).</summary>
public class LedgerConcurrencyTests
{
    [Fact]
    public void A_cycle_already_started_by_another_process_is_not_reset()
    {
        using var dir = new TempDir();
        var service = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 31));   // still on December
        var testCommand = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2027, 1, 1));  // starts January
        testCommand.RecordCall();

        service.Roll(new DateOnly(2027, 1, 1));

        Assert.Equal(new DateOnly(2027, 1, 1), service.CycleStart);
        Assert.Equal(1, service.Used);
    }

    [Fact]
    public async Task Concurrent_ledgers_on_the_same_file_never_lose_an_increment()
    {
        using var dir = new TempDir();
        var a = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 3));
        var b = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 3));

        await Task.WhenAll(
            Task.Run(() => { for (var i = 0; i < 50; i++) a.RecordCall(); }),
            Task.Run(() => { for (var i = 0; i < 50; i++) b.RecordCall(); }));

        Assert.Equal(100, a.Used);
        Assert.Equal(100, b.Used);
    }
}

public class ValidationTests
{
    private static List<string> Errors(Action<UploaderOptions> change)
    {
        var o = ValidOptions(Path.GetTempPath());
        change(o);
        return o.Validate().ToList();
    }

    [Fact]
    public void A_call_cap_of_one_is_fine_for_generation_but_not_with_consumption()
    {
        Assert.Empty(Errors(o => o.Budget.MaxCallsPerPoll = 1));
        Assert.Contains(Errors(o => { o.Budget.MaxCallsPerPoll = 1; o.SolarEdge.UploadConsumption = true; }),
            e => e.Contains("MaxCallsPerPoll", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-30, true)]
    [InlineData(0, false)]
    [InlineData(120, false)]
    [InlineData(706, true)]
    public void Overlap_must_be_between_0_and_120_minutes(int minutes, bool invalid) =>
        Assert.Equal(invalid, Errors(o => o.Budget.OverlapMinutes = minutes).Any(e => e.Contains("OverlapMinutes", StringComparison.Ordinal)));

    [Fact]
    public void Credential_bearing_urls_must_be_https()
    {
        var errors = string.Join('\n', Errors(o =>
        {
            o.SolarEdge.ApiBaseUrl = "http://monitoringapi.solaredge.com/v2";
            o.SolarEdge.AuthorizeUrl = "http://connect.solaredge.com/authorize";
            o.PvOutput.ServiceUrl = "http://pvoutput.org";
        }));
        Assert.Contains("ApiBaseUrl", errors, StringComparison.Ordinal);
        Assert.Contains("AuthorizeUrl", errors, StringComparison.Ordinal);
        Assert.Contains("ServiceUrl", errors, StringComparison.Ordinal);
        Assert.Empty(Errors(o => o.SolarEdge.RedirectUri = "http://localhost:8765/callback"));   // loopback redirect is fine
    }

    [Fact]
    public async Task Pvoutput_client_refuses_to_send_the_key_over_http()
    {
        var handler = new FakeHandler((_, _) => throw new InvalidOperationException("must not be called"));
        var client = new PvOutputClient(new HttpClient(handler), new PvOutputOptions { ApiKey = "k", SystemId = 1, ServiceUrl = "http://pvoutput.org" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetSystemAsync(CancellationToken.None));
        Assert.Empty(handler.Requests);
    }
}

public class CultureTests
{
    [Fact]
    public void Status_keys_and_bucket_files_are_gregorian_on_a_thai_locale_pc()
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("th-TH");
        try
        {
            var status = new Status(new DateOnly(2026, 12, 3), new TimeOnly(10, 5), 100, 1000, null, null, null);
            Assert.Equal("20261203,10:05", status.Key);
            Assert.StartsWith("20261203,10:05,", status.ToBatchEntry(), StringComparison.Ordinal);

            using var dir = new TempDir();
            var store = new BucketStore(dir.Path, SydneyDays);
            store.Merge([new Bucket { StartUtc = Local(2026, 12, 3, 10), EnergyWh = 1 }]);
            Assert.True(File.Exists(dir.File("buckets-2026-12-03.json")));
            Assert.Equal([new DateOnly(2026, 12, 3)], store.StoredDates());
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }
}

public class DaylightEdgeTests
{
    [Fact]
    public void A_zone_far_east_of_its_longitude_still_gets_its_daylight()
    {
        // Kiritimati: UTC+14 at 157°W, so the local date is a day ahead of the solar date.
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Kiritimati");
        var days = new DaylightWindows(new LocationOptions { Latitude = 1.87, Longitude = -157.4, DaylightPaddingMinutes = 30 }, zone);

        var w = Assert.Single(days.DaylightPeriods(new DateOnly(2026, 12, 3)));

        Assert.InRange(w.Length, TimeSpan.FromHours(12.5), TimeSpan.FromHours(13.5));
        var localStart = TimeZoneInfo.ConvertTime(w.Start, zone);
        Assert.InRange(localStart.Hour, 5, 7);
    }
}

public class TwoDaylightPeriodTests
{
    // Fairbanks at midsummer: the padded evening of 20 June runs past local midnight (to about 01:15), then there's a
    // short night before the next sunrise (about 02:30), so 21 June (local) overlaps two separate daylight periods.
    private static readonly TimeZoneInfo Alaska = TimeZoneInfo.FindSystemTimeZoneById("America/Anchorage");
    private static DaylightWindows Days => new(new LocationOptions { Latitude = 64.8, Longitude = -147.7, DaylightPaddingMinutes = 30 }, Alaska);
    private static readonly DateOnly Midsummer = new(2026, 6, 21);

    [Fact]
    public void Both_periods_are_returned_without_the_night_between_them()
    {
        var periods = Days.DaylightPeriods(Midsummer);

        Assert.Equal(2, periods.Count);
        Assert.Equal(Days.LocalMidnight(Midsummer), periods[0].Start);           // yesterday's evening, after midnight
        Assert.Equal(Days.LocalMidnight(Midsummer.AddDays(1)), periods[1].End);  // today's evening, up to midnight
        Assert.True(periods[1].Start - periods[0].End >= TimeSpan.FromMinutes(30), "the night gap must not be covered");
    }

    [Fact]
    public void Coverage_fetches_both_periods_and_skips_the_night()
    {
        var periods = Days.DaylightPeriods(Midsummer);
        var planner = new CoveragePlanner(Days, new BudgetOptions(), new PvOutputOptions());
        var now = Days.LocalMidnight(Midsummer.AddDays(1)) + TimeSpan.FromMinutes(5);

        var ranges = planner.Plan(now, Days.LocalMidnight(Midsummer));

        Assert.Contains(ranges, r => r.Start <= periods[0].Start && r.End >= periods[0].End);
        Assert.Contains(ranges, r => r.Start <= periods[1].Start);
        var gap = new TimeWindow(TelemetryParser.CeilToQuarterHour(periods[0].End), QuarterHour.Floor(periods[1].Start));
        Assert.DoesNotContain(ranges, r => r.Intersect(gap) is not null);
    }

    [Fact]
    public void Polling_skips_the_night_and_resumes_at_the_second_period()
    {
        using var dir = new TempDir();
        var periods = Days.DaylightPeriods(Midsummer);
        var ledger = new CreditLedger(dir.File("credits.json"), 1, Midsummer);
        var planner = new PollPlanner(new BudgetOptions(), new SolarEdgeOptions(), Days);

        var windows = Days.PollingWindows(Midsummer, daylightOnly: true);
        Assert.Equal(2, windows.Count);
        var finalPoll = Days.FinalPollAfter(windows[0]);
        ledger.RecordPoll(finalPoll);
        var plan = planner.Plan(finalPoll + TimeSpan.FromMinutes(1), ledger);

        Assert.Equal(windows[1].Start, plan.NextPollUtc);
        Assert.True(windows[1].Start > periods[1].Start, "polling starts after sunrise, not at the padded start");
    }
}

public class MidnightSunEdgeTests
{
    [Fact]
    public void Only_a_dates_own_midnight_sun_makes_the_whole_local_day_daylight()
    {
        // Rovaniemi, around the end of the midnight-sun season, with no padding: a date whose own sun sets must keep
        // its night out, even when the day before it never had a sunset.
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Helsinki");
        var location = new LocationOptions { Latitude = 66.5, Longitude = 25.7, DaylightPaddingMinutes = 0 };
        var days = new DaylightWindows(location, zone);
        var checkedTransition = false;

        for (var d = new DateOnly(2026, 6, 25); d <= new DateOnly(2026, 7, 25); d = d.AddDays(1))
        {
            var own = SunCalculator.Calculate(d, location.Latitude, location.Longitude);
            var total = days.DaylightPeriods(d).Aggregate(TimeSpan.Zero, (t, w) => t + w.Length);
            if (own.IsAlwaysUp)
            {
                Assert.Equal(days.LocalDay(d).Length, total);
            }
            else
            {
                Assert.True(total < days.LocalDay(d).Length, $"{d:yyyy-MM-dd} has a sunset, so it must have some night");
                checkedTransition |= SunCalculator.Calculate(d.AddDays(-1), location.Latitude, location.Longitude).IsAlwaysUp;
            }
        }
        Assert.True(checkedTransition, "the range should include the first date after the midnight sun");
    }

    [Fact]
    public void An_unreadable_token_file_asks_for_authorize_instead_of_crashing()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("tokens.dat"), "not a token file");
        var store = new TokenStore(dir.File("tokens.dat"), new PlainTextTokenProtector());

        var e = Assert.Throws<ReauthorizationRequiredException>(() => store.Load());
        Assert.Contains("authorize", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("data", true)]
    [InlineData("C:\\ProgramData\\SolarEdgeUploader", false)]
    public void The_data_directory_must_be_a_full_path(string path, bool invalid)
    {
        if (!OperatingSystem.IsWindows() && !invalid) path = "/var/lib/solaredge-uploader";
        var o = ValidOptions(Path.GetTempPath());
        o.DataDirectory = path;
        Assert.Equal(invalid, o.Validate().Any(e => e.Contains("DataDirectory", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(181, true)]
    public void Daylight_padding_must_be_0_to_180_minutes(int minutes, bool invalid)
    {
        var o = ValidOptions(Path.GetTempPath());
        o.Location.DaylightPaddingMinutes = minutes;
        Assert.Equal(invalid, o.Validate().Any(e => e.Contains("DaylightPaddingMinutes", StringComparison.Ordinal)));
    }
}

public class PollingScheduleTests
{
    private static readonly DateOnly Day = new(2026, 12, 4);

    [Fact]
    public void Polling_starts_one_block_after_sunrise_and_ends_at_sunset()
    {
        var sun = SunCalculator.Calculate(Day, SydneyLocation.Latitude, SydneyLocation.Longitude);
        var window = SydneyDays.PollingWindows(Day, daylightOnly: true).Single();

        Assert.Equal(QuarterHour.Ceil(sun.Sunrise!.Value) + QuarterHour.Length, window.Start);   // ~06:00 for a ~05:38 sunrise
        Assert.Equal(sun.Sunset!.Value, window.End);
        Assert.True(window.Start > SydneyDays.DaylightPeriods(Day).Single().Start);
    }

    [Fact]
    public void Paid_tiers_still_poll_all_day()
    {
        Assert.Equal(SydneyDays.LocalDay(Day), SydneyDays.PollingWindows(Day, daylightOnly: false).Single());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(600)]
    public void No_credit_is_spent_on_a_range_too_short_for_a_complete_block(int secondsAfterStart)
    {
        // The 0.1.3 bug: a poll right at the start of the padded window asked for a zero-length range. Any range
        // shorter than one block (here, up to 14 minutes after the block boundary) holds nothing complete.
        var planner = new CoveragePlanner(SydneyDays, new BudgetOptions(), new PvOutputOptions());
        var yesterdaysFinal = QuarterHour.Ceil(SydneyDays.DaylightPeriods(Day.AddDays(-1)).Single().End);
        var blockStart = QuarterHour.Floor(SydneyDays.DaylightPeriods(Day).Single().Start);
        var now = blockStart + TimeSpan.FromSeconds(Math.Min(secondsAfterStart, 14 * 60));

        Assert.Empty(planner.Plan(now, yesterdaysFinal));
    }

    [Fact]
    public void A_whole_simulated_summer_day_spends_credits_only_while_there_is_something_to_fetch()
    {
        using var dir = new TempDir();
        var budget = new BudgetOptions();
        var planner = new PollPlanner(budget, new SolarEdgeOptions(), SydneyDays);
        var coverage = new CoveragePlanner(SydneyDays, budget, new PvOutputOptions());
        var ledger = new CreditLedger(dir.File("credits.json"), 1, Day);
        var polling = SydneyDays.PollingWindows(Day, true).Single();
        var finalPoll = SydneyDays.FinalPollAfter(polling);
        DateTimeOffset? covered = QuarterHour.Ceil(SydneyDays.DaylightPeriods(Day.AddDays(-1)).Single().End);

        var now = SydneyDays.LocalMidnight(Day);
        var calls = new List<(DateTimeOffset At, TimeWindow Range)>();
        while (true)
        {
            var next = planner.Plan(now, ledger).NextPollUtc;
            if (next >= SydneyDays.LocalMidnight(Day.AddDays(1))) break;
            now = next;
            foreach (var r in coverage.Plan(now, covered))
            {
                calls.Add((now, r));
                ledger.RecordCall();
                covered = CoveragePlanner.CoveredAfterFetch(r.End < now ? r.End : now);
            }
            ledger.RecordPoll(now);
        }

        Assert.All(calls, c => Assert.True(c.Range.Length >= QuarterHour.Length, $"short range at {c.At:u}"));
        Assert.Equal(polling.Start, calls[0].At);                                    // first poll one block after sunrise...
        Assert.Equal(QuarterHour.Floor(SydneyDays.DaylightPeriods(Day).Single().Start), calls[0].Range.Start);   // ...fetches from before dawn
        Assert.Equal(finalPoll, calls[^1].At);                                       // last poll: the final one
        Assert.Equal(QuarterHour.Ceil(SydneyDays.DaylightPeriods(Day).Single().End), calls[^1].Range.End);
        Assert.DoesNotContain(calls, c => c.At > polling.End && c.At < finalPoll);  // nothing between sunset and final
        Assert.InRange(calls.Count, 50, 62);                                         // ~14 h at the ~15-16 min summer rate, +1 final
    }
}

public class CoverageEdgeTests
{
    private static CoveragePlanner Planner(int overlap = 30) =>
        new(SydneyDays, new BudgetOptions { OverlapMinutes = overlap }, new PvOutputOptions());

    [Fact]
    public void A_day_whose_last_block_was_unfinished_is_fetched_again()
    {
        var day = SydneyDays.DaylightPeriods(new DateOnly(2026, 12, 2)).Single();
        var coveredBeforeLastBlock = TelemetryParser.AlignToQuarterHour(day.End);   // last block was still running

        var r = Planner().Plan(SydneyDays.DaylightPeriods(new DateOnly(2026, 12, 3)).Single().Start + TimeSpan.FromMinutes(20), coveredBeforeLastBlock);

        Assert.Equal(2, r.Count);
        Assert.Equal(TelemetryParser.CeilToQuarterHour(day.End), r[0].End);
    }

    [Fact]
    public void Consumption_coverage_includes_the_night()
    {
        var now = Local(2026, 12, 3, 9);
        var r = Planner().Plan(now, Local(2026, 12, 2, 21), wholeDays: true);

        Assert.Equal(Local(2026, 12, 2, 20, 30), r[0].Start);
        Assert.Equal(Local(2026, 12, 3, 0), r[0].End);
        Assert.Equal(Local(2026, 12, 3, 0), r[1].Start);
        Assert.Equal(now, r[1].End);
    }

    [Fact]
    public void An_oversized_overlap_is_clamped_so_each_poll_makes_progress()
    {
        var covered = Local(2026, 12, 3, 8);
        var r = Planner(overlap: 10_000).Plan(Local(2026, 12, 3, 20), covered);
        Assert.Equal(covered - TimeSpan.FromMinutes(BudgetOptions.MaxOverlapMinutes), r[0].Start);
        Assert.True(CoveragePlanner.CoveredAfterFetch(r[0].End) > covered);
    }
}

public class EngineFailureTests
{
    private sealed class ScriptedSolarEdge : ISolarEdgeApi
    {
        public Func<TimeWindow, string> Inverters { get; set; } = _ => Fixture("inverters-telemetry.json");
        public Func<TimeWindow, string> Meters { get; set; } = _ => Fixture("meters-telemetry.json");
        public List<TimeWindow> InverterCalls { get; } = [];
        public List<TimeWindow> MeterCalls { get; } = [];

        public Task<string> GetInverterTelemetryAsync(TimeWindow range, IReadOnlyCollection<string> serials, CancellationToken ct)
        {
            InverterCalls.Add(range);
            return Task.FromResult(Inverters(range));
        }

        public Task<string> GetMeterTelemetryAsync(TimeWindow range, CancellationToken ct)
        {
            MeterCalls.Add(range);
            return Task.FromResult(Meters(range));
        }
    }

    private sealed class NoPvOutput : IPvOutputApi
    {
        public Task<BatchResult> AddBatchStatusAsync(IReadOnlyList<string> entries, CancellationToken ct) =>
            Task.FromResult(new BatchResult(BatchOutcome.Success, entries.ToDictionary(e => e[..14], _ => true)));
        public Task<string> GetSystemAsync(CancellationToken ct) => Task.FromResult("");
    }

    private static (UploaderEngine Engine, ScriptedSolarEdge Api, CoverageState Coverage, FakeTimeProvider Time) Make(TempDir dir, Action<UploaderOptions>? configure = null)
    {
        var o = ValidOptions(dir.Path);
        configure?.Invoke(o);
        var time = new FakeTimeProvider(Local(2026, 12, 3, 11));
        var days = new DaylightWindows(o.Location, o.ResolveTimeZone());
        var api = new ScriptedSolarEdge();
        var coverage = new CoverageState(dir.File("coverage.json"));
        var sent = new SentLog(dir.File("sent.json"));
        var engine = new UploaderEngine(o, api, new BucketStore(dir.File("buckets"), days), coverage,
            new CoveragePlanner(days, o.Budget, o.PvOutput), new SlotBuilder(days, 5, false, o.SolarEdge.UploadConsumption),
            new StatusUploader(new NoPvOutput(), sent, o.PvOutput, time, NullLogger.Instance), sent,
            new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 3)), days, time, NullLogger.Instance);
        return (engine, api, coverage, time);
    }

    [Fact]
    public async Task A_failed_meter_call_keeps_the_inverter_data_and_is_retried_alone()
    {
        using var dir = new TempDir();
        var (engine, api, coverage, time) = Make(dir, o => o.SolarEdge.UploadConsumption = true);
        api.Meters = _ => throw new SolarEdgeApiException(HttpStatusCode.BadGateway, "meters down");

        await Assert.ThrowsAsync<SolarEdgeApiException>(() => engine.PollAsync(CancellationToken.None));
        Assert.Equal(Local(2026, 12, 3, 11), coverage.GenerationCoveredUntilUtc);
        Assert.Null(coverage.ConsumptionCoveredUntilUtc);

        api.Meters = _ => Fixture("meters-telemetry.json");
        time.Advance(TimeSpan.FromMinutes(1));
        await engine.PollAsync(CancellationToken.None);

        Assert.Single(api.InverterCalls, r => r.Start < Local(2026, 12, 3, 10));   // the big inverter range wasn't paid for twice
        Assert.Equal(2, api.MeterCalls.Count);
        Assert.NotNull(coverage.ConsumptionCoveredUntilUtc);
    }

    [Fact]
    public async Task Malformed_telemetry_fails_the_poll_without_moving_coverage()
    {
        using var dir = new TempDir();
        var (engine, api, coverage, _) = Make(dir);
        api.Inverters = _ => "{\"inverters\": null}";

        await Assert.ThrowsAsync<SolarEdgeApiException>(() => engine.PollAsync(CancellationToken.None));
        Assert.Null(coverage.GenerationCoveredUntilUtc);
    }

    [Fact]
    public async Task With_a_cap_of_one_call_a_backlog_still_advances_every_poll()
    {
        using var dir = new TempDir();
        var (engine, api, coverage, time) = Make(dir, o => { o.Budget.MaxCallsPerPoll = 1; o.Budget.OverlapMinutes = BudgetOptions.MaxOverlapMinutes; });
        coverage.GenerationCoveredUntilUtc = Local(2026, 11, 30, 12);

        var previous = coverage.GenerationCoveredUntilUtc;
        for (var i = 0; i < 6; i++)
        {
            await engine.PollAsync(CancellationToken.None);
            Assert.True(coverage.GenerationCoveredUntilUtc > previous);
            previous = coverage.GenerationCoveredUntilUtc;
            time.Advance(TimeSpan.FromMinutes(20));
        }
        Assert.Equal(6, api.InverterCalls.Count);
    }
}

public class OAuthFailureTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);

    private sealed class FlakyStore(string path) : ITokenProtector
    {
        public bool Fail { get; set; }
        public string Path => path;
        public byte[] Protect(byte[] plain) => Fail ? throw new IOException("disk full") : plain;
        public byte[] Unprotect(byte[] protectedBytes) => protectedBytes;
    }

    private static (OAuthClient Client, TokenStore Store, FlakyStore Protector, FakeHandler Handler) Make(TempDir dir, Func<HttpRequestMessage, string?, HttpResponseMessage> respond)
    {
        var protector = new FlakyStore(dir.File("tokens.dat"));
        var store = new TokenStore(dir.File("tokens.dat"), protector);
        store.Save(new StoredTokens(1, "old-access", Now.AddMinutes(1), "old-refresh", Now));
        var handler = new FakeHandler(respond);
        var client = new OAuthClient(new HttpClient(handler), new SolarEdgeOptions { ClientId = "c", ClientSecret = "s" }, store, new FakeTimeProvider(Now), NullLogger.Instance);
        return (client, store, protector, handler);
    }

    private static int _rotation;
    private static HttpResponseMessage Rotate() =>
        FakeHandler.Json(HttpStatusCode.OK, $$"""{"access_token":"a{{++_rotation}}","expires_in":60,"refresh_token":"r{{_rotation}}"}""");

    [Fact]
    public async Task A_rotated_token_that_cant_be_saved_is_kept_and_used_until_a_save_succeeds()
    {
        using var dir = new TempDir();
        var (client, store, protector, handler) = Make(dir, (_, _) => Rotate());

        protector.Fail = true;
        var first = await client.GetAccessTokenAsync(false, CancellationToken.None);
        Assert.Equal("old-refresh", store.Load()!.RefreshToken);   // save failed

        var second = await client.GetAccessTokenAsync(true, CancellationToken.None);
        var refreshBody = handler.Requests[1].Body!;
        Assert.DoesNotContain("old-refresh", refreshBody, StringComparison.Ordinal);   // used the unsaved rotated token
        Assert.NotEqual(first.AccessToken, second.AccessToken);

        protector.Fail = false;
        await client.GetAccessTokenAsync(false, CancellationToken.None);
        Assert.NotEqual("old-refresh", store.Load()!.RefreshToken);
    }

    [Fact]
    public async Task An_unsaved_token_never_overwrites_a_newer_authorisation_from_another_process()
    {
        using var dir = new TempDir();
        var (client, store, protector, _) = Make(dir, (_, _) => Rotate());
        protector.Fail = true;
        await client.GetAccessTokenAsync(false, CancellationToken.None);    // refreshed; save failed; pair held in memory
        protector.Fail = false;

        var authorizeElsewhere = new StoredTokens(2, "other-access", Now.AddHours(2), "other-refresh", Now);
        store.Save(authorizeElsewhere);                                      // e.g. 'authorize' run for site 2

        var (token, site) = await client.GetAccessTokenAsync(false, CancellationToken.None);

        Assert.Equal(("other-access", 2L), (token, site));
        Assert.Equal("other-refresh", store.Load()!.RefreshToken);
    }

    [Fact]
    public async Task A_usable_access_token_is_read_without_waiting_for_the_cross_process_lock()
    {
        using var dir = new TempDir();
        var store = new TokenStore(dir.File("tokens.dat"), new PlainTextTokenProtector());
        store.Save(new StoredTokens(1, "valid", Now.AddHours(1), "r", Now));
        var client = new OAuthClient(new HttpClient(new FakeHandler((_, _) => throw new InvalidOperationException())),
            new SolarEdgeOptions { ClientId = "c", ClientSecret = "s" }, store, new FakeTimeProvider(Now), NullLogger.Instance);

        using var heldElsewhere = FileLock.Acquire(store.Path + ".lock");   // e.g. 'authorize' mid-exchange
        var (token, _) = await client.GetAccessTokenAsync(false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("valid", token);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "{\"access_token\":\"x\"}")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{\"error\":\"temporarily_unavailable\"}")]
    [InlineData(HttpStatusCode.InternalServerError, "{\"error\":\"server_error\",\"error_description\":\"oops\"}")]
    [InlineData(HttpStatusCode.BadGateway, "<html>bad gateway</html>")]
    public async Task Temporary_or_garbled_token_replies_are_retryable_and_keep_the_stored_grant(HttpStatusCode status, string body)
    {
        using var dir = new TempDir();
        var (client, store, _, _) = Make(dir, (_, _) => FakeHandler.Json(status, body));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAccessTokenAsync(false, CancellationToken.None));
        Assert.Equal("old-refresh", store.Load()!.RefreshToken);
    }

    [Fact]
    public async Task A_token_endpoint_timeout_is_retryable()
    {
        using var dir = new TempDir();
        var (client, _, _, _) = Make(dir, (_, _) => throw new TaskCanceledException("timeout"));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAccessTokenAsync(false, CancellationToken.None));
    }
}

public class SiteChangeTests
{
    [Fact]
    public async Task Authorising_a_different_site_while_running_stops_rather_than_mixing_data()
    {
        using var dir = new TempDir();
        var now = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(now);
        var store = new TokenStore(dir.File("tokens.dat"), new PlainTextTokenProtector());
        store.Save(new StoredTokens(222, "access", now.AddHours(1), "refresh", now));   // re-authorised for site 222
        var handler = new FakeHandler((_, _) => FakeHandler.Json(HttpStatusCode.OK, "{\"inverters\":{}}"));
        var http = new HttpClient(handler);
        var options = new SolarEdgeOptions { ClientId = "c", ClientSecret = "s" };
        var oauth = new OAuthClient(http, options, store, time, NullLogger.Instance);
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 3));
        using var limiter = new CallsPerMinuteLimiter(10, time);
        var client = new SolarEdgeClient(http, options, oauth, ledger, limiter, time, NullLogger.Instance, pinnedSiteId: 111);

        await Assert.ThrowsAsync<SiteChangedException>(() => client.GetInverterTelemetryAsync(new TimeWindow(now.AddHours(-1), now), [], CancellationToken.None));
        Assert.Empty(handler.Requests);
        Assert.Equal(0, ledger.Used);
    }
}

public class UploaderFailureTests
{
    private sealed class ScriptedPvOutput(Func<IReadOnlyList<string>, BatchResult> respond) : IPvOutputApi
    {
        public List<IReadOnlyList<string>> Batches { get; } = [];
        public Task<BatchResult> AddBatchStatusAsync(IReadOnlyList<string> entries, CancellationToken ct)
        {
            Batches.Add(entries);
            return Task.FromResult(respond(entries));
        }
        public Task<string> GetSystemAsync(CancellationToken ct) => Task.FromResult("");
    }

    private static List<Status> Statuses(int n) =>
        Enumerable.Range(0, n).Select(i => new Status(new DateOnly(2026, 12, 3), new TimeOnly(10, 0).AddMinutes(5 * i), 100 * i, 1000, null, null, null)).ToList();

    private static BatchResult Ack(IEnumerable<string> entries) => new(BatchOutcome.Success, entries.ToDictionary(e => e[..14], _ => true));

    [Fact]
    public async Task Only_statuses_pvoutput_confirms_are_recorded()
    {
        using var dir = new TempDir();
        var api = new ScriptedPvOutput(e => Ack(e.Take(1)));
        var uploader = new StatusUploader(api, new SentLog(dir.File("sent.json")), new PvOutputOptions(), new FakeTimeProvider(), NullLogger.Instance);

        var first = await uploader.UploadAsync(Statuses(2), CancellationToken.None);
        Assert.Equal((1, 1), (first.Sent, first.Pending));

        await uploader.UploadAsync(Statuses(2), CancellationToken.None);
        Assert.Equal([Statuses(2)[1].ToBatchEntry()], api.Batches[1]);
    }

    [Fact]
    public async Task An_empty_reply_confirms_nothing_and_stops_the_pass()
    {
        using var dir = new TempDir();
        var api = new ScriptedPvOutput(_ => new BatchResult(BatchOutcome.Success, new Dictionary<string, bool>()));
        var uploader = new StatusUploader(api, new SentLog(dir.File("sent.json")), new PvOutputOptions(), new FakeTimeProvider(), NullLogger.Instance);

        var summary = await uploader.UploadAsync(Statuses(40), CancellationToken.None);

        Assert.Single(api.Batches);
        Assert.Equal(40, summary.Pending);
    }

    [Fact]
    public async Task A_404_leaves_statuses_pending_instead_of_skipping_them()
    {
        using var dir = new TempDir();
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("not found") });
        var client = new PvOutputClient(new HttpClient(handler), new PvOutputOptions { ApiKey = "k", SystemId = 1 });
        var sent = new SentLog(dir.File("sent.json"));
        var uploader = new StatusUploader(client, sent, new PvOutputOptions(), new FakeTimeProvider(), NullLogger.Instance);

        var summary = await uploader.UploadAsync(Statuses(3), CancellationToken.None);

        Assert.Equal((0, 0, 3), (summary.Sent, summary.Rejected, summary.Pending));
        Assert.Equal(0, sent.Count);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Dry_run_doesnt_mark_anything_as_sent_for_real()
    {
        using var dir = new TempDir();
        var api = new ScriptedPvOutput(Ack);
        var options = new PvOutputOptions { DryRun = true };
        var sent = new SentLog(dir.File("sent.json"));
        var dryRun = new StatusUploader(api, sent, options, new FakeTimeProvider(), NullLogger.Instance);
        await dryRun.UploadAsync(Statuses(3), CancellationToken.None);
        Assert.Equal(0, (await dryRun.UploadAsync(Statuses(3), CancellationToken.None)).Sent);   // not repeated in the log

        var live = new StatusUploader(api, new SentLog(dir.File("sent.json")), new PvOutputOptions(), new FakeTimeProvider(), NullLogger.Instance);
        Assert.Equal(3, (await live.UploadAsync(Statuses(3), CancellationToken.None)).Sent);
        Assert.Single(api.Batches);
    }

    [Fact]
    public async Task A_split_interrupted_by_the_hourly_cap_resumes_where_it_left_off()
    {
        using var dir = new TempDir();
        var bad = Statuses(2)[0].ToBatchEntry();
        var api = new ScriptedPvOutput(e => e.Contains(bad) ? BatchResult.Failed(BatchOutcome.Rejected, "400") : Ack(e));
        var time = new FakeTimeProvider();
        var uploader = new StatusUploader(api, new SentLog(dir.File("sent.json")), new PvOutputOptions { MaxRequestsPerHour = 1 }, time, NullLogger.Instance);

        await uploader.UploadAsync(Statuses(2), CancellationToken.None);                  // [bad, good] rejected; cap hit
        time.Advance(TimeSpan.FromHours(1));
        await uploader.UploadAsync(Statuses(2), CancellationToken.None);                  // [bad] alone
        time.Advance(TimeSpan.FromHours(1));
        var last = await uploader.UploadAsync(Statuses(2), CancellationToken.None);       // [good] alone

        Assert.Equal([2, 1, 1], api.Batches.Select(b => b.Count));
        Assert.Equal(1, last.Sent);
        Assert.Equal(0, last.Pending);
    }

    [Fact]
    public async Task After_a_partial_confirmation_older_statuses_still_go_first()
    {
        using var dir = new TempDir();
        var all = Statuses(40);
        var api = new ScriptedPvOutput(e => Ack(e.Take(1)));   // confirms only the first of each batch
        var time = new FakeTimeProvider();
        var uploader = new StatusUploader(api, new SentLog(dir.File("sent.json")), new PvOutputOptions { MaxRequestsPerHour = 1 }, time, NullLogger.Instance);

        await uploader.UploadAsync(all, CancellationToken.None);   // sends 1–30, only 1 confirmed; 31–40 carried
        time.Advance(TimeSpan.FromHours(1));
        await uploader.UploadAsync(all, CancellationToken.None);

        var second = api.Batches[1];
        Assert.Equal(all[1].ToBatchEntry(), second[0]);            // entry 2, not entry 31
        Assert.Equal(second.OrderBy(e => e, StringComparer.Ordinal), second);
        Assert.Equal(29, second.Count);                               // 2–30; the carried 31–40 batch keeps its boundary
    }

    [Fact]
    public async Task A_failed_sent_log_write_is_retried_without_resending()
    {
        using var dir = new TempDir();
        var path = dir.File("sent.json");
        Directory.CreateDirectory(path);   // a folder in the way makes the write fail
        var api = new ScriptedPvOutput(Ack);
        var sent = new SentLog(path);
        var uploader = new StatusUploader(api, sent, new PvOutputOptions(), new FakeTimeProvider(), NullLogger.Instance);

        // Windows reports the folder in the way as UnauthorizedAccessException, Linux as IOException; the worker handles both.
        var e = await Assert.ThrowsAnyAsync<Exception>(() => uploader.UploadAsync(Statuses(2), CancellationToken.None));
        Assert.True(e is IOException or UnauthorizedAccessException, e.GetType().Name);
        Directory.Delete(path);

        var retry = await uploader.UploadAsync(Statuses(2), CancellationToken.None);
        Assert.Equal(0, retry.Sent);
        Assert.Single(api.Batches);
        Assert.Equal(2, new SentLog(path).Count);   // written on the retry
    }
}
