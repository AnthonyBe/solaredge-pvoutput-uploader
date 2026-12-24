using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace SolarEdgeUploader.Service;

/// <summary>Daily log files (uploader-yyyy-MM-dd.log), keeping the last N days.</summary>
/// <param name="command">The command being run (e.g. <c>status</c>), shown on its lines so they aren't taken for the service's; null for the service.</param>
public sealed class RollingFileLoggerProvider(string directory, int keepDays, string? command = null) : ILoggerProvider
{
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, Logger> _loggers = new();
    private DateOnly _cleaned;

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new Logger(this, c));

    private void Write(LogLevel level, string category, string message, Exception? ex)
    {
        var now = DateTime.Now;
        var line = new StringBuilder()
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss,fff", CultureInfo.InvariantCulture)).Append(' ')
            .Append(level switch { LogLevel.Information => " INFO", LogLevel.Warning => " WARN", LogLevel.Error => "ERROR", LogLevel.Critical => "FATAL", LogLevel.Debug => "DEBUG", _ => "TRACE" })
            .Append(" [").Append(command is null ? "" : $"'{command}' command: ").Append(category[(category.LastIndexOf('.') + 1)..]).Append("] ")
            .Append(message);
        if (ex is not null) line.AppendLine().Append(ex);

        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, "uploader-" + now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log"), line.AppendLine().ToString());
                var today = DateOnly.FromDateTime(now);
                if (_cleaned != today) { _cleaned = today; Cleanup(today); }
            }
            catch (IOException) { /* never let logging take the service down */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void Cleanup(DateOnly today)
    {
        foreach (var f in Directory.EnumerateFiles(directory, "uploader-*.log"))
            if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(f)["uploader-".Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                && d < today.AddDays(-keepDays))
                File.Delete(f);
    }

    public void Dispose() { }

    private sealed class Logger(RollingFileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) owner.Write(logLevel, category, formatter(state, exception), exception);
        }
    }
}
