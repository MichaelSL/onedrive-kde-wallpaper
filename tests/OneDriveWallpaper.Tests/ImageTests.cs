// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Time.Testing;
using OneDriveWallpaper.Images;
using OneDriveWallpaper.Index;
using OneDriveWallpaper.Tests.Fakes;
using SkiaSharp;
using Xunit;

namespace OneDriveWallpaper.Tests;

public sealed class ImageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "odw-img-" + Guid.NewGuid().ToString("N"));
    private readonly IndexStore _store = IndexStore.OpenInMemory();
    private readonly FakeGraphClient _graph = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        _store.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static byte[] MakeImage(int w, int h, SKEncodedImageFormat fmt = SKEncodedImageFormat.Jpeg)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(SKColors.CornflowerBlue);
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(fmt, 90).ToArray();
    }

    /// <summary>Inserts an EXIF APP1 segment with the given orientation right after the JPEG SOI marker.</summary>
    private static byte[] WithOrientation(byte[] jpeg, byte orientation)
    {
        byte[] exif =
        [
            0xFF, 0xE1, 0x00, 0x22, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            0x4D, 0x4D, 0x00, 0x2A, 0, 0, 0, 8,
            0x00, 0x01, 0x01, 0x12, 0x00, 0x03, 0, 0, 0, 1, 0x00, orientation, 0, 0,
            0, 0, 0, 0,
        ];
        return [.. jpeg[..2], .. exif, .. jpeg[2..]];
    }

    private long Seed(int? w = 4000, int? h = 3000)
    {
        _store.SetRoot("root");
        _store.UpsertFolder("root", "Pictures", null);
        _store.UpsertItem(new DriveItemRecord("item1", "root", "a.jpg", "h1", "image/jpeg", w, h, new DateOnly(2016, 3, 14),
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), true, 1000));
        _store.RebuildPaths();
        return Assert.Single(_store.GetCandidates()).PhotoId;
    }

    private ImageCache NewCache(long cap = 1_000_000) => new(_dir, _store, cap, _time);

    private ImageFetcher NewFetcher(out ImageCache cache)
    {
        cache = NewCache();
        return new ImageFetcher(_graph, _store, cache);
    }

    [Fact]
    public void CoverSize_landscape_photo_on_1080p() =>
        Assert.Equal((1920, 1440), ImageTools.CoverSize(4000, 3000, 1920, 1080));

    [Fact]
    public void CoverSize_portrait_photo_on_1080p() =>
        Assert.Equal((1920, 2560), ImageTools.CoverSize(3000, 4000, 1920, 1080));

    [Fact]
    public void CoverSize_never_upscales() =>
        Assert.Equal((800, 600), ImageTools.CoverSize(800, 600, 1920, 1080));

    [Fact]
    public async Task Uses_thumbnail_when_large_enough()
    {
        var id = Seed();
        _graph.Thumbnails["item1"] = MakeImage(1920, 1440);
        var fetcher = NewFetcher(out _);

        var r = await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None);

        Assert.NotNull(r);
        Assert.Equal((1920, 1440), (r.W, r.H));
        Assert.True(File.Exists(r.Path));
        Assert.Equal(0, _graph.ContentCalls);
    }

    [Fact]
    public async Task Falls_back_to_original_when_thumbnail_small_and_writes_only_resized()
    {
        var id = Seed();
        _graph.Thumbnails["item1"] = MakeImage(400, 300);
        _graph.Contents["item1"] = MakeImage(4000, 3000);
        var fetcher = NewFetcher(out _);

        var r = await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None);

        Assert.NotNull(r);
        Assert.Equal(1, _graph.ContentCalls);
        Assert.Equal((1920, 1440), ImageTools.Probe(File.ReadAllBytes(r.Path)));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Undecodable_thumbnail_falls_through_to_original()
    {
        var id = Seed();
        _graph.Thumbnails["item1"] = "not an image"u8.ToArray();
        _graph.Contents["item1"] = MakeImage(4000, 3000);
        var fetcher = NewFetcher(out _);

        Assert.NotNull(await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None));
        Assert.Equal(1, _graph.ContentCalls);
    }

    [Fact]
    public async Task Undecodable_original_returns_null()
    {
        var id = Seed();
        _graph.Contents["item1"] = "\0\0\0\u0018ftypheic....."u8.ToArray();
        var fetcher = NewFetcher(out _);

        Assert.Null(await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Exif_rotated_original_is_resized_upright()
    {
        var id = Seed(w: 3000, h: 4000); // index reports the oriented (portrait) size
        _graph.Contents["item1"] = WithOrientation(MakeImage(400, 300), 6); // stored landscape, displayed portrait
        var fetcher = NewFetcher(out _);

        var r = await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None);

        Assert.NotNull(r);
        var (w, h) = ImageTools.Probe(File.ReadAllBytes(r.Path))!.Value;
        Assert.True(h > w, $"expected portrait, got {w}x{h}");
    }

    [Fact]
    public void Probe_reports_oriented_size() =>
        Assert.Equal((300, 400), ImageTools.Probe(WithOrientation(MakeImage(400, 300), 6)));

    [Fact]
    public async Task Offline_returns_null_and_writes_nothing()
    {
        var id = Seed();
        _graph.Offline = true;
        var fetcher = NewFetcher(out _);

        Assert.Null(await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Unknown_photo_returns_null_without_calling_graph()
    {
        var fetcher = NewFetcher(out _);

        Assert.Null(await fetcher.EnsureAsync(999, 1920, 1080, CancellationToken.None));
        Assert.Equal(0, _graph.ThumbnailCalls + _graph.ContentCalls);
    }

    [Fact]
    public async Task Cache_hit_skips_graph()
    {
        var id = Seed();
        _graph.Thumbnails["item1"] = MakeImage(1920, 1440);
        var fetcher = NewFetcher(out _);

        var first = await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None);
        var second = await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None);

        Assert.Equal(first, second);
        Assert.Equal(1, _graph.ThumbnailCalls);
    }

    [Fact]
    public void Evict_respects_cap_and_pins()
    {
        var cache = NewCache(cap: 200);
        var bytes = new byte[100];
        cache.Put(1, 10, 10, bytes);
        _time.Advance(TimeSpan.FromMinutes(1));
        cache.Put(2, 10, 10, bytes);
        _time.Advance(TimeSpan.FromMinutes(1));
        cache.Put(3, 10, 10, bytes);

        cache.Evict(new HashSet<long> { 1 });

        Assert.Equal([1L, 3L], cache.All().Select(r => r.PhotoId).Order().ToArray());
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public void TryGet_refreshes_last_access_so_it_survives_eviction()
    {
        var cache = NewCache(cap: 200);
        var bytes = new byte[100];
        cache.Put(1, 10, 10, bytes);
        _time.Advance(TimeSpan.FromMinutes(1));
        cache.Put(2, 10, 10, bytes);
        _time.Advance(TimeSpan.FromMinutes(1));
        cache.Put(3, 10, 10, bytes);
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.NotNull(cache.TryGet(1, 10, 10));

        cache.Evict(new HashSet<long>());

        Assert.Equal([1L, 3L], cache.All().Select(r => r.PhotoId).Order().ToArray());
    }

    [Fact]
    public void Evict_reconciles_missing_files_and_orphans()
    {
        var cache = NewCache();
        var r = cache.Put(1, 10, 10, new byte[10]);
        File.Delete(r.Path);
        var orphan = Path.Combine(_dir, "7_5x5.jpg");
        File.WriteAllBytes(orphan, new byte[5]);
        var temp = Path.Combine(_dir, ".8_1x1.jpg.abc.tmp");
        File.WriteAllBytes(temp, new byte[5]);

        cache.Evict(new HashSet<long>());

        Assert.Empty(_store.GetCacheEntries());
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(temp));
    }

    [Fact]
    public void TryGetAny_returns_most_recently_accessed_rendition()
    {
        var cache = NewCache();
        cache.Put(1, 10, 10, new byte[10]);
        _time.Advance(TimeSpan.FromMinutes(1));
        cache.Put(1, 20, 20, new byte[10]);
        _time.Advance(TimeSpan.FromMinutes(1));
        cache.TryGet(1, 10, 10);

        Assert.Equal((10, 10), (cache.TryGetAny(1)!.W, cache.TryGetAny(1)!.H));
        Assert.Null(cache.TryGetAny(2));
    }

    [Fact]
    public void Cache_directory_is_created_private()
    {
        _ = NewCache();
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_dir) & (UnixFileMode)0x1FF);
    }
}
