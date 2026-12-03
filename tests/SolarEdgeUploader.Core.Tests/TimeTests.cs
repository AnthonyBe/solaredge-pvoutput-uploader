using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Time;
using static SolarEdgeUploader.Core.Tests.TestSupport;

namespace SolarEdgeUploader.Core.Tests;

public class SunCalculatorTests
{
    // Published solstice times for Sydney (-33.87, 151.21), to the minute.
    [Theory]
    [InlineData(2026, 12, 21, 5, 41, 20, 5)]   // summer solstice, AEDT
    [InlineData(2026, 6, 21, 7, 0, 16, 54)]    // winter solstice, AEST
    public void Sydney_sunrise_and_sunset_are_within_three_minutes(int y, int m, int d, int riseH, int riseM, int setH, int setM)
    {
        var sun = SunCalculator.Calculate(new DateOnly(y, m, d), -33.87, 151.21);

        Assert.NotNull(sun.Sunrise);
        Assert.NotNull(sun.Sunset);
        Assert.InRange((sun.Sunrise.Value - Local(y, m, d, riseH, riseM)).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(3));
        Assert.InRange((sun.Sunset.Value - Local(y, m, d, setH, setM)).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(3));
    }

    [Fact]
    public void Western_hemisphere_dates_resolve_to_the_same_local_day()
    {
        // Los Angeles, 2026-06-21: sunrise ~05:42 PDT (12:42 UTC), sunset ~20:08 PDT (03:08 UTC next day).
        var sun = SunCalculator.Calculate(new DateOnly(2026, 6, 21), 34.05, -118.24);
        Assert.Equal(new DateTime(2026, 6, 21), sun.Sunrise!.Value.UtcDateTime.Date);
        Assert.Equal(new DateTime(2026, 6, 22), sun.Sunset!.Value.UtcDateTime.Date);
        Assert.InRange(sun.Sunset.Value - sun.Sunrise.Value, TimeSpan.FromHours(14.2), TimeSpan.FromHours(14.6));
    }

    [Fact]
    public void Polar_night_and_midnight_sun_are_reported()
    {
        Assert.Equal(SunTimes.AlwaysDown, SunCalculator.Calculate(new DateOnly(2026, 12, 21), 78.2, 15.6)); // Svalbard
        Assert.True(SunCalculator.Calculate(new DateOnly(2026, 6, 21), 78.2, 15.6).IsAlwaysUp);
    }
}

public class DaylightWindowsTests
{
    [Fact]
    public void Daylight_is_padded_sunrise_to_sunset()
    {
        var w = SydneyDays.DaylightPeriods(new DateOnly(2026, 12, 3)).Single();
        var sun = SunCalculator.Calculate(new DateOnly(2026, 12, 3), SydneyLocation.Latitude, SydneyLocation.Longitude);

        Assert.Equal(sun.Sunrise!.Value - TimeSpan.FromMinutes(30), w.Start);
        Assert.Equal(sun.Sunset!.Value + TimeSpan.FromMinutes(30), w.End);
    }

    [Fact]
    public void Polling_window_is_the_whole_local_day_when_not_daylight_only()
    {
        var w = SydneyDays.PollingWindows(new DateOnly(2026, 12, 3), daylightOnly: false).Single();
        Assert.Equal(Local(2026, 12, 3, 0), w.Start);
        Assert.Equal(Local(2026, 12, 4, 0), w.End);
    }

    [Fact]
    public void Local_day_is_23_hours_when_daylight_saving_starts()
    {
        // Sydney clocks go forward 02:00 → 03:00 on Sunday 4 October 2026.
        Assert.Equal(TimeSpan.FromHours(23), SydneyDays.LocalDay(new DateOnly(2026, 10, 4)).Length);
    }

    [Fact]
    public void Midnight_sun_gives_the_whole_day()
    {
        var days = new DaylightWindows(new LocationOptions { Latitude = 78.2, Longitude = 15.6 }, TimeZoneInfo.Utc);
        Assert.Equal(TimeSpan.FromHours(24), days.DaylightPeriods(new DateOnly(2026, 6, 21)).Single().Length);
        Assert.Empty(days.DaylightPeriods(new DateOnly(2026, 12, 21)));
    }
}
