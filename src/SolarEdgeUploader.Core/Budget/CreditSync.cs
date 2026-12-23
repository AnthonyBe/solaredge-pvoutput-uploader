using System.Globalization;
using Microsoft.Extensions.Logging;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.SolarEdge;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Core.Budget;

/// <summary>
/// Reads the account's credit balance from SolarEdge (free, API 2.3.0) and gives it to the ledger, so planning uses
/// SolarEdge's own figures instead of a local estimate. If it can't be read (an older API, a 404 for accounts without
/// a balance, a network error), the local count carries on and this is logged once.
/// </summary>
public sealed class CreditSync(ISolarEdgeApi api, CreditLedger ledger, BudgetOptions budget, DaylightWindows days, TimeProvider time, ILogger logger)
{
    private bool _reportedFailure;
    private bool _reportedSettings;
    private DateOnly? _loggedOn;

    private const int MaxReads = 3;

    /// <summary>
    /// Reads the balance and updates the ledger. Returns it, or null if it couldn't be read. Never throws for a network,
    /// API, authorisation or file problem: the balance is a bonus, so its failure mustn't stop the service.
    /// </summary>
    /// <param name="allowTokenRefresh">False for a command that only looks: never refreshes the token, and leaves the service's state alone on failure.</param>
    public async Task<CreditBalance?> SyncAsync(CancellationToken ct, bool allowTokenRefresh = true)
    {
        CreditBalance? balance;
        try
        {
            // If a call is recorded or another balance adopted while this one is being read (a command alongside the
            // service), read again. If that keeps happening, treat it as a failed read: the local count stands.
            for (var read = 1; ; read++)
            {
                var revisionBefore = ledger.Revision;
                balance = await api.GetCreditBalanceAsync(ct, allowTokenRefresh);
                if (balance is null || ledger.Sync(balance, time.GetUtcNow(), revisionBefore)) break;
                if (read == MaxReads) throw new SolarEdgeApiException(null, "credits kept changing while the balance was being read");
            }
            if (balance is null && allowTokenRefresh) ledger.MarkBalanceUnavailable();
        }
        catch (Exception e) when (e is SolarEdgeApiException or HttpRequestException or ReauthorizationRequiredException or OAuthErrorException
                                       or IOException or UnauthorizedAccessException
                                       || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            ReportFailure(e.Message);
            if (allowTokenRefresh) TryMarkUnavailable();
            return null;
        }
        if (balance is null)
        {
            ReportFailure("SolarEdge has no credit balance for this account (404)");
            return null;
        }

        _reportedFailure = false;
        ReportSettingsOnce(balance);

        // Once at start-up and then once a day, so the log shows the trend without repeating it every poll.
        var today = days.LocalDate(time.GetUtcNow());
        if (_loggedOn != today)
        {
            _loggedOn = today;
            logger.LogInformation("SolarEdge credit balance: {Summary}", Summary(balance));
        }
        return balance;
    }

    /// <summary>One line describing the balance, in local dates.</summary>
    public string Summary(CreditBalance b)
    {
        var allocated = b.Allocated is { } a ? a.ToString("N0", CultureInfo.InvariantCulture) : "unlimited";
        var left = b.Remaining is { } r ? $", {r.ToString("N0", CultureInfo.InvariantCulture)} left" : "";
        var end = days.ToLocal(b.CycleEndUtc);
        var projection = b.ProjectedDepletionDate is { } p && b.Allocated is not null
            ? (p.ToDateTime(TimeOnly.MinValue) < b.CycleEndUtc.UtcDateTime ? $"; at this rate it runs out on {p:yyyy-MM-dd}" : "; on track to last the cycle")
            : "";
        return string.Create(CultureInfo.InvariantCulture,
            $"{b.Consumed:N0} of {allocated} used{left} (plan {b.Tier}); credits renew {end:yyyy-MM-dd HH:mm}{projection}");
    }

    private void TryMarkUnavailable()
    {
        try { ledger.MarkBalanceUnavailable(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("Couldn't record that the credit balance is unavailable: {Message}", e.Message);
        }
    }

    private void ReportFailure(string why)
    {
        if (_reportedFailure) { logger.LogDebug("SolarEdge credit balance not available: {Why}", why); return; }
        _reportedFailure = true;
        logger.LogInformation("Couldn't read the credit balance from SolarEdge ({Why}); counting credits locally instead", why);
    }

    /// <summary>Points out, once per run, where uploader.json disagrees with what SolarEdge reports.</summary>
    private void ReportSettingsOnce(CreditBalance b)
    {
        if (_reportedSettings) return;
        _reportedSettings = true;

        if (TierLimits.Parse(b.Tier) is { } tier && tier != budget.Tier && budget.Tier != ApiTier.Custom)
            logger.LogWarning(
                "SolarEdge says your plan is {Actual}, but Budget.Tier in uploader.json is {Configured}. Credits are planned from SolarEdge's allocation; "
                + "set Budget.Tier to {Suggested} so the calls-per-minute limit and daylight-only polling match your plan",
                b.Tier, budget.Tier, tier);

        if (b.Allocated is { } alloc && budget.MonthlyCredits is { } configured && configured != alloc)
            logger.LogInformation("SolarEdge allocates {Actual:N0} credits this cycle; using that instead of Budget.MonthlyCredits ({Configured:N0})", alloc, configured);

        var serverDay = b.CycleStartUtc.UtcDateTime.Day;
        if (serverDay != budget.BillingCycleDay && serverDay <= 28)
            logger.LogInformation("SolarEdge's credit cycle starts on day {Actual} of the month; using that instead of Budget.BillingCycleDay ({Configured})",
                serverDay, budget.BillingCycleDay);

        if (b.OverageEnabled)
            logger.LogWarning("Overage is switched on for your SolarEdge account, so calls beyond your allocation would be billed. "
                              + "This program never plans beyond the allocation, but other apps on the same developer account could");
    }
}
