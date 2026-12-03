using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using SolarEdgeUploader.Core.SolarEdge;

namespace SolarEdgeUploader.Service;

/// <summary>
/// One-time SolarEdge Site Access approval. Opens the SolarEdge sign-in page; after you approve, SolarEdge redirects
/// to <c>SolarEdge.RedirectUri</c>, where this command is listening for the one-time code. If the browser can't
/// reach the listener, paste the address it ended up on instead.
/// </summary>
public static class AuthorizeCommand
{
    private static readonly TimeSpan ListenTimeout = TimeSpan.FromMinutes(10);

    public static async Task<int> RunAsync(AppServices app, string? code, string? site)
    {
        var o = app.Options.SolarEdge;
        long siteId;

        // The tokens are decryptable by any account that can read the file, so never save them into a folder that
        // couldn't be locked down.
        if (OperatingSystem.IsWindows() && !app.DataDirectorySecured)
        {
            Console.Error.WriteLine($"Couldn't restrict {app.Options.DataDirectory} to Administrators and SYSTEM, so the tokens won't be saved there.");
            Console.Error.WriteLine("Run 'authorize' from an elevated (Administrator) prompt.");
            return 1;
        }

        if (code is not null)
        {
            // Manual mode: authorize --code <code> --site <site id>
            if (!long.TryParse(site ?? o.SiteId?.ToString(CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out siteId))
            {
                Console.Error.WriteLine("With --code, also pass --site <site id> (or set SolarEdge.SiteId).");
                return 1;
            }
        }
        else
        {
            var state = OAuthClient.NewState();
            var url = app.OAuth.BuildAuthorizeUrl(state);
            Console.WriteLine("Sign in with your mySolarEdge (site owner) login and approve access:");
            Console.WriteLine();
            Console.WriteLine("  " + url);
            Console.WriteLine();
            TryOpenBrowser(url);

            var callback = await WaitForCallbackAsync(o.RedirectUri, state);
            if (callback is null)
            {
                Console.WriteLine("Paste the full address your browser ended up on after approving (it contains code=...):");
                callback = Console.ReadLine();
            }
            if (!OAuthCallback.TryParse(callback, out code, out siteId, out var returnedState, out var error))
            {
                Console.Error.WriteLine(error);
                return 1;
            }
            if (OAuthCallback.Check(returnedState, state) == CallbackMatch.Mismatch)
            {
                Console.Error.WriteLine("That redirect is from an earlier attempt. Run 'authorize' again and use the link it opens.");
                return 1;
            }
        }

        // SolarEdge sends no state/marker back, so a redirect can't be proven to come from this run. Before replacing an
        // existing authorisation with one for a different site, ask.
        long? savedSite = null;
        try { savedSite = app.Tokens.Load()?.SiteId; }
        catch (ReauthorizationRequiredException) { /* unreadable file: nothing worth keeping */ }
        var conflicts = new[] { (Site: o.SiteId, What: "configured (SolarEdge.SiteId)"), (Site: savedSite, What: "already authorised") }
            .Where(c => c.Site is { } s && s != siteId)
            .Select(c => $"site {c.Site} is {c.What}")
            .ToList();
        if (conflicts.Count > 0 && !Confirm($"This approval is for SolarEdge site {siteId}, but {string.Join(" and ", conflicts)}. Save it anyway? [y/N] "))
        {
            Console.Error.WriteLine("Not saved.");
            return 1;
        }

        try
        {
            var tokens = await app.OAuth.ExchangeCodeAsync(code, siteId, CancellationToken.None);
            Console.WriteLine($"Authorised for SolarEdge site {tokens.SiteId}. Tokens saved (encrypted) to {app.Tokens.Path}.");
            if (o.SiteId is { } configured && configured != tokens.SiteId)
                Console.WriteLine($"Note: SolarEdge.SiteId in the config is {configured}, but you approved site {tokens.SiteId}. The config value wins; remove it if that's wrong.");
            Console.WriteLine("Next: run 'SolarEdgeUploader.exe test', then install the service.");
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Couldn't save the tokens to {app.Tokens.Path}: {e.Message}");
            Console.Error.WriteLine("Run 'authorize' again from an elevated (Administrator) prompt.");
            return 1;
        }
        catch (Exception e) when (e is OAuthErrorException or HttpRequestException)
        {
            Console.Error.WriteLine($"SolarEdge didn't accept the code: {e.Message}");
            Console.Error.WriteLine("Codes are single-use and short-lived; run 'authorize' again.");
            return 1;
        }
    }

    private static async Task<string?> WaitForCallbackAsync(string redirectUri, string expectedState)
    {
        var uri = new Uri(redirectUri);
        if (uri.Scheme != Uri.UriSchemeHttp || !uri.IsLoopback)
        {
            Console.WriteLine($"The redirect URI {redirectUri} isn't a local http address, so it can't be caught automatically.");
            return null;
        }

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://{uri.Host}:{uri.Port}/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException e)
        {
            Console.WriteLine($"Couldn't listen on {uri.Host}:{uri.Port} ({e.Message}).");
            return null;
        }

        Console.WriteLine($"Waiting up to {ListenTimeout.TotalMinutes:F0} minutes for SolarEdge to redirect to {redirectUri} ...");
        using var timeout = new CancellationTokenSource(ListenTimeout);
        while (!timeout.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var path = ctx.Request.Url?.AbsolutePath.TrimEnd('/') ?? "";
            if (!path.Equals(uri.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }

            // A redirect from an older attempt (e.g. a stale browser tab) carries a different marker: ignore it and keep
            // listening for this run's. SolarEdge may not echo a marker at all; that's accepted.
            var url = ctx.Request.Url?.ToString();
            var marker = OAuthCallback.Marker(ctx.Request.QueryString["state"], ctx.Request.QueryString["external_id"]);
            if (OAuthCallback.Check(marker, expectedState) == CallbackMatch.Mismatch)
            {
                await RespondAsync(ctx, 400, "That sign-in link is from an earlier attempt. Use the one the console just opened.");
                Console.WriteLine("Ignored a redirect from an earlier attempt; still waiting...");
                continue;
            }

            // Only a real SolarEdge redirect ends the wait: one with code and site_id, or an OAuth error. Anything else
            // on the callback path (a reload, a bare /callback) is answered and ignored.
            var isError = !string.IsNullOrEmpty(ctx.Request.QueryString["error"]);
            if (!isError && !OAuthCallback.TryParse(url, out _, out _, out _, out var why))
            {
                await RespondAsync(ctx, 400, $"This isn't a SolarEdge sign-in redirect ({why}). Approve access in the SolarEdge tab.");
                Console.WriteLine($"Ignored a request without a code ({why}); still waiting...");
                continue;
            }

            await RespondAsync(ctx, 200, isError
                ? "SolarEdge reported an error; see the console."
                : "Done. You can close this tab and go back to the console.");
            return url;
        }

        Console.WriteLine("Timed out waiting for the redirect.");
        return null;
    }

    private static bool Confirm(string question)
    {
        Console.Write(question);
        var answer = Console.ReadLine()?.Trim();
        return answer is not null && (answer.Equals("y", StringComparison.OrdinalIgnoreCase) || answer.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task RespondAsync(HttpListenerContext ctx, int status, string message)
    {
        var body = Encoding.UTF8.GetBytes(
            "<!doctype html><title>SolarEdge Uploader</title><body style=\"font-family:sans-serif\"><p>" +
            WebUtility.HtmlEncode(message) + "</p></body>");
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.ContentLength64 = body.Length;
        await ctx.Response.OutputStream.WriteAsync(body);
        ctx.Response.Close();
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            Console.WriteLine("(Couldn't open a browser automatically; copy the address above into one.)");
        }
    }
}
