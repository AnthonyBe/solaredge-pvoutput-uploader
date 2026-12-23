using SolarEdgeUploader.Core.Budget;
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
    private static readonly TimeSpan UploadRetry = StatusUploader.RetryDelay;
    /// <summary>How often to check the balance while out of credits, to notice a plan upgrade before the cycle ends.</summary>
    private static readonly TimeSpan ExhaustedRecheck = TimeSpan.FromHours(1);

    private static readonly TimeSpan ReauthorizeWait = TimeSpan.FromHours(1);

    /// <summary>A catch-up has been announced in the log and hasn't finished yet.</summary>
    private bool _catchingUp;
    private string? _catchUpLogged;

    /// <summary>When to try the uploads PVOutput couldn't take again; null if none are waiting.</summary>
    private DateTimeOffset? _uploadRetryAt;
    /// <summary>Newest status sent in the last upload pass that sent any (local time, as shown in the log).</summary>
    private string? _uploadedTo;
    /// <summary>Statuses PVOutput refused (and that were skipped) since the catch-up began.</summary>
    private int _rejected;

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
        await SafeUploadAsync(stoppingToken);   // first: data already fetched shouldn't wait for SolarEdge
        await app.Credits.SyncAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = app.Time.GetUtcNow();
            app.Ledger.Roll(app.Days.LocalDate(now), now);
            var plan = app.Planner.Plan(now, app.Ledger, app.Engine.LastDataForOutageCheck());
            LogCatchUp(plan);
            if (plan.NextPollUtc > now)
                logger.LogInformation("Next SolarEdge poll {When} ({Reason})",
                    Local(plan.NextPollUtc), plan.Reason);

            var checkBalanceAt = now + ExhaustedRecheck;

            // Wait, waking to retry uploads PVOutput couldn't take, and every few hours to keep the
            // token alive.
            while (app.Time.GetUtcNow() < plan.NextPollUtc && !stoppingToken.IsCancellationRequested)
            {
                var wait = plan.NextPollUtc - app.Time.GetUtcNow();
                var cap = plan.BudgetExhausted ? checkBalanceAt - app.Time.GetUtcNow() : TimeSpan.FromHours(6);
                if (_uploadRetryAt is { } retryAt && retryAt - app.Time.GetUtcNow() is var untilRetry && untilRetry < cap) cap = untilRetry;
                if (cap < TimeSpan.FromSeconds(1)) cap = TimeSpan.FromSeconds(1);
                await Task.Delay(wait < cap ? wait : cap, app.Time, stoppingToken);
                if (_uploadRetryAt is not null)
                {
                    await SafeUploadAsync(stoppingToken);
                    LogCatchUp(plan);
                }
                await SafeKeepAliveAsync(stoppingToken);
                if (plan.BudgetExhausted)
                {
                    // Re-planned even if the balance isn't read this time, or can't be: a command run meanwhile may have adopted a newer balance.
                    if (app.Time.GetUtcNow() >= checkBalanceAt)
                    {
                        await app.Credits.SyncAsync(stoppingToken);
                        checkBalanceAt = app.Time.GetUtcNow() + ExhaustedRecheck;
                    }
                    var checkedAt = app.Time.GetUtcNow();
                    app.Ledger.Roll(app.Days.LocalDate(checkedAt), checkedAt);
                    var fresh = app.Planner.Plan(checkedAt, app.Ledger, app.Engine.LastDataForOutageCheck());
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
            var due = app.Planner.Plan(wokeAt, app.Ledger, app.Engine.LastDataForOutageCheck());
            if (due.BudgetExhausted || due.NextPollUtc > wokeAt) continue;

            try
            {
                var result = await app.Engine.PollAsync(stoppingToken, due.MaxCalls);
                logger.LogInformation("Poll done: {Calls} SolarEdge calls, {Buckets} 15-minute values{More}",
                    result.Calls, result.Buckets, result.MoreToFetch ? " (more to fetch at the next poll)" : "");
            }
            catch (ReauthorizationRequiredException e)
            {
                logger.LogError("{Message} Checking again at {Next}", e.Message, Local(app.Time.GetUtcNow() + ReauthorizeWait));
                await SafeUploadAsync(stoppingToken);   // anything already fetched still goes up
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
                await SafeUploadAsync(stoppingToken);   // ranges fetched before the limit
                continue;
            }
            catch (Exception e) when (e is SolarEdgeApiException or HttpRequestException or IOException or UnauthorizedAccessException
                                           or OAuthErrorException || (e is TaskCanceledException && !stoppingToken.IsCancellationRequested))
            {
                // Failed calls cost no credits; count it as a poll so the retry waits for the normal interval.
                await SafeRecordPollAsync(stoppingToken);
                var retry = app.Planner.Plan(app.Time.GetUtcNow(), app.Ledger, app.Engine.LastDataForOutageCheck()).NextPollUtc;
                // Not for a network problem, which an update wouldn't fix.
                var update = e is SolarEdgeApiException { Status: not null } or OAuthErrorException ? app.Updates.Hint : "";
                logger.LogWarning("SolarEdge poll failed: {Message}. Trying again at {Next}.{Update}", e.Message, Local(retry), update);
            }

            await SafeUploadAsync(stoppingToken);
        }
    }

    /// <summary>
    /// While old data is being caught up, says what the goal is, how far it has got, what happens next and when, and
    /// about when it ends: once at the start, whenever it makes progress, and once when it's done (fetched and uploaded).
    /// </summary>
    private void LogCatchUp(PollPlan plan)
    {
        var current = app.Engine.GetCatchUp(plan.BudgetExhausted ? null : plan.MaxCalls);
        if (current is null && !_catchingUp) return;

        var uploaded = _uploadedTo is null || app.Options.PvOutput.DryRun ? "" : $"; uploaded to PVOutput up to {_uploadedTo}";
        var state = $"{current?.Consumption}|{current?.FetchedUntilUtc}|{(current is null ? _uploadedTo : "")}|{current is null && _uploadRetryAt is null}";
        if (_catchingUp && state == _catchUpLogged) return;
        _catchUpLogged = state;

        if (current is null)
        {
            var until = Local(app.Coverage.GenerationCoveredUntilUtc ?? app.Time.GetUtcNow());
            if (_uploadRetryAt is { } retry)
            {
                logger.LogInformation("Catch-up progress: everything has been fetched from SolarEdge (up to {Until}){Uploaded}. The rest of the uploads continue at {Retry}",
                    until, uploaded, Local(retry));
                return;
            }
            _catchingUp = false;
            if (app.Options.PvOutput.DryRun)
            {
                logger.LogInformation("Caught up (DRY RUN): everything up to {Until} has been fetched from SolarEdge{Gaps}. Nothing was sent to PVOutput", until, app.Engine.PendingGapsNote());
                return;
            }
            logger.LogInformation("Caught up: everything up to {Until} has been fetched from SolarEdge and uploaded to PVOutput{Except}{Gaps}. Back to normal polling", until,
                _rejected > 0 ? $", except {_rejected} status(es) PVOutput rejected (see the warnings above)" : "", app.Engine.PendingGapsNote());
            return;
        }

        var now = app.Time.GetUtcNow();
        var next = plan.NextPollUtc > now ? plan.NextPollUtc : now;
        var last = Local(app.Planner.EstimatePoll(next, plan.Interval, current.PollsLeft - 1));
        var what = current.Consumption ? "consumption" : "generation";
        var from = Local(current.FetchedUntilUtc ?? current.NextFromUtc);
        if (!_catchingUp)
            logger.LogInformation(
                "Catching up: {What} data from {From} until now hasn't been fetched yet. Goal: get all of it from SolarEdge into PVOutput, oldest first. "
                + "That takes about {Requests} SolarEdge requests (1 credit each), at most {PerPoll} per poll: {Polls} poll(s), the last at about {Last}",
                what, from, current.RequestsLeft, current.MaxRequestsPerPoll, current.PollsLeft, last);
        else
            logger.LogInformation("Catch-up progress: {What} data fetched from SolarEdge up to {From}{Uploaded}. {Polls} more poll(s) to go, the last at about {Last}",
                what, from, uploaded, current.PollsLeft, last);
        logger.LogInformation("Catch-up, next step at {Next}: fetch {From} to {To} from SolarEdge, then upload it to PVOutput",
            Local(next), Local(current.NextFromUtc), Local(current.NextToUtc));
        if (!_catchingUp) _rejected = 0;
        _catchingUp = true;
    }

    private string Local(DateTimeOffset utc) =>
        app.Days.ToLocal(utc).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Records a failed poll. If even that can't be saved, waits a little, so the retry can't become a tight loop.</summary>
    private async Task SafeRecordPollAsync(CancellationToken ct)
    {
        try
        {
            app.Ledger.RecordPoll(app.Time.GetUtcNow());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Couldn't record the poll: {Message}. Continuing at {Next}", e.Message, Local(app.Time.GetUtcNow() + UploadRetry));
            await Task.Delay(UploadRetry, app.Time, ct);
        }
    }

    /// <summary>Uploads whatever is pending, unless uploads are paused until a later time.</summary>
    private async Task SafeUploadAsync(CancellationToken ct)
    {
        if (_uploadRetryAt > app.Time.GetUtcNow()) return;
        try
        {
            var summary = await app.Engine.UploadPendingAsync(ct);
            _uploadRetryAt = summary.RetryAtUtc;
            _uploadedTo = summary.LastSent ?? _uploadedTo;
            _rejected += summary.Rejected;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException
                                       || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            _uploadRetryAt = app.Time.GetUtcNow() + UploadRetry;
            logger.LogWarning("PVOutput upload failed: {Message}. Trying again at {Next}", e.Message, Local(_uploadRetryAt.Value));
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
