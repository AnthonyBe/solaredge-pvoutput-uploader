using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Data;

namespace SolarEdgeUploader.Core.SolarEdge;

/// <summary>The stored authorisation can't be used any more; the owner has to run <c>authorize</c> again.</summary>
public sealed class ReauthorizationRequiredException(string message) : Exception(message);

/// <summary>
/// SolarEdge ONE Site Access (OAuth 2.0 authorisation code) for a homeowner's own site.
/// Access tokens last 2 hours; each refresh returns a new refresh token, and a refresh token expires after
/// 14 days without use.
/// </summary>
/// <remarks>
/// Refreshes run under a cross-process lock and always start from the token file on disk, so the service, the
/// <c>test</c> command and a re-run of <c>authorize</c> never refresh with a token another process has already
/// rotated. If saving a rotated pair fails, it's kept in memory (and used) until a save succeeds.
/// </remarks>
public sealed class OAuthClient(HttpClient http, SolarEdgeOptions options, TokenStore store, TimeProvider time, ILogger logger) : IDisposable
{
    /// <summary>Refresh the access token when it has less than this left.</summary>
    internal static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    /// <summary>Refresh at least this often, so the 14-day idle expiry is never reached.</summary>
    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromDays(7);

    /// <summary>OAuth errors that mean the stored grant or app credentials were refused (RFC 6749 §5.2).</summary>
    private static readonly HashSet<string> RefusedErrors = ["invalid_grant", "invalid_request", "invalid_client", "unauthorized_client"];

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>A rotated token pair that couldn't be saved yet. It is the only valid one, so it wins over the file
    /// unless the file has changed since (another process authorised or refreshed).</summary>
    private StoredTokens? _unsaved;

    /// <summary>The refresh token that was in the file when <see cref="_unsaved"/> was obtained.</summary>
    private string? _unsavedReplaces;

    /// <summary>Token exchanges and refreshes can include a slow network call; wait long enough for one to finish.</summary>
    private static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(3);

    /// <summary>Raised after each successful token refresh (for the credit ledger).</summary>
    public event Action? Refreshed;

    public void Dispose() => _gate.Dispose();

    private Uri TokenEndpoint => RequireHttps(new Uri(options.ApiBaseUrl.TrimEnd('/') + "/oauth2/token"));

    private string LockPath => store.Path + ".lock";

    /// <summary>
    /// The URL to open in a browser to approve access. <paramref name="state"/> is sent as both <c>state</c> and
    /// <c>external_id</c>; SolarEdge documents echoing <c>external_id</c> back on the redirect.
    /// </summary>
    public string BuildAuthorizeUrl(string state)
    {
        var q = new Dictionary<string, string>
        {
            ["client_id"] = options.ClientId,
            ["scope"] = options.Scopes,
            ["redirect_uri"] = options.RedirectUri,
            ["state"] = state,
            ["external_id"] = state,
        };
        return options.AuthorizeUrl + "?" + string.Join('&', q.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
    }

    public static string NewState() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>Exchanges the one-time code from the redirect for tokens and saves them.</summary>
    public async Task<StoredTokens> ExchangeCodeAsync(string code, long siteId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var _ = FileLock.Acquire(LockPath, LockTimeout);
            var response = await PostTokenAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = options.ClientId,
                ["client_secret"] = options.ClientSecret,
                ["redirect_uri"] = options.RedirectUri,
            }, ct);
            var tokens = ToStored(siteId, response);
            store.Save(tokens);
            _unsaved = null;
            _unsavedReplaces = null;
            return tokens;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A valid access token, refreshing (and saving the rotated refresh token) if needed.</summary>
    /// <exception cref="ReauthorizationRequiredException">No authorisation, or SolarEdge refused it.</exception>
    /// <exception cref="HttpRequestException">A temporary failure; try again later.</exception>
    public async Task<(string AccessToken, long SiteId)> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Fast path, no cross-process lock: a usable access token in the file (written atomically) is enough.
            // Only refreshing, or retrying an unsaved pair, needs the lock.
            if (!forceRefresh && _unsaved is null && store.Load() is { } onDisk && IsUsable(onDisk))
                return (onDisk.AccessToken, onDisk.SiteId);

            using var _ = FileLock.Acquire(LockPath, LockTimeout);
            var tokens = Current() ?? throw new ReauthorizationRequiredException("No SolarEdge authorisation found. Run 'SolarEdgeUploader.exe authorize'.");
            if (!forceRefresh && IsUsable(tokens))
                return (tokens.AccessToken, tokens.SiteId);

            tokens = await RefreshLockedAsync(tokens, ct);
            return (tokens.AccessToken, tokens.SiteId);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The saved access token if it's still valid, otherwise null. Never refreshes, so a command that only looks (such
    /// as <c>status</c>) can't rotate the refresh token and then exit without having saved it.
    /// </summary>
    public string? SavedAccessToken() => store.Load() is { } saved && IsUsable(saved) ? saved.AccessToken : null;

