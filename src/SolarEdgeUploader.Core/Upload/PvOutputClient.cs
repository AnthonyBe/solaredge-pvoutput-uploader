using System.Globalization;
using System.Net;
using SolarEdgeUploader.Core.Config;

namespace SolarEdgeUploader.Core.Upload;

public enum BatchOutcome { Success, ConnectionError, Unauthorized, RateLimited, Rejected }

/// <summary>Result of an addbatchstatus call. <see cref="Accepted"/>: per status key, true = added/updated.</summary>
public sealed record BatchResult(BatchOutcome Outcome, IReadOnlyDictionary<string, bool> Accepted, string? Message = null)
{
    public static BatchResult Failed(BatchOutcome o, string message) => new(o, new Dictionary<string, bool>(), message);
}

public interface IPvOutputApi
{
    Task<BatchResult> AddBatchStatusAsync(IReadOnlyList<string> entries, CancellationToken ct);
    Task<string> GetSystemAsync(CancellationToken ct);
}

/// <summary>PVOutput r2 API. The API key goes in headers on a POST, never in a URL.</summary>
public sealed class PvOutputClient(HttpClient http, PvOutputOptions options) : IPvOutputApi
{
    private Uri Endpoint(string page)
    {
        var uri = new Uri(new Uri(options.ServiceUrl.TrimEnd('/') + "/"), "service/r2/" + page);
        return uri.Scheme == Uri.UriSchemeHttps ? uri : throw new InvalidOperationException("PvOutput.ServiceUrl must be https:// (it carries the API key).");
    }

    private HttpRequestMessage Request(HttpMethod method, string page, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(method, Endpoint(page)) { Content = content };
        req.Headers.Add("X-Pvoutput-Apikey", options.ApiKey);
        req.Headers.Add("X-Pvoutput-SystemId", options.SystemId.ToString(CultureInfo.InvariantCulture));
        return req;
    }

    public async Task<string> GetSystemAsync(CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, "getsystem.jsp");
        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"getsystem.jsp {(int)resp.StatusCode}: {body.Trim()}", null, resp.StatusCode);
        return body.Trim();
    }

    public async Task<BatchResult> AddBatchStatusAsync(IReadOnlyList<string> entries, CancellationToken ct)
    {
        using var form = new FormUrlEncodedContent([new("data", string.Join(';', entries))]);
        using var req = Request(HttpMethod.Post, "addbatchstatus.jsp", form);
        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, ct);
        }
        catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return BatchResult.Failed(BatchOutcome.ConnectionError, e.Message);
        }

        using (resp)
        {
            var body = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            return resp.StatusCode switch
            {
                HttpStatusCode.OK => new BatchResult(BatchOutcome.Success, ParseResponse(body)),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when body.Contains("Exceeded", StringComparison.OrdinalIgnoreCase)
                    => BatchResult.Failed(BatchOutcome.RateLimited, body),
                HttpStatusCode.TooManyRequests => BatchResult.Failed(BatchOutcome.RateLimited, body),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => BatchResult.Failed(BatchOutcome.Unauthorized, body),
                // Only a documented 400 means "this data is bad". Anything else (404, 3xx, 5xx...) leaves it pending.
                HttpStatusCode.BadRequest => BatchResult.Failed(BatchOutcome.Rejected, $"400 {body}"),
                _ => BatchResult.Failed(BatchOutcome.ConnectionError, $"{(int)resp.StatusCode} {body}"),
            };
        }
    }

    /// <summary>"20261203,10:05,1;20261203,10:10,0" — 1 = added/updated, 0 = nothing changed.</summary>
    public static IReadOnlyDictionary<string, bool> ParseResponse(string body)
    {
        var map = new Dictionary<string, bool>();
        foreach (var item in body.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var f = item.Split(',');
            if (f.Length >= 3 && f[0].Length == 8 && f[1].Contains(':', StringComparison.Ordinal))
                map[$"{f[0]},{NormaliseTime(f[1])}"] = f[2].Trim() == "1";
        }
        return map;
    }

    private static string NormaliseTime(string t) =>
        TimeOnly.TryParseExact(t.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.ToString("HH\\:mm", CultureInfo.InvariantCulture)
            : t.Trim();
}
