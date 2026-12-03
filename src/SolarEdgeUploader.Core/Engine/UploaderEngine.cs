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
/// One poll = fetch the SolarEdge data not yet seen (daylight only, ≤ 12 h per call, at most MaxCallsPerPoll calls),
/// merge it into the bucket store, then upload whatever statuses changed.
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
    PollPlanner planner,
    DaylightWindows days,
    TimeProvider time,
    ILogger logger)
{
    public async Task<PollResult> PollAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        ledger.Roll(days.LocalDate(now));
        var ranges = coveragePlanner.Plan(now, coverage.CoveredUntilUtc);
        var calls = 0;
        var bucketCount = 0;

        foreach (var range in ranges)
        {
            if (calls + planner.CreditsPerPoll > options.Budget.MaxCallsPerPoll ||
                ledger.Used + planner.CreditsPerPoll > options.Budget.Limits.MonthlyCredits)
            {
                ledger.RecordPoll(now);
                logger.LogInformation("Fetched {Calls} ranges this poll; the rest of the backlog is fetched on later polls", calls);
                return new PollResult(calls, bucketCount, MoreToFetch: true);
            }

            var json = await solarEdge.GetInverterTelemetryAsync(range, options.SolarEdge.InverterSerials, ct);
            calls++;
            var fetched = TelemetryParser.ParseInverters(json, options.SolarEdge.InverterSerials).ToList();

            if (options.SolarEdge.UploadConsumption)
            {
                var meters = await solarEdge.GetMeterTelemetryAsync(range, ct);
                calls++;
                fetched.AddRange(TelemetryParser.ParseMeters(meters));
            }

            // Drop the window still in progress; it's fetched complete next time.
            var complete = fetched.Where(b => b.EndUtc <= now).ToList();
            buckets.Merge(complete);
            bucketCount += complete.Count;
            coverage.CoveredUntilUtc = CoveragePlanner.CoveredAfterFetch(range.End < now ? range.End : now);
        }

        if (ranges.Count == 0 && coverage.CoveredUntilUtc is null)
            coverage.CoveredUntilUtc = CoveragePlanner.CoveredAfterFetch(now);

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
