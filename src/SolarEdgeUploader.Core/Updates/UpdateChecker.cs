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
public sealed class UpdateChecker(HttpClient http, Version current, string statePath, bool enabled, TimeProvider time, ILogger logger)
{
    public const string LatestReleaseApi = "https://api.github.com/repos/AnthonyBe/solaredge-pvoutput-uploader/releases/latest";
    public const string ReleasePage = "https://github.com/AnthonyBe/solaredge-pvoutput-uploader/releases/latest";

    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    /// <summary>A check this recent is reused at start-up, so a service that keeps restarting doesn't keep asking.</summary>
    private static readonly TimeSpan ReuseFor = TimeSpan.FromHours(1);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private sealed class State
    {
        public DateTimeOffset CheckedUtc { get; set; }
        public string? Latest { get; set; }
        public string? Warned { get; set; }
    }

    private bool _reportedFailure;
    private string? _warned;

    /// <summary>The newest release found by the last check, if it's newer than this one.</summary>
    public Version? Newer => enabled && Parse(ReadState()?.Latest) is { } v && v > current ? v : null;

    /// <summary>A sentence to add to a message about a SolarEdge problem that an update may fix; empty if there's none.</summary>
    public string Hint => Newer is { } v ? $" Version {v} of this program is available and may fix this: {ReleasePage}" : "";

    /// <summary>Checks (unless that was done very recently) and logs a newer version. Never throws, except when cancelled.</summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        if (!enabled) return;
        ct.ThrowIfCancellationRequested();
        var state = ReadState();
        var now = time.GetUtcNow();
        if (state is null || now - state.CheckedUtc >= ReuseFor || state.CheckedUtc > now)
        {
            if (await FetchLatestAsync(ct) is not { } latest) return;
            state = new State { CheckedUtc = now, Latest = latest.ToString(), Warned = state?.Warned };
            Save(state);
        }

        if (Parse(state.Latest) is not { } newest || newest <= current) return;
        var first = state.Warned != state.Latest && _warned != state.Latest;
        logger.Log(first ? LogLevel.Warning : LogLevel.Information,
            "Version {Latest} of this program is available (you have {Current}). What's new, and the download: {Page}. How to update: see \"Updating to a new version\" in the README",
            newest, current, ReleasePage);
        if (!first) return;
        _warned = state.Latest;   // even if saving fails, only warn once per run
        state.Warned = state.Latest;
        Save(state);
    }

    private async Task<Version?> FetchLatestAsync(CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var resp = await http.SendAsync(request, limit.Token);
            if (resp.StatusCode != HttpStatusCode.OK) return Failed($"GitHub returned {(int)resp.StatusCode}");
            using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(limit.Token));
            var tag = json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString() : null;
            if (Parse(tag) is not { } version) return Failed("GitHub's answer had no version number");
            _reportedFailure = false;
            return version;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return Failed(e is OperationCanceledException ? "timed out" : e.Message);
        }
    }

    private Version? Failed(string why)
    {
        logger.Log(_reportedFailure ? LogLevel.Debug : LogLevel.Information,
            "Couldn't check for a new version of this program ({Why}). Uploads aren't affected; it's checked once a day", why);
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
