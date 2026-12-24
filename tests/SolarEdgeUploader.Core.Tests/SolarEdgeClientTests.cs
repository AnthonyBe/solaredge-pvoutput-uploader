using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SolarEdgeUploader.Core.Budget;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.SolarEdge;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Core.Tests;

public class OAuthClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
    private const string NewTokens = """{"access_token":"new-access","token_type":"Bearer","expires_in":7200,"refresh_token":"new-refresh"}""";

    private static (OAuthClient Client, TokenStore Store, FakeHandler Handler, FakeTimeProvider Time) Make(TempDir dir, Func<HttpRequestMessage, string?, HttpResponseMessage> respond, StoredTokens? existing = null)
    {
        var store = new TokenStore(dir.File("tokens.dat"), new PlainTextTokenProtector());
        if (existing is not null) store.Save(existing);
        var handler = new FakeHandler(respond);
        var time = new FakeTimeProvider(Now);
        var options = new SolarEdgeOptions { ClientId = "cid", ClientSecret = "secret" };
        return (new OAuthClient(new HttpClient(handler), options, store, time, NullLogger.Instance), store, handler, time);
    }

    private static StoredTokens Tokens(DateTimeOffset accessExpiry, DateTimeOffset? issued = null) =>
        new(2951500, "old-access", accessExpiry, "old-refresh", issued ?? Now);

    [Fact]
    public async Task A_valid_access_token_is_used_without_calling_solaredge()
    {
        using var dir = new TempDir();
        var (client, _, handler, _) = Make(dir, (_, _) => throw new InvalidOperationException(), Tokens(Now.AddHours(1)));

        var (token, site) = await client.GetAccessTokenAsync(false, CancellationToken.None);

        Assert.Equal(("old-access", 2951500L), (token, site));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task An_expiring_token_is_refreshed_and_the_rotated_refresh_token_saved()
    {
        using var dir = new TempDir();
        var (client, store, handler, _) = Make(dir, (_, _) => FakeHandler.Json(HttpStatusCode.OK, NewTokens), Tokens(Now.AddMinutes(4)));
        var refreshed = 0;
        client.Refreshed += () => refreshed++;

        var (token, _) = await client.GetAccessTokenAsync(false, CancellationToken.None);

        Assert.Equal("new-access", token);
        Assert.Equal(1, refreshed);
        var (req, body) = handler.Requests.Single();
        Assert.Equal("https://monitoringapi.solaredge.com/v2/oauth2/token", req.RequestUri!.ToString());
        Assert.Contains("\"grant_type\":\"refresh_token\"", body, StringComparison.Ordinal);
        Assert.Contains("\"refresh_token\":\"old-refresh\"", body, StringComparison.Ordinal);
        var saved = store.Load()!;
        Assert.Equal(("new-refresh", Now.AddHours(2), 2951500L), (saved.RefreshToken, saved.AccessTokenExpiresUtc, saved.SiteId));
    }

    [Fact]
    public async Task A_refused_refresh_token_asks_for_reauthorisation()
    {
        using var dir = new TempDir();
        var (client, _, _, _) = Make(dir,
            (_, _) => FakeHandler.Json(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"Refresh token expired"}"""),
            Tokens(Now.AddMinutes(-1)));

        var e = await Assert.ThrowsAsync<ReauthorizationRequiredException>(() => client.GetAccessTokenAsync(false, CancellationToken.None));
        Assert.Contains("authorize", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_stored_tokens_asks_for_authorisation()
    {
        using var dir = new TempDir();
        var (client, _, _, _) = Make(dir, (_, _) => throw new InvalidOperationException());
        await Assert.ThrowsAsync<ReauthorizationRequiredException>(() => client.GetAccessTokenAsync(false, CancellationToken.None));
    }

    [Fact]
    public async Task Keep_alive_refreshes_only_after_a_week_without_a_refresh()
    {
        using var dir = new TempDir();
        var (client, _, handler, time) = Make(dir, (_, _) => FakeHandler.Json(HttpStatusCode.OK, NewTokens), Tokens(Now.AddHours(1)));

        Assert.False(await client.KeepAliveAsync(CancellationToken.None));
        time.Advance(TimeSpan.FromDays(7));
        Assert.True(await client.KeepAliveAsync(CancellationToken.None));
        Assert.Single(handler.Requests);
        Assert.False(await client.KeepAliveAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Code_exchange_sends_the_redirect_uri_and_stores_the_site()
    {
        using var dir = new TempDir();
        var (client, store, handler, _) = Make(dir, (_, _) => FakeHandler.Json(HttpStatusCode.OK, NewTokens));

        await client.ExchangeCodeAsync("the-code", 12345, CancellationToken.None);

        var body = handler.Requests.Single().Body!;
        Assert.Contains("\"grant_type\":\"authorization_code\"", body, StringComparison.Ordinal);
        Assert.Contains("\"code\":\"the-code\"", body, StringComparison.Ordinal);
        Assert.Contains("\"redirect_uri\":\"http://localhost:8765/callback\"", body, StringComparison.Ordinal);
        Assert.Equal(12345, store.Load()!.SiteId);
    }

    [Fact]
    public void Authorize_url_escapes_scopes_and_redirect()
    {
        using var dir = new TempDir();
        var (client, _, _, _) = Make(dir, (_, _) => throw new InvalidOperationException());
        Assert.Equal(
            "https://connect.solaredge.com/authorize?client_id=cid&scope=SITE_DATA%20DEVICE_DATA&redirect_uri=http%3A%2F%2Flocalhost%3A8765%2Fcallback&state=s1&external_id=s1",
            client.BuildAuthorizeUrl("s1"));
    }

    [Theory]
    [InlineData("http://localhost:8765/callback?code=abc&site_id=2951500&state=xyz", true, "abc", 2951500L, "xyz")]
    [InlineData("code=abc&site_id=7", true, "abc", 7L, null)]
    [InlineData("http://localhost:8765/callback?site_id=2951500&code=abc&external_id=xyz", true, "abc", 2951500L, "xyz")]
    [InlineData("http://localhost:8765/callback?code=abc&site_id=1&state=&external_id=xyz", true, "abc", 1L, "xyz")]
    [InlineData("http://localhost:8765/callback?error=access_denied", false, "", 0L, null)]
    [InlineData("http://localhost:8765/callback?code=abc", false, "", 0L, null)]
    [InlineData("", false, "", 0L, null)]
    public void Callback_parsing(string url, bool ok, string code, long site, string? state)
    {
        Assert.Equal(ok, OAuthCallback.TryParse(url, out var c, out var s, out var st, out var error));
        if (ok) Assert.Equal((code, site, state), (c, s, st));
        else Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData("s1", CallbackMatch.Matches)]
    [InlineData(null, CallbackMatch.NotEchoed)]     // SolarEdge's documented callback has no state
    [InlineData("", CallbackMatch.NotEchoed)]
    [InlineData("old", CallbackMatch.Mismatch)]     // a stale tab from an earlier attempt
    public void Returned_marker_is_compared_with_this_run(string? returned, CallbackMatch expected) =>
        Assert.Equal(expected, OAuthCallback.Check(returned, "s1"));

    [Fact]
    public void Token_file_round_trips_through_the_protector()
    {
        using var dir = new TempDir();
        var store = new TokenStore(dir.File("tokens.dat"), new XorProtector());
        var tokens = Tokens(Now);
        store.Save(tokens);
        Assert.DoesNotContain("old-refresh", File.ReadAllText(dir.File("tokens.dat")), StringComparison.Ordinal);
        Assert.Equal(tokens, store.Load());
    }

    private sealed class XorProtector : ITokenProtector
    {
        public byte[] Protect(byte[] plain) => plain.Select(b => (byte)(b ^ 0x5A)).ToArray();
        public byte[] Unprotect(byte[] protectedBytes) => Protect(protectedBytes);
    }
}

public class SolarEdgeClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeWindow Range = new(Now.AddHours(-2), Now);

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task Request_times_are_logged_in_the_sites_time_zone_not_UTC()
    {
        using var dir = new TempDir();
        var time = new FakeTimeProvider(Now);
        var store = new TokenStore(dir.File("tokens.dat"), new PlainTextTokenProtector());
        store.Save(new StoredTokens(2951500, "access", Now.AddHours(1), "refresh", Now));
        var http = new HttpClient(new FakeHandler((_, _) => FakeHandler.Json(HttpStatusCode.OK, "{\"inverters\":{}}")));
        var options = new SolarEdgeOptions { ClientId = "cid", ClientSecret = "secret" };
        var log = new CapturingLogger();
        var client = new SolarEdgeClient(http, options, new OAuthClient(http, options, store, time, NullLogger.Instance),
            new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 3)), new CallsPerMinuteLimiter(10, time), time, log,
            displayZone: TestSupport.Sydney);

        await client.GetInverterTelemetryAsync(Range, [], CancellationToken.None);

        // 2026-12-02 22:00Z → 2026-12-03 00:00Z is 09:00 → 11:00 in Sydney (UTC+11).
        Assert.Contains(log.Messages, m => m.Contains("2026-12-03 09:00 → 2026-12-03 11:00", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Messages, m => m.Contains('Z', StringComparison.Ordinal) && m.Contains("telemetry", StringComparison.Ordinal));
    }

    private static (SolarEdgeClient Client, CreditLedger Ledger, FakeHandler Handler, FakeTimeProvider Time) Make(TempDir dir, Func<HttpRequestMessage, string?, HttpResponseMessage> respond, long? siteOverride = null)
    {
        // One fake clock for OAuth, the limiter and the client: nothing here waits on the real clock.
        var time = new FakeTimeProvider(Now);
        var store = new TokenStore(dir.File("tokens.dat"), new PlainTextTokenProtector());
        store.Save(new StoredTokens(2951500, "access", Now.AddHours(1), "refresh", Now));
        var handler = new FakeHandler(respond);
        var http = new HttpClient(handler);
        var options = new SolarEdgeOptions { ClientId = "cid", ClientSecret = "secret", SiteId = siteOverride };
        var oauth = new OAuthClient(http, options, store, time, NullLogger.Instance);
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 3));
        var limiter = new CallsPerMinuteLimiter(10, time);
        return (new SolarEdgeClient(http, options, oauth, ledger, limiter, time, NullLogger.Instance), ledger, handler, time);
    }

    /// <summary>Advances fake time a second at a time until the task finishes (at most 5 fake minutes).</summary>
    private static async Task<T> RunWithFakeTime<T>(Task<T> task, FakeTimeProvider time)
    {
        for (var i = 0; i < 300 && !task.IsCompleted; i++)
        {
            await Task.Yield();
            time.Advance(TimeSpan.FromSeconds(1));
        }
        return await task;
    }

    [Fact]
    public async Task Telemetry_request_has_bearer_token_utc_range_and_costs_one_credit()
    {
        using var dir = new TempDir();
        var (client, ledger, handler, time) = Make(dir, (_, _) => FakeHandler.Json(HttpStatusCode.OK, "{\"inverters\":{}}"));

        await client.GetInverterTelemetryAsync(Range, [], CancellationToken.None);

        var req = handler.Requests.Single().Request;
        Assert.Equal("https://monitoringapi.solaredge.com/v2/sites/2951500/inverters/telemetry?from=2026-12-02T22:00:00Z&to=2026-12-03T00:00:00Z&resolution=QUARTER_HOUR",
            req.RequestUri!.ToString());
        Assert.Equal("Bearer access", req.Headers.Authorization!.ToString());
        Assert.Equal(1, ledger.Used);
    }

    [Fact]
    public async Task Serials_and_configured_site_id_shape_the_path()
    {
        using var dir = new TempDir();
        var (client, _, handler, _) = Make(dir, (_, _) => FakeHandler.Json(HttpStatusCode.OK, "{}"), siteOverride: 99);

        await client.GetInverterTelemetryAsync(Range, ["7E1234B5-67", "7E1234B5-68"], CancellationToken.None);
        await client.GetMeterTelemetryAsync(Range, CancellationToken.None);

        Assert.StartsWith("https://monitoringapi.solaredge.com/v2/sites/99/inverters/7E1234B5-67,7E1234B5-68/telemetry?", handler.Requests[0].Request.RequestUri!.ToString(), StringComparison.Ordinal);
        Assert.StartsWith("https://monitoringapi.solaredge.com/v2/sites/99/meters/telemetry?", handler.Requests[1].Request.RequestUri!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Monthly_credit_limit_429_stops_and_is_recorded()
    {
        using var dir = new TempDir();
        var (client, ledger, handler, time) = Make(dir, (_, _) =>
        {
            var r = FakeHandler.Json(HttpStatusCode.TooManyRequests, """{"detail":"Monthly credit limit reached."}""");
            r.Headers.Add("x-ratelimit-remaining-minute", "7");
            return r;
        });

        await Assert.ThrowsAsync<CreditLimitReachedException>(() => client.GetInverterTelemetryAsync(Range, [], CancellationToken.None));
        Assert.True(ledger.LimitReached);
        Assert.Equal(0, ledger.Used);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Per_minute_429_is_retried_once_after_retry_after()
    {
        using var dir = new TempDir();
        var calls = 0;
        var (client, ledger, handler, time) = Make(dir, (_, _) =>
        {
            if (calls++ > 0) return FakeHandler.Json(HttpStatusCode.OK, "{}");
            var r = FakeHandler.Json(HttpStatusCode.TooManyRequests, """{"message":"API rate limit exceeded"}""");
            r.Headers.Add("x-ratelimit-remaining-minute", "0");
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(20));
            return r;
        });

        await RunWithFakeTime(client.GetInverterTelemetryAsync(Range, [], CancellationToken.None), time);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(1, ledger.Used);
    }

    [Fact]
    public async Task A_401_forces_one_token_refresh_and_retries()
    {
        using var dir = new TempDir();
        var (client, ledger, handler, time) = Make(dir, (req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v2/oauth2/token" => FakeHandler.Json(HttpStatusCode.OK, """{"access_token":"fresh","expires_in":7200,"refresh_token":"r2"}"""),
            _ when req.Headers.Authorization!.Parameter == "access" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            _ => FakeHandler.Json(HttpStatusCode.OK, "{}"),
        });

        await client.GetInverterTelemetryAsync(Range, [], CancellationToken.None);

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal("Bearer fresh", handler.Requests[2].Request.Headers.Authorization!.ToString());
        Assert.Equal(1, ledger.Used);
    }

    [Fact]
    public async Task Server_errors_are_reported_and_free()
    {
        using var dir = new TempDir();
        var (client, ledger, _, _) = Make(dir, (_, _) => FakeHandler.Json(HttpStatusCode.BadRequest, """{"detail":"Range too long"}"""));

        var e = await Assert.ThrowsAsync<SolarEdgeApiException>(() => client.GetInverterTelemetryAsync(Range, [], CancellationToken.None));
        Assert.Equal(HttpStatusCode.BadRequest, e.Status);
        Assert.Contains("Range too long", e.Message, StringComparison.Ordinal);
        Assert.Equal(0, ledger.Used);
    }

    [Fact]
    public async Task Calls_per_minute_limiter_holds_calls_beyond_its_share()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 3, 0, 0, 5, TimeSpan.Zero));
        var waits = new List<DateTimeOffset>();
        using var limiter = new CallsPerMinuteLimiter(10, time, onWait: waits.Add);   // 70% of 10 = 7 per clock minute

        for (var i = 0; i < 7; i++) await limiter.WaitAsync(CancellationToken.None);
        Assert.Empty(waits);
        var eighth = limiter.WaitAsync(CancellationToken.None);
        Assert.False(eighth.IsCompleted);
        Assert.Equal(new DateTimeOffset(2026, 12, 3, 0, 1, 0, 250, TimeSpan.Zero), Assert.Single(waits));

        time.Advance(TimeSpan.FromSeconds(50));
        await Task.Yield();
        Assert.False(eighth.IsCompleted);   // still the same clock minute

        time.Advance(TimeSpan.FromSeconds(6));
        await eighth;
        Assert.True(eighth.IsCompletedSuccessfully);
    }
}
