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
        var ok = true;
        try
        {
            var system = await app.PvOutput.GetSystemAsync(CancellationToken.None);
            var f = system.Split(';')[0].Split(',');
            Console.WriteLine($"PVOutput OK: system '{f[0]}' ({(f.Length > 1 ? f[1] : "?")} W).");
            if (f.Length > 15 && int.TryParse(f[15], NumberStyles.Integer, CultureInfo.InvariantCulture, out var interval) && interval != app.Options.PvOutput.StatusIntervalMinutes)
            {
                Console.WriteLine($"  WARNING: PVOutput's status interval is {interval} min but PvOutput.StatusIntervalMinutes is {app.Options.PvOutput.StatusIntervalMinutes}.");
                ok = false;
            }
        }
        catch (HttpRequestException e)
        {
            Console.Error.WriteLine($"PVOutput FAILED: {e.Message}");
            ok = false;
        }

        if (skipSolarEdge) return ok ? 0 : 1;

        try
        {
            var now = app.Time.GetUtcNow();
            var range = new TimeWindow(TelemetryParser.AlignToQuarterHour(now - TimeSpan.FromHours(2)), now);
            Console.WriteLine($"Reading SolarEdge inverter telemetry for the last 2 hours (uses 1 credit; {app.Ledger.Used} used this cycle)...");
            var json = await app.SolarEdge.GetInverterTelemetryAsync(range, app.Options.SolarEdge.InverterSerials, CancellationToken.None);
            var buckets = TelemetryParser.ParseInverters(json, app.Options.SolarEdge.InverterSerials);
            Console.WriteLine($"SolarEdge OK: {buckets.Count} 15-minute values.");
            foreach (var b in buckets)
                Console.WriteLine($"  {TimeZoneInfo.ConvertTime(b.StartUtc, app.Days.Zone):yyyy-MM-dd HH:mm}  {b.EnergyWh,8:0.#} Wh  {b.PowerW,8:0} W  {b.VoltageV,6:0.0} V");

            var date = app.Days.LocalDate(now);
            var preview = app.Slots.Build(date, buckets, now).TakeLast(6).ToList();
            if (preview.Count > 0)
            {
                Console.WriteLine("These would become PVOutput statuses like (energy here is only from the last 2 hours):");
                preview.ForEach(s => Console.WriteLine("  " + s.ToBatchEntry()));
            }
        }
        catch (Exception e) when (e is SolarEdgeApiException or ReauthorizationRequiredException or CreditLimitReachedException or HttpRequestException)
        {
            Console.Error.WriteLine($"SolarEdge FAILED: {e.Message}");
            ok = false;
        }

        return ok ? 0 : 1;
    }

    public static int Status(AppServices app)
    {
        var now = app.Time.GetUtcNow();
        var zone = app.Days.Zone;
        var limits = app.Options.Budget.Limits;
        app.Ledger.Roll(app.Days.LocalDate(now));
        var plan = app.Planner.Plan(now, app.Ledger);
        var tokens = app.Tokens.Load();

        Console.WriteLine($"Tier:              {app.Options.Budget.Tier} ({limits.MonthlyCredits} credits/month, {limits.CallsPerMinute} calls/min)");
        Console.WriteLine($"Billing cycle:     {app.Ledger.CycleStart:yyyy-MM-dd} to {app.Ledger.NextCycleStart:yyyy-MM-dd}");
        Console.WriteLine($"Credits used:      {app.Ledger.Used} of {app.Planner.PlannedCredits} planned ({app.Ledger.TokenRefreshes} token refreshes){(app.Ledger.LimitReached ? "  LIMIT REACHED" : "")}");
        Console.WriteLine($"Last poll:         {Local(app.Ledger.LastPollUtc, zone)}");
        Console.WriteLine($"Next poll:         {Local(plan.NextPollUtc, zone)} ({plan.Reason})");
        Console.WriteLine($"Fetched up to:     {Local(app.Coverage.CoveredUntilUtc, zone)}");
        Console.WriteLine($"Statuses tracked:  {app.Sent.Count}");
        Console.WriteLine(tokens is null
            ? "SolarEdge access:  not authorised; run 'authorize'"
            : $"SolarEdge access:  site {tokens.SiteId}, refresh token issued {Local(tokens.RefreshTokenIssuedUtc, zone)} (expires after 14 days unused)");
        var sun = app.Days.Daylight(app.Days.LocalDate(now));
        if (sun is { } w) Console.WriteLine($"Today's window:    {Local(w.Start, zone)} to {Local(w.End, zone)}");
        return 0;
    }

    private static string Local(DateTimeOffset? utc, TimeZoneInfo zone) =>
        utc is { } t ? TimeZoneInfo.ConvertTime(t, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "never";
}
