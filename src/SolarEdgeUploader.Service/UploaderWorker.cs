using SolarEdgeUploader.Core.SolarEdge;

namespace SolarEdgeUploader.Service;

/// <summary>
/// The service loop: wait for the next planned poll (re-trying pending PVOutput uploads every few minutes while
/// waiting), poll SolarEdge, upload, repeat. Keeps the OAuth authorisation alive even when no credits are left.
/// </summary>
public sealed class UploaderWorker(AppServices app, ILogger<UploaderWorker> logger) : BackgroundService
{
    private static readonly TimeSpan UploadRetry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReauthorizeWait = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = app.Options;
        logger.LogInformation(
            "SolarEdge → PVOutput uploader {Version} started. Tier {Tier}: {Credits} credits/month, {Cpm} calls/min; planning to use {Planned}. PVOutput system {System}, {Interval}-minute statuses{Dry}.",
            typeof(UploaderWorker).Assembly.GetName().Version?.ToString(3), o.Budget.Tier, o.Budget.Limits.MonthlyCredits, o.Budget.Limits.CallsPerMinute,
            app.Planner.PlannedCredits, o.PvOutput.SystemId, o.PvOutput.StatusIntervalMinutes, o.PvOutput.DryRun ? " (DRY RUN)" : "");

        var pendingUploads = (await SafeUploadAsync(stoppingToken)).HasPending;

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = app.Time.GetUtcNow();
            app.Ledger.Roll(app.Days.LocalDate(now));
            var plan = app.Planner.Plan(now, app.Ledger);
            if (plan.NextPollUtc > now)
                logger.LogInformation("Next SolarEdge poll {When:yyyy-MM-dd HH:mm} ({Reason})",
                    TimeZoneInfo.ConvertTime(plan.NextPollUtc, app.Days.Zone), plan.Reason);

            // Wait, waking every few minutes to retry uploads PVOutput couldn't take, and daily to keep the token alive.
            while (app.Time.GetUtcNow() < plan.NextPollUtc && !stoppingToken.IsCancellationRequested)
            {
                var wait = plan.NextPollUtc - app.Time.GetUtcNow();
                var cap = pendingUploads ? UploadRetry : TimeSpan.FromHours(6);
                await Task.Delay(wait < cap ? wait : cap, app.Time, stoppingToken);
                if (pendingUploads) pendingUploads = (await SafeUploadAsync(stoppingToken)).HasPending;
                await SafeKeepAliveAsync(stoppingToken);
            }
            if (stoppingToken.IsCancellationRequested) break;
            if (plan.BudgetExhausted) continue;   // re-plan: the cycle has rolled over

            try
            {
                var result = await app.Engine.PollAsync(stoppingToken);
                logger.LogInformation("Poll done: {Calls} SolarEdge calls, {Buckets} 15-minute values{More}",
                    result.Calls, result.Buckets, result.MoreToFetch ? " (more backlog to fetch)" : "");
            }
            catch (ReauthorizationRequiredException e)
            {
                logger.LogError("{Message}", e.Message);
                await Task.Delay(ReauthorizeWait, app.Time, stoppingToken);
                continue;
            }
            catch (CreditLimitReachedException e)
            {
                logger.LogError("{Message}", e.Message);
                continue;
            }
            catch (Exception e) when (e is SolarEdgeApiException or HttpRequestException or IOException)
            {
                // Failed calls cost no credits; count it as a poll so the retry waits for the normal interval.
                logger.LogWarning("SolarEdge poll failed: {Message}. Trying again at the next planned poll.", e.Message);
                app.Ledger.RecordPoll(app.Time.GetUtcNow());
            }

            pendingUploads = (await SafeUploadAsync(stoppingToken)).HasPending;
        }
    }

    private async Task<Core.Upload.UploadSummary> SafeUploadAsync(CancellationToken ct)
    {
        try
        {
            return await app.Engine.UploadPendingAsync(ct);
        }
        catch (Exception e) when (e is IOException or HttpRequestException)
        {
            logger.LogWarning("PVOutput upload failed: {Message}", e.Message);
            return new Core.Upload.UploadSummary(0, 0, 1, e.Message);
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
        catch (Exception e) when (e is HttpRequestException or OAuthErrorException or IOException)
        {
            logger.LogWarning("SolarEdge token keep-alive failed: {Message}", e.Message);
        }
    }
}
