using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Data;
using SolarEdgeUploader.Core.Upload;
using static SolarEdgeUploader.Core.Tests.TestSupport;

namespace SolarEdgeUploader.Core.Tests;

public class SlotBuilderTests
{
    private static readonly DateOnly Day = new(2026, 12, 3);
    private static readonly DateTimeOffset Late = Local(2026, 12, 3, 23, 0);

    private static Bucket B(int h, int m, double? e, double? p, double? v = null) =>
        new() { StartUtc = Local(2026, 12, 3, h, m), EnergyWh = e, PowerW = p, VoltageV = v };

    [Fact]
    public void Each_15_minute_bucket_fills_three_5_minute_slots_with_interpolated_cumulative_energy()
    {
        var s = new SlotBuilder(SydneyDays, 5, false, false)
            .Build(Day, [B(10, 0, 300, 1200), B(10, 15, 600, 2400)], Late);

        Assert.Equal(
            ["20261203,10:05,100,1200", "20261203,10:10,200,1200", "20261203,10:15,300,1200",
             "20261203,10:20,500,2400", "20261203,10:25,700,2400", "20261203,10:30,900,2400"],
            s.Select(x => x.ToBatchEntry()));
    }

    [Fact]
    public void Fifteen_minute_interval_gives_one_slot_per_bucket_at_its_end()
    {
        var s = new SlotBuilder(SydneyDays, 15, false, false).Build(Day, [B(10, 0, 300, 1200), B(10, 15, 600, 2400)], Late);
        Assert.Equal(["20261203,10:15,300,1200", "20261203,10:30,900,2400"], s.Select(x => x.ToBatchEntry()));
    }

    [Fact]
    public void Cumulative_energy_carries_over_gaps_and_unordered_input()
    {
        var s = new SlotBuilder(SydneyDays, 15, false, false).Build(Day, [B(12, 0, 50, 200), B(9, 0, 100, 400)], Late);
        Assert.Equal(["20261203,09:15,100,400", "20261203,12:15,150,200"], s.Select(x => x.ToBatchEntry()));
    }

    [Fact]
    public void Missing_energy_is_derived_from_power_and_missing_power_from_energy()
    {
        var s = new SlotBuilder(SydneyDays, 15, false, false).Build(Day, [B(10, 0, null, 2000), B(10, 15, 250, null)], Late);
        Assert.Equal(["20261203,10:15,500,2000", "20261203,10:30,750,1000"], s.Select(x => x.ToBatchEntry()));
    }

    [Fact]
    public void Negative_standby_values_are_clamped_to_zero()
    {
        var s = new SlotBuilder(SydneyDays, 15, false, false).Build(Day, [B(5, 0, -2, -8), B(5, 15, 10, 40)], Late);
        Assert.Equal(["20261203,05:15,0,0", "20261203,05:30,10,40"], s.Select(x => x.ToBatchEntry()));
    }

    [Fact]
    public void Slots_in_the_future_are_not_built()
    {
        var s = new SlotBuilder(SydneyDays, 5, false, false).Build(Day, [B(10, 0, 300, 1200)], Local(2026, 12, 3, 10, 11));
        Assert.Equal(["20261203,10:05,100,1200", "20261203,10:10,200,1200"], s.Select(x => x.ToBatchEntry()));
    }

    [Fact]
    public void The_midnight_slot_and_other_days_buckets_are_skipped()
    {
        var buckets = new[] { B(23, 45, 15, 60), new Bucket { StartUtc = Local(2026, 12, 4, 0, 0), EnergyWh = 9, PowerW = 9 } };
        var s = new SlotBuilder(SydneyDays, 15, false, false).Build(Day, buckets, Local(2026, 12, 4, 6));
        Assert.Empty(s);  // 23:45–00:00 would be stamped 00:00 the next day
    }

    [Fact]
    public void Repeated_local_times_when_clocks_go_back_are_sent_once()
    {
        // Sydney: 03:00 AEDT → 02:00 AEST on Sunday 5 April 2026, so 02:00–03:00 happens twice.
        var first = new DateTimeOffset(2026, 4, 4, 15, 0, 0, TimeSpan.Zero);   // 02:00 AEDT
        var buckets = Enumerable.Range(0, 8).Select(i => new Bucket { StartUtc = first.AddMinutes(15 * i), EnergyWh = 1, PowerW = 4 }).ToList();
        var s = new SlotBuilder(SydneyDays, 15, false, false).Build(new DateOnly(2026, 4, 5), buckets, first.AddDays(1));

        // The repeated 02:00–02:45 AEST slots are skipped. 03:00 AEST (from the last bucket, after the clocks went
        // back) carries the energy of all eight buckets.
        Assert.Equal(
            ["20260405,02:15,1,4", "20260405,02:30,2,4", "20260405,02:45,3,4", "20260405,03:00,8,4"],
            s.Select(x => x.ToBatchEntry()));
    }

