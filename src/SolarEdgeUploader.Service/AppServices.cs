using System.Security.AccessControl;
using SolarEdgeUploader.Core.Budget;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Data;
using SolarEdgeUploader.Core.Engine;
using SolarEdgeUploader.Core.SolarEdge;
using SolarEdgeUploader.Core.Time;
using SolarEdgeUploader.Core.Updates;
using SolarEdgeUploader.Core.Upload;

namespace SolarEdgeUploader.Service;

/// <summary>Everything the commands and the worker need, built once from the options.</summary>
public sealed class AppServices : IDisposable
{
    private readonly HttpClient _http;
    private readonly HttpClient _github;

    public AppServices(UploaderOptions options, ILoggerFactory loggers, TimeProvider time)
    {
        Options = options;
        Time = time;
        var zone = options.ResolveTimeZone();
        Days = new DaylightWindows(options.Location, zone);
        var data = options.DataDirectory;
        Directory.CreateDirectory(data);
        var log = loggers.CreateLogger("Setup");
        if (OperatingSystem.IsWindows())
        {
            try
            {
                SecureDirectory.Restrict(data);
                DataDirectorySecured = true;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or PrivilegeNotHeldException or InvalidOperationException)
            {
                log.LogWarning("Couldn't restrict {Data} to Administrators and SYSTEM ({Message}). Run from an elevated prompt.", data, e.Message);
            }
        }

        // No automatic redirects: a redirect must never carry the PVOutput API key or SolarEdge tokens to another origin.
        _http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15), AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"SolarEdgeUploader/{typeof(AppServices).Assembly.GetName().Version?.ToString(3)}");

        // Separate from the client above: it never carries a key. UpdateChecker follows GitHub's own redirects.
        _github = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15), AllowAutoRedirect = false });
        var version = typeof(AppServices).Assembly.GetName().Version!;
        _github.DefaultRequestHeaders.UserAgent.ParseAdd("SolarEdgeUploader");
        Updates = new UpdateChecker(_github, new Version(version.Major, version.Minor, version.Build), Path.Combine(data, "update-check.json"),
            options.CheckForUpdates, zone, time, loggers.CreateLogger("Update"));

        ITokenProtector protector = OperatingSystem.IsWindows() ? new DpapiTokenProtector() : new PlainTextTokenProtector();
        Tokens = new TokenStore(Path.Combine(data, "tokens.dat"), protector);
        if (options.SolarEdge.SiteId is { } configuredSite)
        {
            SiteId = configuredSite;
        }
        else
        {
            try { SiteId = Tokens.Load()?.SiteId; }
            catch (ReauthorizationRequiredException e) { log.LogWarning("{Message}", e.Message); }
        }
        Ledger = new CreditLedger(Path.Combine(data, "credits.json"), options.Budget.BillingCycleDay, Days.LocalDate(time.GetUtcNow()), time.GetUtcNow());

        var solarEdgeLog = loggers.CreateLogger("SolarEdge");
        OAuth = new OAuthClient(_http, options.SolarEdge, Tokens, time, loggers.CreateLogger("OAuth"));
        OAuth.Refreshed += () => Ledger.RecordTokenRefresh(options.Budget.CountTokenRefreshes);
        Limiter = new CallsPerMinuteLimiter(options.Budget.Limits.CallsPerMinute, time, onWait: until =>
            solarEdgeLog.LogInformation("Waiting until {Until:HH:mm:ss} to stay under SolarEdge's limit of {Limit} calls a minute", Days.ToLocal(until), options.Budget.Limits.CallsPerMinute));
        SolarEdge = new SolarEdgeClient(_http, options.SolarEdge, OAuth, Ledger, Limiter, time, loggers.CreateLogger("SolarEdge"), SiteId, zone);
        PvOutput = new PvOutputClient(_http, options.PvOutput);

        // Fetched data belongs to one SolarEdge site and the sent log to one PVOutput system, so changing either
        // in the config starts fresh instead of mixing them up.
        var siteDir = Path.Combine(data, SiteId is { } site ? $"site-{site}" : "site-unauthorised");
        var pvo = new Uri(options.PvOutput.ServiceUrl);
        var pvoDir = Path.Combine(data, $"pvoutput-{pvo.Host}-{options.PvOutput.SystemId}");
        Buckets = new BucketStore(Path.Combine(siteDir, "buckets"), Days);
        Coverage = new CoverageState(Path.Combine(siteDir, "coverage.json"));
        Sent = new SentLog(Path.Combine(pvoDir, "sent.json"));
        Planner = new PollPlanner(options.Budget, options.SolarEdge, Days);
        Credits = new CreditSync(SolarEdge, Ledger, options.Budget, Days, time, loggers.CreateLogger("SolarEdge"));
        Slots = new SlotBuilder(Days, options.PvOutput.StatusIntervalMinutes, options.SolarEdge.UploadVoltage, options.SolarEdge.UploadConsumption);
        Uploader = new StatusUploader(PvOutput, Sent, options.PvOutput, time, loggers.CreateLogger("PVOutput"));
        Engine = new UploaderEngine(options, SolarEdge, Buckets, Coverage, new CoveragePlanner(Days, options.Budget, options.PvOutput),
            Slots, Uploader, Sent, Ledger, Days, time, loggers.CreateLogger("Engine"));
        Engine.NextPollAfter = now => Planner.Plan(now, Ledger, Engine.LastDataForOutageCheck()).NextPollUtc;
        Engine.NewerVersionHint = () => Updates.Hint;
    }

    public UploaderOptions Options { get; }

    /// <summary>True when the data folder's owner and ACL were set to Administrators/SYSTEM (Windows, elevated).</summary>
    public bool DataDirectorySecured { get; }

    /// <summary>The SolarEdge site (config, else the authorised one); null before <c>authorize</c>.</summary>
    public long? SiteId { get; }
    public TimeProvider Time { get; }
    public DaylightWindows Days { get; }
    public TokenStore Tokens { get; }
    public CreditLedger Ledger { get; }
    public OAuthClient OAuth { get; }
    public CallsPerMinuteLimiter Limiter { get; }
    public SolarEdgeClient SolarEdge { get; }
    public PvOutputClient PvOutput { get; }
    public BucketStore Buckets { get; }
    public CoverageState Coverage { get; }
    public SentLog Sent { get; }
    public PollPlanner Planner { get; }
    public CreditSync Credits { get; }
    public SlotBuilder Slots { get; }
    public StatusUploader Uploader { get; }
    public UploaderEngine Engine { get; }
    public UpdateChecker Updates { get; }

    public void Dispose()
    {
        OAuth.Dispose();
        Limiter.Dispose();
        _http.Dispose();
        _github.Dispose();
    }
}
