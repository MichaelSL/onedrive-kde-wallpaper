// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Index;
using OneDriveWallpaper.Picking;
using OneDriveWallpaper.Tests.Fakes;
using Xunit;

namespace OneDriveWallpaper.Tests;

public sealed class PickerTests
{
    private static readonly DateOnly Today = new(2026, 12, 5);
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset StartOfToday = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlySet<long> NoBusy = new HashSet<long>();
    private static readonly EligibilityRules Rules = new(false, [], 0, OrientationFilter.Any);

    private static IndexStore NewStore(params DateOnly[] dates)
    {
        var s = IndexStore.OpenInMemory();
        s.SetRoot("root");
        s.UpsertFolder("root", "Pictures", null);
        for (var i = 0; i < dates.Length; i++)
            s.UpsertItem(new DriveItemRecord($"i{i + 1}", "root", $"p{i + 1}.jpg", $"h{i + 1}", "image/jpeg", 4000, 3000,
                dates[i], Now, true, 1));
        s.RebuildPaths();
        return s;
    }

    private static IndexStore Plain(int n) => NewStore(Enumerable.Repeat(new DateOnly(2020, 6, 1), n).ToArray());

    [Fact]
    public void Returns_null_when_nothing_eligible()
    {
        using var s = NewStore();
        Assert.Null(new Picker(s, new FixedRandom()).Pick(Rules, 0, Today, Now, StartOfToday, NoBusy));
        using var s2 = Plain(2);
        Assert.Null(new Picker(s2, new FixedRandom()).Pick(Rules with { RequireCameraInfo = true, MinLongEdgePx = 99999 },
            0, Today, Now, StartOfToday, NoBusy));
    }

    [Fact]
    public void Random_pick_avoids_busy()
    {
        using var s = Plain(3);
        var busy = new HashSet<long> { 1, 2 };
        var r = new Picker(s, new FixedRandom()).Pick(Rules, 0, Today, Now, StartOfToday, busy);
        Assert.Equal(new PickResult(3, false), r);
        Assert.Null(new Picker(s, new FixedRandom()).Pick(Rules, 0, Today, Now, StartOfToday, new HashSet<long> { 1, 2, 3 }));
    }

    [Fact]
    public void Shuffle_bag_no_repeat_until_80_percent()
    {
        using var s = Plain(10);
        var picker = new Picker(s, new FixedRandom());
        var seen = new HashSet<long>();
        for (var i = 0; i < 8; i++)
        {
            var r = picker.Pick(Rules, 0, Today, Now, StartOfToday, NoBusy)!;
            Assert.True(seen.Add(r.PhotoId));
            s.RecordShown(r.PhotoId, "slot", Now.AddMinutes(-100 + i));
            Assert.Equal(0, s.GetEpoch());
        }
        var ninth = picker.Pick(Rules, 0, Today, Now, StartOfToday, NoBusy);
        Assert.NotNull(ninth);
        Assert.Equal(1, s.GetEpoch());
    }

    [Fact]
    public void On_this_day_prefers_same_month_day_prior_year()
    {
        using var s = NewStore(new DateOnly(2020, 6, 1), new DateOnly(2019, 12, 5), new DateOnly(2019, 12, 6));
        var r = new Picker(s, new FixedRandom(0.0)).Pick(Rules, 1.0, Today, Now, StartOfToday, NoBusy);
        Assert.Equal(new PickResult(2, true), r);
    }

    [Fact]
    public void On_this_day_falls_back_to_iso_week_then_random()
    {
        // 2026-12-05 is ISO week 49; 2019-12-06 is week 49 of 2019.
        using var s = NewStore(new DateOnly(2020, 6, 1), new DateOnly(2019, 12, 6), new DateOnly(2019, 1, 1));
        var r = new Picker(s, new FixedRandom(0.0)).Pick(Rules, 1.0, Today, Now, StartOfToday, NoBusy);
        Assert.Equal(new PickResult(2, true), r);

        using var s2 = NewStore(new DateOnly(2020, 6, 1), new DateOnly(2019, 1, 1));
        var r2 = new Picker(s2, new FixedRandom(0.0)).Pick(Rules, 1.0, Today, Now, StartOfToday, NoBusy);
        Assert.False(r2!.IsOnThisDay);
    }

