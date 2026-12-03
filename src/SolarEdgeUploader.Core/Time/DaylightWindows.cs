using SolarEdgeUploader.Core.Config;

namespace SolarEdgeUploader.Core.Time;

/// <summary>A UTC time range, end exclusive.</summary>
public readonly record struct TimeWindow(DateTimeOffset Start, DateTimeOffset End)
{
    public TimeSpan Length => End > Start ? End - Start : TimeSpan.Zero;
    public bool Contains(DateTimeOffset t) => t >= Start && t < End;

    public TimeWindow? Intersect(TimeWindow other)
    {
        var s = Start > other.Start ? Start : other.Start;
        var e = End < other.End ? End : other.End;
        return e > s ? new TimeWindow(s, e) : null;
    }
}

/// <summary>Works out, per local day, when there is (or might be) solar production worth paying a credit for.</summary>
public sealed class DaylightWindows(LocationOptions location, TimeZoneInfo zone)
{
    public TimeZoneInfo Zone => zone;

    public DateOnly LocalDate(DateTimeOffset utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, zone).DateTime);

    /// <summary>Local midnight-to-midnight of a date, in UTC.</summary>
    public TimeWindow LocalDay(DateOnly date) => new(LocalMidnight(date), LocalMidnight(date.AddDays(1)));

    public DateTimeOffset LocalMidnight(DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        // Midnight can be skipped by a DST change in some zones; step forward to the first valid minute.
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    /// <summary>
    /// Every daylight period (sunrise minus padding to sunset plus padding) that overlaps the local day, clipped to the
    /// day, in time order. Empty if the sun never rises.
    /// </summary>
    /// <remarks>
    /// A local day can overlap two separate daylight periods: at high latitudes in summer the padded evening of the
    /// previous solar day can run past local midnight, and where the time zone is far from the longitude (e.g. UTC+14
    /// at 157°W) the solar date is a day out from the civil date. So the neighbouring dates' sun times are checked
    /// too, and each overlap is kept separately; the night between them is not included.
    /// </remarks>
    public IReadOnlyList<TimeWindow> DaylightPeriods(DateOnly date)
    {
        var day = LocalDay(date);
        var pad = TimeSpan.FromMinutes(location.DaylightPaddingMinutes);
        var overlaps = new List<TimeWindow>();
        for (var offset = -1; offset <= 1; offset++)
        {
            var sun = SunCalculator.Calculate(date.AddDays(offset), location.Latitude, location.Longitude);
            // Only this date's own midnight sun makes the whole local day daylight. A neighbouring always-up date adds
            // nothing: this date's own sunrise/sunset already bound its daylight, and its night must stay out.
            if (sun.IsAlwaysUp && offset == 0) return [day];
            if (sun.Sunrise is { } rise && sun.Sunset is { } set && new TimeWindow(rise - pad, set + pad).Intersect(day) is { } overlap)
                overlaps.Add(overlap);
        }

        // Merge periods that touch or overlap (e.g. padding that bridges a very short night).
        var merged = new List<TimeWindow>();
        foreach (var w in overlaps.OrderBy(w => w.Start))
        {
            if (merged.Count > 0 && w.Start <= merged[^1].End)
                merged[^1] = new TimeWindow(merged[^1].Start, w.End > merged[^1].End ? w.End : merged[^1].End);
            else
                merged.Add(w);
        }
        return merged;
    }

    /// <summary>The windows in which polls are scheduled on a date: the daylight periods, or the whole day.</summary>
    public IReadOnlyList<TimeWindow> PollingWindows(DateOnly date, bool daylightOnly) => daylightOnly ? DaylightPeriods(date) : [LocalDay(date)];
}
