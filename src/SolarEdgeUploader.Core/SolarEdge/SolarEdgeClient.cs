using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SolarEdgeUploader.Core.Budget;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Core.SolarEdge;

/// <summary>SolarEdge returned "Monthly credit limit reached". Retrying won't help until the cycle resets.</summary>
public sealed class CreditLimitReachedException(string message) : Exception(message);

/// <summary>
/// The authorised SolarEdge site is no longer the one this process started with (someone ran <c>authorize</c> for
/// another site). Data is kept per site, so the process must restart to switch.
/// </summary>
public sealed class SiteChangedException(long startedWith, long nowAuthorised)
    : Exception($"The authorised SolarEdge site changed from {startedWith} to {nowAuthorised}. Restarting to switch sites.");

/// <summary>A SolarEdge API call failed.</summary>
public sealed class SolarEdgeApiException(HttpStatusCode? status, string message) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

public interface ISolarEdgeApi
{
    /// <summary>QUARTER_HOUR inverter telemetry (all inverters, or the given serials) for a range of at most 12 hours.</summary>
    Task<string> GetInverterTelemetryAsync(TimeWindow range, IReadOnlyCollection<string> serials, CancellationToken ct);

    /// <summary>QUARTER_HOUR meter telemetry for a range of at most 12 hours.</summary>
    Task<string> GetMeterTelemetryAsync(TimeWindow range, CancellationToken ct);

    /// <summary>
    /// The developer account's credit balance (free). Null if SolarEdge has no balance for the account (404). Throws
    /// <see cref="SolarEdgeApiException"/> on other failures.
    /// </summary>
    /// <param name="allowTokenRefresh">False to use only a saved access token that's still valid, and never refresh it.</param>
    Task<CreditBalance?> GetCreditBalanceAsync(CancellationToken ct, bool allowTokenRefresh = true) => Task.FromResult<CreditBalance?>(null);
}

