// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Time.Testing;
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Graph;
using OneDriveWallpaper.Images;
using OneDriveWallpaper.Index;
using OneDriveWallpaper.Picking;
using OneDriveWallpaper.Slots;
using OneDriveWallpaper.Tests.Fakes;
using SkiaSharp;
using Xunit;

namespace OneDriveWallpaper.Tests;

public sealed class SlotServiceTests : IDisposable
{
    private const int W = 320, H = 240, Daily = 1440;
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly byte[] Thumb = MakeImage(640, 480);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "odw-slot-" + Guid.NewGuid().ToString("N"));
    private readonly FakeGraphClient _graph = new();
    // 12:00 in Berlin.
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 11, 0, 0, TimeSpan.Zero));
    private AppConfig _config = new();
    private readonly List<IndexStore> _stores = [];

    public void Dispose()
    {
        foreach (var s in _stores) s.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string CacheDir => Path.Combine(_root, "cache");

    private static byte[] MakeImage(int w, int h)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(SKColors.CornflowerBlue);
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(SKEncodedImageFormat.Jpeg, 80).ToArray();
    }

    private IndexStore NewStore(string? path = null)
    {
        var s = path is null ? IndexStore.OpenInMemory() : new IndexStore(path);
        _stores.Add(s);
        return s;
    }

    /// <summary>Adds n photos (photo id k = item "i{k}") with thumbnails available from the fake Graph.</summary>
    private void Seed(IndexStore store, int n)
    {
        store.SetRoot("root");
        store.UpsertFolder("root", "Pictures", null);
        for (var k = 1; k <= n; k++)
        {
            store.UpsertItem(new DriveItemRecord($"i{k}", "root", $"p{k}.jpg", $"h{k}", "image/jpeg", 4000, 3000,
                new DateOnly(2016, 3, 14), new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), true, 1000));
            _graph.Thumbnails[$"i{k}"] = Thumb;
        }
        store.RebuildPaths();
    }

    private sealed record Harness(IndexStore Store, ImageCache Cache, ImageFetcher Fetcher, SlotService Svc);

    private Harness New(IndexStore store, long cap = 100_000_000, IRandomSource? rng = null)
    {
        var cache = new ImageCache(CacheDir, store, cap, _time);
        var fetcher = new ImageFetcher(_graph, store, cache);
        var svc = new SlotService(store, new Picker(store, rng ?? new FixedRandom()), fetcher, cache, () => _config, _time, Berlin);
        return new Harness(store, cache, fetcher, svc);
    }

    private static Task<SlotView> Current(Harness h, string slot, int interval = Daily) =>
        h.Svc.GetCurrentAsync(slot, W, H, interval, CancellationToken.None);

    [Fact]
    public async Task Empty_index_returns_indexing_or_no_photos_without_throwing()
    {
        var h = New(NewStore());
        var indexing = true;
        h.Svc.IsIndexing = () => indexing;

        Assert.Equal(new SlotView(null, null, null, false, null, "indexing"), await Current(h, "a"));
        indexing = false;
        Assert.Equal(new SlotView(null, null, null, false, null, "no_photos"), await Current(h, "a"));

        Assert.Equal("no_photos", (await h.Svc.NextAsync("a", CancellationToken.None)).State);
        await h.Svc.NextAllAsync(CancellationToken.None);
        await h.Svc.ExcludeAsync(42, CancellationToken.None);
        await h.Svc.PendingPrefetch;
        Assert.Null(h.Store.GetSlot("a")!.CurrentPhoto);
    }

    [Fact]
    public async Task Current_view_has_rendition_url_date_and_caption()
    {
        var store = NewStore();
        Seed(store, 1);
        var h = New(store);

        var v = await Current(h, "a");

        Assert.Equal(new SlotView(1, "/image/1?w=320&h=240", "2016-03-14", false, "14 March 2016", "ok"), v);
    }

    [Fact]
    public async Task Slot_with_nothing_else_takes_another_slots_queued_next_photo()
    {
        // Found in CI: with 2 photos, once slot a has photo 2 queued as its next, slot b used to get nothing.
        var store = NewStore();
        Seed(store, 2);
        var h = New(store);
        var a = await Current(h, "a");
        await h.Svc.PendingPrefetch;
        var aRow = store.GetSlot("a")!;
        Assert.NotNull(aRow.NextPhoto);
        Assert.NotEqual(a.PhotoId, aRow.NextPhoto);

        var b = await Current(h, "b");

        Assert.Equal(aRow.NextPhoto, b.PhotoId); // queued photos are a soft reservation; current photos are hard
        Assert.Equal(a.PhotoId, (await Current(h, "a")).PhotoId);
    }

    [Theory]
    [InlineData(2)] // the shuffle bag resets every day, so only the busy set keeps the slots apart
    [InlineData(4)]
    public async Task Two_slots_never_show_same_photo(int photos)
    {
        var store = NewStore();
        Seed(store, photos);
        var h = New(store, rng: new FixedRandom(0.99, 0, 1, 2, 0, 3, 1, 0, 2, 1, 0, 3, 0, 2, 1));

        for (var day = 0; day < 8; day++)
        {
            // Alternate which screen polls first after midnight.
            var (first, second) = day % 3 == 1 ? ("b", "a") : ("a", "b");
            var x = await Current(h, first);
            var y = await Current(h, second);
            var (a, b) = first == "a" ? (x, y) : (y, x);
            Assert.NotNull(a.PhotoId);
            Assert.NotNull(b.PhotoId);
            Assert.NotEqual(a.PhotoId, b.PhotoId);
            if (day % 2 == 0) await h.Svc.PendingPrefetch;
            _time.Advance(TimeSpan.FromDays(1));
        }
        await h.Svc.PendingPrefetch;
        var slots = store.GetSlots();
        Assert.NotEqual(slots[0].CurrentPhoto, slots[1].CurrentPhoto);
    }

    [Fact]
    public async Task Concurrent_polls_rotate_each_slot_once()
    {
        var store = NewStore();
        Seed(store, 6);
        var h = New(store);

        var views = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => Current(h, i % 2 == 0 ? "a" : "b"))));
        await h.Svc.PendingPrefetch;

        Assert.Single(views.Where(v => v.PhotoId == store.GetSlot("a")!.CurrentPhoto).Select(v => v.PhotoId).Distinct());
        Assert.Equal(10, views.Count(v => v.PhotoId == store.GetSlot("a")!.CurrentPhoto));
        Assert.Equal(10, views.Count(v => v.PhotoId == store.GetSlot("b")!.CurrentPhoto));
        Assert.NotEqual(store.GetSlot("a")!.CurrentPhoto, store.GetSlot("b")!.CurrentPhoto);
        Assert.Equal(2, store.GetShownSince(DateTimeOffset.MinValue).Count);
    }

    [Fact]
    public async Task Current_persists_across_service_restart()
    {
        Directory.CreateDirectory(_root);
        var db = Path.Combine(_root, "index.db");
        var store1 = NewStore(db);
        Seed(store1, 5);
        var h1 = New(store1);
        var first = await Current(h1, "a");
        await h1.Svc.PendingPrefetch;
        var shownSince = store1.GetSlot("a")!.ShownSince;
        store1.Dispose();
        _stores.Remove(store1);

        _time.Advance(TimeSpan.FromHours(6)); // 18:00, same local day
        var h2 = New(NewStore(db), rng: new FixedRandom(0.99, 3, 3, 3));
        var again = await Current(h2, "a");

        Assert.Equal(first.PhotoId, again.PhotoId);
        Assert.Equal(first.ImageUrl, again.ImageUrl);
        Assert.Equal(shownSince, h2.Store.GetSlot("a")!.ShownSince);
        Assert.Single(h2.Store.GetShownSince(DateTimeOffset.MinValue));
    }

    [Fact]
    public async Task Exclude_rotates_slots_showing_it()
    {
        var store = NewStore();
        Seed(store, 5);
        var h = New(store);
        var a = await Current(h, "a");
        var b = await Current(h, "b");
        await h.Svc.PendingPrefetch;

        await h.Svc.ExcludeAsync(a.PhotoId!.Value, CancellationToken.None);

        var a2 = await Current(h, "a");
        Assert.NotNull(a2.PhotoId);
        Assert.NotEqual(a.PhotoId, a2.PhotoId);
        Assert.NotEqual(b.PhotoId, a2.PhotoId);
        Assert.Equal(b.PhotoId, (await Current(h, "b")).PhotoId);
        Assert.DoesNotContain(store.GetCandidates(), c => c.PhotoId == a.PhotoId);

        await h.Svc.PendingPrefetch;
        Assert.Equal(1, h.Svc.ResetExclusions());
    }

    [Fact]
    public async Task Deleted_current_photo_rotates_on_next_poll()
    {
        var store = NewStore();
        Seed(store, 4);
        var h = New(store);
        var first = (await Current(h, "a")).PhotoId!.Value;
        await h.Svc.PendingPrefetch;

        store.MarkDeleted(store.GetItemIdForPhoto(first)!);
        store.RebuildPaths();

        // Same local day, not due: the poll still rotates because the current photo is gone.
        _time.Advance(TimeSpan.FromMinutes(1));
        var next = await Current(h, "a");
        Assert.NotNull(next.PhotoId);
        Assert.NotEqual(first, next.PhotoId);

        for (var day = 0; day < 6; day++)
        {
            await h.Svc.PendingPrefetch;
            _time.Advance(TimeSpan.FromDays(1));
            Assert.NotEqual(first, (await Current(h, "a")).PhotoId);
            Assert.NotEqual(first, store.GetSlot("a")!.NextPhoto);
        }
    }

    [Fact]
    public async Task Moved_to_excluded_path_rotates_on_next_poll()
    {
        var store = NewStore();
        Seed(store, 3);
        var h = New(store);
        var first = (await Current(h, "a")).PhotoId!.Value;
        await h.Svc.PendingPrefetch;

        store.UpsertFolder("shots", "Screenshots", "root");
        var itemId = store.GetItemIdForPhoto(first)!;
        store.UpsertItem(new DriveItemRecord(itemId, "shots", $"p{first}.jpg", $"h{first}", "image/jpeg", 4000, 3000,
            new DateOnly(2016, 3, 14), new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), true, 1000));
        store.RebuildPaths();

        Assert.NotEqual(first, (await Current(h, "a")).PhotoId);
    }

    [Fact]
    public async Task Cached_image_still_served_after_delete_until_rotation()
    {
        var store = NewStore();
        Seed(store, 6);
        var h = New(store, cap: 1); // everything unpinned is evicted on every rotation
        var p = (await Current(h, "a")).PhotoId!.Value;
        await h.Svc.PendingPrefetch;
        await Current(h, "b");
        await h.Svc.PendingPrefetch;

        store.MarkDeleted(store.GetItemIdForPhoto(p)!);
        store.RebuildPaths();

        // Another slot rotating triggers eviction; the deleted photo is still slot a's current, so it stays pinned.
        await h.Svc.NextAsync("b", CancellationToken.None);
        await h.Svc.PendingPrefetch;
        Assert.NotNull(h.Cache.TryGetAny(p));
        Assert.Equal(p, store.GetSlot("a")!.CurrentPhoto);

        // Slot a's next poll rotates away; the rendition is then no longer pinned and is evicted.
        var a = await Current(h, "a");
        await h.Svc.PendingPrefetch;
        Assert.NotEqual(p, a.PhotoId);
        Assert.Null(h.Cache.TryGetAny(p));
        Assert.NotNull(h.Cache.TryGetAny(a.PhotoId!.Value));
    }

    [Fact]
    public async Task Offline_falls_back_to_cached_photo()
    {
        var store = NewStore();
        Seed(store, 3);
        var h = New(store);
        // Photo 2 is cached at a different (640x480) size than the slot's screen.
        Assert.NotNull(await h.Fetcher.EnsureAsync(2, 640, 480, CancellationToken.None));
        _graph.Offline = true;

        var v = await Current(h, "a");

        Assert.Equal(2, v.PhotoId);
        Assert.Equal("/image/2?w=640&h=480", v.ImageUrl);
        Assert.Equal("offline", v.State);
        Assert.Equal("14 March 2016", v.Caption);
        await h.Svc.PendingPrefetch;
    }

    [Fact]
    public async Task Offline_with_nothing_cached_keeps_current_and_retries()
    {
        var store = NewStore();
        Seed(store, 3);
        var h = New(store);
        var first = await Current(h, "a");
        await h.Svc.PendingPrefetch;
        var since = store.GetSlot("a")!.ShownSince;
        store.SaveSlot(store.GetSlot("a")! with { NextPhoto = null });
        foreach (var r in h.Cache.All().Where(r => r.PhotoId != first.PhotoId)) File.Delete(r.Path); // only the current is cached
        _graph.Offline = true;
        _time.Advance(TimeSpan.FromDays(1));

        var kept = await Current(h, "a");

        Assert.Equal(first.PhotoId, kept.PhotoId);
        Assert.Equal(first.ImageUrl, kept.ImageUrl);
        Assert.Equal(since, store.GetSlot("a")!.ShownSince);

        _graph.Offline = false;
        var rotated = await Current(h, "a");
        Assert.NotEqual(first.PhotoId, rotated.PhotoId);
        Assert.Equal("ok", rotated.State);
        await h.Svc.PendingPrefetch;
    }

    [Fact]
    public async Task Excluding_only_photo_returns_no_photo()
    {
        var store = NewStore();
        Seed(store, 1);
        var h = New(store);
        var first = await Current(h, "a");
        await h.Svc.PendingPrefetch;
        foreach (var r in h.Cache.All()) File.Delete(r.Path); // any fetch of the excluded photo would now hit Graph
        var (thumbs, contents) = (_graph.ThumbnailCalls, _graph.ContentCalls);

        await h.Svc.ExcludeAsync(first.PhotoId!.Value, CancellationToken.None);
        var v = await Current(h, "a");

        Assert.Equal(new SlotView(null, null, null, false, null, "no_photos"), v);
        var slot = store.GetSlot("a")!;
        Assert.Null(slot.CurrentPhoto);
        Assert.Null(slot.NextPhoto);
        Assert.Equal((thumbs, contents), (_graph.ThumbnailCalls, _graph.ContentCalls));
    }

    [Fact]
    public async Task Excluding_while_offline_with_only_that_photo_cached_returns_no_photo()
    {
        var store = NewStore();
        Seed(store, 2);
        var h = New(store);
        var first = await Current(h, "a");
        await h.Svc.PendingPrefetch;
        store.SaveSlot(store.GetSlot("a")! with { NextPhoto = null });
        foreach (var r in h.Cache.All().Where(r => r.PhotoId != first.PhotoId)) File.Delete(r.Path);
        _graph.Offline = true;
        var thumbs = _graph.ThumbnailCalls;

        await h.Svc.ExcludeAsync(first.PhotoId!.Value, CancellationToken.None);
        var v = await Current(h, "a");

        // The other photo is eligible but unfetchable; the excluded one must not be shown even though it is cached.
        Assert.Null(v.PhotoId);
        Assert.Null(v.ImageUrl);
        Assert.Equal("offline", v.State);
        Assert.Null(store.GetSlot("a")!.CurrentPhoto);
        // Only the replacement candidate was tried (once per rotation attempt), never the excluded photo.
        Assert.Equal(thumbs + 2, _graph.ThumbnailCalls);
    }

    [Fact]
    public async Task Deleted_current_kept_when_no_replacement_available()
    {
        var store = NewStore();
        Seed(store, 1);
        var h = New(store);
        var first = await Current(h, "a");
        await h.Svc.PendingPrefetch;
        store.MarkDeleted("i1");
        store.RebuildPaths();
        var (thumbs, contents) = (_graph.ThumbnailCalls, _graph.ContentCalls);

        var v = await Current(h, "a");

        Assert.Equal(first.PhotoId, v.PhotoId);
        Assert.Equal(first.ImageUrl, v.ImageUrl);
        Assert.Equal("14 March 2016", v.Caption);
        Assert.Equal("offline", v.State);
        Assert.Equal(first.PhotoId, store.GetSlot("a")!.CurrentPhoto);
        Assert.Equal((thumbs, contents), (_graph.ThumbnailCalls, _graph.ContentCalls));
    }

    [Fact]
    public async Task Prefetch_evicts_to_cache_cap_even_when_its_pick_is_discarded()
    {
        var store = NewStore();
        Seed(store, 6);
        // Random draws in order: rotation 1, its prefetch, rotation 2, prefetch P, rotation 3 (index 2), its prefetch (index 1),
        // so neither rotation 3 nor its prefetch lands on P's discarded pick and that rendition stays unpinned.
        var h = New(store, cap: 1, rng: new FixedRandom(0.99, 0, 0, 0, 0, 2, 1)); // everything unpinned must go
        var timeout = TimeSpan.FromSeconds(10);
        await Current(h, "a").WaitAsync(timeout);
        await h.Svc.PendingPrefetch.WaitAsync(timeout);
        var hold = new TaskCompletionSource();
        _graph.HoldNextThumbnail = hold.Task;
        await h.Svc.NextAsync("a", CancellationToken.None).WaitAsync(timeout); // uses the prefetched next; its prefetch P is started
        await _graph.ThumbnailHeld.Task.WaitAsync(timeout); // P is fetching outside the gate
        await h.Svc.NextAsync("a", CancellationToken.None).WaitAsync(timeout); // slot moves on: P's pick will be discarded
        hold.SetResult();
        await h.Svc.PendingPrefetch.WaitAsync(timeout);

        var slot = store.GetSlot("a")!;
        Assert.All(h.Cache.All(), r => Assert.True(r.PhotoId == slot.CurrentPhoto || r.PhotoId == slot.NextPhoto,
            $"unpinned rendition of photo {r.PhotoId} left in a full cache"));
    }

    [Fact]
    public async Task Stale_slots_pruned_after_7_days()
    {
        var store = NewStore();
        Seed(store, 3);
        var h = New(store);
        await Current(h, "a");
        await Current(h, "b");
        await h.Svc.PendingPrefetch;

        _time.Advance(TimeSpan.FromDays(3));
        await Current(h, "a");
        await h.Svc.PendingPrefetch;
        Assert.Equal(["a", "b"], store.GetSlots().Select(s => s.Id));

        _time.Advance(TimeSpan.FromDays(5)); // b last seen 8 days ago, a 5 days ago
        await Current(h, "a");
        await h.Svc.PendingPrefetch;
        Assert.Equal(["a"], store.GetSlots().Select(s => s.Id));
    }

    [Fact]
    public async Task Prefetched_next_is_used_on_rotation()
    {
        var store = NewStore();
        Seed(store, 4);
        // Picks: first rotation -> index 0, prefetch -> index 0, second rotation's own pick -> index 2 (not the prefetched one).
        var h = New(store, rng: new FixedRandom(0.99, 0, 0, 2));
        var first = await Current(h, "a");
        await h.Svc.PendingPrefetch;
        var next = store.GetSlot("a")!.NextPhoto;
        Assert.NotNull(next);
        Assert.NotEqual(first.PhotoId, next);
        var thumbCalls = _graph.ThumbnailCalls;

        _graph.Thumbnails.Remove($"i{next}"); // rotation must serve the prefetched cache entry, not re-fetch
        _time.Advance(TimeSpan.FromDays(1));
        var second = await Current(h, "a");
        await h.Svc.PendingPrefetch;

        Assert.Equal(next, second.PhotoId);
        Assert.Equal("ok", second.State);
        Assert.NotEqual(second.PhotoId, store.GetSlot("a")!.NextPhoto);
        Assert.Equal(thumbCalls + 1, _graph.ThumbnailCalls); // 0 for the rotation + 1 for the next prefetch
    }

    [Fact]
    public async Task Next_rotates_immediately_and_next_all_rotates_every_slot()
    {
        var store = NewStore();
        Seed(store, 6);
        var h = New(store);
        var a = await Current(h, "a");
        var b = await Current(h, "b");

        var a2 = await h.Svc.NextAsync("a", CancellationToken.None);
        Assert.NotEqual(a.PhotoId, a2.PhotoId);
        Assert.Equal("ok", a2.State);

        await h.Svc.NextAllAsync(CancellationToken.None);
        Assert.NotEqual(a2.PhotoId, store.GetSlot("a")!.CurrentPhoto);
        Assert.NotEqual(b.PhotoId, store.GetSlot("b")!.CurrentPhoto);
        await h.Svc.PendingPrefetch;
    }

    [Fact]
    public async Task Offline_pick_is_provisional_and_upgraded_on_next_online_poll()
    {
        var store = NewStore();
        Seed(store, 3);
        var h = New(store);
        Assert.NotNull(await h.Fetcher.EnsureAsync(2, 640, 480, CancellationToken.None));
        _graph.Offline = true;

        var offline = await Current(h, "a"); // woke up offline: only the cached photo can be shown
        Assert.Equal(2, offline.PhotoId);
        Assert.Equal("offline", offline.State);
        var slot = store.GetSlot("a")!;
        Assert.True(slot.Provisional);
        var shownSince = slot.ShownSince;
        await h.Svc.PendingPrefetch;

        _graph.Offline = false;
        _time.Advance(TimeSpan.FromMinutes(1)); // same day, not due
        var online = await Current(h, "a");

        Assert.NotEqual(2, online.PhotoId);
        Assert.Equal("ok", online.State);
        slot = store.GetSlot("a")!;
        Assert.False(slot.Provisional);
        Assert.Equal(shownSince, slot.ShownSince); // the upgrade keeps the shown day: next rotation still at midnight
        var upgraded = online.PhotoId;
        await h.Svc.PendingPrefetch;

        _time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(upgraded, (await Current(h, "a")).PhotoId);
        await h.Svc.PendingPrefetch;
    }

    [Fact]
    public async Task Failed_prefetch_is_retried_on_a_later_poll()
    {
        var store = NewStore();
        Seed(store, 3);
        _graph.Thumbnails.Remove("i2"); // the prefetch picks photo 2, which cannot be fetched yet
        var h = New(store);
        var first = await Current(h, "a");
        Assert.Equal(1, first.PhotoId);
        await h.Svc.PendingPrefetch;
        Assert.Null(store.GetSlot("a")!.NextPhoto);

        _graph.Thumbnails["i2"] = Thumb;
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, (await Current(h, "a")).PhotoId);
        await h.Svc.PendingPrefetch;

        Assert.NotNull(store.GetSlot("a")!.NextPhoto);
    }

    [Fact]
    public async Task On_this_day_fetch_failure_falls_back_to_prefetched_next()
    {
        var store = NewStore();
        Seed(store, 3);
        // Photo 4 was taken on today's date in a past year but cannot be fetched.
        store.UpsertItem(new DriveItemRecord("i4", "root", "p4.jpg", "h4", "image/jpeg", 4000, 3000,
            new DateOnly(2016, 12, 6), new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), true, 1000));
        store.RebuildPaths();
        _config = _config with { OnThisDayProbability = 0 };
        // Draws: rotation 1 -> photo 1, prefetch -> photo 2, on-this-day pick -> photo 4, any further random pick -> index 1.
        var h = New(store, rng: new FixedRandom(0.99, 0, 0, 0, 1, 1, 1));
        Assert.Equal(1, (await Current(h, "a")).PhotoId);
        await h.Svc.PendingPrefetch;
        Assert.Equal(2, store.GetSlot("a")!.NextPhoto);

        var requested = new List<string>();
        _graph.OnThumbnail = (id, _) =>
        {
            lock (requested) requested.Add(id);
            return Task.CompletedTask;
        };
        _config = _config with { OnThisDayProbability = 1 };
        _time.Advance(TimeSpan.FromDays(1)); // 6 December

        var v = await Current(h, "a");
        await h.Svc.PendingPrefetch;

        Assert.Equal(2, v.PhotoId);
        Assert.False(v.IsOnThisDay);
        Assert.Equal("i4", requested[0]); // the failed on-this-day attempt hit Graph
        Assert.DoesNotContain("i2", requested); // photo 2 was served from the prefetched cache
    }

    [Fact]
    public async Task Offline_fallback_prefers_cached_photos_not_recently_shown()
    {
        var store = NewStore();
        Seed(store, 10);
        var h = New(store);
        for (var k = 1; k <= 10; k++)
        {
            Assert.NotNull(await h.Fetcher.EnsureAsync(k, 640, 480, CancellationToken.None));
            if (k < 10) store.RecordShown(k, "old", _time.GetUtcNow() - TimeSpan.FromDays(10));
        }
        _graph.Offline = true;

        Assert.Equal(10, (await Current(h, "a")).PhotoId);
        // Once the only fresh cached photo is taken, any cached eligible photo is better than nothing.
        var b = await Current(h, "b");
        Assert.NotNull(b.PhotoId);
        Assert.NotEqual(10, b.PhotoId);
        await h.Svc.PendingPrefetch;
    }

    [Fact]
    public async Task Aborted_request_does_not_cancel_its_rotation()
    {
        var store = NewStore();
        Seed(store, 1); // a single photo: the prefetch has nothing to pick, so every thumbnail call is a rotation fetch
        var h = New(store);
        var hold = new TaskCompletionSource();
        _graph.HoldNextThumbnail = hold.Task;
        using var cts = new CancellationTokenSource();

        var aborted = h.Svc.GetCurrentAsync("a", W, H, Daily, cts.Token);
        await _graph.ThumbnailHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel(); // the plugin's XHR timed out
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => aborted.WaitAsync(TimeSpan.FromSeconds(10)));

        var joined = Current(h, "a"); // the next poll joins the rotation still in flight
        hold.SetResult();
        var v = await joined.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, v.PhotoId);
        Assert.Equal("ok", v.State);
        Assert.Equal(1, _graph.ThumbnailCalls);
        Assert.Equal(1, (await Current(h, "a")).PhotoId);
        Assert.Equal(1, _graph.ThumbnailCalls);
        await h.Svc.PendingPrefetch.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Disposing_the_service_cancels_in_flight_rotation()
    {
        var store = NewStore();
        Seed(store, 1);
        var h = New(store);
        _graph.HoldNextThumbnail = new TaskCompletionSource().Task; // never completes
        var pending = Current(h, "a");
        await _graph.ThumbnailHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        h.Svc.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>Every thumbnail request hangs until cancelled; <paramref name="started"/> completes on the first.</summary>
    private void HangGraph(TaskCompletionSource started) =>
        _graph.OnThumbnail = async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

    [Fact]
    public async Task Hanging_fetch_times_out_and_rotation_falls_back_to_cache()
    {
        var store = NewStore();
        Seed(store, 5);
        var h = New(store);
        Assert.NotNull(await h.Fetcher.EnsureAsync(2, 640, 480, CancellationToken.None));
        var thumbs = _graph.ThumbnailCalls;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HangGraph(started);

        var pending = Current(h, "a");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _time.Advance(SlotService.FetchTimeout); // one fetch timeout: no further network attempt may follow
        var v = await pending.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, v.PhotoId);
        Assert.Equal("offline", v.State);
        Assert.Equal(thumbs + 1, _graph.ThumbnailCalls);
        await h.Svc.PendingPrefetch.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Excluded_photo_is_not_returned_while_another_rotation_holds_the_gate()
    {
        var store = NewStore();
        Seed(store, 5);
        var h = New(store);
        var shown = (await Current(h, "a")).PhotoId!.Value;
        await h.Svc.PendingPrefetch;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HangGraph(started);
        var stuck = Current(h, "b"); // a new screen: its rotation hangs on the network, holding the gate
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Svc.ExcludeAsync(shown, cts.Token));
        Assert.True(store.IsExcluded(shown)); // recorded even though the rotation could not run yet

        var poll = Current(h, "a");
        _time.Advance(TimeSpan.FromSeconds(1));
        var v = await poll.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.NotEqual(shown, v.PhotoId);
        Assert.Null(v.ImageUrl);
        Assert.False(stuck.IsCompleted);
        h.Svc.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stuck.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Missing_item_on_OneDrive_is_skipped_without_going_offline()
    {
        var store = NewStore();
        Seed(store, 3);
        var h = New(store);
        Assert.NotNull(await h.Fetcher.EnsureAsync(3, 640, 480, CancellationToken.None)); // a cache fallback exists
        // Photo 1 (the first pick) is stale: no thumbnail and its content is gone.
        _graph.Thumbnails.Remove("i1");
        _graph.OnThumbnail = (item, _) =>
        {
            if (item == "i1") _graph.ContentError = new GraphItemUnavailableException("404");
            else _graph.ContentError = null;
            return Task.CompletedTask;
        };

        var v = await Current(h, "a");

        Assert.NotNull(v.PhotoId);
        Assert.NotEqual(1, v.PhotoId);
        Assert.Equal("ok", v.State);
        Assert.False(store.GetSlot("a")!.Provisional);
        await h.Svc.PendingPrefetch;
    }

    [Fact]
    public async Task Photo_excluded_during_its_fetch_is_not_recorded_and_another_is_picked()
    {
        var store = NewStore();
        Seed(store, 3);
        var h = New(store);
        var hold = new TaskCompletionSource();
        _graph.HoldNextThumbnail = hold.Task;

        var pending = Current(h, "a"); // the first pick is photo 1
        await _graph.ThumbnailHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var exclude = h.Svc.ExcludeAsync(1, CancellationToken.None);
        hold.SetResult();
        var v = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        await exclude.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(v.PhotoId);
        Assert.NotEqual(1, v.PhotoId);
        Assert.Equal("ok", v.State);
        Assert.Equal(v.PhotoId, store.GetSlot("a")!.CurrentPhoto);
        await h.Svc.PendingPrefetch;
    }

    [Fact]
    public async Task At_most_one_prefetch_runs_per_slot()
    {
        var store = NewStore();
        Seed(store, 6);
        var h = New(store);
        var calls = 0;
        var holding = false;
        var overlapped = false;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _graph.OnThumbnail = async (_, ct) =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 2)
            {
                // The first prefetch hangs.
                Volatile.Write(ref holding, true);
                held.SetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { Volatile.Write(ref holding, false); }
            }
            else if (n >= 4 && Volatile.Read(ref holding))
            {
                overlapped = true; // a second prefetch for the slot started while the first was still in flight
            }
        };

        Assert.Equal(1, (await Current(h, "a")).PhotoId);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var next = await h.Svc.NextAsync("a", CancellationToken.None); // call 3; starts the slot's next prefetch
        await h.Svc.PendingPrefetch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(overlapped);
        Assert.Equal(4, calls);
        Assert.NotNull(store.GetSlot("a")!.NextPhoto);
        Assert.NotEqual(next.PhotoId, store.GetSlot("a")!.NextPhoto);
    }

    [Fact]
    public async Task Not_due_poll_does_not_scan_candidates_or_rewrite_the_slot()
    {
        var store = NewStore();
        Seed(store, 5);
        var h = New(store);
        var first = await Current(h, "a");
        await h.Svc.PendingPrefetch;
        // An index change invalidates the cached eligible list; a not-due poll must still not rescan.
        store.Exclude(store.GetCandidates().First(c => c.PhotoId != first.PhotoId && c.PhotoId != store.GetSlot("a")!.NextPhoto).PhotoId);
        var scans = store.CandidateScans;
        var seen = store.GetSlot("a")!.LastSeen;

        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(first.PhotoId, (await Current(h, "a")).PhotoId);
        }

        Assert.Equal(scans, store.CandidateScans);
        Assert.Equal(seen, store.GetSlot("a")!.LastSeen); // last_seen is refreshed at most hourly

        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(first.PhotoId, (await Current(h, "a")).PhotoId);
        Assert.Equal(_time.GetUtcNow(), store.GetSlot("a")!.LastSeen);
        Assert.Equal(scans, store.CandidateScans);
    }

    [Fact]
    public async Task Eligible_list_is_cached_until_the_index_generation_changes()
    {
        var store = NewStore();
        Seed(store, 5);
        var h = New(store);
        await Current(h, "a");
        await h.Svc.PendingPrefetch;
        var scans = store.CandidateScans;

        _time.Advance(TimeSpan.FromDays(1));
        var rotated = await Current(h, "a"); // a rotation (with its picks) reuses the cached list
        await h.Svc.PendingPrefetch;
        Assert.Equal(5, h.Svc.EligibleCount());
        Assert.Equal(scans, store.CandidateScans);

        var other = store.GetCandidates().First(c => c.PhotoId != rotated.PhotoId && c.PhotoId != store.GetSlot("a")!.NextPhoto).PhotoId;
        scans = store.CandidateScans;
        store.Exclude(other);

        Assert.Equal(4, h.Svc.EligibleCount());
        Assert.Equal(scans + 1, store.CandidateScans);
        Assert.Equal(4, h.Svc.EligibleCount());
        Assert.Equal(scans + 1, store.CandidateScans);
    }
}
