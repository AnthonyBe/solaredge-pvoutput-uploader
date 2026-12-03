using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Core.Data;

/// <summary>Remembers how far the SolarEdge data has been fetched (<c>coverage.json</c>).</summary>
public sealed class CoverageState(string path)
{
    private sealed class State { public DateTimeOffset? CoveredUntilUtc { get; set; } }

    public DateTimeOffset? CoveredUntilUtc
    {
        get => JsonFile.Read<State>(path)?.CoveredUntilUtc;
        set => JsonFile.Write(path, new State { CoveredUntilUtc = value });
    }
}

/// <summary>
/// Decides which time ranges to request from SolarEdge. Only daylight is fetched (there's no generation at night),
/// each request is at most 12 hours (the QUARTER_HOUR limit), and nothing older than PVOutput will accept is asked for.
/// </summary>
public sealed class CoveragePlanner(DaylightWindows days, BudgetOptions budget, PvOutputOptions pvOutput)
{
    public static readonly TimeSpan MaxRequestSpan = TimeSpan.FromHours(12);

    /// <summary>SolarEdge keeps QUARTER_HOUR data for one year.</summary>
    public static readonly TimeSpan MaxSolarEdgeHistory = TimeSpan.FromDays(365);

    /// <summary>The ranges to fetch now, oldest first.</summary>
    public IReadOnlyList<TimeWindow> Plan(DateTimeOffset nowUtc, DateTimeOffset? coveredUntilUtc)
    {
        var today = days.LocalDate(nowUtc);
        var from = coveredUntilUtc is { } covered
            ? covered - TimeSpan.FromMinutes(budget.OverlapMinutes)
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
            if (days.Daylight(d) is not { } daylight || range.Intersect(daylight) is not { } want) continue;

            // The overlap re-read is for data still settling. A daylight window that has ended and was already
            // fetched to (within one window of) its end needs nothing more, so don't spend a credit on it again.
            if (daylight.End <= nowUtc && coveredUntilUtc is { } c && want.End <= c + Bucket.Length) continue;
            for (var start = want.Start; start < want.End; start += MaxRequestSpan)
            {
                var end = start + MaxRequestSpan < want.End ? start + MaxRequestSpan : want.End;
                result.Add(new TimeWindow(start, end));
            }
        }
        return result;
    }

    /// <summary>
    /// What to record as covered after successfully fetching up to <paramref name="fetchedTo"/>: the start of the
    /// window that was still in progress, so it's fetched again (complete) next time.
    /// </summary>
    public static DateTimeOffset CoveredAfterFetch(DateTimeOffset fetchedTo) =>
        SolarEdge.TelemetryParser.AlignToQuarterHour(fetchedTo);
}