    [Fact]
    public void Voltage_and_consumption_are_added_when_enabled()
    {
        var b = new Bucket { StartUtc = Local(2026, 12, 3, 10, 0), EnergyWh = 300, PowerW = 1200, VoltageV = 241.26, ConsumptionEnergyWh = 150, ConsumptionPowerW = 600 };

        var both = new SlotBuilder(SydneyDays, 15, includeVoltage: true, includeConsumption: true).Build(Day, [b], Late).Single();
        var voltOnly = new SlotBuilder(SydneyDays, 15, includeVoltage: true, includeConsumption: false).Build(Day, [b], Late).Single();
        var neither = new SlotBuilder(SydneyDays, 15, false, false).Build(Day, [b], Late).Single();

        Assert.Equal("20261203,10:15,300,1200,150,600,,241.3", both.ToBatchEntry());
        Assert.Equal("20261203,10:15,300,1200,-1,-1,,241.3", voltOnly.ToBatchEntry());
        Assert.Equal("20261203,10:15,300,1200", neither.ToBatchEntry());
    }

    [Fact]
    public void Consumption_only_bucket_sends_no_generation()
    {
        var b = new Bucket { StartUtc = Local(2026, 12, 3, 22, 0), ConsumptionEnergyWh = 100, ConsumptionPowerW = 400 };
        var s = new SlotBuilder(SydneyDays, 15, false, includeConsumption: true).Build(Day, [b], Late).Single();
        Assert.Equal("20261203,22:15,-1,-1,100,400", s.ToBatchEntry());
    }
}

public class PvOutputClientTests
{
    [Fact]
    public void Batch_response_is_parsed_and_times_normalised()
    {
        var r = PvOutputClient.ParseResponse("20261203,9:05,1;20261203,10:10,0;garbage");
        Assert.Equal(2, r.Count);
        Assert.True(r["20261203,09:05"]);
        Assert.False(r["20261203,10:10"]);
    }

    [Fact]
    public async Task Api_key_goes_in_headers_and_entries_in_the_form_body()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("20261203,10:05,1") });
        var client = new PvOutputClient(new HttpClient(handler), new PvOutputOptions { ApiKey = "abc", SystemId = 42 });

        var result = await client.AddBatchStatusAsync(["20261203,10:05,100,1200"], CancellationToken.None);

        Assert.Equal(BatchOutcome.Success, result.Outcome);
        var (req, body) = handler.Requests.Single();
        Assert.Equal("https://pvoutput.org/service/r2/addbatchstatus.jsp", req.RequestUri!.ToString());
        Assert.Equal("abc", req.Headers.GetValues("X-Pvoutput-Apikey").Single());
        Assert.Equal("42", req.Headers.GetValues("X-Pvoutput-SystemId").Single());
        Assert.Equal("data=20261203%2C10%3A05%2C100%2C1200", body);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.BadRequest, "Bad request 400: Moon Powered", BatchOutcome.Rejected)]
    [InlineData(System.Net.HttpStatusCode.Unauthorized, "Unauthorized 401: Invalid API Key", BatchOutcome.Unauthorized)]
    [InlineData(System.Net.HttpStatusCode.Forbidden, "Forbidden 403: Exceeded 60 requests per hour", BatchOutcome.RateLimited)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable, "down", BatchOutcome.ConnectionError)]
    public async Task Errors_are_classified(System.Net.HttpStatusCode status, string body, BatchOutcome expected)
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body) });
        var client = new PvOutputClient(new HttpClient(handler), new PvOutputOptions { ApiKey = "k", SystemId = 1 });
        Assert.Equal(expected, (await client.AddBatchStatusAsync(["x"], CancellationToken.None)).Outcome);
    }
}

public class StatusUploaderTests
{
    private sealed class FakePvOutput(Func<IReadOnlyList<string>, BatchResult> respond) : IPvOutputApi
    {
        public List<IReadOnlyList<string>> Batches { get; } = [];
        public Task<BatchResult> AddBatchStatusAsync(IReadOnlyList<string> entries, CancellationToken ct)
        {
            Batches.Add(entries);
            return Task.FromResult(respond(entries));
        }
        public Task<string> GetSystemAsync(CancellationToken ct) => Task.FromResult("Test,5000");
    }

    private static BatchResult Ok(IReadOnlyList<string> e) => new(BatchOutcome.Success, e.ToDictionary(x => x[..14], _ => true));

    private static List<Status> Statuses(int n) =>
        Enumerable.Range(0, n).Select(i => new Status(new DateOnly(2026, 12, 3), new TimeOnly(10, 0).AddMinutes(5 * i), 100 * i, 1000, null, null, null)).ToList();

