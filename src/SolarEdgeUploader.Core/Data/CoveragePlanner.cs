using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.SolarEdge;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Core.Data;

/// <summary>
/// How far each SolarEdge data stream has been fetched (<c>coverage.json</c>). Generation (inverters) and consumption
/// (meters) are tracked separately, so a failed meter call never causes the inverter range to be fetched (and paid
/// for) again.
/// </summary>
public sealed class CoverageState(string path)
{
    private sealed class State
    {
        /// <summary>Generation cursor (name kept from 0.1.0).</summary>
        public DateTimeOffset? CoveredUntilUtc { get; set; }
        public DateTimeOffset? ConsumptionCoveredUntilUtc { get; set; }
        public DateTimeOffset? LastGenerationDataUtc { get; set; }
        public DateOnly? OutageWarnedOn { get; set; }
        public List<DataGap> Gaps { get; set; } = [];
    }

    private readonly Lock _gate = new();

    public DateTimeOffset? GenerationCoveredUntilUtc
    {
        get => Read().CoveredUntilUtc;
        set => Change(s => s.CoveredUntilUtc = value);
    }

    public DateTimeOffset? ConsumptionCoveredUntilUtc
    {
        get => Read().ConsumptionCoveredUntilUtc;
        set => Change(s => s.ConsumptionCoveredUntilUtc = value);
    }

    /// <summary>End of the newest 15-minute block of inverter data SolarEdge has returned.</summary>
    public DateTimeOffset? LastGenerationDataUtc
    {
        get => Read().LastGenerationDataUtc;
        set => Change(s => s.LastGenerationDataUtc = value);
    }

    /// <summary>Local date the last "no data" warning was logged (one reminder a day while an outage lasts).</summary>
    public DateOnly? OutageWarnedOn
    {
        get => Read().OutageWarnedOn;
        set => Change(s => s.OutageWarnedOn = value);
    }

    /// <summary>Periods that had no inverter data, to fetch again later (see <see cref="DataGap"/>).</summary>
    public IReadOnlyList<DataGap> Gaps
    {
        get => Read().Gaps;
        set => Change(s => s.Gaps = [.. value]);
    }

    /// <summary>
    /// Records new inverter data in one write: the newest data time, any gaps found before it (to fetch again), and,
    /// if there were gaps, clears the outage warning so a new outage is reported again.
    /// </summary>
    public void RecordData(DateTimeOffset lastDataUtc, IReadOnlyCollection<DataGap> newGaps) => Change(s =>
    {
        s.LastGenerationDataUtc = lastDataUtc;
        if (newGaps.Count == 0) return;
        s.Gaps = [.. s.Gaps, .. newGaps];
        s.OutageWarnedOn = null;
    });

    private State Read() => JsonFile.Read<State>(path) ?? new State();

    private void Change(Action<State> change)
    {
        lock (_gate)
        {
            var s = Read();
            change(s);
            JsonFile.Write(path, s);
        }
    }
}

/// <summary>
/// A daylight period that SolarEdge returned no inverter data for, found when data started arriving again. An inverter
/// that lost its internet connection usually keeps its readings and uploads them once it's back, so the period is
/// fetched again later: <see cref="NextAttemptUtc"/> is when, and <see cref="AttemptsLeft"/> how many more times.
/// </summary>
/// <param name="FetchedUntilUtc">How far the current attempt has got, if it's spread over several polls.</param>
public sealed record DataGap(DateTimeOffset FromUtc, DateTimeOffset ToUtc, DateTimeOffset NextAttemptUtc, int AttemptsLeft, DateTimeOffset? FetchedUntilUtc = null);

/// <summary>
/// Decides which time ranges to request from SolarEdge. Generation is only fetched in daylight (there is none at
/// night); consumption is fetched for whole days. Each request is at most 12 hours (the QUARTER_HOUR limit), and
/// nothing older than PVOutput will accept is asked for.
/// </summary>
public sealed class CoveragePlanner(DaylightWindows days, BudgetOptions budget, PvOutputOptions pvOutput)
{
    public static readonly TimeSpan MaxRequestSpan = TimeSpan.FromHours(12);

