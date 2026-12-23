using SolarEdgeUploader.Core.SolarEdge;
using SolarEdgeUploader.Core.Upload;

namespace SolarEdgeUploader.Service;

/// <summary>
/// The service loop: wait for the next planned poll (re-trying pending PVOutput uploads every few minutes while
/// waiting), poll SolarEdge, upload, repeat. Keeps the OAuth authorisation alive even when no credits are left.
/// </summary>
/// <remarks>
/// Expected failures (network, SolarEdge/PVOutput errors, malformed replies, file I/O) are logged and retried at the
/// next planned poll. Anything else is logged as fatal and stops the service with a non-zero exit code, so Windows'
/// restart-on-failure actions bring it back. As a service, that exit code is reported to the Service Control
/// Manager in the STOPPED status (ServiceBase.ExitCode), and the installer sets the service's failure-actions flag so
/// a stop with a non-zero code counts as a failure.
/// </remarks>
public sealed class UploaderWorker(AppServices app, IHostLifetime lifetime, ILogger<UploaderWorker> logger) : BackgroundService
{
    private static readonly TimeSpan UploadRetry = TimeSpan.FromMinutes(5);
    /// <summary>How often to check the balance while out of credits, to notice a plan upgrade before the cycle ends.</summary>
    private static readonly TimeSpan ExhaustedRecheck = TimeSpan.FromHours(1);

    private static readonly TimeSpan ReauthorizeWait = TimeSpan.FromHours(1);

