// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Index;
using Xunit;

namespace OneDriveWallpaper.Tests;

public sealed class IndexStoreTests
{
    private static readonly DateTimeOffset Created = new(2020, 5, 6, 7, 8, 9, TimeSpan.Zero);

    private static IndexStore NewStore()
    {
        var s = IndexStore.OpenInMemory();
        s.SetRoot("root");
        s.UpsertFolder("root", "Pictures", null);
        return s;
    }

    private static void DateFolders(IndexStore s)
    {
        s.UpsertFolder("y", "2016", "root");
        s.UpsertFolder("m", "03", "y");
        s.UpsertFolder("d", "14", "m");
    }

    private static DriveItemRecord Item(string id, string parent, string name = "a.jpg", string hash = "h1",
        DateOnly? taken = null, DateTimeOffset? created = null) =>
        new(id, parent, name, hash, "image/jpeg", 4000, 3000, taken, created ?? Created, true, 1234);

    [Fact]
    public void Duplicate_hashes_yield_one_candidate()
    {
        using var s = NewStore();
        DateFolders(s);
        s.UpsertItem(Item("i2", "d", "b.jpg"));
        s.UpsertItem(Item("i1", "d", "a.jpg"));
        s.RebuildPaths();
        var c = Assert.Single(s.GetCandidates());
        Assert.Equal("i1", c.ItemId);
        Assert.Equal("i1", s.GetItemIdForPhoto(c.PhotoId));
    }

    [Fact]
    public void Path_and_date_fallback_from_folders()
    {
        using var s = NewStore();
        DateFolders(s);
        s.UpsertItem(Item("i1", "d"));
        s.RebuildPaths();
        var c = Assert.Single(s.GetCandidates());
        Assert.Equal("2016/03/14/a.jpg", c.RelPath);
        Assert.Equal(new DateOnly(2016, 3, 14), c.TakenDate);
        Assert.Equal(4000, c.Width);
        Assert.Equal(3000, c.Height);
        Assert.True(c.HasCamera);
    }

    [Fact]
    public void Explicit_taken_date_wins_over_folder()
    {
        using var s = NewStore();
        DateFolders(s);
        s.UpsertItem(Item("i1", "d", taken: new DateOnly(2015, 1, 2)));
        s.RebuildPaths();
        Assert.Equal(new DateOnly(2015, 1, 2), Assert.Single(s.GetCandidates()).TakenDate);
    }

    [Fact]
    public void Non_dated_folder_falls_back_to_created_at()
    {
        using var s = NewStore();
        s.UpsertFolder("misc", "Misc", "root");
        s.UpsertItem(Item("i1", "misc"));
        s.RebuildPaths();
        var c = Assert.Single(s.GetCandidates());
        Assert.Equal("Misc/a.jpg", c.RelPath);
        Assert.Equal(new DateOnly(2020, 5, 6), c.TakenDate);
    }

    [Fact]
    public void Invalid_calendar_date_in_path_falls_back_to_created_at()
    {
        using var s = NewStore();
        s.UpsertFolder("y", "2016", "root");
        s.UpsertFolder("m", "13", "y");
        s.UpsertFolder("d", "45", "m");
        s.UpsertItem(Item("i1", "d"));
        s.RebuildPaths();
        Assert.Equal(new DateOnly(2020, 5, 6), Assert.Single(s.GetCandidates()).TakenDate);
    }

    [Fact]
    public void Moving_item_to_other_date_folder_updates_date()
    {
        using var s = NewStore();
        DateFolders(s);
        s.UpsertFolder("d2", "15", "m");
        s.UpsertItem(Item("i1", "d"));
        s.RebuildPaths();
        s.UpsertItem(Item("i1", "d2"));
        s.RebuildPaths();
        var c = Assert.Single(s.GetCandidates());
        Assert.Equal("2016/03/15/a.jpg", c.RelPath);
        Assert.Equal(new DateOnly(2016, 3, 15), c.TakenDate);
    }

    [Fact]
    public void Items_outside_root_are_not_candidates()
    {
        using var s = NewStore();
        s.UpsertFolder("other", "Other", null);
        s.UpsertItem(Item("i1", "other"));
        s.RebuildPaths();
        Assert.Empty(s.GetCandidates());
    }

    [Fact]
    public void Deleted_folder_hides_descendants()
    {
        using var s = NewStore();
        DateFolders(s);
        s.UpsertItem(Item("i1", "d"));
        s.RebuildPaths();
        Assert.Single(s.GetCandidates());
        s.MarkDeleted("m");
        s.RebuildPaths();
        Assert.Empty(s.GetCandidates());
    }

