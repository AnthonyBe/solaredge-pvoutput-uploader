using System.Globalization;
using SolarEdgeUploader.Core.SolarEdge;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Service;

/// <summary>The <c>test</c> and <c>status</c> commands.</summary>
public static class Commands
{
    /// <summary>Checks PVOutput credentials and does one SolarEdge read of the last two hours. Uploads nothing.</summary>
    public static async Task<int> TestAsync(AppServices app, bool skipSolarEdge)
    {
        var ok = await TestPvOutputAsync(app);
        if (skipSolarEdge) return ok ? 0 : 1;

        try
        {
            var now = app.Time.GetUtcNow();
            var range = new TimeWindow(TelemetryParser.AlignToQuarterHour(now - TimeSpan.FromHours(2)), now);
            Console.WriteLine("Reading SolarEdge inverter telemetry for the last 2 hours (uses 1 credit)...");
            var json = await app.SolarEdge.GetInverterTelemetryAsync(range, app.Options.SolarEdge.InverterSerials, CancellationToken.None);
            var buckets = TelemetryParser.ParseInverters(json, app.Options.SolarEdge.InverterSerials);
            Console.WriteLine($"SolarEdge OK: {buckets.Count} 15-minute values.");
            foreach (var b in buckets)
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {TimeZoneInfo.ConvertTime(b.StartUtc, app.Days.Zone):yyyy-MM-dd HH:mm}  {b.EnergyWh,8:0.#} Wh  {b.PowerW,8:0} W  {b.VoltageV,6:0.0} V"));

            var date = app.Days.LocalDate(now);
            var preview = app.Slots.Build(date, buckets, now).TakeLast(6).ToList();
            if (preview.Count > 0)
            {
                Console.WriteLine("These would become PVOutput statuses like (energy here is only from the last 2 hours):");
                preview.ForEach(s => Console.WriteLine("  " + s.ToBatchEntry()));
            }
        }
        catch (Exception e) when (e is SolarEdgeApiException or ReauthorizationRequiredException or CreditLimitReachedException
                                       or HttpRequestException or OAuthErrorException or TaskCanceledException or IOException)
        {
            // These messages never include tokens or the client secret.
            Console.Error.WriteLine($"SolarEdge FAILED: {(e is TaskCanceledException ? "timed out" : e.Message)}");
            ok = false;
        }

        // After the read above, which has renewed (and saved) the access token if it needed to. Never refreshes here, and
        // still tried if that read failed, since a used-up allowance is one reason it might.
        if (app.SiteId is not null)
            Console.WriteLine(await app.Credits.SyncAsync(CancellationToken.None, allowTokenRefresh: false) is { } balance
                ? $"SolarEdge credits OK: {app.Credits.Summary(balance)}."
                : "SolarEdge credit balance: not available, so credits are counted locally (see the log line above).");

        return ok ? 0 : 1;
    }

    private static async Task<bool> TestPvOutputAsync(AppServices app)
    {
        string system;
        try
        {
            system = await app.PvOutput.GetSystemAsync(CancellationToken.None);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine($"PVOutput FAILED: {(e is TaskCanceledException ? "timed out" : e.Message)}");
            return false;
        }

        // getsystem.jsp: name,size,postcode,panels,panel power,panel brand,inverters,inverter power,inverter brand,
        // orientation,tilt,shade,install date,latitude,longitude,status interval,...
        var f = system.Split(';')[0].Split(',');
        if (f.Length < 16 || string.IsNullOrWhiteSpace(f[0])
            || !int.TryParse(f[15], NumberStyles.Integer, CultureInfo.InvariantCulture, out var interval))
        {
            Console.Error.WriteLine("PVOutput FAILED: getsystem.jsp didn't return the system details (name and status interval).");
            return false;
        }

        Console.WriteLine($"PVOutput OK: system '{f[0]}' ({f[1]} W), {interval}-minute status interval.");
        if (interval != app.Options.PvOutput.StatusIntervalMinutes)
        {
            Console.Error.WriteLine($"  PVOutput's status interval is {interval} min but PvOutput.StatusIntervalMinutes is {app.Options.PvOutput.StatusIntervalMinutes}. Make them match.");
            return false;
        }
        return true;
    }

    public static async Task<int> StatusAsync(AppServices app)
    {
        var now = app.Time.GetUtcNow();
        var zone = app.Days.Zone;
        var limits = app.Options.Budget.Limits;
        app.Ledger.Roll(app.Days.LocalDate(now), now);
        var balance = app.SiteId is not null ? await app.Credits.SyncAsync(CancellationToken.None, allowTokenRefresh: false) : null;
        var plan = app.Planner.Plan(now, app.Ledger, app.Engine.LastDataForOutageCheck());
        StoredTokens? tokens = null;
        string? tokenProblem = null;
        try { tokens = app.Tokens.Load(); }
        catch (ReauthorizationRequiredException e) { tokenProblem = e.Message; }

        var running = typeof(Commands).Assembly.GetName().Version?.ToString(3);
        Console.WriteLine($"Version:           {running}{(app.Updates.Newer is { } newer ? $"  ** {newer} is available: {SolarEdgeUploader.Core.Updates.UpdateChecker.ReleasePage} **" : "")}");
        Console.WriteLine($"Tier:              {app.Options.Budget.Tier} ({limits.MonthlyCredits} credits/month, {limits.CallsPerMinute} calls/min) in uploader.json");
        if (balance is not null)
        {
            Console.WriteLine($"SolarEdge says:    {app.Credits.Summary(balance)}");
            Console.WriteLine($"Billing cycle:     {Local(balance.CycleStartUtc, zone)} to {Local(balance.CycleEndUtc, zone)} (from SolarEdge)");
        }
        else
        {
            Console.WriteLine(app.Ledger.LastBalance is { } known
                ? $"SolarEdge said:    {app.Credits.Summary(known.Balance)} (read {Local(known.AtUtc, zone)}; not available right now)"
                : "SolarEdge says:    (credit balance not available; counting credits locally)");
            Console.WriteLine(app.Ledger.HasServerCycle
                ? $"Billing cycle:     ends {Local(app.Ledger.CycleEndUtc(app.Days.LocalMidnight), zone)} (from SolarEdge's last known cycle)"
                : $"Billing cycle:     {Date(app.Ledger.CycleStart)} to {Date(app.Ledger.NextCycleStart)} (from Budget.BillingCycleDay)");
        }
        Console.WriteLine($"Credits used:      {app.Ledger.Used} of {app.Planner.PlannedCreditsFor(app.Ledger)} planned{(app.Ledger.LimitReached ? "  LIMIT REACHED" : "")}");
        Console.WriteLine($"Last poll:         {Local(app.Ledger.LastPollUtc, zone)}");
        Console.WriteLine($"Next poll:         {Local(plan.NextPollUtc, zone)} ({plan.Reason})");
        Console.WriteLine($"Generation up to:  {Local(app.Coverage.GenerationCoveredUntilUtc, zone)}");
        if (app.Engine.GetCatchUp(plan.BudgetExhausted ? null : plan.MaxCalls) is { } c)
            Console.WriteLine($"Catching up:       the next poll fetches {Local(c.NextFromUtc, zone)} to {Local(c.NextToUtc, zone)}{(c.Consumption ? " (consumption)" : "")}; about {c.PollsLeft} poll(s) until up to date");
        var lastData = app.Coverage.LastGenerationDataUtc;
        var outage = SolarEdgeUploader.Core.Engine.DataOutage.IsOutage(app.Days, app.Options.Budget, app.Engine.LastDataForOutageCheck(), now);
        Console.WriteLine($"Last data:         {Local(lastData, zone)}{(outage ? "  ** NO DATA FROM SOLAREDGE SINCE THEN: check the SolarEdge app, the inverter, and your internet connection **" : "")}");
        foreach (var gap in app.Coverage.Gaps)
            Console.WriteLine($"Gap to re-fetch:   {Local(gap.FromUtc, zone)} to {Local(gap.ToUtc, zone)}, next try {Local(gap.NextAttemptUtc, zone)}");
        if (app.Options.SolarEdge.UploadConsumption)
            Console.WriteLine($"Consumption up to: {Local(app.Coverage.ConsumptionCoveredUntilUtc, zone)}");
        Console.WriteLine($"Statuses tracked:  {app.Sent.Count}");
        Console.WriteLine(tokens is null
            ? $"SolarEdge access:  {tokenProblem ?? "not authorised; run 'authorize'"}"
            : $"SolarEdge access:  site {tokens.SiteId}, refresh token issued {Local(tokens.RefreshTokenIssuedUtc, zone)} (expires after 14 days unused)");
        var today = app.Days.LocalDate(now);
        foreach (var w in app.Days.DaylightPeriods(today))
            Console.WriteLine($"Fetching today:    {Local(w.Start, zone)} to {Local(w.End, zone)} (sunrise/sunset ± padding)");
        foreach (var w in app.Days.PollingWindows(today, app.Options.Budget.EffectiveDaylightOnly))
            Console.WriteLine($"Polling today:     {Local(w.Start, zone)} to {Local(w.End, zone)}" +
                              (app.Options.Budget.EffectiveDaylightOnly ? $", final poll {Local(app.Days.FinalPollAfter(w), zone)}" : ""));
        return 0;
    }

    private static string Date(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Local(DateTimeOffset? utc, TimeZoneInfo zone) =>
        utc is { } t ? TimeZoneInfo.ConvertTime(t, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "never";
}