    [Fact]
    public void On_this_day_skips_photos_shown_in_last_30_days()
    {
        using var s = NewStore(new DateOnly(2019, 12, 5), new DateOnly(2018, 12, 5));
        // Non-UTC offset: 20 days ago, expressed at +10:00.
        s.RecordShown(1, "slot", Now.AddDays(-20).ToOffset(TimeSpan.FromHours(10)));
        var r = new Picker(s, new FixedRandom(0.0)).Pick(Rules, 1.0, Today, Now, StartOfToday, NoBusy);
        Assert.Equal(new PickResult(2, true), r);

        // Older than 30 days is fine again.
        using var s2 = NewStore(new DateOnly(2019, 12, 5));
        s2.RecordShown(1, "slot", Now.AddDays(-31).ToOffset(TimeSpan.FromHours(-8)));
        Assert.Equal(new PickResult(1, true), new Picker(s2, new FixedRandom(0.0)).Pick(Rules, 1.0, Today, Now, StartOfToday, NoBusy));

        // Busy also skipped.
        Assert.Null(new Picker(s2, new FixedRandom(0.0)).Pick(Rules, 1.0, Today, Now, StartOfToday, new HashSet<long> { 1 }));
    }

    [Fact]
    public void On_this_day_ignores_current_year()
    {
        using var s = NewStore(new DateOnly(2026, 12, 5));
        var r = new Picker(s, new FixedRandom(0.0)).Pick(Rules, 1.0, Today, Now, StartOfToday, NoBusy);
        Assert.Equal(new PickResult(1, false), r);
    }

    [Fact]
    public void Feb29_photo_eligible_on_Feb28_non_leap()
    {
        using var s = NewStore(new DateOnly(2020, 6, 1), new DateOnly(2016, 2, 29));
        var feb28 = new DateOnly(2027, 2, 28);
        var r = new Picker(s, new FixedRandom(0.0)).Pick(Rules, 1.0, feb28, Now, StartOfToday, NoBusy);
        Assert.Equal(new PickResult(2, true), r);

        // Leap year: Feb 28 does not match Feb 29 photos by month/day.
        using var s2 = NewStore(new DateOnly(2016, 2, 29), new DateOnly(2016, 2, 28));
        var r2 = new Picker(s2, new FixedRandom(0.0)).Pick(Rules, 1.0, new DateOnly(2028, 2, 28), Now, StartOfToday, NoBusy);
        Assert.Equal(new PickResult(2, true), r2);
    }

    [Fact]
    public void Shown_since_compares_instants_across_offsets()
    {
        using var s = Plain(2);
        s.RecordShown(1, "a", new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.FromHours(10))); // 2026-12-04T23:00Z
        s.RecordShown(2, "a", new DateTimeOffset(2026, 12, 5, 1, 0, 0, TimeSpan.FromHours(-5))); // 2026-12-05T06:00Z
        Assert.Equal(new HashSet<long> { 2 }, s.GetShownSince(StartOfToday));
        Assert.Equal(new HashSet<long> { 1, 2 }, s.GetShownSince(StartOfToday.AddHours(-2)));
    }

    [Fact]
    public void On_this_day_iso_week_across_year_boundary()
    {
        // 2027-01-04 is in ISO week 1 of 2027; 2019-12-30 is in ISO week 1 of 2020.
        using var s = NewStore(new DateOnly(2019, 6, 1), new DateOnly(2019, 12, 30));
        var r = new Picker(s, new FixedRandom(0.0)).Pick(Rules, 1.0, new DateOnly(2027, 1, 4), Now, StartOfToday, NoBusy);
        Assert.Equal(new PickResult(2, true), r);
    }

    [Fact]
    public void On_this_day_on_leap_day_matches_only_feb29()
    {
        using var s = NewStore(new DateOnly(2016, 2, 28), new DateOnly(2016, 2, 29));
        var r = new Picker(s, new FixedRandom(0.0)).Pick(Rules, 1.0, new DateOnly(2028, 2, 29), Now, StartOfToday, NoBusy);
        Assert.Equal(new PickResult(2, true), r);
    }

    [Fact]
    public void Non_leap_feb28_pool_includes_both_feb28_and_feb29()
    {
        using var s = NewStore(new DateOnly(2016, 2, 28), new DateOnly(2016, 2, 29));
        var feb28 = new DateOnly(2027, 2, 28);
        Assert.Equal(new PickResult(1, true), new Picker(s, new FixedRandom(0.0, 0)).Pick(Rules, 1.0, feb28, Now, StartOfToday, NoBusy));
        Assert.Equal(new PickResult(2, true), new Picker(s, new FixedRandom(0.0, 1)).Pick(Rules, 1.0, feb28, Now, StartOfToday, NoBusy));
    }

    [Fact]
    public void Refill_after_epoch_increment_excludes_photos_shown_today()
    {
        using var s = Plain(10);
        for (var id = 1; id <= 10; id++)
            s.RecordShown(id, "slot", id == 1 ? Now.AddHours(-1) : Now.AddDays(-1));
        var r = new Picker(s, new FixedRandom()).Pick(Rules, 0, Today, Now, StartOfToday, NoBusy);
        Assert.Equal(1, s.GetEpoch());
        Assert.Equal(new PickResult(2, false), r);
    }
}
