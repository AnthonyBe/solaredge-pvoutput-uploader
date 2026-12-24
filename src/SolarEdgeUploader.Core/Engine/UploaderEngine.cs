using System.Runtime.ExceptionServices;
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
    /// <summary>Given the time of the poll just made, when the next one is; for the outage warning.</summary>
    public Func<DateTimeOffset, DateTimeOffset>? NextPollAfter { get; set; }

    /// <summary>A sentence about a newer version of this program, or empty; a change to SolarEdge's API can look like an outage.</summary>
    public Func<string>? NewerVersionHint { get; set; }

    /// <param name="maxCalls">Credits the planner allows this poll (what's left less the final-poll reserve); also capped by MaxCallsPerPoll.</param>
    public async Task<PollResult> PollAsync(CancellationToken ct, int? maxCalls = null)
    {
        var callCap = Math.Min(options.Budget.MaxCallsPerPoll, maxCalls ?? int.MaxValue);
        var now = time.GetUtcNow();
        ledger.Roll(days.LocalDate(now), now);
        var calls = 0;
        var bucketCount = 0;
        var newBlocks = new List<Bucket>();
        var lastDataBefore = coverage.LastGenerationDataUtc;
        var fetchedGeneration = false;

        // Generation first (daylight only), then consumption (whole days) on its own cursor. Each range is saved as
        // soon as it's fetched, so a later failure never makes an earlier, already-paid-for call be repeated.
        var work = PlanWork(now);

        ExceptionDispatchInfo? failure = null;
        var generationFailed = false;

        // Generation data that's been merged is tracked even if a later request in this poll fails.
        try
        {
            foreach (var (range, meters) in work)
            {
                if (calls + 1 > callCap || !CreditLeft())
                {
                    ledger.RecordPoll(now);
                    return new PollResult(calls, bucketCount, MoreToFetch: true);
                }

                IReadOnlyList<Bucket> fetched;
                try
                {
                    fetched = meters
                        ? TelemetryParser.ParseMeters(await solarEdge.GetMeterTelemetryAsync(range, ct))
                        : TelemetryParser.ParseInverters(await solarEdge.GetInverterTelemetryAsync(range, options.SolarEdge.InverterSerials, ct), options.SolarEdge.InverterSerials);
                }
                catch (Exception e) when (e is SolarEdgeApiException { Status: not null } || (meters && e is (SolarEdgeApiException or HttpRequestException)))
                {
                    // Reported once the gaps have had their turn: an old period may be readable when this one isn't. If
                    // SolarEdge couldn't be reached for generation at all, a gap request would only fail too.
                    failure = ExceptionDispatchInfo.Capture(e);
                    generationFailed = !meters;
                    calls++;
                    break;
                }
                calls++;

                // Drop the window still in progress; it's fetched complete next time.
                var complete = fetched.Where(b => b.EndUtc <= now).ToList();
                buckets.Merge(complete);
                bucketCount += complete.Count;
                LogFetched(meters ? "consumption" : "generation", range.End < now ? range : new TimeWindow(range.Start, now), complete.Count);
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

        // A failed request leaves its cursor alone, even on the first run, so nothing is skipped.
        if (!generationFailed && coverage.GenerationCoveredUntilUtc is null)
            coverage.GenerationCoveredUntilUtc = CoveragePlanner.CoveredAfterFetch(now);
        if (options.SolarEdge.UploadConsumption && failure is null && coverage.ConsumptionCoveredUntilUtc is null)
            coverage.ConsumptionCoveredUntilUtc = CoveragePlanner.CoveredAfterFetch(now);

        // At the lowest MaxCallsPerPoll the normal requests use every call, so a gap would never be filled. It gets one
        // extra then, if the credits allow it.
        var callsLeft = callCap - calls;
        if (callsLeft == 0 && calls <= (options.SolarEdge.UploadConsumption ? 2 : 1) && calls < (maxCalls ?? int.MaxValue)) callsLeft = 1;
        var refetched = await RefetchGapsAsync(now, callsLeft, ct);
        failure?.Throw();
        ledger.RecordPoll(now);
        return new PollResult(calls + refetched.Calls, bucketCount + refetched.Buckets, refetched.More);
    }

    /// <summary>The requests to make now: generation first (daylight only), then consumption (whole days).</summary>
    private List<(TimeWindow Range, bool Meters)> PlanWork(DateTimeOffset now)
    {
        var work = coveragePlanner.Plan(now, coverage.GenerationCoveredUntilUtc).Select(r => (Range: r, Meters: false)).ToList();
        if (options.SolarEdge.UploadConsumption)
            work.AddRange(coveragePlanner.Plan(now, coverage.ConsumptionCoveredUntilUtc, wholeDays: true).Select(r => (Range: r, Meters: true)));
        return work;
    }

    /// <summary>Where the catch-up is up to, or null when the data is up to date.</summary>
    /// <param name="maxCalls">Credits the planner allows per poll, as for <see cref="PollAsync"/>.</param>
    public CatchUp? GetCatchUp(int? maxCalls = null)
    {
        var now = time.GetUtcNow();
        var work = PlanWork(now);
        foreach (var meters in new[] { false, true })
        {
            var stream = work.Where(w => w.Meters == meters).Select(w => w.Range).ToList();
            if (stream.Count == 0) continue;
            var fetched = meters ? coverage.ConsumptionCoveredUntilUtc : coverage.GenerationCoveredUntilUtc;
            if (!CatchUp.IsBehind(days, options.Budget, fetched ?? stream[0].Start, now)) continue;
            var perPoll = Math.Max(1, Math.Min(options.Budget.MaxCallsPerPoll, maxCalls ?? int.MaxValue));
            return CatchUp.From(meters, fetched, work, perPoll);
        }
        return null;
    }

    /// <summary>
    /// The newest inverter data, for deciding whether SolarEdge has an outage. Null while catching up: the newest data is
    /// old then only because the newer data hasn't been asked for yet.
    /// </summary>
    public DateTimeOffset? LastDataForOutageCheck() =>
        CatchUp.IsBehind(days, options.Budget, coverage.GenerationCoveredUntilUtc, time.GetUtcNow()) ? null : coverage.LastGenerationDataUtc;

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
                + "That period will be fetched again at the first poll after {First:yyyy-MM-dd HH:mm}, and if data is still missing, once more a day after that (about {Second:yyyy-MM-dd HH:mm}), "
                + "in case the inverter stored readings and sends them late",
                days.ToLocal(gap.ToUtc), days.ToLocal(gap.FromUtc), days.ToLocal(gap.NextAttemptUtc), days.ToLocal(gap.NextAttemptUtc + DataOutage.SecondRefetchDelay));
    }

    private void WarnIfOutage(DateTimeOffset now, DateTimeOffset lastData)
    {
        if (CatchUp.IsBehind(days, options.Budget, coverage.GenerationCoveredUntilUtc, now)) return;   // newer data not asked for yet
        var today = days.LocalDate(now);
        if (!DataOutage.IsOutage(days, options.Budget, lastData, now) || coverage.OutageWarnedOn == today) return;

        var next = "";
        try
        {
            if (NextPollAfter is not null)
            {
                ledger.RecordPoll(now);   // the next poll is planned from this one
                next = $" (next at {Local(NextPollAfter(now))})";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The time is a nicety; the warning isn't.
        }
        logger.LogWarning(
            "SolarEdge has had no data since {Since:yyyy-MM-dd HH:mm}: check in the SolarEdge app for any errors (e.g. \"Site not communicating\"), "
            + "check your inverter and its connection to SolarEdge, and check your internet connection. "
            + "Until data comes back, SolarEdge is checked every {Minutes} minutes{Next} to save credits; any readings the inverter stored are fetched once it's back.{Update}",
            days.ToLocal(lastData), options.Budget.OutagePollMinutes, next, NewerVersionHint?.Invoke() ?? "");
        coverage.OutageWarnedOn = today;
    }

    /// <summary>
    /// Fetches the gaps that are due again: just the gap, after everything else this poll, with the requests left. If the
    /// cap is reached it carries on at the next poll. A gap that's been filled isn't tried again.
    /// </summary>
    /// <returns>Requests made, blocks fetched, and whether some of a due gap is still to be fetched.</returns>
    private async Task<(int Calls, int Buckets, bool More)> RefetchGapsAsync(DateTimeOffset now, int callsLeft, CancellationToken ct)
    {
        int calls = 0, bucketCount = 0;
        var oldestUseful = days.LocalMidnight(days.LocalDate(now).AddDays(-(options.PvOutput.MaxHistoryDays - 1)));
        foreach (var due in coverage.Gaps.ToList())
        {
            if (due.ToUtc <= oldestUseful) { ReplaceGap(due, null); continue; }   // PVOutput no longer accepts it
            if (due.NextAttemptUtc > now) continue;

            var gap = due;
            var usefulFrom = gap.FromUtc < oldestUseful ? oldestUseful : gap.FromUtc;
            var from = gap.FetchedUntilUtc is { } done && done > usefulFrom ? done : usefulFrom;
            var period = $"{Local(gap.FromUtc)} to {Local(gap.ToUtc)}";
            if (Filled())   // by the normal requests, which re-read a little, so there's no need to spend a credit
            {
                Close();
                continue;
            }

            Exception? failure = null;
            foreach (var range in coveragePlanner.PlanGap(from, gap.ToUtc))
            {
                if (calls + 1 > callsLeft || !CreditLeft()) return (calls, bucketCount, true);
                if (gap.FetchedUntilUtc is null)
                    logger.LogInformation("Fetching {From:yyyy-MM-dd HH:mm} to {To:yyyy-MM-dd HH:mm} from SolarEdge again, in case the inverter has sent the readings it missed",
                        days.ToLocal(gap.FromUtc), days.ToLocal(gap.ToUtc));

                IReadOnlyList<Bucket> fetched;
                calls++;
                try
                {
                    fetched = [.. TelemetryParser.ParseInverters(await solarEdge.GetInverterTelemetryAsync(range, options.SolarEdge.InverterSerials, ct), options.SolarEdge.InverterSerials)
                        .Where(b => b.EndUtc <= now)];   // as for any other request: never a block still in progress
                }
                catch (Exception e) when (e is SolarEdgeApiException or HttpRequestException)
                {
                    failure = e;
                    break;
                }
                buckets.Merge(fetched);
                bucketCount += fetched.Count;
                LogFetched("generation", range, fetched.Count);
                gap = ReplaceGap(gap, gap with { FetchedUntilUtc = range.End })!;
            }

            // Not for a network problem, which an update wouldn't fix.
            var update = failure is SolarEdgeApiException { Status: not null } ? NewerVersionHint?.Invoke() ?? "" : "";
            if (failure is not null and not SolarEdgeApiException { Status: System.Net.HttpStatusCode.OK })
            {
                // Refused or unreachable, which costs nothing: this isn't counted as a try, but it's never repeated at every poll.
                var later = now + DataOutage.FirstRefetchDelay;
                ReplaceGap(gap, gap with { NextAttemptUtc = later });
                logger.LogWarning("Couldn't fetch the missing period {Period} again: {Message}. Trying again at the first poll after {Next}.{Update}", period, failure.Message, Local(later), update);
                continue;
            }

            // An answer that can't be read did cost a credit, so it counts as a try like any other.
            if (failure is not null) logger.LogWarning("Couldn't read SolarEdge's data for the missing period {Period}: {Message}.{Update}", period, failure.Message, update);
            if (failure is null && Filled())
            {
                Close();
            }
            else if (gap.AttemptsLeft > 1)
            {
                var next = now + DataOutage.SecondRefetchDelay;
                ReplaceGap(gap, gap with { NextAttemptUtc = next, AttemptsLeft = gap.AttemptsLeft - 1, FetchedUntilUtc = null });
                logger.LogInformation("SolarEdge still has data missing for {Period}. Trying once more at the first poll after {Next}", period, Local(next));
            }
            else
            {
                ReplaceGap(gap, null);
                logger.LogInformation("SolarEdge still has data missing for {Period}, so it won't be tried again. If the inverter was off then, there's nothing to fill in", period);
            }

            bool Filled() => LongestMissing(usefulFrom, gap.ToUtc) < DataOutage.MinGapToRefetch;

            void Close()
            {
                ReplaceGap(gap, null);
                logger.LogInformation("Gap filled: SolarEdge now has the data for {Period}", period);
            }
        }
        return (calls, bucketCount, false);
    }

    /// <summary>
    /// Which periods are still missing and when they're tried again, to add to a message that says everything else is
    /// done; empty if there are none.
    /// </summary>
    public string PendingGapsNote()
    {
        var now = time.GetUtcNow();
        var gaps = coverage.Gaps.Select(g =>
            $"{Local(g.FromUtc)} to {Local(g.ToUtc)} (tried again at {(g.NextAttemptUtc > now ? $"the first poll after {Local(g.NextAttemptUtc)}" : "the next poll")})").ToList();
        return gaps.Count == 0 ? "" : $". SolarEdge had no data for {string.Join(", ", gaps)}";
    }

    /// <summary>The longest daylight stretch in a period that still has no generation data.</summary>
    private TimeSpan LongestMissing(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        var longest = TimeSpan.Zero;
        var previous = fromUtc;
        var stored = new List<Bucket>();
        for (var d = days.LocalDate(fromUtc); d <= days.LocalDate(toUtc); d = d.AddDays(1))
            stored.AddRange(buckets.Load(d).Where(b => b.StartUtc >= fromUtc && b.StartUtc < toUtc && (b.EnergyWh ?? b.PowerW) is not null));
        foreach (var next in stored.Select(b => (b.StartUtc, b.EndUtc)).Append((toUtc, toUtc)))
        {
            var missing = days.SunUpTimeBetween(previous, next.Item1);
            if (missing > longest) longest = missing;
            previous = next.Item2;
        }
        return longest;
    }

    private DataGap? ReplaceGap(DataGap old, DataGap? replacement)
    {
        coverage.Gaps = [.. coverage.Gaps.SelectMany(g => g == old ? replacement is null ? [] : new[] { replacement } : [g])];
        return replacement;
    }

    private bool CreditLeft() => ledger.Used + 1 <= ledger.Allocated(options.Budget.Limits.MonthlyCredits);

    private void LogFetched(string what, TimeWindow range, int count) =>
        logger.LogInformation("Fetched {What} data from SolarEdge for {From} to {To}: {Count} 15-minute values ({Used} credits used this cycle)",
            what, Local(range.Start), Local(range.End), count, ledger.Used);

    private string Local(DateTimeOffset utc) => days.ToLocal(utc).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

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
            logger.LogInformation("{Uploaded} {Sent} statuses to PVOutput{Range} ({Rejected} rejected, {Pending} pending)",
                options.PvOutput.DryRun ? "DRY RUN: would have uploaded" : "Uploaded", summary.Sent, summary.FirstSent is { } first ? $", {first} to {summary.LastSent}" : "", summary.Rejected, summary.Pending);

        if (summary.RetryAtUtc is { } retry)
            logger.Log(summary.DoneByUtc is null ? LogLevel.Warning : LogLevel.Information,
                "PVOutput uploads paused: {Pending} statuses waiting{From} ({Why}). Continuing at {Retry:yyyy-MM-dd HH:mm}{Done}",
                summary.Pending, summary.FirstPending is { } f ? $", starting with {f}" : "", summary.StoppedBecause ?? "PVOutput didn't confirm them", days.ToLocal(retry),
                summary.DoneByUtc is { } done ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"; these should all be uploaded by about {days.ToLocal(done):yyyy-MM-dd HH:mm}") : "");

        buckets.Prune(oldest.AddDays(-1));
        sent.Prune(oldest.AddDays(-1));
        return summary;
    }
}
