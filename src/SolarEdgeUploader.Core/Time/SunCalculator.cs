namespace SolarEdgeUploader.Core.Time;

/// <summary>Sunrise and sunset (UTC) for a local calendar date. Accurate to a minute or two, which is plenty for
/// deciding when to spend SolarEdge credits.</summary>
public static class SunCalculator
{
    private const double J2000 = 2451545.0;
    private const double UnixEpochJulian = 2440587.5;

    /// <summary>
    /// The sunrise equation (NOAA / Meeus approximation). <paramref name="longitude"/> is east-positive.
    /// Returns <see cref="SunTimes.AlwaysDown"/> during polar night and <see cref="SunTimes.AlwaysUp"/> under the midnight sun.
    /// </summary>
    public static SunTimes Calculate(DateOnly localDate, double latitude, double longitude)
    {
        // Solar noon of the local date: 12:00 UTC shifted by longitude.
        var noonUtcJulian = ToJulian(localDate.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc));
        var jStar = noonUtcJulian - J2000 - longitude / 360.0;

        var m = Normalise(357.5291 + 0.98560028 * jStar);
        var mRad = Rad(m);
        var c = 1.9148 * Math.Sin(mRad) + 0.0200 * Math.Sin(2 * mRad) + 0.0003 * Math.Sin(3 * mRad);
        var lambda = Normalise(m + c + 180 + 102.9372);
        var lRad = Rad(lambda);
        var transit = J2000 + jStar + 0.0053 * Math.Sin(mRad) - 0.0069 * Math.Sin(2 * lRad);

        var sinDecl = Math.Sin(lRad) * Math.Sin(Rad(23.4397));
        var cosDecl = Math.Cos(Math.Asin(sinDecl));
        var phi = Rad(latitude);
        var cosHourAngle = (Math.Sin(Rad(-0.833)) - Math.Sin(phi) * sinDecl) / (Math.Cos(phi) * cosDecl);

        if (cosHourAngle > 1) return SunTimes.AlwaysDown;
        if (cosHourAngle < -1) return SunTimes.AlwaysUp;

        var hourAngle = Math.Acos(cosHourAngle) * 180 / Math.PI;
        return new SunTimes(FromJulian(transit - hourAngle / 360), FromJulian(transit + hourAngle / 360));
    }

    private static double Rad(double deg) => deg * Math.PI / 180;
    private static double Normalise(double deg) => ((deg % 360) + 360) % 360;
    private static double ToJulian(DateTime utc) => utc.Ticks / (double)TimeSpan.TicksPerDay + 1721425.5;

    private static DateTimeOffset FromJulian(double julian) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round((julian - UnixEpochJulian) * 86_400_000));
}

/// <summary>Sunrise/sunset in UTC. Both null = the sun doesn't rise; <see cref="IsAlwaysUp"/> = it doesn't set.</summary>
public sealed record SunTimes(DateTimeOffset? Sunrise, DateTimeOffset? Sunset, bool IsAlwaysUp = false)
{
    public static readonly SunTimes AlwaysDown = new(null, null);
    public static readonly SunTimes AlwaysUp = new(null, null, IsAlwaysUp: true);
}