/// <summary>
/// SolarEdge ONE Basic Monitoring API (v2). Every successful telemetry call costs one credit and is recorded in the
/// ledger; failed calls and the credit balance are free. Calls are paced under the tier's calls-per-minute ceiling.
/// </summary>
public sealed class SolarEdgeClient(
    HttpClient http,
    SolarEdgeOptions options,
    OAuthClient oauth,
    CreditLedger ledger,
    CallsPerMinuteLimiter limiter,
    TimeProvider time,
    ILogger logger,
    long? pinnedSiteId = null,
    TimeZoneInfo? displayZone = null) : ISolarEdgeApi
{
    /// <summary>Times in the log are shown in the site's time zone, like the rest of the log (requests are sent in UTC).</summary>
    private DateTimeOffset ForLog(DateTimeOffset utc) => displayZone is null ? utc : TimeZoneInfo.ConvertTime(utc, displayZone);

    public Task<string> GetInverterTelemetryAsync(TimeWindow range, IReadOnlyCollection<string> serials, CancellationToken ct) =>
        GetAsync(serials.Count == 0
            ? "inverters/telemetry"
            : $"inverters/{string.Join(',', serials.Select(Uri.EscapeDataString))}/telemetry", range, ct);

    public Task<string> GetMeterTelemetryAsync(TimeWindow range, CancellationToken ct) => GetAsync("meters/telemetry", range, ct);

    private DateTimeOffset _noBalanceRefreshBefore;

    public async Task<CreditBalance?> GetCreditBalanceAsync(CancellationToken ct, bool allowTokenRefresh = true)
    {
        var refreshedFor401 = false;
        while (true)
        {
            var token = allowTokenRefresh
                ? (await oauth.GetAccessTokenAsync(forceRefresh: false, ct)).AccessToken
                : oauth.SavedAccessToken() ?? throw new SolarEdgeApiException(null, "the saved access token has expired; the service renews it at its next poll");
            await limiter.WaitAsync(ct);   // free, but it still counts toward the calls-per-minute limit
            using var request = new HttpRequestMessage(HttpMethod.Get, OAuthClient.RequireHttps(new Uri($"{options.ApiBaseUrl.TrimEnd('/')}/accounts/credits")));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            HttpResponseMessage resp;
            try
            {
                resp = await http.SendAsync(request, ct);
            }
            catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
            {
                throw new SolarEdgeApiException(null, $"SolarEdge accounts/credits: {e.Message}");
            }

            using (resp)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode)
                {
                    try
                    {
                        var balance = JsonSerializer.Deserialize<CreditBalance>(body)
                                      ?? throw new SolarEdgeApiException(resp.StatusCode, "SolarEdge accounts/credits returned an empty body");
                        // Never let a malformed answer replace a good local count.
                        if (balance.Consumed < 0 || balance.Allocated < 0 || balance.HardCap < 0 || balance.CycleStartUtc == default || balance.CycleEndUtc <= balance.CycleStartUtc)
                            throw new SolarEdgeApiException(resp.StatusCode, "SolarEdge accounts/credits returned an invalid count, limit or cycle");
                        _noBalanceRefreshBefore = default;
                        return balance;
                    }
                    catch (JsonException e)
                    {
                        throw new SolarEdgeApiException(resp.StatusCode, $"Unexpected SolarEdge accounts/credits response: {e.Message}");
                    }
                }
                if (resp.StatusCode == HttpStatusCode.NotFound) return null;
                if (resp.StatusCode == HttpStatusCode.Unauthorized && allowTokenRefresh && !refreshedFor401 && time.GetUtcNow() >= _noBalanceRefreshBefore)
                {
                    // If a fresh token is refused too, the token isn't the problem: don't refresh for this again today.
                    refreshedFor401 = true;
                    _noBalanceRefreshBefore = time.GetUtcNow() + TimeSpan.FromDays(1);
                    await oauth.GetAccessTokenAsync(forceRefresh: true, ct);
                    continue;
                }
                throw new SolarEdgeApiException(resp.StatusCode, $"SolarEdge accounts/credits returned {(int)resp.StatusCode}: {Truncate(body)}");
            }
        }
    }

    private async Task<string> GetAsync(string path, TimeWindow range, CancellationToken ct)
    {
        var refreshedFor401 = false;
        var retriedFor429 = false;
        while (true)
        {
            var (token, siteId) = await oauth.GetAccessTokenAsync(forceRefresh: false, ct);
            var site = options.SiteId ?? siteId;
            if (pinnedSiteId is { } pinned && site != pinned) throw new SiteChangedException(pinned, site);
            var url = $"{options.ApiBaseUrl.TrimEnd('/')}/sites/{site}/{path}?from={Format(range.Start)}&to={Format(range.End)}&resolution=QUARTER_HOUR";

            await limiter.WaitAsync(ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, OAuthClient.RequireHttps(new Uri(url)));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            HttpResponseMessage resp;
            try
            {
                resp = await http.SendAsync(request, ct);
            }
            catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
            {
                throw new SolarEdgeApiException(null, $"SolarEdge {path}: {e.Message}");
            }

            using (resp)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode)
                {
                    ledger.RecordCall(nowUtc: time.GetUtcNow());
                    logger.LogDebug("SolarEdge {Path} {From:yyyy-MM-dd HH:mm} → {To:yyyy-MM-dd HH:mm}: {Bytes} bytes (credits used this cycle: {Used})",
                        path, ForLog(range.Start), ForLog(range.End), body.Length, ledger.Used);
                    return body;
                }

                if (resp.StatusCode == HttpStatusCode.Unauthorized && !refreshedFor401)
                {
                    refreshedFor401 = true;
                    await oauth.GetAccessTokenAsync(forceRefresh: true, ct);
                    continue;
                }

                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    // Tier keys (docs): remaining-minute 0 = per-minute rate limit (wait, retry); > 0 = monthly credit
                    // limit (stop). Keys with a monthly limit (API 2.1.0 docs) send remaining-month and
                    // remaining-second instead: remaining-month 0 = monthly limit.
                    var isCreditLimit = HeaderInt(resp, "x-ratelimit-remaining-minute") > 0
                                        || HeaderInt(resp, "x-ratelimit-remaining-month") == 0
                                        || body.Contains("credit limit", StringComparison.OrdinalIgnoreCase);
                    if (isCreditLimit)
                    {
                        ledger.MarkLimitReached();
                        throw new CreditLimitReachedException("SolarEdge: monthly credit limit reached.");
                    }
                    if (!retriedFor429)
                    {
                        retriedFor429 = true;
                        var wait = RetryAfter(resp) ?? UntilNextMinute();
                        logger.LogWarning("SolarEdge per-minute rate limit hit; retrying in {Seconds:F0} s, at {At:yyyy-MM-dd HH:mm:ss}", wait.TotalSeconds, ForLog(time.GetUtcNow() + wait));
                        await Task.Delay(wait, time, ct);
                        continue;
                    }
                }

                throw new SolarEdgeApiException(resp.StatusCode, $"SolarEdge {path} returned {(int)resp.StatusCode}: {Truncate(body)}");
            }
        }
    }

    private TimeSpan UntilNextMinute()
    {
        var now = time.GetUtcNow();
        return TimeSpan.FromSeconds(60 - now.Second + 1);
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage resp)
    {
        if (resp.Headers.RetryAfter?.Delta is { } delta) return delta + TimeSpan.FromSeconds(1);
        return null;
    }

    private static string? Header(HttpResponseMessage resp, string name) =>
        resp.Headers.TryGetValues(name, out var v) ? v.FirstOrDefault() : null;

    private static int? HeaderInt(HttpResponseMessage resp, string name) =>
        Header(resp, name) is { } v && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    internal static string Format(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300] + "…";
}

/// <summary>
/// Keeps calls under a share of the tier's per-minute ceiling. SolarEdge uses fixed clock-minute windows, shared by
/// every app on the developer account, so this leaves headroom (70% by default, as SolarEdge recommends).
/// <c>onWait</c> is told when a call has to wait, and until when.
/// </summary>
public sealed class CallsPerMinuteLimiter(int callsPerMinute, TimeProvider time, double share = 0.7, Action<DateTimeOffset>? onWait = null) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly int _allowed = Math.Max(1, (int)Math.Floor(callsPerMinute * share));
    private long _minute = -1;
    private int _count;

    public void Dispose() => _gate.Dispose();

    public async Task WaitAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            while (true)
            {
                var now = time.GetUtcNow();
                var minute = now.ToUnixTimeSeconds() / 60;
                if (minute != _minute) { _minute = minute; _count = 0; }
                if (_count < _allowed) { _count++; return; }
                var wait = TimeSpan.FromSeconds(60 - now.Second) + TimeSpan.FromMilliseconds(250);
                onWait?.Invoke(now + wait);
                await Task.Delay(wait, time, ct);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
