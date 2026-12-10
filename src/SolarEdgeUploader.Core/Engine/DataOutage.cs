using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Core.Engine;

/// <summary>
/// Spotting that SolarEdge has stopped returning inverter data (the inverter is off, has lost its connection, or
/// SolarEdge's platform is behind), and noticing the gap once data comes back.
/// <para>
/// Only daylight counts: no data at night is normal, and on a paid tier the service polls through the night. Time is
/// measured from the end of the newest block received, over sun-up time only (sunrise to sunset, no padding).
/// </para>
/// </summary>
public static class DataOutage
{
    /// <summary>
    /// A gap in daylight data at least this long, found when data comes back, is fetched again later. Shorter gaps are
    /// normal: an inverter can wake a little after sunrise, and the 30-minute overlap already re-reads the rest.
    /// </summary>
    public static readonly TimeSpan MinGapToRefetch = TimeSpan.FromHours(1);

    /// <summary>How long after data returns to fetch the gap again, giving the inverter time to upload what it stored.</summary>
    public static readonly TimeSpan FirstRefetchDelay = TimeSpan.FromHours(1);

    /// <summary>When to try again if the first attempt was too early.</summary>
    public static readonly TimeSpan SecondRefetchDelay = TimeSpan.FromHours(24);

    public const int RefetchAttempts = 2;

    public static TimeSpan Threshold(BudgetOptions budget) => TimeSpan.FromHours(budget.NoDataWarningHours);

    /// <summary>Daylight time since the last inverter data, or null if none has been seen yet (first run).</summary>
    public static TimeSpan? DaylightWithoutData(DaylightWindows days, DateTimeOffset? lastDataUtc, DateTimeOffset nowUtc) =>
        lastDataUtc is { } last ? days.SunUpTimeBetween(last, nowUtc) : null;

    public static bool IsOutage(DaylightWindows days, BudgetOptions budget, DateTimeOffset? lastDataUtc, DateTimeOffset nowUtc) =>
        DaylightWithoutData(days, lastDataUtc, nowUtc) >= Threshold(budget);
}
