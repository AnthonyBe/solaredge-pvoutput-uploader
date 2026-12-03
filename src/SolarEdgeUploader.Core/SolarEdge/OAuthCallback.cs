using System.Globalization;
using System.Web;

namespace SolarEdgeUploader.Core.SolarEdge;

/// <summary>How a redirect's request marker compares with the one this <c>authorize</c> run sent.</summary>
public enum CallbackMatch
{
    /// <summary>It carries this run's marker.</summary>
    Matches,

    /// <summary>It carries no marker at all (SolarEdge Connect doesn't always echo one back).</summary>
    NotEchoed,

    /// <summary>It carries a different marker: a redirect from an earlier attempt.</summary>
    Mismatch,
}

/// <summary>The redirect SolarEdge Connect sends after the owner approves (or refuses) access.</summary>
/// <remarks>
/// The request marker is sent as both <c>state</c> (standard OAuth) and <c>external_id</c> (which SolarEdge documents as
/// echoed back), and either one coming back counts. SolarEdge's documented callback parameters are only <c>code</c>,
/// <c>site_id</c> and <c>external_id</c>, so a redirect with no marker is accepted; one with a different marker is not.
/// </remarks>
public static class OAuthCallback
{
    /// <summary>Compares a returned marker (from <see cref="TryParse"/>) with the one this run sent.</summary>
    public static CallbackMatch Check(string? returned, string expected) =>
        string.IsNullOrEmpty(returned) ? CallbackMatch.NotEchoed
        : string.Equals(returned, expected, StringComparison.Ordinal) ? CallbackMatch.Matches
        : CallbackMatch.Mismatch;

    /// <summary>
    /// Parses "...?code=X&amp;site_id=123[&amp;state=Y][&amp;external_id=Y]" (a full URL or just the query).
    /// <paramref name="state"/> is the returned marker: <c>state</c>, else <c>external_id</c>, else null.
    /// </summary>
    public static bool TryParse(string? callback, out string code, out long siteId, out string? state, out string error)
    {
        code = ""; siteId = 0; state = null; error = "";
        if (string.IsNullOrWhiteSpace(callback)) { error = "Nothing was pasted."; return false; }
        var q = callback.Contains('?', StringComparison.Ordinal) ? callback[(callback.IndexOf('?', StringComparison.Ordinal) + 1)..] : callback;
        var p = HttpUtility.ParseQueryString(q.Trim());
        if (p["error"] is { } err) { error = $"SolarEdge returned an error: {err} {p["error_description"]}"; return false; }
        if (string.IsNullOrEmpty(p["code"])) { error = "No code= in that address."; return false; }
        if (!long.TryParse(p["site_id"], NumberStyles.Integer, CultureInfo.InvariantCulture, out siteId)) { error = "No site_id= in that address."; return false; }
        code = p["code"]!;
        state = Marker(p["state"], p["external_id"]);
        return true;
    }

    /// <summary>The returned request marker: <c>state</c> if present, else <c>external_id</c>.</summary>
    public static string? Marker(string? state, string? externalId) =>
        !string.IsNullOrEmpty(state) ? state : !string.IsNullOrEmpty(externalId) ? externalId : null;
}
