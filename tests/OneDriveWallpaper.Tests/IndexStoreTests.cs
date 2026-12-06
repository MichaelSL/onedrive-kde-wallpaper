// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Index;
using System.Diagnostics;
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

    [Fact]
    public void RebuildPaths_scales_linearly()
    {
        using var s = NewStore();
        using (var batch = s.BeginBatch())
        {
            for (var f = 0; f < 26; f++)
            {
                s.UpsertFolder($"top{f}", $"T{f}", "root");
                for (var k = 0; k < 1000; k++) s.UpsertFolder($"f{f}-{k}", $"S{k}", $"top{f}");
            }
            for (var n = 0; n < 50_000; n++)
                s.UpsertItem(Item($"i{n}", $"f{n % 26}-{n % 1000}", $"p{n}.jpg", hash: $"h{n}"));
            batch.Commit();
        }
        var sw = Stopwatch.StartNew();
        s.RebuildPaths();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"RebuildPaths took {sw.Elapsed}");
        Assert.Equal((50_000, 0), s.GetCounts());
    }

    [Fact]
    public void Batch_of_20k_upserts_is_fast()
    {
        using var s = NewStore();
        var sw = Stopwatch.StartNew();
        using (var batch = s.BeginBatch())
        {
            for (var n = 0; n < 20_000; n++) s.UpsertItem(Item($"i{n}", "root", $"p{n}.jpg", hash: $"h{n}"));
            batch.Commit();
        }
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"batch took {sw.Elapsed}");
        s.RebuildPaths();
        Assert.Equal(20_000, s.GetCandidates().Count);
    }

    [Fact]
    public void Batch_disposed_without_commit_writes_nothing()
    {
        using var s = NewStore();
        using (s.BeginBatch())
        {
            s.UpsertFolder("x", "X", "root");
            s.UpsertItem(Item("i1", "x"));
        }
        s.RebuildPaths();
        Assert.Empty(s.GetCandidates());
        s.UpsertItem(Item("i2", "root", hash: "h2")); // store still usable after rollback
        s.RebuildPaths();
        Assert.Single(s.GetCandidates());
    }

    [Fact]
    public void Empty_hash_is_rejected()
    {
        using var s = NewStore();
        Assert.Throws<ArgumentException>(() => s.UpsertItem(Item("i1", "root", hash: " ")));
    }

    [Fact]
    public void Batch_used_from_other_thread_throws_and_store_stays_usable()
    {
        using var s = NewStore();
        var batch = s.BeginBatch();
        s.UpsertFolder("x", "X", "root");
        Exception? onOther = null;
        var t = new Thread(() =>
        {
            try { batch.Dispose(); } catch (Exception e) { onOther = e; }
        });
        t.Start();
        t.Join();
        Assert.IsType<InvalidOperationException>(onOther);
        Exception? commitOther = null;
        t = new Thread(() =>
        {
            try { batch.Commit(); } catch (Exception e) { commitOther = e; }
        });
        t.Start();
        t.Join();
        Assert.IsType<InvalidOperationException>(commitOther);

        batch.Commit();
        batch.Dispose();

        Exception? failure = null;
        t = new Thread(() =>
        {
            try { s.UpsertItem(Item("i1", "x")); s.RebuildPaths(); Assert.Single(s.GetCandidates()); }
            catch (Exception e) { failure = e; }
        });
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(5)), "store deadlocked");
        Assert.Null(failure);
    }

    [Fact]
    public void Calls_after_commit_before_dispose_run_normally()
    {
        using var s = NewStore();
        using var batch = s.BeginBatch();
        s.UpsertFolder("x", "X", "root");
        batch.Commit();
        s.UpsertItem(Item("i1", "x"));
        s.RebuildPaths();
        Assert.Single(s.GetCandidates());
        Assert.Throws<InvalidOperationException>(batch.Commit);
    }

    [Fact]
    public void Invalid_path_dates_fall_back_to_created_at()
    {
        using var s = NewStore();
        foreach (var (y, m, d) in new[] { ("2016", "13", "45"), ("2015", "02", "29"), ("0000", "01", "01") })
        {
            s.UpsertFolder("y" + y + m, y, "root");
            s.UpsertFolder("m" + y + m, m, "y" + y + m);
            s.UpsertFolder("d" + y + m, d, "m" + y + m);
            s.UpsertItem(Item("i" + y + m, "d" + y + m, hash: "h" + y + m));
        }
        s.RebuildPaths();
        var c = s.GetCandidates();
        Assert.Equal(3, c.Count);
        Assert.All(c, x => Assert.Equal(new DateOnly(2020, 5, 6), x.TakenDate));
    }

    [Fact]
    public void Migration_tolerates_reset_user_version_when_column_exists()
    {
        var dir = Path.Combine(Path.GetTempPath(), "odw-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = Path.Combine(dir, "index.db");
        try
        {
            using (var s = new IndexStore(db))
                s.SaveSlot(new SlotRow("a", 1440, 320, 240, 7, false, null, null, DateTimeOffset.UnixEpoch) with { Provisional = true });
            // E.g. a crash between the ALTER and the user_version write of an earlier, non-transactional migration.
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "PRAGMA user_version = 1";
                cmd.ExecuteNonQuery();
            }

            using (var s = new IndexStore(db))
                Assert.True(s.GetSlot("a")!.Provisional);

            using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "PRAGMA user_version";
                Assert.Equal((long)IndexStore.SchemaVersion, cmd.ExecuteScalar());
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Version_1_database_is_migrated_and_keeps_slots()
    {
        var dir = Path.Combine(Path.GetTempPath(), "odw-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = Path.Combine(dir, "index.db");
        try
        {
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE slots(
                        id TEXT PRIMARY KEY, interval_min INTEGER, width INTEGER, height INTEGER, current_photo INTEGER,
                        current_on_this_day INTEGER NOT NULL DEFAULT 0, shown_since TEXT, next_photo INTEGER, last_seen TEXT);
                    INSERT INTO slots VALUES('a', 1440, 320, 240, 7, 0, '2026-12-05T11:00:00.0000000Z', NULL, '2026-12-05T11:00:00.0000000Z');
                    PRAGMA user_version = 1;
                    """;
                cmd.ExecuteNonQuery();
            }

            using (var s = new IndexStore(db))
            {
                var row = s.GetSlot("a")!;
                Assert.Equal(7, row.CurrentPhoto);
                Assert.False(row.Provisional);
                s.SaveSlot(row with { Provisional = true });
            }

            using (var s = new IndexStore(db)) // reopening an already-migrated database is a no-op
                Assert.True(s.GetSlot("a")!.Provisional);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Generation_changes_on_every_candidate_affecting_write()
    {
        using var s = NewStore();
        var g = s.Generation;
        void Changed(Action write)
        {
            write();
            Assert.True(s.Generation > g);
            g = s.Generation;
        }

        Changed(() => s.UpsertItem(Item("i1", "root")));
        Changed(s.RebuildPaths);
        Changed(() => s.Exclude(1));
        Changed(() => s.ResetExclusions());
        Changed(() => s.MarkDeleted("i1"));
        Changed(s.ResetIndex);
        s.SaveSlot(new SlotRow("a", 1440, 1, 1, null, false, null, null, Created));
        Assert.Equal(g, s.Generation);
    }

    [Fact]
    public void GetCandidate_returns_the_single_candidate_row()
    {
        using var s = NewStore();
        s.UpsertItem(Item("i1", "root"));
        s.UpsertItem(Item("i2", "root", "b.jpg", "h2"));
        s.RebuildPaths();
        var all = s.GetCandidates();
        var scans = s.CandidateScans;

        Assert.Equal(all[1], s.GetCandidate(all[1].PhotoId));
        Assert.Null(s.GetCandidate(999));
        s.Exclude(all[0].PhotoId);
        Assert.Null(s.GetCandidate(all[0].PhotoId));
        Assert.Equal(scans, s.CandidateScans);
    }

    [Fact]
    public void Database_and_new_directory_are_private()
    {
        var root = Path.Combine(Path.GetTempPath(), "odw-perm-" + Guid.NewGuid().ToString("N"));
        try
        {
            var db = Path.Combine(root, "data", "index.db");
            using (new IndexStore(db))
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(Path.GetDirectoryName(db)!));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(db));
            }

            File.SetUnixFileMode(db, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            using (new IndexStore(db))
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(db));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
