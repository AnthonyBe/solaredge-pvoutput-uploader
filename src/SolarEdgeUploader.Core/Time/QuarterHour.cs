namespace SolarEdgeUploader.Core.Time;

/// <summary>SolarEdge's 15-minute blocks: rounding times to block boundaries (UTC).</summary>
public static class QuarterHour
{
    public static readonly TimeSpan Length = TimeSpan.FromMinutes(15);

    /// <summary>The start of the 15-minute block containing <paramref name="utc"/>.</summary>
    public static DateTimeOffset Floor(DateTimeOffset utc)
    {
        var ticks = utc.UtcTicks - utc.UtcTicks % Length.Ticks;
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    /// <summary>The end of the 15-minute block containing <paramref name="utc"/> (unchanged if already on a boundary).</summary>
    public static DateTimeOffset Ceil(DateTimeOffset utc)
    {
        var floor = Floor(utc);
        return floor == utc ? floor : floor + Length;
    }
}