    /// <summary>SolarEdge keeps QUARTER_HOUR data for one year.</summary>
    public static readonly TimeSpan MaxSolarEdgeHistory = TimeSpan.FromDays(365);

    /// <summary>The ranges to fetch now, oldest first.</summary>
    /// <param name="wholeDays">Fetch whole local days (consumption) rather than daylight only (generation).</param>
    public IReadOnlyList<TimeWindow> Plan(DateTimeOffset nowUtc, DateTimeOffset? coveredUntilUtc, bool wholeDays = false)
    {
        var today = days.LocalDate(nowUtc);
        var from = coveredUntilUtc is { } covered
            ? covered - TimeSpan.FromMinutes(Math.Clamp(budget.OverlapMinutes, 0, BudgetOptions.MaxOverlapMinutes))
            : days.LocalMidnight(today.AddDays(-budget.InitialBackfillDays));

        // PVOutput rejects statuses older than 14 (or 90) days; keep a day's margin for the time zone.
        var oldestUseful = days.LocalMidnight(today.AddDays(-(pvOutput.MaxHistoryDays - 1)));
        var oldestAvailable = nowUtc - MaxSolarEdgeHistory + TimeSpan.FromHours(1);
        if (from < oldestUseful) from = oldestUseful;
        if (from < oldestAvailable) from = oldestAvailable;
        if (from >= nowUtc) return [];

        var range = new TimeWindow(from, nowUtc);
        var result = new List<TimeWindow>();
        for (var d = days.LocalDate(from); d <= today; d = d.AddDays(1))
        {
            IReadOnlyList<TimeWindow> windows = wholeDays ? [days.LocalDay(d)] : days.DaylightPeriods(d);
            foreach (var w in windows)
            {
                if (range.Intersect(w) is not { } want) continue;

                // The overlap re-read is for data still settling. A window that has ended, and whose last 15-minute
                // block was already fetched complete, needs nothing more; don't spend a credit on it again.
                if (w.End <= nowUtc && coveredUntilUtc is { } c && TelemetryParser.CeilToQuarterHour(want.End) <= c) continue;

                // Start on a block boundary (SolarEdge only returns blocks that start inside the range), and extend to
                // the end of the last block if it's over, so the first and last blocks are fetched complete.
                var wantStart = QuarterHour.Floor(want.Start);
                var ceil = QuarterHour.Ceil(want.End);
                var wantEnd = ceil <= nowUtc ? ceil : want.End;
                for (var start = wantStart; start < wantEnd; start += MaxRequestSpan)
                {
                    var end = start + MaxRequestSpan < wantEnd ? start + MaxRequestSpan : wantEnd;
                    // A range that can't hold one complete block returns nothing usable: don't spend a credit on it.
                    if (end - start < QuarterHour.Length) continue;
                    result.Add(new TimeWindow(start, end));
                }
            }
        }
        return result;
    }

    /// <summary>The daylight requests that cover a gap (or what's left of it), oldest first. Nothing after the gap is included.</summary>
    public IReadOnlyList<TimeWindow> PlanGap(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        var range = new TimeWindow(QuarterHour.Floor(fromUtc), QuarterHour.Ceil(toUtc));
        var result = new List<TimeWindow>();
        for (var d = days.LocalDate(range.Start); d <= days.LocalDate(range.End); d = d.AddDays(1))
            foreach (var w in days.DaylightPeriods(d))
            {
                if (range.Intersect(w) is not { } want) continue;
                var wantEnd = QuarterHour.Ceil(want.End);
                for (var start = QuarterHour.Floor(want.Start); start < wantEnd; start += MaxRequestSpan)
                    result.Add(new TimeWindow(start, start + MaxRequestSpan < wantEnd ? start + MaxRequestSpan : wantEnd));
            }
        return result;
    }

    /// <summary>
    /// What to record as covered after successfully fetching up to <paramref name="fetchedTo"/>: the start of the
    /// window that was still in progress, so it's fetched again (complete) next time.
    /// </summary>
    public static DateTimeOffset CoveredAfterFetch(DateTimeOffset fetchedTo) => TelemetryParser.AlignToQuarterHour(fetchedTo);
}
