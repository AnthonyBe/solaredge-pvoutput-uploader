using SolarEdgeUploader.Core.Budget;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Data;
using SolarEdgeUploader.Core.Engine;
using SolarEdgeUploader.Core.SolarEdge;
using SolarEdgeUploader.Core.Time;
using SolarEdgeUploader.Core.Upload;

namespace SolarEdgeUploader.Service;

/// <summary>Everything the commands and the worker need, built once from the options.</summary>
public sealed class AppServices : IDisposable
{
    private readonly HttpClient _http;

    public AppServices(UploaderOptions options, ILoggerFactory loggers, TimeProvider time)
    {
        Options = options;
        Time = time;
        var zone = options.ResolveTimeZone();
        Days = new DaylightWindows(options.Location, zone);
        var data = options.DataDirectory;
        Directory.CreateDirectory(data);

        _http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15) }) { Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"SolarEdgeUploader/{typeof(AppServices).Assembly.GetName().Version?.ToString(3)}");

        ITokenProtector protector = OperatingSystem.IsWindows() ? new DpapiTokenProtector() : new PlainTextTokenProtector();
        Tokens = new TokenStore(Path.Combine(data, "tokens.dat"), protector);
        Ledger = new CreditLedger(Path.Combine(data, "credits.json"), options.Budget.BillingCycleDay, Days.LocalDate(time.GetUtcNow()));

        OAuth = new OAuthClient(_http, options.SolarEdge, Tokens, time, loggers.CreateLogger("OAuth"));
        OAuth.Refreshed += () => Ledger.RecordTokenRefresh(options.Budget.CountTokenRefreshes);
        Limiter = new CallsPerMinuteLimiter(options.Budget.Limits.CallsPerMinute, time);
        SolarEdge = new SolarEdgeClient(_http, options.SolarEdge, OAuth, Ledger, Limiter, time, loggers.CreateLogger("SolarEdge"));
        PvOutput = new PvOutputClient(_http, options.PvOutput);

        Buckets = new BucketStore(Path.Combine(data, "buckets"), Days);
        Coverage = new CoverageState(Path.Combine(data, "coverage.json"));
        Sent = new SentLog(Path.Combine(data, "sent.json"));
        Planner = new PollPlanner(options.Budget, options.SolarEdge, Days);
        Slots = new SlotBuilder(Days, options.PvOutput.StatusIntervalMinutes, options.SolarEdge.UploadVoltage, options.SolarEdge.UploadConsumption);
        Uploader = new StatusUploader(PvOutput, Sent, options.PvOutput, time, loggers.CreateLogger("PVOutput"));
        Engine = new UploaderEngine(options, SolarEdge, Buckets, Coverage, new CoveragePlanner(Days, options.Budget, options.PvOutput),
            Slots, Uploader, Sent, Ledger, Planner, Days, time, loggers.CreateLogger("Engine"));
    }

    public UploaderOptions Options { get; }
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
    public SlotBuilder Slots { get; }
    public StatusUploader Uploader { get; }
    public UploaderEngine Engine { get; }

    public void Dispose()
    {
        OAuth.Dispose();
        Limiter.Dispose();
        _http.Dispose();
    }
}
