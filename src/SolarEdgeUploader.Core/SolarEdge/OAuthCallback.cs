using System.Globalization;
using System.Web;

namespace SolarEdgeUploader.Core.SolarEdge;

/// <summary>The redirect SolarEdge Connect sends after the owner approves (or refuses) access.</summary>
public static class OAuthCallback
{
    /// <summary>Parses "...?code=X&amp;site_id=123&amp;state=Y" (a full URL or just the query).</summary>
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
        state = p["state"];
        return true;
    }
}
