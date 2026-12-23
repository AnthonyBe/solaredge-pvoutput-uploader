using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SolarEdgeUploader.Core.Budget;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.SolarEdge;
using SolarEdgeUploader.Core.Time;
using static SolarEdgeUploader.Core.Tests.TestSupport;

namespace SolarEdgeUploader.Core.Tests;

/// <summary>
/// SolarEdge's credit balance (GET /accounts/credits, API 2.3.0): free to call, account-level, with the cycle dates.
/// It replaces the local estimate whenever it can be read, and the local count carries on when it can't.
/// </summary>
public class CreditBalanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 23, 0, 0, TimeSpan.Zero);   // 23 Dec, 10:00 Sydney

    /// <summary>The documented example, as a Free account part-way through December.</summary>
    private const string FreeBalance = """
        {
          "tier": "FREE",
          "allocated": 2000,
          "consumed": 1180,
          "remaining": 820,
          "overageEnabled": false,
          "overage": 0,
          "hardCap": 2000,
          "cycleStart": "2026-12-01T00:00:00Z",
          "cycleEnd": "2027-01-01T00:00:00Z",
          "lastConsumptionDate": "2026-12-22",
          "projectedDepletionDate": "2027-01-03"
        }
        """;

    private static (SolarEdgeClient Client, CreditLedger Ledger, FakeHandler Handler) MakeClient(TempDir dir, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var time = new FakeTimeProvider(Now);
        var store = new TokenStore(dir.File("tokens.dat"), new PlainTextTokenProtector());
        store.Save(new StoredTokens(2951500, "access", Now.AddHours(1), "refresh", Now));
        var handler = new FakeHandler((r, _) => respond(r));
        var http = new HttpClient(handler);
        var options = new SolarEdgeOptions { ClientId = "cid", ClientSecret = "secret" };
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23));
        var client = new SolarEdgeClient(http, options, new OAuthClient(http, options, store, time, NullLogger.Instance), ledger,
            new CallsPerMinuteLimiter(10, time), time, NullLogger.Instance);
        return (client, ledger, handler);
    }

    private static CreditBalance Balance(long consumed, long allocated = 2000, string cycleStart = "2026-12-01", string cycleEnd = "2027-01-01", bool overage = false) => new()
    {
        Tier = "FREE",
        Allocated = allocated,
        Consumed = consumed,
        Remaining = Math.Max(0, allocated - consumed),
        OverageEnabled = overage,
        HardCap = overage ? allocated + 1000 : allocated,
        CycleStartUtc = DateTimeOffset.Parse(cycleStart + "T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
        CycleEndUtc = DateTimeOffset.Parse(cycleEnd + "T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
    };

    [Fact]
    public async Task The_balance_is_read_from_accounts_credits_and_costs_nothing()
    {
        using var dir = new TempDir();
        var (client, ledger, handler) = MakeClient(dir, _ => FakeHandler.Json(HttpStatusCode.OK, FreeBalance));

        var balance = await client.GetCreditBalanceAsync(CancellationToken.None);

        Assert.NotNull(balance);
        Assert.Equal(("FREE", 2000L, 1180L, 820L), (balance.Tier, balance.Allocated, balance.Consumed, balance.Remaining));
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), balance.CycleEndUtc);
        Assert.Equal(new DateOnly(2027, 1, 3), balance.ProjectedDepletionDate);
        var request = Assert.Single(handler.Requests).Request;
        Assert.Equal("https://monitoringapi.solaredge.com/v2/accounts/credits", request.RequestUri!.ToString());
        Assert.Equal("Bearer access", request.Headers.Authorization!.ToString());
        Assert.Equal(0, ledger.Used);   // free
    }

    [Fact]
    public async Task No_balance_for_the_account_is_null_not_an_error()
    {
        using var dir = new TempDir();
        var (client, _, _) = MakeClient(dir, _ => FakeHandler.Json(HttpStatusCode.NotFound, """{"title":"Not Found"}"""));

        Assert.Null(await client.GetCreditBalanceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_429_with_no_monthly_credits_left_is_the_credit_limit()
    {
        // Keys with a monthly limit send remaining-month / remaining-second instead of remaining-minute (API 2.1.0 docs).
        using var dir = new TempDir();
        var (client, ledger, _) = MakeClient(dir, _ =>
        {
            var r = FakeHandler.Json(HttpStatusCode.TooManyRequests, """{"message":"Limit exceeded"}""");
            r.Headers.Add("x-ratelimit-remaining-month", "0");
            r.Headers.Add("x-ratelimit-remaining-second", "4");
            return r;
        });

        await Assert.ThrowsAsync<CreditLimitReachedException>(() =>
            client.GetInverterTelemetryAsync(new TimeWindow(Now.AddHours(-1), Now), [], CancellationToken.None));
        Assert.True(ledger.LimitReached);
    }

    [Fact]
    public void SolarEdges_figures_replace_the_local_count()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 17, new DateOnly(2026, 12, 23));   // BillingCycleDay wrong
        ledger.RecordCall(40);

        ledger.Sync(Balance(consumed: 1180, allocated: 20_000), Now);

        Assert.Equal(1180, ledger.Used);                                   // includes other apps on the account
        Assert.Equal(20_000, ledger.Allocated(configured: 2000));          // e.g. after a mid-cycle upgrade
        Assert.Equal(new DateOnly(2026, 12, 1), ledger.CycleStart);
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), ledger.CycleEndUtc(SydneyDays.LocalMidnight));
        Assert.False(ledger.LimitReached);
        Assert.Equal(1180, ledger.LastBalance!.Value.Balance.Consumed);
    }

    [Fact]
    public void Reaching_the_allocation_counts_as_the_limit_even_with_overage_on()
    {
        // Overage is billed, so the uploader never goes into it.
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23));

        ledger.Sync(Balance(consumed: 2000, overage: true), Now);

        Assert.True(ledger.LimitReached);
    }

    [Fact]
    public void Once_synced_the_cycle_rolls_at_SolarEdges_cycle_end_not_local_midnight()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 31));
        ledger.Sync(Balance(consumed: 1700), Now);

        // Local midnight in Sydney on 1 January is 13:00 UTC on 31 December: SolarEdge hasn't renewed yet.
        var sydneyMidnight = SydneyDays.LocalMidnight(new DateOnly(2027, 1, 1));
        ledger.Roll(new DateOnly(2027, 1, 1), sydneyMidnight);
        Assert.Equal(1700, ledger.Used);

        ledger.Roll(new DateOnly(2027, 1, 1), new DateTimeOffset(2027, 1, 1, 0, 0, 1, TimeSpan.Zero));
        Assert.Equal(0, ledger.Used);
        Assert.Equal(new DateOnly(2027, 1, 1), ledger.CycleStart);
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero), ledger.CycleEndUtc(SydneyDays.LocalMidnight));   // until the next sync
    }

    [Fact]
    public void The_planner_uses_SolarEdges_allocation_and_cycle_end()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23));
        var planner = new PollPlanner(new BudgetOptions(), new SolarEdgeOptions(), SydneyDays);
        ledger.Sync(Balance(consumed: 1690), Now);
        Assert.False(planner.Plan(Now, ledger).BudgetExhausted);
        Assert.Equal(1700, planner.PlannedCreditsFor(ledger));

        ledger.Sync(Balance(consumed: 1700), Now);
        var exhausted = planner.Plan(Now, ledger);
        Assert.True(exhausted.BudgetExhausted);
        Assert.Contains("2027-01-01 11:00", exhausted.Reason, StringComparison.Ordinal);   // SolarEdge's renewal, in Sydney time

        ledger.Sync(Balance(consumed: 1700, allocated: 20_000), Now);                       // upgraded mid-cycle
        Assert.False(planner.Plan(Now, ledger).BudgetExhausted);
        Assert.Equal(17_000, planner.PlannedCreditsFor(ledger));
    }

    private sealed class ScriptedApi(Func<CreditBalance?> balance) : ISolarEdgeApi
    {
        public int Calls { get; private set; }
        public Task<string> GetInverterTelemetryAsync(TimeWindow range, IReadOnlyCollection<string> serials, CancellationToken ct) => Task.FromResult("{}");
        public Task<string> GetMeterTelemetryAsync(TimeWindow range, CancellationToken ct) => Task.FromResult("{}");
        public Task<CreditBalance?> GetCreditBalanceAsync(CancellationToken ct, bool allowTokenRefresh = true) { Calls++; return Task.FromResult(balance()); }
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task When_the_balance_cant_be_read_the_local_count_carries_on_and_it_is_said_once()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23));
        ledger.RecordCall(12);
        var log = new ListLogger();
        var sync = new CreditSync(new ScriptedApi(() => throw new SolarEdgeApiException(HttpStatusCode.Forbidden, "403")), ledger,
            new BudgetOptions(), SydneyDays, new FakeTimeProvider(Now), log);

        Assert.Null(await sync.SyncAsync(CancellationToken.None));
        Assert.Null(await sync.SyncAsync(CancellationToken.None));

        Assert.Equal(12, ledger.Used);
        Assert.Single(log.Entries, e => e.Level >= LogLevel.Information && e.Message.StartsWith("Couldn't read the credit balance", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Differences_from_uploader_json_are_pointed_out_once()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 17, new DateOnly(2026, 12, 23));
        var log = new ListLogger();
        var balance = Balance(consumed: 100, allocated: 20_000, overage: true) with { Tier = "BUSINESS_STARTER" };
        var sync = new CreditSync(new ScriptedApi(() => balance), ledger, new BudgetOptions { BillingCycleDay = 17 }, SydneyDays, new FakeTimeProvider(Now), log);

        await sync.SyncAsync(CancellationToken.None);
        await sync.SyncAsync(CancellationToken.None);

        var messages = log.Entries.Select(e => e.Message).ToList();
        Assert.Single(messages, m => m.Contains("SolarEdge says your plan is BUSINESS_STARTER", StringComparison.Ordinal));
        Assert.Single(messages, m => m.Contains("credit cycle starts on day 1", StringComparison.Ordinal));
        Assert.Single(messages, m => m.Contains("Overage is switched on", StringComparison.Ordinal));
        Assert.Single(messages, m => m.StartsWith("SolarEdge credit balance: 100 of 20,000 used", StringComparison.Ordinal));   // once a day
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"tier":"FREE","consumed":5}""")]
    [InlineData("""{"consumed":5,"cycleStart":"2026-12-01T00:00:00Z","cycleEnd":"2026-12-01T00:00:00Z"}""")]
    [InlineData("""{"consumed":0,"allocated":-1,"cycleStart":"2026-12-01T00:00:00Z","cycleEnd":"2027-01-01T00:00:00Z"}""")]
    [InlineData("""{"consumed":0,"hardCap":-1,"cycleStart":"2026-12-01T00:00:00Z","cycleEnd":"2027-01-01T00:00:00Z"}""")]
    public async Task An_incomplete_balance_is_refused(string body)
    {
        using var dir = new TempDir();
        var (client, _, _) = MakeClient(dir, _ => FakeHandler.Json(HttpStatusCode.OK, body));

        await Assert.ThrowsAsync<SolarEdgeApiException>(() => client.GetCreditBalanceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Without_token_refresh_a_401_is_final()
    {
        using var dir = new TempDir();
        var (client, _, handler) = MakeClient(dir, _ => FakeHandler.Json(HttpStatusCode.Unauthorized, "{}"));

        await Assert.ThrowsAsync<SolarEdgeApiException>(() => client.GetCreditBalanceAsync(CancellationToken.None, allowTokenRefresh: false));

        Assert.Single(handler.Requests);   // no token request
    }

    [Fact]
    public void A_ledger_opened_after_renewal_starts_the_new_cycle()
    {
        using var dir = new TempDir();
        new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23)).Sync(Balance(consumed: 1700), Now);

        var later = new DateTimeOffset(2027, 1, 1, 5, 0, 0, TimeSpan.Zero);
        var reopened = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2027, 1, 1), later);
        reopened.RecordCall();
        reopened.Roll(new DateOnly(2027, 1, 1), later.AddMinutes(1));

        Assert.Equal(1, reopened.Used);
    }

    [Fact]
    public void Several_expired_cycles_are_skipped_at_once()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23));
        ledger.Sync(Balance(consumed: 1700), Now);

        var april = new DateTimeOffset(2027, 4, 10, 0, 0, 0, TimeSpan.Zero);
        ledger.Roll(new DateOnly(2027, 4, 10), april);
        ledger.RecordCall();
        ledger.Roll(new DateOnly(2027, 4, 10), april.AddMinutes(1));

        Assert.Equal(1, ledger.Used);
        Assert.Equal(new DateOnly(2027, 4, 1), ledger.CycleStart);
        Assert.Equal(new DateTimeOffset(2027, 5, 1, 0, 0, 0, TimeSpan.Zero), ledger.CycleEndUtc(SydneyDays.LocalMidnight));
    }

    [Fact]
    public void Another_process_sees_a_sync_that_moved_the_cycle_start_earlier()
    {
        using var dir = new TempDir();
        var service = new CreditLedger(dir.File("credits.json"), 17, new DateOnly(2026, 12, 23));   // local guess: 17 Dec
        var command = new CreditLedger(dir.File("credits.json"), 17, new DateOnly(2026, 12, 23));

        service.Sync(Balance(consumed: 1180), Now);   // really 1 Dec
        command.RecordCall();

        Assert.Equal(1181, command.Used);
        Assert.Equal(1181, service.Used);
        Assert.True(service.HasServerCycle);
    }

    [Fact]
    public async Task A_call_recorded_during_the_read_makes_it_read_again()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23));
        var reads = 0;
        var api = new ScriptedApi(() =>
        {
            if (++reads > 1) return Balance(consumed: 101);
            ledger.RecordCall();                 // the test command, while the service reads the balance
            return Balance(consumed: 100);       // from before that call
        });

        await new CreditSync(api, ledger, new BudgetOptions(), SydneyDays, new FakeTimeProvider(Now), NullLogger.Instance).SyncAsync(CancellationToken.None);

        Assert.Equal(2, api.Calls);
        Assert.Equal(101, ledger.Used);
    }

    [Fact]
    public async Task A_failed_read_goes_back_to_reserving_for_token_refreshes()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23));
        var planner = new PollPlanner(new BudgetOptions { CountTokenRefreshes = true }, new SolarEdgeOptions(), SydneyDays);
        ledger.Sync(Balance(consumed: 1500), Now);
        var synced = planner.Plan(Now, ledger).Interval;

        var sync = new CreditSync(new ScriptedApi(() => throw new HttpRequestException("offline")), ledger, new BudgetOptions(), SydneyDays, new FakeTimeProvider(Now), NullLogger.Instance);
        await sync.SyncAsync(CancellationToken.None);

        Assert.False(ledger.BalanceAvailable);
        Assert.NotNull(ledger.LastBalance);
        Assert.Equal(1500, ledger.Used);
        Assert.True(planner.Plan(Now, ledger).Interval > synced);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_problem_never_stops_the_service(bool io)
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23));
        var api = new ScriptedApi(() => throw (io ? new IOException("locked") : new UnauthorizedAccessException("denied")));

        Assert.Null(await new CreditSync(api, ledger, new BudgetOptions(), SydneyDays, new FakeTimeProvider(Now), NullLogger.Instance).SyncAsync(CancellationToken.None));
    }

    [Fact]
    public void A_cycle_ending_on_the_31st_returns_to_the_31st_after_February()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 31, new DateOnly(2027, 1, 15));
        ledger.Sync(Balance(consumed: 10, cycleStart: "2026-12-31", cycleEnd: "2027-01-31"), Now);

        ledger.Roll(new DateOnly(2027, 2, 1), new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2027, 2, 28, 0, 0, 0, TimeSpan.Zero), ledger.CycleEndUtc(SydneyDays.LocalMidnight));
        ledger.Roll(new DateOnly(2027, 3, 1), new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2027, 3, 31, 0, 0, 0, TimeSpan.Zero), ledger.CycleEndUtc(SydneyDays.LocalMidnight));
    }

    [Fact]
    public void A_call_finishing_after_renewal_counts_in_the_new_cycle()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23));
        ledger.Sync(Balance(consumed: 1700), Now);

        var renewed = new DateTimeOffset(2027, 1, 1, 0, 0, 5, TimeSpan.Zero);
        ledger.RecordCall(nowUtc: renewed);
        ledger.Roll(new DateOnly(2027, 1, 1), renewed.AddMinutes(1));

        Assert.Equal(1, ledger.Used);
    }

    [Fact]
    public void An_older_balance_cant_replace_one_adopted_while_it_was_being_read()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23));
        var before = ledger.Revision;

        Assert.True(ledger.Sync(Balance(consumed: 101), Now, before));
        Assert.False(ledger.Sync(Balance(consumed: 100), Now, before));

        Assert.Equal(101, ledger.Used);
        Assert.True(ledger.Sync(Balance(consumed: 90), Now, ledger.Revision));   // a genuine correction still applies
    }

    [Fact]
    public async Task If_credits_keep_changing_it_counts_as_a_failed_read()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23));
        ledger.Sync(Balance(consumed: 100), Now);
        var api = new ScriptedApi(() => { ledger.RecordCall(); return Balance(consumed: 100); });

        Assert.Null(await new CreditSync(api, ledger, new BudgetOptions(), SydneyDays, new FakeTimeProvider(Now), NullLogger.Instance).SyncAsync(CancellationToken.None));

        Assert.Equal(3, api.Calls);
        Assert.Equal(103, ledger.Used);
        Assert.False(ledger.BalanceAvailable);
    }

    [Fact]
    public async Task If_a_refreshed_token_is_refused_too_later_reads_dont_refresh_again()
    {
        using var dir = new TempDir();
        var (client, _, handler) = MakeClient(dir, r => r.Method == HttpMethod.Post
            ? FakeHandler.Json(HttpStatusCode.OK, """{"access_token":"a2","refresh_token":"r2","expires_in":7200,"site_id":1234567}""")
            : FakeHandler.Json(HttpStatusCode.Unauthorized, "{}"));

        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAsync<SolarEdgeApiException>(() => client.GetCreditBalanceAsync(CancellationToken.None));

        Assert.Single(handler.Requests, r => r.Request.Method == HttpMethod.Post);
    }

    [Fact]
    public void A_balance_requested_before_a_rollover_is_out_of_date()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 23));
        ledger.Sync(Balance(consumed: 1700), Now);
        var before = ledger.Revision;

        var renewed = new DateTimeOffset(2027, 1, 1, 0, 0, 5, TimeSpan.Zero);
        ledger.Roll(new DateOnly(2027, 1, 1), renewed);

        Assert.False(ledger.Sync(Balance(consumed: 1700), renewed, before));
        Assert.Equal(0, ledger.Used);
    }
}
