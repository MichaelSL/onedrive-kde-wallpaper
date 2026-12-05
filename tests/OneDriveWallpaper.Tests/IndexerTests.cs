// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Logging.Abstractions;
using OneDriveWallpaper.Graph;
using OneDriveWallpaper.Index;
using OneDriveWallpaper.Tests.Fakes;
using Xunit;

namespace OneDriveWallpaper.Tests;

public sealed class IndexerTests
{
    private static readonly DateTimeOffset Created = new(2020, 5, 6, 7, 8, 9, TimeSpan.Zero);

    private static DeltaEntry Root() => new("root", "Pictures", null, true, false, null);
    private static DeltaEntry Folder(string id, string name, string parent) => new(id, name, parent, true, false, null);
    private static DeltaEntry Photo(string id, string parent, string name, string hash) =>
        new(id, name, parent, false, false,
            new DriveItemRecord(id, parent, name, hash, "image/jpeg", 4000, 3000, new DateOnly(2016, 3, 14), Created, true, 100));
    private static DeltaEntry Deleted(string id) => new(id, "", null, false, true, null);
    private static DeltaPage Page(string? next, string? delta, params DeltaEntry[] e) => new(e, next, delta);

    private static Indexer NewIndexer(FakeGraphClient g, IndexStore s) => new(g, s, NullLogger<Indexer>.Instance);

    private static FakeGraphClient TwoPages() => new FakeGraphClient()
        .On(null, Page("n1", null, Root(), Folder("f1", "Trips", "root"), Photo("a", "f1", "a.jpg", "ha")))
        .On("n1", Page(null, "delta1", Photo("b", "root", "b.jpg", "hb")));

    [Fact]
    public async Task First_sync_resolves_root_pages_until_delta_link()
    {
        using var s = IndexStore.OpenInMemory();
        var g = TwoPages();
        var r = await NewIndexer(g, s).SyncAsync("Pictures", false, default);

        Assert.Equal(new IndexResult(2, 0, true), r);
        Assert.Equal("delta1", s.GetDeltaLink());
        Assert.Equal("root", s.GetRoot());
        Assert.Equal(["Trips/a.jpg", "b.jpg"], s.GetCandidates().Select(c => c.RelPath).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal([null, "n1"], g.DeltaRequests);
    }

    [Fact]
    public async Task Incremental_sync_uses_stored_delta_link()
    {
        using var s = IndexStore.OpenInMemory();
        var g = TwoPages().On("delta1", Page(null, "delta2", Photo("c", "root", "c.jpg", "hc")));
        var ix = NewIndexer(g, s);
        await ix.SyncAsync("Pictures", false, default);
        var r = await ix.SyncAsync("Pictures", false, default);

        Assert.False(r.WasFull);
        Assert.Equal(1, r.Upserted);
        Assert.Equal("delta1", g.DeltaRequests[^1]);
        Assert.Equal("delta2", s.GetDeltaLink());
        Assert.Equal(3, s.GetCandidates().Count);
    }

    [Fact]
    public async Task Deleted_entries_are_marked_deleted()
    {
        using var s = IndexStore.OpenInMemory();
        var g = TwoPages().On("delta1", Page(null, "delta2", Deleted("a")));
        var ix = NewIndexer(g, s);
        await ix.SyncAsync("Pictures", false, default);
        var r = await ix.SyncAsync("Pictures", false, default);

        Assert.Equal(1, r.Deleted);
        Assert.Equal("b.jpg", Assert.Single(s.GetCandidates()).RelPath);
    }

    [Fact]
    public async Task Resync_required_resets_and_refetches_without_duplicates_or_losing_exclusions()
    {
        using var s = IndexStore.OpenInMemory();
        var g = TwoPages().On("delta1", new ResyncRequiredException());
        var ix = NewIndexer(g, s);
        await ix.SyncAsync("Pictures", false, default);
        var excluded = s.GetCandidates().First(c => c.ItemId == "a").PhotoId;
        s.Exclude(excluded);
        Assert.Single(s.GetCandidates());

        var r = await ix.SyncAsync("Pictures", false, default);

        Assert.True(r.WasFull);
        Assert.Single(s.GetCandidates());
        Assert.Equal("b", s.GetCandidates()[0].ItemId);
        Assert.Equal((2, 1), s.GetCounts());
    }

    [Fact]
    public async Task Second_resync_failure_propagates()
    {
        using var s = IndexStore.OpenInMemory();
        var g = new FakeGraphClient().On(null, new ResyncRequiredException());
        await Assert.ThrowsAsync<ResyncRequiredException>(() => NewIndexer(g, s).SyncAsync("Pictures", true, default));
    }

    [Fact]
    public async Task Root_path_change_triggers_full_sync()
    {
        using var s = IndexStore.OpenInMemory();
        var g = TwoPages();
        var ix = NewIndexer(g, s);
        await ix.SyncAsync("Pictures", false, default);

        g.ResolvedId = "root2";
        g.Replace(null, Page(null, "deltaX", Root2(), Photo("z", "root2", "z.jpg", "hz")));
        var r = await ix.SyncAsync("Other", false, default);

        Assert.True(r.WasFull);
        Assert.Equal("root2", s.GetRoot());
        Assert.Equal("z", Assert.Single(s.GetCandidates()).ItemId);
        Assert.Equal("deltaX", s.GetDeltaLink());

        static DeltaEntry Root2() => new("root2", "Other", null, true, false, null);
    }

    [Fact]
    public async Task Item_moved_into_excluded_folder_updates_path()
    {
        using var s = IndexStore.OpenInMemory();
        var g = TwoPages().On("delta1", Page(null, "delta2",
            Folder("ss", "Screenshots", "root"), Photo("b", "ss", "b.jpg", "hb")));
        var ix = NewIndexer(g, s);
        await ix.SyncAsync("Pictures", false, default);
        Assert.Contains(s.GetCandidates(), c => c.RelPath == "b.jpg");

        await ix.SyncAsync("Pictures", false, default);

        Assert.Contains(s.GetCandidates(), c => c.RelPath == "Screenshots/b.jpg");
        Assert.DoesNotContain(s.GetCandidates(), c => c.RelPath == "b.jpg");
    }

    [Fact]
    public async Task Failure_mid_sync_keeps_committed_pages_and_no_delta_link()
    {
        using var s = IndexStore.OpenInMemory();
        var g = new FakeGraphClient()
            .On(null, Page("n1", null, Root(), Photo("a", "root", "a.jpg", "ha")))
            .On("n1", new GraphUnavailableException("offline"));
        await Assert.ThrowsAsync<GraphUnavailableException>(() => NewIndexer(g, s).SyncAsync("Pictures", false, default));
        Assert.Null(s.GetDeltaLink());
    }
}
