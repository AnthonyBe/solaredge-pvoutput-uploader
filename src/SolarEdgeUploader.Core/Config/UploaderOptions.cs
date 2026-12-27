namespace SolarEdgeUploader.Core.Config;

/// <summary>Root of <c>uploader.json</c>.</summary>
public sealed class UploaderOptions
{
    public SolarEdgeOptions SolarEdge { get; set; } = new();
    public PvOutputOptions PvOutput { get; set; } = new();
    public BudgetOptions Budget { get; set; } = new();
    public LocationOptions Location { get; set; } = new();

    /// <summary>Tokens, the credit ledger, fetched data and the sent log live here.</summary>
    public string DataDirectory { get; set; } = @"C:\ProgramData\SolarEdgeUploader";

    /// <summary>Service log folder. Defaults to <c>&lt;DataDirectory&gt;\logs</c>.</summary>
    public string? LogDirectory { get; set; }

    /// <summary>IANA or Windows time zone id of the site, e.g. <c>Australia/Sydney</c>. Defaults to the PC's zone.</summary>
    public string? TimeZone { get; set; }

    /// <summary>Check GitHub once a day for a newer version of this program and say so in the log.</summary>
    public bool CheckForUpdates { get; set; } = true;

    public string ResolvedLogDirectory => LogDirectory ?? Path.Combine(DataDirectory, "logs");

    public TimeZoneInfo ResolveTimeZone() =>
        string.IsNullOrWhiteSpace(TimeZone) ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(TimeZone);

    /// <summary>True for an absolute https:// URL.</summary>
    public static bool IsHttps(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;

    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(SolarEdge.ClientId)) yield return "SolarEdge.ClientId is required (from your Site Access app in the SolarEdge developer console).";
        if (string.IsNullOrWhiteSpace(SolarEdge.ClientSecret)) yield return "SolarEdge.ClientSecret is required.";
        if (!Uri.TryCreate(SolarEdge.RedirectUri, UriKind.Absolute, out _)) yield return "SolarEdge.RedirectUri must be an absolute URL that matches the app's Redirect URI.";
        if (!IsHttps(SolarEdge.ApiBaseUrl)) yield return "SolarEdge.ApiBaseUrl must be an https:// URL (it carries the client secret and tokens).";
        if (!IsHttps(SolarEdge.AuthorizeUrl)) yield return "SolarEdge.AuthorizeUrl must be an https:// URL.";
        if (!IsHttps(PvOutput.ServiceUrl)) yield return "PvOutput.ServiceUrl must be an https:// URL (it carries the API key).";

        if (string.IsNullOrWhiteSpace(PvOutput.ApiKey)) yield return "PvOutput.ApiKey is required.";
        if (PvOutput.SystemId <= 0) yield return "PvOutput.SystemId is required.";
        if (PvOutput.StatusIntervalMinutes is not (5 or 15))
            yield return "PvOutput.StatusIntervalMinutes must be 5 or 15 (SolarEdge data comes in 15-minute blocks, which don't split evenly into 10-minute slots).";
        if (PvOutput.MaxRequestsPerHour < 1 || PvOutput.MaxRequestsPerHour > PvOutput.ApiRequestsPerHourLimit)
            yield return $"PvOutput.MaxRequestsPerHour must be 1-{PvOutput.ApiRequestsPerHourLimit}.";

