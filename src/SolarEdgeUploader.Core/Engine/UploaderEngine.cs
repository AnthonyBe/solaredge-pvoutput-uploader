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
        ledger.Roll(days.LocalDate(now), now);
        var calls = 0;
        var bucketCount = 0;
        StartDueRefetches(now);
        var newBlocks = new List<Bucket>();
        var lastDataBefore = coverage.LastGenerationDataUtc;
        var fetchedGeneration = false;

        // Generation first (daylight only), then consumption (whole days) on its own cursor. Each range is saved as
        // soon as it's fetched, so a later failure never makes an earlier, already-paid-for call be repeated.
        var work = coveragePlanner.Plan(now, coverage.GenerationCoveredUntilUtc)
            .Select(r => (Range: r, Meters: false))
            .ToList();
        if (options.SolarEdge.UploadConsumption)
            work.AddRange(coveragePlanner.Plan(now, coverage.ConsumptionCoveredUntilUtc, wholeDays: true).Select(r => (Range: r, Meters: true)));

        // Generation data that's been merged is tracked even if a later request in this poll fails.
        try
        {
            foreach (var (range, meters) in work)
            {
                if (calls + 1 > callCap || ledger.Used + 1 > ledger.Allocated(options.Budget.Limits.MonthlyCredits))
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
                if (!meters)
                {
                    fetchedGeneration = true;
                    newBlocks.AddRange(complete.Where(b => lastDataBefore is not { } before || b.EndUtc > before));
                }

                var covered = CoveragePlanner.CoveredAfterFetch(range.End < now ? range.End : now);
                if (meters) coverage.ConsumptionCoveredUntilUtc = covered;
                else coverage.GenerationCoveredUntilUtc = covered;
            }
        }
        finally
        {
            TrackData(now, lastDataBefore, newBlocks, fetchedGeneration);
        }

        if (coverage.GenerationCoveredUntilUtc is null)
            coverage.GenerationCoveredUntilUtc = CoveragePlanner.CoveredAfterFetch(now);
        if (options.SolarEdge.UploadConsumption && coverage.ConsumptionCoveredUntilUtc is null)
            coverage.ConsumptionCoveredUntilUtc = CoveragePlanner.CoveredAfterFetch(now);

        ledger.RecordPoll(now);
        return new PollResult(calls, bucketCount, MoreToFetch: false);
    }

    /// <summary>
    /// After a poll: records the newest inverter data, notices a daylight gap when data comes back (and schedules it
    /// to be fetched again), and warns once a day while SolarEdge has had no data for too long.
    /// </summary>
    private void TrackData(DateTimeOffset now, DateTimeOffset? lastDataBefore, List<Bucket> newBlocks, bool fetchedGeneration)
    {
        if (!fetchedGeneration) return;   // no successful inverter request this poll: nothing learned

        if (newBlocks.Count == 0)
        {
            // Start the clock on the first run, so an inverter that's already off is still noticed.
            if (lastDataBefore is null) coverage.LastGenerationDataUtc = QuarterHour.Floor(now);
            else WarnIfOutage(now, lastDataBefore.Value);
            return;
        }

        // Every daylight stretch of an hour or more with no data, before or between the new blocks, is a gap. One
        // catch-up response can span an outage, so the blocks aren't assumed to be contiguous.
        var gaps = new List<DataGap>();
        DateTimeOffset? previousEnd = lastDataBefore;
        foreach (var block in newBlocks.OrderBy(b => b.StartUtc))
        {
            if (previousEnd is { } end && days.SunUpTimeBetween(end, block.StartUtc) >= DataOutage.MinGapToRefetch)
                gaps.Add(new DataGap(end, block.StartUtc, now + DataOutage.FirstRefetchDelay, DataOutage.RefetchAttempts));
            if (previousEnd is not { } p || block.EndUtc > p) previousEnd = block.EndUtc;
        }

        // The new last-data time and the gaps are saved together, so a stop between them can't lose a gap.
        coverage.RecordData(previousEnd!.Value, gaps);
        foreach (var gap in gaps)
            logger.LogInformation(
                "SolarEdge data is back: new data from {Back:yyyy-MM-dd HH:mm}, after none since {Since:yyyy-MM-dd HH:mm}. "
                + "That period will be fetched again in about an hour, and again tomorrow, in case the inverter stored readings and sends them late",
                days.ToLocal(gap.ToUtc), days.ToLocal(gap.FromUtc));
    }

    private void WarnIfOutage(DateTimeOffset now, DateTimeOffset lastData)
    {
        var today = days.LocalDate(now);
        if (!DataOutage.IsOutage(days, options.Budget, lastData, now) || coverage.OutageWarnedOn == today) return;

        coverage.OutageWarnedOn = today;
        logger.LogWarning(
            "SolarEdge has had no data since {Since:yyyy-MM-dd HH:mm}: check in the SolarEdge app for any errors (e.g. \"Site not communicating\"), "
            + "check your inverter and its connection to SolarEdge, and check your internet connection. "
            + "Until data comes back, SolarEdge is checked every {Minutes} minutes to save credits; any readings the inverter stored are fetched once it's back",
            days.ToLocal(lastData), options.Budget.OutagePollMinutes);
    }

    /// <summary>
    /// Gaps due to be fetched again: move the cursor back to the start of each, so this poll (and the next, if the
    /// per-poll cap is reached) fetches it again. Gaps PVOutput no longer accepts are dropped.
    /// </summary>
    private void StartDueRefetches(DateTimeOffset now)
    {
        var gaps = coverage.Gaps;
        if (gaps.Count == 0) return;

        var oldestUseful = days.LocalMidnight(days.LocalDate(now).AddDays(-(options.PvOutput.MaxHistoryDays - 1)));
        var keep = new List<DataGap>();
        foreach (var gap in gaps)
        {
            if (gap.ToUtc <= oldestUseful) continue;
            if (gap.NextAttemptUtc > now) { keep.Add(gap); continue; }

            if (coverage.GenerationCoveredUntilUtc is not { } cursor || gap.FromUtc < cursor)
                coverage.GenerationCoveredUntilUtc = gap.FromUtc;
            logger.LogInformation("Fetching {From:yyyy-MM-dd HH:mm} to {To:yyyy-MM-dd HH:mm} from SolarEdge again, in case the inverter has sent the readings it missed",
                days.ToLocal(gap.FromUtc), days.ToLocal(gap.ToUtc));
            if (gap.AttemptsLeft > 1)
                keep.Add(gap with { NextAttemptUtc = now + DataOutage.SecondRefetchDelay, AttemptsLeft = gap.AttemptsLeft - 1 });
        }
        coverage.Gaps = keep;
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
