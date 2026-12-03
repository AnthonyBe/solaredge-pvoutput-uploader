using System.Security.Cryptography;
using System.Text.Json;
using SolarEdgeUploader.Core.Data;

namespace SolarEdgeUploader.Core.SolarEdge;

/// <summary>Encrypts the token file at rest. The service uses Windows DPAPI.</summary>
public interface ITokenProtector
{
    byte[] Protect(byte[] plain);
    byte[] Unprotect(byte[] protectedBytes);
}

/// <summary>No encryption. Only for tests and non-Windows development.</summary>
public sealed class PlainTextTokenProtector : ITokenProtector
{
    public byte[] Protect(byte[] plain) => plain;
    public byte[] Unprotect(byte[] protectedBytes) => protectedBytes;
}

/// <summary>The OAuth state for one SolarEdge site.</summary>
public sealed record StoredTokens(
    long SiteId,
    string AccessToken,
    DateTimeOffset AccessTokenExpiresUtc,
    string RefreshToken,
    DateTimeOffset RefreshTokenIssuedUtc);

/// <summary>
/// Persists tokens. An unreadable file (wrong machine, corrupted) is reported as
/// <see cref="ReauthorizationRequiredException"/>, so <c>authorize</c> can simply replace it. SolarEdge rotates the refresh token on every refresh and the old one stops working at once,
/// so the new pair is written (atomically) before it is used. Losing it means running <c>authorize</c> again.
/// </summary>
public sealed class TokenStore(string path, ITokenProtector protector)
{
    private readonly Lock _gate = new();

    public string Path => path;

    public StoredTokens? Load()
    {
        lock (_gate)
        {
            if (!File.Exists(path)) return null;
            try
            {
                var plain = protector.Unprotect(File.ReadAllBytes(path));
                return JsonSerializer.Deserialize<StoredTokens>(plain, JsonFile.Options)
                       ?? throw new JsonException("empty token file");
            }
            catch (Exception e) when (e is CryptographicException or JsonException)
            {
                // e.g. copied from another PC (DPAPI is per machine) or corrupted. 'authorize' replaces it.
                throw new ReauthorizationRequiredException($"Couldn't read the SolarEdge tokens in {path} ({e.Message}). Run 'SolarEdgeUploader.exe authorize' again.");
            }
        }
    }

    public void Save(StoredTokens tokens)
    {
        lock (_gate)
        {
            JsonFile.WriteBytes(path, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(tokens, JsonFile.Options)));
        }
    }
}