    [Fact]
    public void Deleted_item_is_not_a_candidate()
    {
        using var s = NewStore();
        DateFolders(s);
        s.UpsertItem(Item("i1", "d"));
        s.MarkDeleted("i1");
        s.RebuildPaths();
        Assert.Empty(s.GetCandidates());
    }

    [Fact]
    public void Deleting_representative_falls_back_to_duplicate()
    {
        using var s = NewStore();
        DateFolders(s);
        s.UpsertItem(Item("i1", "d", "a.jpg"));
        s.UpsertItem(Item("i2", "d", "b.jpg"));
        s.MarkDeleted("i1");
        s.RebuildPaths();
        Assert.Equal("i2", Assert.Single(s.GetCandidates()).ItemId);
    }

    [Fact]
    public void Children_before_parents_still_resolve()
    {
        using var s = IndexStore.OpenInMemory();
        s.SetRoot("root");
        s.UpsertItem(Item("i1", "d"));
        DateFolders(s);
        s.UpsertFolder("root", "Pictures", null);
        s.RebuildPaths();
        Assert.Equal("2016/03/14/a.jpg", Assert.Single(s.GetCandidates()).RelPath);
    }

    [Fact]
    public void Excluded_photo_not_candidate_and_reset_restores()
    {
        using var s = NewStore();
        DateFolders(s);
        s.UpsertItem(Item("i1", "d"));
        s.RebuildPaths();
        var id = Assert.Single(s.GetCandidates()).PhotoId;
        s.Exclude(id);
        Assert.Empty(s.GetCandidates());
        Assert.Equal((1, 1), s.GetCounts());
        Assert.Equal(1, s.ResetExclusions());
        Assert.Single(s.GetCandidates());
        Assert.Equal((1, 0), s.GetCounts());
    }

    [Fact]
    public void ResetIndex_keeps_exclusions()
    {
        using var s = NewStore();
        DateFolders(s);
        s.UpsertItem(Item("i1", "d"));
        s.RebuildPaths();
        s.Exclude(Assert.Single(s.GetCandidates()).PhotoId);
        s.SetDeltaLink("link");
        s.ResetIndex();
        Assert.Null(s.GetDeltaLink());
        Assert.Equal((0, 1), s.GetCounts());

        s.UpsertFolder("root", "Pictures", null);
        DateFolders(s);
        s.UpsertItem(Item("i9", "d"));
        s.RebuildPaths();
        Assert.Empty(s.GetCandidates());
        Assert.Equal((1, 1), s.GetCounts());
    }

    [Fact]
    public void Changed_hash_relinks_item_to_new_photo()
    {
        using var s = NewStore();
        DateFolders(s);
        s.UpsertItem(Item("i1", "d", hash: "h1"));
        s.RebuildPaths();
        var before = Assert.Single(s.GetCandidates()).PhotoId;
        s.UpsertItem(Item("i1", "d", hash: "h2"));
        s.RebuildPaths();
        var after = Assert.Single(s.GetCandidates()).PhotoId;
        Assert.NotEqual(before, after);
        Assert.Null(s.GetItemIdForPhoto(before));
    }

    [Fact]
    public void Root_and_delta_link_round_trip()
    {
        using var s = IndexStore.OpenInMemory();
        Assert.Null(s.GetRoot());
        Assert.Null(s.GetDeltaLink());
        s.SetRoot("r");
        s.SetDeltaLink("x");
        Assert.Equal("r", s.GetRoot());
        Assert.Equal("x", s.GetDeltaLink());
        s.SetDeltaLink(null);
        Assert.Null(s.GetDeltaLink());
    }

    [Fact]
    public void Reopen_file_db_preserves_data()
    {
        var dir = Path.Combine(Path.GetTempPath(), "odw-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "index.db");
        try
        {
            using (var s = new IndexStore(path))
            {
                s.SetRoot("root");
                s.UpsertFolder("root", "Pictures", null);
                DateFolders(s);
                s.UpsertItem(Item("i1", "d"));
                s.RebuildPaths();
                s.SetDeltaLink("dl");
            }
            using (var s = new IndexStore(path))
            {
                Assert.Equal("root", s.GetRoot());
                Assert.Equal("dl", s.GetDeltaLink());
                var c = Assert.Single(s.GetCandidates());
                Assert.Equal("2016/03/14/a.jpg", c.RelPath);
                Assert.Equal(new DateOnly(2016, 3, 14), c.TakenDate);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