    /// <summary>Set when the loop ended on an unexpected exception; Program turns it into the exit code.</summary>
    public static bool Failed { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // normal shutdown
        }
        catch (Exception e)
        {
            Failed = true;
            logger.LogCritical(e, "Uploader stopped unexpectedly: {Message}", e.Message);
            if (OperatingSystem.IsWindows()) ReportFailureToServiceManager();
            throw;   // the host stops (BackgroundServiceExceptionBehavior.StopHost)
        }
    }

    /// <summary>
    /// Logs a requested stop (Stop-Service, a restart, Windows shutting down). A new start in the log without this line
    /// before it means the last run ended abruptly: a crash, or the PC losing power.
    /// </summary>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        if (!Failed) logger.LogInformation("Service stopping: a stop or restart was requested, or Windows is shutting down.");
        return base.StopAsync(cancellationToken);
    }

    /// <summary>
    /// The Windows service lifetime is a ServiceBase; a non-zero ExitCode is what it reports to the SCM when it stops.
    /// (Calling Environment.Exit from here instead can deadlock with the host's own shutdown.)
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void ReportFailureToServiceManager()
    {
        if (lifetime is System.ServiceProcess.ServiceBase service) service.ExitCode = 1;
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        var o = app.Options;
        logger.LogInformation(
            "SolarEdge → PVOutput uploader {Version} started. Site {Site}. Tier {Tier}: {Credits} credits/month, {Cpm} calls/min; planning to use {Planned}. PVOutput system {System}, {Interval}-minute statuses{Dry}.",
            typeof(UploaderWorker).Assembly.GetName().Version?.ToString(3), app.SiteId, o.Budget.Tier, o.Budget.Limits.MonthlyCredits, o.Budget.Limits.CallsPerMinute,
            app.Planner.PlannedCredits, o.PvOutput.SystemId, o.PvOutput.StatusIntervalMinutes, o.PvOutput.DryRun ? " (DRY RUN)" : "");
        await app.Credits.SyncAsync(stoppingToken);

        var pendingUploads = (await SafeUploadAsync(stoppingToken)).HasPending;

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = app.Time.GetUtcNow();
            app.Ledger.Roll(app.Days.LocalDate(now), now);
            var plan = app.Planner.Plan(now, app.Ledger, app.Coverage.LastGenerationDataUtc);
            if (plan.NextPollUtc > now)
                logger.LogInformation("Next SolarEdge poll {When} ({Reason})",
                    TimeZoneInfo.ConvertTime(plan.NextPollUtc, app.Days.Zone).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture), plan.Reason);

            // Wait, waking every few minutes to retry uploads PVOutput couldn't take, and every few hours to keep the
            // token alive.
            while (app.Time.GetUtcNow() < plan.NextPollUtc && !stoppingToken.IsCancellationRequested)
            {
                var wait = plan.NextPollUtc - app.Time.GetUtcNow();
                var cap = pendingUploads ? UploadRetry : plan.BudgetExhausted ? ExhaustedRecheck : TimeSpan.FromHours(6);
                await Task.Delay(wait < cap ? wait : cap, app.Time, stoppingToken);
                if (pendingUploads) pendingUploads = (await SafeUploadAsync(stoppingToken)).HasPending;
                await SafeKeepAliveAsync(stoppingToken);
                if (plan.BudgetExhausted)
                {
                    // Re-planned even if this read fails: a command run meanwhile may have adopted a newer balance.
                    await app.Credits.SyncAsync(stoppingToken);
                    var checkedAt = app.Time.GetUtcNow();
                    app.Ledger.Roll(app.Days.LocalDate(checkedAt), checkedAt);
                    var fresh = app.Planner.Plan(checkedAt, app.Ledger, app.Coverage.LastGenerationDataUtc);
                    if (!fresh.BudgetExhausted || fresh.NextPollUtc != plan.NextPollUtc) break;   // credits added, or a new renewal time
                }
            }
            if (stoppingToken.IsCancellationRequested) break;
            if (plan.BudgetExhausted) continue;   // re-plan: the cycle has rolled over, or the balance changed

            // Re-plan on waking: credits, the cycle or the final-poll reserve may have changed while waiting. SolarEdge's
            // balance is read first (free), so the plan uses its figures. Only poll if the poll is still due now, and only
            // spend what the planner allows.
            var wokeAt = app.Time.GetUtcNow();
            app.Ledger.Roll(app.Days.LocalDate(wokeAt), wokeAt);
            await app.Credits.SyncAsync(stoppingToken);
            var due = app.Planner.Plan(wokeAt, app.Ledger, app.Coverage.LastGenerationDataUtc);
            if (due.BudgetExhausted || due.NextPollUtc > wokeAt) continue;

            try
            {
                var result = await app.Engine.PollAsync(stoppingToken, due.MaxCalls);
                logger.LogInformation("Poll done: {Calls} SolarEdge calls, {Buckets} 15-minute values{More}",
                    result.Calls, result.Buckets, result.MoreToFetch ? " (more backlog to fetch)" : "");
            }
            catch (ReauthorizationRequiredException e)
            {
                logger.LogError("{Message}", e.Message);
                pendingUploads = (await SafeUploadAsync(stoppingToken)).HasPending;   // anything already fetched still goes up
                await Task.Delay(ReauthorizeWait, app.Time, stoppingToken);
                continue;
            }
            catch (CreditLimitReachedException e)
            {
                logger.LogError("{Message}", e.Message);
                // Count it as a poll: if SolarEdge's balance lags and still shows credits, the retry waits for the normal
                // interval instead of looping.
                await SafeRecordPollAsync(stoppingToken);
                await app.Credits.SyncAsync(stoppingToken);   // free even now: gives the exact time credits renew
                pendingUploads = (await SafeUploadAsync(stoppingToken)).HasPending;   // ranges fetched before the limit
                continue;
            }
            catch (Exception e) when (e is SolarEdgeApiException or HttpRequestException or IOException or UnauthorizedAccessException
                                           or OAuthErrorException || (e is TaskCanceledException && !stoppingToken.IsCancellationRequested))
            {
                // Failed calls cost no credits; count it as a poll so the retry waits for the normal interval.
                logger.LogWarning("SolarEdge poll failed: {Message}. Trying again at the next planned poll.", e.Message);
                await SafeRecordPollAsync(stoppingToken);
            }

            pendingUploads = (await SafeUploadAsync(stoppingToken)).HasPending;
        }
    }

    /// <summary>Records a failed poll. If even that can't be saved, waits a little, so the retry can't become a tight loop.</summary>
    private async Task SafeRecordPollAsync(CancellationToken ct)
    {
        try
        {
            app.Ledger.RecordPoll(app.Time.GetUtcNow());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Couldn't record the poll: {Message}", e.Message);
            await Task.Delay(UploadRetry, app.Time, ct);
        }
    }

    private async Task<UploadSummary> SafeUploadAsync(CancellationToken ct)
    {
        try
        {
            return await app.Engine.UploadPendingAsync(ct);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException
                                       || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("PVOutput upload failed: {Message}", e.Message);
            return new UploadSummary(0, 0, 1, e.Message);
        }
    }

    private async Task SafeKeepAliveAsync(CancellationToken ct)
    {
        try
        {
            await app.OAuth.KeepAliveAsync(ct);
        }
        catch (ReauthorizationRequiredException e)
        {
            logger.LogError("{Message}", e.Message);
        }
        catch (Exception e) when (e is HttpRequestException or OAuthErrorException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("SolarEdge token keep-alive failed: {Message}", e.Message);
        }
    }
}
