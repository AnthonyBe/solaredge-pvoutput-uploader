using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SolarEdgeUploader.Core.Data;

namespace SolarEdgeUploader.Core.Updates;

/// <summary>
/// Looks for a newer release on GitHub and says so in the log. It never downloads or installs anything: the service has
/// full rights on the PC, so updating stays the user's decision. Only GitHub is contacted, and nothing about the user
/// or their system is sent.
/// </summary>
/// <remarks>
/// The first message about a version is a warning, so it also reaches the Windows Event Log; after that it's repeated
/// as information. The result is kept in a small file, so <c>status</c> can show it without a request of its own.
/// A failed check never affects the service.
/// </remarks>
public sealed class UpdateChecker(HttpClient http, Version current, string statePath, bool enabled, TimeZoneInfo zone, TimeProvider time, ILogger logger)
{
    public const string LatestReleaseApi = "https://api.github.com/repos/AnthonyBe/solaredge-pvoutput-uploader/releases/latest";
    public const string ReleasePage = "https://github.com/AnthonyBe/solaredge-pvoutput-uploader/releases/latest";

    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    /// <summary>
    /// How soon to try again after a failed check, for example because the network wasn't ready when the PC started. Also
    /// the least time between requests, so a service that keeps restarting doesn't keep asking.
    /// </summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private sealed class State
    {
        public DateTimeOffset TriedUtc { get; set; }     // the last attempt, whether or not it worked
        public DateTimeOffset? CheckedUtc { get; set; }  // the last one that worked
        public string? Latest { get; set; }
        public string? Warned { get; set; }
    }

    private bool _reportedFailure;
    private string? _warned;
    private DateTimeOffset? _loggedUtc;

    /// <summary>The newest release found by the last check, if it's newer than this one.</summary>
    public Version? Newer => NewerIn(ReadState());

    private Version? NewerIn(State? state) => enabled && Parse(state?.Latest) is { } v && v > current ? v : null;

    /// <summary>A sentence to add to a message about a SolarEdge problem that an update may fix; empty if there's none.</summary>
    public string Hint => Newer is { } v ? $" Version {v} of this program is available and may fix this: {ReleasePage}" : "";

    /// <summary>What <c>status</c> shows after the version. It never looks up to date unless that was really checked.</summary>
    public string Summary
    {
        get
        {
            if (!enabled) return "(checking for new versions is off)";
            var state = ReadState();   // once: the service may save a new result at any moment
            if (NewerIn(state) is { } v) return $"** {v} is available: {ReleasePage} **";
            return state?.CheckedUtc is { } at ? $"(up to date, checked {Local(at)})" : "(not checked for a new version yet)";
        }
    }

    /// <summary>
    /// Checks (unless that was tried very recently) and logs a newer version, at most once a day. Never throws, except
    /// when cancelled.
    /// </summary>
    /// <returns>How long to wait before the next check: a day, or an hour if this one failed.</returns>
    public async Task<TimeSpan> CheckAsync(CancellationToken ct)
    {
        if (!enabled) return Interval;
        ct.ThrowIfCancellationRequested();
        var now = time.GetUtcNow();
        var state = ReadState() ?? new State();
        if (now - state.TriedUtc >= RetryAfter || state.TriedUtc > now)
        {
            var latest = await FetchLatestAsync(now + RetryAfter, ct);
            state.TriedUtc = now;
            if (latest is not null)
            {
                state.CheckedUtc = now;
                state.Latest = latest.ToString();
            }
            Save(state);
        }

        LogNewer(state, now);
        var next = state.CheckedUtc == state.TriedUtc ? state.TriedUtc + Interval : state.TriedUtc + RetryAfter;
        return next - now > TimeSpan.FromMinutes(1) ? next - now : TimeSpan.FromMinutes(1);
    }

    private void LogNewer(State state, DateTimeOffset now)
    {
        if (Parse(state.Latest) is not { } newest || newest <= current) return;
        var first = state.Warned != state.Latest && _warned != state.Latest;
        if (!first && now - _loggedUtc < Interval) return;   // an hourly retry after a failed check doesn't repeat it
        _loggedUtc = now;
        logger.Log(first ? LogLevel.Warning : LogLevel.Information,
            "Version {Latest} of this program is available (you have {Current}). What's new, and the download: {Page}. How to update: see \"Updating to a new version\" in the README",
            newest, current, ReleasePage);
        if (!first) return;
        _warned = state.Latest;   // even if saving fails, only warn once per run
        state.Warned = state.Latest;
        Save(state);
    }

    private string Local(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private async Task<Version?> FetchLatestAsync(DateTimeOffset retryUtc, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Timeout);
            using var resp = await GetAsync(new Uri(LatestReleaseApi), limit.Token);
            if (resp.StatusCode != HttpStatusCode.OK) return Failed($"GitHub returned {(int)resp.StatusCode}", retryUtc);
            using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(limit.Token));
            var tag = json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString() : null;
            if (Parse(tag) is not { } version) return Failed("GitHub's answer had no version number", retryUtc);
            _reportedFailure = false;
            return version;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException or IOException
                                       or InvalidOperationException)   // the last: a reply in an unknown character set
        {
            ct.ThrowIfCancellationRequested();
            return Failed(e is OperationCanceledException ? "timed out" : e.Message, retryUtc);
        }
    }

    /// <summary>
    /// Follows a redirect, which GitHub sends if a repository is renamed, but only to GitHub's API itself. The client
    /// passed in must not follow redirects by itself.
    /// </summary>
    private async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken ct)
    {
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            var resp = await http.SendAsync(request, ct);
            if ((int)resp.StatusCode is not (301 or 302 or 307 or 308) || resp.Headers.Location is not { } location || redirects == 3) return resp;
            var target = new Uri(uri, location);
            if (target.Scheme != Uri.UriSchemeHttps || target.Authority != uri.Authority) return resp;
            resp.Dispose();
            uri = target;
        }
    }

    private Version? Failed(string why, DateTimeOffset retryUtc)
    {
        logger.Log(_reportedFailure ? LogLevel.Debug : LogLevel.Information,
            "Couldn't check for a new version of this program ({Why}). Uploads aren't affected. Trying again at {Retry}", why, Local(retryUtc));
        _reportedFailure = true;
        return null;
    }

    /// <summary>"v0.1.7" or "0.1.7"; null for anything else, including pre-releases.</summary>
    internal static Version? Parse(string? tag) =>
        Version.TryParse(tag?.TrimStart('v', 'V'), out var v) && v is { Build: >= 0, Revision: < 0 } ? v : null;

    private State? ReadState()
    {
        try { return JsonFile.Read<State>(statePath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void Save(State state)
    {
        try { JsonFile.Write(statePath, state); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("Couldn't save the result of the version check: {Message}", e.Message);
        }
    }
}
