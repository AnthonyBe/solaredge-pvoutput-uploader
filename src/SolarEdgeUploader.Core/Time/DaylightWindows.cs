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
    /// Sunrise minus padding to sunset plus padding, clipped to the local day. Null if the sun never rises.
    /// </summary>
    /// <remarks>
    /// The solar calculation is keyed by calendar date at the site's longitude, which can be a day out from the
    /// civil date where the time zone is far from the longitude (e.g. UTC+14 at 157°W). So the neighbouring dates'
    /// sun times are checked too, and whichever daylight period overlaps this local day most is used.
    /// </remarks>
    public TimeWindow? Daylight(DateOnly date)
    {
        var day = LocalDay(date);
        var pad = TimeSpan.FromMinutes(location.DaylightPaddingMinutes);
        TimeWindow? best = null;
        for (var offset = -1; offset <= 1; offset++)
        {
            var sun = SunCalculator.Calculate(date.AddDays(offset), location.Latitude, location.Longitude);
            if (sun.IsAlwaysUp && offset == 0) return day;
            if (sun.Sunrise is not { } rise || sun.Sunset is not { } set) continue;
            if (new TimeWindow(rise - pad, set + pad).Intersect(day) is { } overlap && (best is null || overlap.Length > best.Value.Length))
                best = overlap;
        }
        return best;
    }

    /// <summary>The window in which polls are scheduled on a date: daylight, or the whole day.</summary>
    public TimeWindow? PollingWindow(DateOnly date, bool daylightOnly) => daylightOnly ? Daylight(date) : LocalDay(date);
}
