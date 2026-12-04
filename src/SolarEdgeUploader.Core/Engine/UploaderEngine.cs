using Microsoft.Extensions.Logging;
using SolarEdgeUploader.Core.Budget;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Data;
using SolarEdgeUploader.Core.SolarEdge;
using SolarEdgeUploader.Core.Time;
using SolarEdgeUploader.Core.Upload;

namespace SolarEdgeUploader.Core.Engine;

/// <summary>Result of one poll.</summary>
public sealed record PollResult(int Calls, int Buckets, bool MoreToFetch);

/// <summary>
/// One poll = fetch the SolarEdge data not yet seen (≤ 12 h per call, at most MaxCallsPerPoll calls), merge it into
/// the bucket store, then upload whatever statuses changed.
/// </summary>
public sealed class UploaderEngine(
    UploaderOptions options,
    ISolarEdgeApi solarEdge,
    BucketStore buckets,
    CoverageState coverage,
    CoveragePlanner coveragePlanner,
    SlotBuilder slots,
    StatusUploader uploader,
    SentLog sent,
    CreditLedger ledger,
    DaylightWindows days,
    TimeProvider time,
    ILogger logger)
{
    /// <param name="maxCalls">Credits the planner allows this poll (what's left less the final-poll reserve); also capped by MaxCallsPerPoll.</param>
    public async Task<PollResult> PollAsync(CancellationToken ct, int? maxCalls = null)
    {
        var callCap = Math.Min(options.Budget.MaxCallsPerPoll, maxCalls ?? int.MaxValue);
        var now = time.GetUtcNow();
        ledger.Roll(days.LocalDate(now));
        var calls = 0;
        var bucketCount = 0;

        // Generation first (daylight only), then consumption (whole days) on its own cursor. Each range is saved as
        // soon as it's fetched, so a later failure never makes an earlier, already-paid-for call be repeated.
        var work = coveragePlanner.Plan(now, coverage.GenerationCoveredUntilUtc)
            .Select(r => (Range: r, Meters: false))
            .ToList();
        if (options.SolarEdge.UploadConsumption)
            work.AddRange(coveragePlanner.Plan(now, coverage.ConsumptionCoveredUntilUtc, wholeDays: true).Select(r => (Range: r, Meters: true)));

        foreach (var (range, meters) in work)
        {
            if (calls + 1 > callCap || ledger.Used + 1 > options.Budget.Limits.MonthlyCredits)
            {
                ledger.RecordPoll(now);
                logger.LogInformation("Made {Calls} SolarEdge calls this poll; the rest of the backlog is fetched on later polls", calls);
                return new PollResult(calls, bucketCount, MoreToFetch: true);
            }

            var fetched = meters
                ? TelemetryParser.ParseMeters(await solarEdge.GetMeterTelemetryAsync(range, ct))
                : TelemetryParser.ParseInverters(await solarEdge.GetInverterTelemetryAsync(range, options.SolarEdge.InverterSerials, ct), options.SolarEdge.InverterSerials);
            calls++;

            // Drop the window still in progress; it's fetched complete next time.
            var complete = fetched.Where(b => b.EndUtc <= now).ToList();
            buckets.Merge(complete);
            bucketCount += complete.Count;

            var covered = CoveragePlanner.CoveredAfterFetch(range.End < now ? range.End : now);
            if (meters) coverage.ConsumptionCoveredUntilUtc = covered;
            else coverage.GenerationCoveredUntilUtc = covered;
        }

        if (coverage.GenerationCoveredUntilUtc is null)
            coverage.GenerationCoveredUntilUtc = CoveragePlanner.CoveredAfterFetch(now);
        if (options.SolarEdge.UploadConsumption && coverage.ConsumptionCoveredUntilUtc is null)
            coverage.ConsumptionCoveredUntilUtc = CoveragePlanner.CoveredAfterFetch(now);

        ledger.RecordPoll(now);
        return new PollResult(calls, bucketCount, MoreToFetch: false);
    }

    /// <summary>Uploads any statuses (within PVOutput's history limit) that haven't been sent in their current form.</summary>
    public async Task<UploadSummary> UploadPendingAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var today = days.LocalDate(now);
        var oldest = today.AddDays(-(options.PvOutput.MaxHistoryDays - 1));

        var statuses = buckets.StoredDates()
            .Where(d => d >= oldest && d <= today)
            .SelectMany(d => slots.Build(d, buckets.Load(d), now))
            .ToList();

        var summary = await uploader.UploadAsync(statuses, ct);
        if (summary.Sent > 0 || summary.Rejected > 0)
            logger.LogInformation("Uploaded {Sent} statuses to PVOutput ({Rejected} rejected, {Pending} pending)", summary.Sent, summary.Rejected, summary.Pending);

        buckets.Prune(oldest.AddDays(-1));
        sent.Prune(oldest.AddDays(-1));
        return summary;
    }
}
