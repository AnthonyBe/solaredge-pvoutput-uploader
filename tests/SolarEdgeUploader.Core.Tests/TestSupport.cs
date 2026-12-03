using System.Net;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Core.Tests;

internal static class TestSupport
{
    public static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    /// <summary>Pymble, NSW.</summary>
    public static LocationOptions SydneyLocation => new() { Latitude = -33.74, Longitude = 151.14, DaylightPaddingMinutes = 30 };

    public static DaylightWindows SydneyDays => new(SydneyLocation, Sydney);

    /// <summary>A Sydney local time as UTC.</summary>
    public static DateTimeOffset Local(int y, int mo, int d, int h, int mi = 0)
    {
        var local = new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, Sydney.GetUtcOffset(local)).ToUniversalTime();
    }

    public static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    public static UploaderOptions ValidOptions(string dataDir) => new()
    {
        SolarEdge = new SolarEdgeOptions { ClientId = "client", ClientSecret = "secret" },
        PvOutput = new PvOutputOptions { ApiKey = "key", SystemId = 1234 },
        Location = SydneyLocation,
        TimeZone = "Australia/Sydney",
        DataDirectory = dataDir,
    };
}

/// <summary>A temp folder deleted at the end of the test.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "seu-tests-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } }
}

/// <summary>Scripted HTTP responses; records every request.</summary>
internal sealed class FakeHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        return respond(request, body);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
}
