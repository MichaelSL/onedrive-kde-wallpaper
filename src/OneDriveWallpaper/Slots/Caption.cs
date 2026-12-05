// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;

namespace OneDriveWallpaper.Slots;

public static class Caption
{
    public static string For(DateOnly taken, bool onThisDay) => onThisDay
        ? string.Create(CultureInfo.InvariantCulture, $"On this day · {taken.Year}")
        : taken.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
}
