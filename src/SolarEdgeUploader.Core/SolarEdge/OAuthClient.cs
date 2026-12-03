using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SolarEdgeUploader.Core.Config;

namespace SolarEdgeUploader.Core.SolarEdge;

/// <summary>The stored authorisation can't be used any more; the owner has to run <c>authorize</c> again.</summary>
public sealed class ReauthorizationRequiredException(string message) : Exception(message);

/// <summary>
/// SolarEdge ONE Site Access (OAuth 2.0 authorisation code) for a homeowner's own site.
/// Access tokens last 2 hours; each refresh returns a new refresh token, and a refresh token expires after
/// 14 days without use.
/// </summary>
public sealed class OAuthClient(HttpClient http, SolarEdgeOptions options, TokenStore store, TimeProvider time, ILogger logger) : IDisposable
{
    /// <summary>Refresh the access token when it has less than this left.</summary>
    internal static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    /// <summary>Refresh at least this often, so the 14-day idle expiry is never reached.</summary>
    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromDays(7);

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Raised after each successful token refresh (for the credit ledger).</summary>
    public event Action? Refreshed;

    public void Dispose() => _gate.Dispose();

    private Uri TokenEndpoint => new(options.ApiBaseUrl.TrimEnd('/') + "/oauth2/token");

    /// <summary>The URL to open in a browser to approve access. <paramref name="state"/> is echoed back.</summary>
    public string BuildAuthorizeUrl(string state)
    {
        var q = new Dictionary<string, string>
        {
            ["client_id"] = options.ClientId,
            ["scope"] = options.Scopes,
            ["redirect_uri"] = options.RedirectUri,
            ["state"] = state,
        };
        return options.AuthorizeUrl + "?" + string.Join('&', q.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
    }

    public static string NewState() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>Exchanges the one-time code from the redirect for tokens and saves them.</summary>
    public async Task<StoredTokens> ExchangeCodeAsync(string code, long siteId, CancellationToken ct)
    {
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
        return tokens;
    }

    /// <summary>A valid access token, refreshing (and saving the rotated refresh token) if needed.</summary>
    public async Task<(string AccessToken, long SiteId)> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var tokens = store.Load() ?? throw new ReauthorizationRequiredException("No SolarEdge authorisation found. Run 'SolarEdgeUploader.exe authorize'.");
            if (!forceRefresh && tokens.AccessTokenExpiresUtc - time.GetUtcNow() > RefreshMargin)
                return (tokens.AccessToken, tokens.SiteId);

            tokens = await RefreshLockedAsync(tokens, ct);
            return (tokens.AccessToken, tokens.SiteId);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Refreshes if the refresh token hasn't been used for <see cref="KeepAliveInterval"/>. Returns true if it refreshed.</summary>
    public async Task<bool> KeepAliveAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var tokens = store.Load();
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
        catch (OAuthErrorException e) when (e.Error is "invalid_grant" or "invalid_request" or "invalid_client" or "unauthorized_client")
        {
            throw new ReauthorizationRequiredException(
                $"SolarEdge refused the stored refresh token ({e.Error}: {e.Description}). Run 'SolarEdgeUploader.exe authorize' again.");
        }

        // Save before anything else: the previous refresh token is already dead.
        var updated = ToStored(current.SiteId, response);
        store.Save(updated);
        logger.LogDebug("SolarEdge access token refreshed; valid until {Expiry:u}", updated.AccessTokenExpiresUtc);
        Refreshed?.Invoke();
        return updated;
    }

    private StoredTokens ToStored(long siteId, TokenResponse r)
    {
        var now = time.GetUtcNow();
        return new StoredTokens(siteId, r.AccessToken, now.AddSeconds(r.ExpiresIn > 0 ? r.ExpiresIn : 7200), r.RefreshToken, now);
    }

    private async Task<TokenResponse> PostTokenAsync(Dictionary<string, string> body, CancellationToken ct)
    {
        using var resp = await http.PostAsJsonAsync(TokenEndpoint, body, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (resp.IsSuccessStatusCode)
        {
            var token = JsonSerializer.Deserialize<TokenResponse>(text);
            if (token is null || string.IsNullOrEmpty(token.AccessToken) || string.IsNullOrEmpty(token.RefreshToken))
                throw new HttpRequestException("SolarEdge token response did not contain both an access and a refresh token.");
            return token;
        }

        OAuthError? error = null;
        try { error = JsonSerializer.Deserialize<OAuthError>(text); }
        catch (JsonException) { /* not an RFC 6749 body */ }
        if (error?.Error is { Length: > 0 })
            throw new OAuthErrorException(error.Error, error.Description ?? "");
        throw new HttpRequestException($"SolarEdge token endpoint returned {(int)resp.StatusCode}: {Truncate(text)}", null, resp.StatusCode);
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300] + "…";

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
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
