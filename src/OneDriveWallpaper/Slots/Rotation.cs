// SPDX-License-Identifier: GPL-2.0-or-later
namespace OneDriveWallpaper.Slots;

public static class Rotation
{
    private const int MinutesPerDay = 1440;

    /// <summary>
    /// Whole-day intervals (≥ 1440 min) are calendar-aligned: due once the local date has advanced by
    /// <c>intervalMinutes / 1440</c> days, however many midnights passed or how long the days were (DST).
    /// Shorter intervals are plain elapsed time.
    /// </summary>
    public static bool IsDue(DateTimeOffset shownSince, DateTimeOffset now, int intervalMinutes, TimeZoneInfo tz)
    {
        if (intervalMinutes >= MinutesPerDay)
            return LocalDate(now, tz).DayNumber - LocalDate(shownSince, tz).DayNumber >= intervalMinutes / MinutesPerDay;
        return now - shownSince >= TimeSpan.FromMinutes(intervalMinutes);
    }

    internal static DateOnly LocalDate(DateTimeOffset t, TimeZoneInfo tz) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, tz).DateTime);
}