    /// <summary>Refreshes if the refresh token hasn't been used for <see cref="KeepAliveInterval"/>. Returns true if it refreshed.</summary>
    public async Task<bool> KeepAliveAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var _ = FileLock.Acquire(LockPath, LockTimeout);
            var tokens = Current();
            if (tokens is null || time.GetUtcNow() - tokens.RefreshTokenIssuedUtc < KeepAliveInterval) return false;
            logger.LogInformation("Refreshing the SolarEdge token to keep the authorisation alive (unused for {Days:F0} days)",
                (time.GetUtcNow() - tokens.RefreshTokenIssuedUtc).TotalDays);
            await RefreshLockedAsync(tokens, ct);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsUsable(StoredTokens t) => t.AccessTokenExpiresUtc - time.GetUtcNow() > RefreshMargin;

    /// <summary>
    /// The newest token pair (call under the file lock). An unsaved rotated pair wins, and its save is retried, but
    /// only while the file still holds the grant it replaced: if another process has since written a new
    /// authorisation or refresh, that one is newer and is kept.
    /// </summary>
    private StoredTokens? Current()
    {
        var onDisk = store.Load();
        if (_unsaved is not { } pending) return onDisk;

        if (onDisk is not null && onDisk.RefreshToken != _unsavedReplaces)
        {
            logger.LogWarning("The SolarEdge token file was updated by another process; using that instead of the unsaved refreshed token.");
            _unsaved = null;
            _unsavedReplaces = null;
            return onDisk;
        }

        if (TrySave(pending))
        {
            _unsaved = null;
            _unsavedReplaces = null;
        }
        return pending;
    }

    private bool TrySave(StoredTokens tokens)
    {
        try
        {
            store.Save(tokens);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError("Couldn't save the rotated SolarEdge tokens to {Path}: {Message}. Keeping them in memory and retrying; " +
                            "if the service stops before this succeeds, run 'authorize' again.", store.Path, e.Message);
            return false;
        }
    }

    private async Task<StoredTokens> RefreshLockedAsync(StoredTokens current, CancellationToken ct)
    {
        TokenResponse response;
        try
        {
            response = await PostTokenAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = current.RefreshToken,
                ["client_id"] = options.ClientId,
                ["client_secret"] = options.ClientSecret,
            }, ct);
        }
        catch (OAuthErrorException e) when (RefusedErrors.Contains(e.Error))
        {
            throw new ReauthorizationRequiredException(
                $"SolarEdge refused the stored refresh token ({e.Error}: {e.Description}). Run 'SolarEdgeUploader.exe authorize' again.");
        }
        catch (OAuthErrorException e)
        {
            // e.g. server_error / temporarily_unavailable: keep the stored grant and retry at the next poll.
            throw new HttpRequestException($"SolarEdge token endpoint error ({e.Error}: {e.Description}); will retry.");
        }

        // Save before anything else: the previous refresh token is already dead. If the save fails, keep the new pair
        // in memory (remembering which grant it replaced) and retry; a restart before that succeeds loses it.
        var updated = ToStored(current.SiteId, response);
        if (TrySave(updated))
        {
            _unsaved = null;
            _unsavedReplaces = null;
        }
        else
        {
            _unsavedReplaces = _unsaved is null ? current.RefreshToken : _unsavedReplaces;
            _unsaved = updated;
        }
        logger.LogDebug("SolarEdge access token refreshed; valid until {Expiry:u}", updated.AccessTokenExpiresUtc);
        Refreshed?.Invoke();
        return updated;
    }

    private StoredTokens ToStored(long siteId, TokenResponse r)
    {
        var now = time.GetUtcNow();
        return new StoredTokens(siteId, r.AccessToken!, now.AddSeconds(r.ExpiresIn > 0 ? r.ExpiresIn : 7200), r.RefreshToken!, now);
    }

    private async Task<TokenResponse> PostTokenAsync(Dictionary<string, string> body, CancellationToken ct)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await http.PostAsJsonAsync(TokenEndpoint, body, ct);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("SolarEdge token endpoint timed out.", e);
        }

        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
            {
                // If SolarEdge rotated the token but the reply can't be read, the old refresh token may already be
                // dead. That can't be recovered here: the next refresh will be refused and ask for 'authorize'.
                TokenResponse? token;
                try { token = JsonSerializer.Deserialize<TokenResponse>(text); }
                catch (JsonException) { token = null; }
                if (token is null || string.IsNullOrEmpty(token.AccessToken) || string.IsNullOrEmpty(token.RefreshToken))
                    throw new HttpRequestException("SolarEdge token response was not a valid token pair.");
                return token;
            }

            OAuthError? error = null;
            try { error = JsonSerializer.Deserialize<OAuthError>(text); }
            catch (JsonException) { /* not an RFC 6749 body */ }
            if (error?.Error is { Length: > 0 })
                throw new OAuthErrorException(error.Error, error.Description ?? "");
            throw new HttpRequestException($"SolarEdge token endpoint returned {(int)resp.StatusCode}.", null, resp.StatusCode);
        }
    }

    internal static Uri RequireHttps(Uri uri) => uri.Scheme == Uri.UriSchemeHttps
        ? uri
        : throw new InvalidOperationException($"Refusing to send credentials to non-HTTPS URL {uri.GetLeftPart(UriPartial.Authority)}.");

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);

    private sealed record OAuthError(
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("error_description")] string? Description);
}

public sealed class OAuthErrorException(string error, string description)
    : Exception($"{error}: {description}")
{
    public string Error { get; } = error;
    public string Description { get; } = description;
}