        if (Budget.Tier == ApiTier.Custom && (Budget.MonthlyCredits is null || Budget.CallsPerMinute is null))
            yield return "Budget.Tier Custom needs Budget.MonthlyCredits and Budget.CallsPerMinute.";
        if (Budget.MonthlyCredits is <= 0) yield return "Budget.MonthlyCredits must be positive.";
        if (Budget.CallsPerMinute is <= 0) yield return "Budget.CallsPerMinute must be positive.";
        if (Budget.BillingCycleDay is < 1 or > 31) yield return "Budget.BillingCycleDay must be 1-31.";
        if (Budget.BudgetFraction is <= 0 or > 1) yield return "Budget.BudgetFraction must be greater than 0 and at most 1.";
        if (Budget.MinPollMinutes < 15) yield return "Budget.MinPollMinutes must be at least 15 (SolarEdge's finest resolution).";
        if (Budget.MaxPollMinutes < Budget.MinPollMinutes) yield return "Budget.MaxPollMinutes must be at least Budget.MinPollMinutes.";
        if (Budget.InitialBackfillDays < 0) yield return "Budget.InitialBackfillDays can't be negative.";
        var creditsPerPoll = SolarEdge.UploadConsumption ? 2 : 1;
        if (Budget.MaxCallsPerPoll < creditsPerPoll)
            yield return $"Budget.MaxCallsPerPoll must be at least {creditsPerPoll}{(SolarEdge.UploadConsumption ? " when SolarEdge.UploadConsumption is on (inverters + meters)" : "")}.";
        if (Budget.OverlapMinutes is < 0 or > BudgetOptions.MaxOverlapMinutes)
            yield return $"Budget.OverlapMinutes must be 0-{BudgetOptions.MaxOverlapMinutes}.";
        if (Budget.NoDataWarningHours is < 1 or > 24)
            yield return "Budget.NoDataWarningHours must be 1-24.";
        if (Budget.OutagePollMinutes is < 1 or > 240)
            yield return "Budget.OutagePollMinutes must be 1-240.";

        if (Location.Latitude is < -90 or > 90) yield return "Location.Latitude must be between -90 and 90.";
        if (Location.Longitude is < -180 or > 180) yield return "Location.Longitude must be between -180 and 180.";
        if (Location.Latitude == 0 && Location.Longitude == 0) yield return "Location.Latitude/Longitude are required (used to skip API calls at night).";
        if (Location.DaylightPaddingMinutes is < 0 or > 180) yield return "Location.DaylightPaddingMinutes must be 0-180.";
        if (string.IsNullOrWhiteSpace(DataDirectory) || !Path.IsPathFullyQualified(DataDirectory))
            yield return "DataDirectory must be a full path (e.g. C:\\ProgramData\\SolarEdgeUploader): a service doesn't start in the exe's folder.";
        else if (DataFolder.PathProblem(DataDirectory) is { } folderProblem)
            yield return folderProblem;
        if (LogDirectory is { } logDir && !Path.IsPathFullyQualified(logDir))
            yield return "LogDirectory must be a full path.";

        string? tzError = null;
        try { ResolveTimeZone(); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { tzError = $"TimeZone '{TimeZone}' is not a known time zone."; }
        if (tzError is not null) yield return tzError;
    }
}

public sealed class SolarEdgeOptions
{
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";

    /// <summary>Optional. Normally taken from the <c>site_id</c> returned when you run <c>authorize</c>.</summary>
    public long? SiteId { get; set; }

    /// <summary>Must exactly match the Redirect URI on your Site Access app. <c>authorize</c> listens on it.</summary>
    public string RedirectUri { get; set; } = "http://localhost:8765/callback";

    public string ApiBaseUrl { get; set; } = "https://monitoringapi.solaredge.com/v2";
    public string AuthorizeUrl { get; set; } = "https://connect.solaredge.com/authorize";
    public string Scopes { get; set; } = "SITE_DATA DEVICE_DATA";

    /// <summary>Only these inverters are summed. Empty = every inverter on the site (same as the old auto uploader).</summary>
    public string[] InverterSerials { get; set; } = [];

    /// <summary>Also read the site's meters and upload consumption (v3/v4). Costs one extra credit per poll.
    /// Leave off if another uploader (e.g. a Powerwall service) already sends consumption.</summary>
    public bool UploadConsumption { get; set; }

    /// <summary>Upload inverter AC voltage as v6. Leave off if another uploader already sends voltage.</summary>
    public bool UploadVoltage { get; set; }
}

public sealed class PvOutputOptions
{
    public string ApiKey { get; set; } = "";
    public long SystemId { get; set; }
    public string ServiceUrl { get; set; } = "https://pvoutput.org";