    [Fact]
    public async Task Sends_in_batches_and_never_resends_unchanged_statuses()
    {
        using var dir = new TempDir();
        var api = new FakePvOutput(Ok);
        var uploader = new StatusUploader(api, new SentLog(dir.File("sent.json")), new PvOutputOptions(), new FakeTimeProvider(), NullLogger.Instance);

        var first = await uploader.UploadAsync(Statuses(35), CancellationToken.None);
        var again = await uploader.UploadAsync(Statuses(35), CancellationToken.None);

        Assert.Equal(35, first.Sent);
        Assert.Equal([30, 5], api.Batches.Select(b => b.Count));
        Assert.Equal(0, again.Sent);
        Assert.Equal(2, api.Batches.Count);
    }

    [Fact]
    public async Task A_changed_status_is_sent_again()
    {
        using var dir = new TempDir();
        var api = new FakePvOutput(Ok);
        var sent = new SentLog(dir.File("sent.json"));
        var uploader = new StatusUploader(api, sent, new PvOutputOptions(), new FakeTimeProvider(), NullLogger.Instance);
        await uploader.UploadAsync(Statuses(3), CancellationToken.None);

        var revised = Statuses(3);
        revised[2] = revised[2] with { EnergyWh = 999 };
        await uploader.UploadAsync(revised, CancellationToken.None);

        Assert.Equal(["20261203,10:10,999,1000"], api.Batches.Last());
    }

    [Fact]
    public async Task A_rejected_batch_is_split_to_isolate_and_skip_the_bad_status()
    {
        using var dir = new TempDir();
        var bad = Statuses(8)[5].ToBatchEntry();
        var api = new FakePvOutput(e => e.Contains(bad) ? BatchResult.Failed(BatchOutcome.Rejected, "400 Bad request") : Ok(e));
        var uploader = new StatusUploader(api, new SentLog(dir.File("sent.json")), new PvOutputOptions(), new FakeTimeProvider(), NullLogger.Instance);

        var summary = await uploader.UploadAsync(Statuses(8), CancellationToken.None);

        Assert.Equal(7, summary.Sent);
        Assert.Equal(1, summary.Rejected);
        Assert.Equal(0, summary.Pending);
        Assert.Contains(api.Batches, b => b.Count == 1 && b[0] == bad);
        Assert.Equal(0, (await uploader.UploadAsync(Statuses(8), CancellationToken.None)).Sent);
    }

    [Fact]
    public async Task Connection_errors_leave_statuses_pending()
    {
        using var dir = new TempDir();
        var api = new FakePvOutput(_ => BatchResult.Failed(BatchOutcome.ConnectionError, "timeout"));
        var uploader = new StatusUploader(api, new SentLog(dir.File("sent.json")), new PvOutputOptions(), new FakeTimeProvider(), NullLogger.Instance);

        var summary = await uploader.UploadAsync(Statuses(4), CancellationToken.None);

        Assert.Equal(4, summary.Pending);
        Assert.True(summary.HasPending);
    }

    [Fact]
    public async Task Requests_are_capped_per_hour()
    {
        using var dir = new TempDir();
        var time = new FakeTimeProvider();
        var api = new FakePvOutput(Ok);
        var options = new PvOutputOptions { MaxRequestsPerHour = 2 };
        var uploader = new StatusUploader(api, new SentLog(dir.File("sent.json")), options, time, NullLogger.Instance);

        var summary = await uploader.UploadAsync(Statuses(90), CancellationToken.None);   // 3 batches of 30
        Assert.Equal(60, summary.Sent);
        Assert.Equal(30, summary.Pending);

        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(30, (await uploader.UploadAsync(Statuses(90), CancellationToken.None)).Sent);
    }

    [Fact]
    public async Task Dry_run_sends_nothing()
    {
        using var dir = new TempDir();
        var api = new FakePvOutput(Ok);
        var uploader = new StatusUploader(api, new SentLog(dir.File("sent.json")), new PvOutputOptions { DryRun = true }, new FakeTimeProvider(), NullLogger.Instance);

        Assert.Equal(3, (await uploader.UploadAsync(Statuses(3), CancellationToken.None)).Sent);
        Assert.Empty(api.Batches);
    }

    [Fact]
    public void Donation_mode_raises_batch_size_and_history()
    {
        Assert.Equal((30, 14), (new PvOutputOptions().BatchSize, new PvOutputOptions().MaxHistoryDays));
        Assert.Equal((100, 90), (new PvOutputOptions { DonationMode = true }.BatchSize, new PvOutputOptions { DonationMode = true }.MaxHistoryDays));
    }

    [Fact]
    public void Sent_log_prunes_old_days_and_survives_a_restart()
    {
        using var dir = new TempDir();
        var log = new SentLog(dir.File("sent.json"));
        log.MarkSent(["20261120,10:05,1,1", "20261203,10:05,2,2"]);
        log.Prune(new DateOnly(2026, 11, 21));

        var reopened = new SentLog(dir.File("sent.json"));
        Assert.Equal(1, reopened.Count);
        Assert.True(reopened.IsCurrent(new Status(new DateOnly(2026, 12, 3), new TimeOnly(10, 5), 2, 2, null, null, null)));
    }
}
