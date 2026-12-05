// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Slots;
using Xunit;

namespace OneDriveWallpaper.Tests;

public sealed class RotationTests
{
    private const int Daily = 1440;
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    /// <summary>A Berlin wall-clock time as an instant.</summary>
    private static DateTimeOffset Local(int y, int mo, int d, int h, int mi)
    {
        var wall = new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, Berlin.GetUtcOffset(wall));
    }

    [Fact]
    public void Daily_rotates_after_local_midnight_not_24h()
    {
        var shown = Local(2026, 12, 5, 23, 50);
        Assert.False(Rotation.IsDue(shown, Local(2026, 12, 5, 23, 59), Daily, Berlin));
        Assert.True(Rotation.IsDue(shown, Local(2026, 12, 6, 0, 1), Daily, Berlin));
    }

    [Fact]
    public void Daily_not_due_same_day()
    {
        Assert.False(Rotation.IsDue(Local(2026, 12, 5, 0, 5), Local(2026, 12, 5, 23, 55), Daily, Berlin));
        // Midnight UTC is 01:00 in Berlin: still the same local day.
        Assert.False(Rotation.IsDue(Local(2026, 12, 5, 0, 30), Local(2026, 12, 5, 23, 30), Daily, Berlin));
    }

    [Fact]
    public void Asleep_three_midnights_rotates_once()
    {
        var shown = Local(2026, 12, 1, 10, 0);
        var wake = Local(2026, 12, 4, 8, 0);
        Assert.True(Rotation.IsDue(shown, wake, Daily, Berlin));

        // After the rotation shownSince = wake; the rest of that day is not due again.
        Assert.False(Rotation.IsDue(wake, wake.AddMinutes(1), Daily, Berlin));
        Assert.False(Rotation.IsDue(wake, Local(2026, 12, 4, 23, 59), Daily, Berlin));
        Assert.True(Rotation.IsDue(wake, Local(2026, 12, 5, 0, 0), Daily, Berlin));
    }

    [Fact]
    public void Dst_change_day_still_one_rotation()
    {
        // Autumn: 25 Oct 2026 is 25 hours long. 25 h after a 00:30 rotation is still the same local day.
        var autumn = Local(2026, 10, 25, 0, 30);
        Assert.True(Rotation.IsDue(Local(2026, 10, 24, 12, 0), autumn, Daily, Berlin));
        var lateSameDay = Local(2026, 10, 25, 23, 30);
        Assert.True(lateSameDay - autumn >= TimeSpan.FromHours(24));
        Assert.False(Rotation.IsDue(autumn, lateSameDay, Daily, Berlin));
        Assert.True(Rotation.IsDue(autumn, Local(2026, 10, 26, 0, 1), Daily, Berlin));

        // Spring: 29 Mar 2026 is 23 hours long; the next local midnight is due although < 24 h have passed.
        var spring = Local(2026, 3, 29, 0, 30);
        var nextMidnight = Local(2026, 3, 30, 0, 1);
        Assert.True(nextMidnight - spring < TimeSpan.FromHours(24));
        Assert.False(Rotation.IsDue(spring, Local(2026, 3, 29, 23, 59), Daily, Berlin));
        Assert.True(Rotation.IsDue(spring, nextMidnight, Daily, Berlin));
    }

    [Fact]
    public void Multi_day_interval_counts_local_dates()
    {
        var shown = Local(2026, 12, 5, 23, 0);
        Assert.False(Rotation.IsDue(shown, Local(2026, 12, 6, 12, 0), 2 * Daily, Berlin));
        Assert.True(Rotation.IsDue(shown, Local(2026, 12, 7, 0, 1), 2 * Daily, Berlin));
    }

    [Fact]
    public void Short_interval_elapsed()
    {
        var shown = Local(2026, 12, 5, 23, 30);
        Assert.False(Rotation.IsDue(shown, shown.AddMinutes(59), 60, Berlin));
        Assert.True(Rotation.IsDue(shown, shown.AddMinutes(60), 60, Berlin));
    }

    [Fact]
    public void Caption_formats_taken_date_with_invariant_culture() =>
        Assert.Equal("14 March 2016", Caption.For(new DateOnly(2016, 3, 14), false));

    [Fact]
    public void Caption_on_this_day_shows_year() =>
        Assert.Equal("On this day · 2016", Caption.For(new DateOnly(2016, 3, 14), true));
}