    /// <summary>Must match the Status Interval of your PVOutput system (5 or 15).</summary>
    public int StatusIntervalMinutes { get; set; } = 5;

    /// <summary>Donation accounts: 100 statuses per batch, 90 days of history, 300 requests/hour.</summary>
    public bool DonationMode { get; set; }

    /// <summary>Log what would be uploaded without sending it.</summary>
    public bool DryRun { get; set; }

    /// <summary>Most PVOutput requests this service makes per hour. PVOutput's limit (60, or 300 with a donation) is
    /// per API key, so leave room for any other uploader using the same key.</summary>
    public int MaxRequestsPerHour { get; set; } = 20;

    public int BatchSize => DonationMode ? 100 : 30;
    public int MaxHistoryDays => DonationMode ? 90 : 14;
    public int ApiRequestsPerHourLimit => DonationMode ? 300 : 60;
}

public sealed class BudgetOptions
{
    public ApiTier Tier { get; set; } = ApiTier.Free;

    /// <summary>Overrides the tier's monthly credits (required for Custom).</summary>
    public int? MonthlyCredits { get; set; }

    /// <summary>Overrides the tier's calls-per-minute ceiling (required for Custom).</summary>
    public int? CallsPerMinute { get; set; }

    /// <summary>Day of the month your SolarEdge credits reset (see Usage in the developer console).</summary>
    public int BillingCycleDay { get; set; } = 1;

    /// <summary>Share of the monthly credits this service plans to use. The rest is headroom for retries and your own testing.</summary>
    public double BudgetFraction { get; set; } = 0.85;

    public int MinPollMinutes { get; set; } = 15;
    public int MaxPollMinutes { get; set; } = 120;

    /// <summary>Only poll between sunrise and just after sunset. Defaults to on for Free, off for paid tiers.</summary>
    public bool? DaylightOnly { get; set; }

    /// <summary>Treat each OAuth token refresh (about every 2 hours while polling) as costing a credit. Off by default:
    /// in December 2026 refreshes did not appear in the developer console's credit usage. Turn it on if they start to,
    /// and the planner will reserve credits for them.</summary>
    public bool CountTokenRefreshes { get; set; }

    /// <summary>Re-read this much already-fetched data on every poll, to pick up late or revised SolarEdge values.</summary>
    public int OverlapMinutes { get; set; } = 30;

    /// <summary>Upper bound for <see cref="OverlapMinutes"/>, well under one 12-hour request so every poll makes progress.</summary>
    public const int MaxOverlapMinutes = 120;

    /// <summary>How far back to fetch on the very first run (0 = since midnight today).</summary>
    public int InitialBackfillDays { get; set; }

    /// <summary>Most SolarEdge calls in one poll. Larger gaps (after downtime) are caught up over the next polls.</summary>
    public int MaxCallsPerPoll { get; set; } = 6;

    /// <summary>
    /// Hours of daylight (sunrise to sunset) without any new inverter data from SolarEdge before it's treated as an
    /// outage: a warning is logged (and written to the Windows Event Log), and polling backs off to
    /// <see cref="OutagePollMinutes"/>. SolarEdge's platform is sometimes late, so this isn't too short.
    /// </summary>
    public int NoDataWarningHours { get; set; } = 3;

    /// <summary>
    /// Poll interval while there's an outage (see <see cref="NoDataWarningHours"/>), to save credits. Polling is never
    /// more often than the normal interval, so a value below it (or below <see cref="MinPollMinutes"/>) has no effect.
    /// </summary>
    public int OutagePollMinutes { get; set; } = 60;

    public TierLimits Limits
    {
        get
        {
            var preset = TierLimits.For(Tier);
            return new TierLimits(MonthlyCredits ?? preset.MonthlyCredits, CallsPerMinute ?? preset.CallsPerMinute);
        }
    }

    public bool EffectiveDaylightOnly => DaylightOnly ?? Tier == ApiTier.Free;
}

public sealed class LocationOptions
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }

    /// <summary>Data is fetched from this long before sunrise to this long after sunset.</summary>
    public int DaylightPaddingMinutes { get; set; } = 30;
}
