using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Service;

// ---- Command line ---------------------------------------------------------------------------
//   SolarEdgeUploader.exe                     run (as a Windows service, or in a console for testing)
//   SolarEdgeUploader.exe authorize           one-time: approve access to your SolarEdge site in a browser
//   SolarEdgeUploader.exe validate            check the config and exit
//   SolarEdgeUploader.exe test                PVOutput check + one SolarEdge read (1 credit); uploads nothing
//   SolarEdgeUploader.exe status              credits used, next poll, what's been fetched
//   --config <file>                           use a config file other than uploader.json next to the exe
var configPath = ArgValue(args, "--config") ?? Environment.GetEnvironmentVariable("SOLAREDGE_UPLOADER_CONFIG")
                 ?? "uploader.json";
configPath = Path.GetFullPath(configPath, AppContext.BaseDirectory);   // a relative path starts at the exe's folder
var optionValues = new HashSet<string?> { ArgValue(args, "--config"), ArgValue(args, "--code"), ArgValue(args, "--site") };
var command = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal) && !optionValues.Contains(a))?.ToLowerInvariant() ?? "run";

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [], ContentRootPath = AppContext.BaseDirectory });
builder.Configuration.Sources.Clear();
builder.Configuration
    .AddJsonFile(configPath, optional: false, reloadOnChange: false)
    // e.g. SOLAREDGE_UPLOADER_PvOutput__DryRun. Not for secrets: other accounts can read a machine-wide variable.
    .AddEnvironmentVariables("SOLAREDGE_UPLOADER_");

var options = builder.Configuration.Get<UploaderOptions>() ?? new UploaderOptions();
var errors = options.Validate().ToList();
// Before anything uses the data folder, because using it locks everyone else out of what's in it.
if (errors.Count == 0 && DataFolder.Problem(options.DataDirectory, [configPath, options.ResolvedLogDirectory]) is { } folderProblem)
    errors.Add(folderProblem);
if (errors.Count > 0)
{
    Console.Error.WriteLine($"Configuration errors in {configPath}:");
    errors.ForEach(e => Console.Error.WriteLine("  - " + e));
    return 2;
}
if (command == "validate") { Console.WriteLine($"{configPath} is valid."); return 0; }

builder.Services.AddWindowsService(o => o.ServiceName = "SolarEdgeUploader");
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "yyyy-MM-dd HH:mm:ss "; });
builder.Logging.AddProvider(new RollingFileLoggerProvider(options.ResolvedLogDirectory, keepDays: 30, command == "run" ? null : command));
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
if (OperatingSystem.IsWindows())
    AddWindowsEventLog(builder.Logging);

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new AppServices(options, sp.GetRequiredService<ILoggerFactory>(), TimeProvider.System));

switch (command)
{
    case "run":
    {
        builder.Services.AddHostedService<UploaderWorker>();
        builder.Services.AddHostedService<UpdateCheckWorker>();
        using var host = builder.Build();
        if (host.Services.GetRequiredService<AppServices>().SiteId is null)
        {
            // Fetched data is kept per SolarEdge site, so there's nothing sensible to run until a site is authorised.
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup")
                .LogCritical("No SolarEdge authorisation found. Run 'SolarEdgeUploader.exe authorize' first, then start the service.");
            return 3;
        }
        await host.RunAsync();
        // Non-zero when the worker failed, so Windows' restart-on-failure actions apply.
        return UploaderWorker.Failed ? 1 : 0;
    }
    case "authorize":
    {
        using var host = builder.Build();
        return await AuthorizeCommand.RunAsync(host.Services.GetRequiredService<AppServices>(), ArgValue(args, "--code"), ArgValue(args, "--site"));
    }
    case "test":
    {
        using var host = builder.Build();
        return await Commands.TestAsync(host.Services.GetRequiredService<AppServices>(), skipSolarEdge: args.Contains("--no-solaredge"));
    }
    case "status":
    {
        using var host = builder.Build();
        return await Commands.StatusAsync(host.Services.GetRequiredService<AppServices>());
    }
    default:
        Console.Error.WriteLine($"Unknown command '{command}'. Commands: run (default), authorize, validate, test, status.");
        return 1;
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static void AddWindowsEventLog(ILoggingBuilder logging) =>
    logging.AddEventLog(new Microsoft.Extensions.Logging.EventLog.EventLogSettings { SourceName = "SolarEdgeUploader" })
           .AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(l => l >= LogLevel.Warning);

static string? ArgValue(string[] a, string name)
{
    var i = Array.FindIndex(a, x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
    return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
}
