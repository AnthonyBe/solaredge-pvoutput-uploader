using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using SolarEdgeUploader.Core.Updates;

namespace SolarEdgeUploader.Core.Tests;

public class UpdateCheckerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed record Rig(UpdateChecker Checker, FakeHandler Handler, FakeTimeProvider Time, ListLogger Log);

    private static Rig Make(TempDir dir, Func<HttpResponseMessage> respond, string current = "0.1.7", bool enabled = true, DateTimeOffset? now = null)
    {
        var handler = new FakeHandler((_, _) => respond());
        var time = new FakeTimeProvider(now ?? Now);
        var log = new ListLogger();
        return new Rig(new UpdateChecker(new HttpClient(handler), Version.Parse(current), dir.File("update-check.json"), enabled, TestSupport.Sydney, time, log), handler, time, log);
    }

    private static Func<HttpResponseMessage> Tag(string tag) => () => FakeHandler.Json(HttpStatusCode.OK, $$"""{"tag_name":"{{tag}}","html_url":"https://example.invalid/"}""");

    [Fact]
    public async Task A_newer_version_is_a_warning_once_then_information_each_day()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Tag("v0.1.10"));

        await rig.Checker.CheckAsync(CancellationToken.None);
        rig.Time.Advance(UpdateChecker.Interval);
        await rig.Checker.CheckAsync(CancellationToken.None);

        Assert.Equal([LogLevel.Warning, LogLevel.Information], rig.Log.Entries.Select(e => e.Level));
        Assert.All(rig.Log.Entries, e => Assert.StartsWith("Version 0.1.10 of this program is available (you have 0.1.7)", e.Message, StringComparison.Ordinal));
        Assert.All(rig.Log.Entries, e => Assert.DoesNotContain("example.invalid", e.Message, StringComparison.Ordinal));   // our own link, not one from the reply
        Assert.Contains("0.1.10", rig.Checker.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restart_reuses_a_recent_check_and_doesnt_warn_again()
    {
        using var dir = new TempDir();
        await Make(dir, Tag("v0.1.8")).Checker.CheckAsync(CancellationToken.None);

        var restarted = Make(dir, Tag("v0.1.8"), now: Now.AddMinutes(10));
        await restarted.Checker.CheckAsync(CancellationToken.None);

        Assert.Empty(restarted.Handler.Requests);
        Assert.Equal(LogLevel.Information, Assert.Single(restarted.Log.Entries).Level);
    }

    [Theory]
    [InlineData("v0.1.7")]
    [InlineData("v0.1.6")]
    public async Task Nothing_is_said_when_up_to_date(string tag)
    {
        using var dir = new TempDir();
        var rig = Make(dir, Tag(tag));

        await rig.Checker.CheckAsync(CancellationToken.None);

        Assert.Empty(rig.Log.Entries);
        Assert.Null(rig.Checker.Newer);
        Assert.Equal("", rig.Checker.Hint);
    }

    [Fact]
    public async Task After_updating_the_saved_result_no_longer_counts_as_newer()
    {
        using var dir = new TempDir();
        await Make(dir, Tag("v0.1.8")).Checker.CheckAsync(CancellationToken.None);

        Assert.Null(Make(dir, Tag("v0.1.8"), current: "0.1.8").Checker.Newer);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "{}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, """{"tag_name":"v0.2.0-beta"}""")]
    [InlineData(HttpStatusCode.OK, """{"tag_name":5}""")]
    public async Task A_failed_check_is_mentioned_once_and_never_throws(HttpStatusCode status, string body)
    {
        using var dir = new TempDir();
        var rig = Make(dir, () => FakeHandler.Json(status, body));

        await rig.Checker.CheckAsync(CancellationToken.None);
        await rig.Checker.CheckAsync(CancellationToken.None);

        Assert.Single(rig.Log.Entries, e => e.Level == LogLevel.Information);
        Assert.DoesNotContain(rig.Log.Entries, e => e.Level > LogLevel.Information);
        Assert.Null(rig.Checker.Newer);
    }

    [Fact]
    public async Task A_network_failure_keeps_the_last_known_answer()
    {
        using var dir = new TempDir();
        await Make(dir, Tag("v0.1.8")).Checker.CheckAsync(CancellationToken.None);

        var offline = Make(dir, () => throw new HttpRequestException("no network"), now: Now.AddDays(1));
        await offline.Checker.CheckAsync(CancellationToken.None);

        Assert.Equal(new Version(0, 1, 8), offline.Checker.Newer);
    }

    [Fact]
    public async Task Switched_off_it_contacts_nobody()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Tag("v9.9.9"), enabled: false);

        await rig.Checker.CheckAsync(CancellationToken.None);

        Assert.Empty(rig.Handler.Requests);
        Assert.Null(rig.Checker.Newer);
    }

    [Fact]
    public async Task Cancelling_stops_it()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Tag("v0.1.8"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Checker.CheckAsync(new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task Nothing_about_the_user_is_sent()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Tag("v0.1.7"));

        await rig.Checker.CheckAsync(CancellationToken.None);

        var request = Assert.Single(rig.Handler.Requests).Request;
        Assert.Equal(UpdateChecker.LatestReleaseApi, request.RequestUri!.ToString());
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public async Task A_failed_check_is_tried_again_in_an_hour_and_a_good_one_in_a_day()
    {
        using var dir = new TempDir();
        var online = false;
        var rig = Make(dir, () => online ? Tag("v0.1.8")() : throw new HttpRequestException("no network yet"));

        Assert.Equal(TimeSpan.FromHours(1), await rig.Checker.CheckAsync(CancellationToken.None));
        Assert.EndsWith("Trying again at 2026-12-23 12:00", Assert.Single(rig.Log.Entries).Message, StringComparison.Ordinal);

        online = true;
        rig.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(TimeSpan.FromDays(1), await rig.Checker.CheckAsync(CancellationToken.None));
        Assert.Equal(new Version(0, 1, 8), rig.Checker.Newer);
    }

    [Fact]
    public async Task Offline_a_version_already_known_is_still_logged_once_a_day()
    {
        using var dir = new TempDir();
        await Make(dir, Tag("v0.1.8")).Checker.CheckAsync(CancellationToken.None);
        var offline = Make(dir, () => throw new HttpRequestException("no network"), now: Now.AddDays(1));

        for (var hour = 0; hour < 25; hour++, offline.Time.Advance(TimeSpan.FromHours(1)))
            await offline.Checker.CheckAsync(CancellationToken.None);

        Assert.Equal(2, offline.Log.Entries.Count(e => e.Message.StartsWith("Version 0.1.8", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Restarting_while_GitHub_refuses_doesnt_keep_asking()
    {
        using var dir = new TempDir();
        await Make(dir, () => FakeHandler.Json(HttpStatusCode.Forbidden, "{}")).Checker.CheckAsync(CancellationToken.None);

        var restarted = Make(dir, Tag("v0.1.8"), now: Now.AddMinutes(20));
        Assert.Equal(TimeSpan.FromMinutes(40), await restarted.Checker.CheckAsync(CancellationToken.None));

        Assert.Empty(restarted.Handler.Requests);
    }

    [Fact]
    public async Task Status_only_says_up_to_date_after_a_check()
    {
        using var dir = new TempDir();
        var rig = Make(dir, Tag("v0.1.7"));
        Assert.Equal("(not checked for a new version yet)", rig.Checker.Summary);

        await rig.Checker.CheckAsync(CancellationToken.None);

        Assert.Equal("(up to date, checked 2026-12-23 11:00)", rig.Checker.Summary);
        Assert.Contains("0.1.7 is available", Make(dir, Tag("v0.1.7"), current: "0.1.6").Checker.Summary, StringComparison.Ordinal);
        Assert.Equal("(checking for new versions is off)", Make(dir, Tag("v0.1.7"), current: "0.1.6", enabled: false).Checker.Summary);
    }

    [Fact]
    public async Task A_reply_in_an_unknown_character_set_is_only_a_failed_check()
    {
        using var dir = new TempDir();
        var rig = Make(dir, () =>
        {
            var reply = FakeHandler.Json(HttpStatusCode.OK, """{"tag_name":"v0.1.8"}""");
            reply.Content.Headers.ContentType!.CharSet = "no-such-charset";
            return reply;
        });

        Assert.Equal(UpdateChecker.RetryAfter, await rig.Checker.CheckAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("https://api.github.com/repositories/1/releases/latest", 2)]
    [InlineData("https://example.invalid/latest", 1)]
    [InlineData("http://api.github.com/latest", 1)]
    [InlineData("https://api.github.com:8443/latest", 1)]
    public async Task Only_GitHubs_own_redirects_are_followed(string location, int requests)
    {
        using var dir = new TempDir();
        var first = true;
        var rig = Make(dir, () =>
        {
            if (!first) return Tag("v0.1.8")();
            first = false;
            var moved = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
            moved.Headers.Location = new Uri(location);
            return moved;
        });

        await rig.Checker.CheckAsync(CancellationToken.None);

        Assert.Equal(requests, rig.Handler.Requests.Count);
        Assert.Equal(requests == 2, rig.Checker.Newer is not null);
    }

    [Fact]
    public async Task Endless_redirects_are_given_up_on()
    {
        using var dir = new TempDir();
        var rig = Make(dir, () =>
        {
            var moved = new HttpResponseMessage(HttpStatusCode.Found);
            moved.Headers.Location = new Uri(UpdateChecker.LatestReleaseApi);
            return moved;
        });

        await rig.Checker.CheckAsync(CancellationToken.None);

        Assert.Equal(4, rig.Handler.Requests.Count);
        Assert.Null(rig.Checker.Newer);
    }
}
