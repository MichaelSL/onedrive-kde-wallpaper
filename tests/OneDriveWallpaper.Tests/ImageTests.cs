// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Time.Testing;
using OneDriveWallpaper.Graph;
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

    private static byte[] MakeQuadrants(int w, int h)
    {
        using var bmp = new SKBitmap(w, h);
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(SKColors.Black);
            using var p = new SKPaint();
            void Fill(SKColor col, int x, int y) { p.Color = col; c.DrawRect(x, y, w / 2, h / 2, p); }
            Fill(SKColors.Red, 0, 0);
            Fill(SKColors.Lime, w / 2, 0);
            Fill(SKColors.Blue, 0, h / 2);
            Fill(SKColors.Yellow, w / 2, h / 2);
        }
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(SKEncodedImageFormat.Jpeg, 95).ToArray();
    }

    private static string Name(SKColor c) =>
        c.Red > 150 && c.Green > 150 && c.Blue < 100 ? "yellow"
        : c.Red > 150 && c.Green < 100 && c.Blue < 100 ? "red"
        : c.Green > 150 && c.Red < 100 && c.Blue < 100 ? "green"
        : c.Blue > 150 && c.Red < 100 && c.Green < 100 ? "blue" : $"other({c})";

    // Source quadrants (landscape): TL red, TR green, BL blue, BR yellow. Expected upright top-left / bottom-right.
    [Theory]
    [InlineData((byte)6, false, "blue", "green")]
    [InlineData((byte)8, false, "green", "blue")]
    [InlineData((byte)3, true, "yellow", "red")]
    public async Task Exif_rotated_original_is_resized_upright(byte orientation, bool landscape, string topLeft, string bottomRight)
    {
        var id = Seed(w: 400, h: 200); // Graph may report the unoriented size
        _graph.Contents["item1"] = WithOrientation(MakeQuadrants(400, 200), orientation);
        var fetcher = NewFetcher(out _);

        var r = await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None);

        Assert.NotNull(r);
        using var bmp = SKBitmap.Decode(r.Path);
        Assert.Equal(landscape, bmp.Width > bmp.Height);
        Assert.Equal(2.0, landscape ? (double)bmp.Width / bmp.Height : (double)bmp.Height / bmp.Width, 0.05);
        Assert.Equal(topLeft, Name(bmp.GetPixel(bmp.Width / 8, bmp.Height / 8)));
        Assert.Equal(bottomRight, Name(bmp.GetPixel(bmp.Width * 7 / 8, bmp.Height * 7 / 8)));
    }

    [Fact]
    public async Task Truncated_original_returns_null()
    {
        var id = Seed();
        var full = MakeQuadrants(1200, 900);
        _graph.Contents["item1"] = full[..(full.Length / 2)];
        var fetcher = NewFetcher(out _);

        Assert.Null(await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Non_positive_screen_returns_null()
    {
        var id = Seed();
        var fetcher = NewFetcher(out _);

        Assert.Null(await fetcher.EnsureAsync(id, 0, 1080, CancellationToken.None));
        Assert.Equal(0, _graph.ThumbnailCalls);
    }

    [Fact]
    public void TryGet_without_db_row_is_a_miss()
    {
        var cache = NewCache();
        File.WriteAllBytes(Path.Combine(_dir, "5_10x10.jpg"), new byte[10]);

        Assert.Null(cache.TryGet(5, 10, 10));
    }

    [Fact]
    public void Evict_removes_stale_temp_files_only()
    {
        var cache = NewCache();
        var stale = Path.Combine(_dir, ".a.tmp");
        var fresh = Path.Combine(_dir, ".b.tmp");
        File.WriteAllBytes(stale, [1]);
        File.WriteAllBytes(fresh, [1]);
        File.SetLastWriteTimeUtc(stale, _time.GetUtcNow().UtcDateTime.AddHours(-2));
        File.SetLastWriteTimeUtc(fresh, _time.GetUtcNow().UtcDateTime.AddMinutes(-5));

        cache.Evict(new HashSet<long>());

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void Probe_reports_oriented_size() =>
        Assert.Equal((300, 400), ImageTools.Probe(WithOrientation(MakeImage(400, 300), 6)));

    [Fact]
    public async Task Offline_throws_unavailable_and_writes_nothing()
    {
        var id = Seed();
        _graph.Offline = true;
        var fetcher = NewFetcher(out _);

        // The caller (rotation) tells a network failure apart from an unusable photo.
        await Assert.ThrowsAsync<GraphUnavailableException>(() => fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Item_error_on_original_returns_null()
    {
        var id = Seed();
        _graph.ContentError = new GraphItemUnavailableException("404");
        var fetcher = NewFetcher(out _);

        Assert.Null(await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Small_thumbnail_is_used_when_original_download_times_out()
    {
        var id = Seed();
        var thumb = MakeImage(400, 300);
        _graph.Thumbnails["item1"] = thumb;
        _graph.ContentError = new OperationCanceledException("per-fetch timeout");
        var fetcher = NewFetcher(out _);

        var r = await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None);

        Assert.NotNull(r);
        Assert.Equal(thumb, File.ReadAllBytes(r.Path));
    }

    [Fact]
    public async Task Small_thumbnail_is_used_when_original_download_is_unavailable()
    {
        var id = Seed();
        var thumb = MakeImage(400, 300);
        _graph.Thumbnails["item1"] = thumb;
        _graph.ContentError = new GraphUnavailableException("timeout");
        var fetcher = NewFetcher(out _);

        var r = await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None);

        Assert.NotNull(r);
        Assert.Equal(1, _graph.ContentCalls);
        Assert.Equal(thumb, File.ReadAllBytes(r.Path));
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
    public void Evict_uses_the_current_cap()
    {
        long cap = 300;
        var cache = new ImageCache(_dir, _store, () => cap, _time);
        var bytes = new byte[100];
        for (var id = 1; id <= 3; id++)
        {
            cache.Put(id, 10, 10, bytes);
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        cache.Evict(new HashSet<long>());
        Assert.Equal(3, cache.All().Count);

        cap = 100; // config reload lowers the cap
        cache.Evict(new HashSet<long>());

        Assert.Equal([3L], cache.All().Select(r => r.PhotoId).ToArray());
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
        _time.Advance(TimeSpan.FromHours(1)); // hits refresh last_access at most hourly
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
        File.SetLastWriteTimeUtc(temp, _time.GetUtcNow().UtcDateTime);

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
        _time.Advance(TimeSpan.FromHours(1)); // hits refresh last_access at most hourly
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

    [Fact]
    public void TryGet_refreshes_last_access_at_most_hourly()
    {
        var cache = NewCache();
        cache.Put(1, 10, 10, new byte[10]);
        var put = _store.GetCacheEntryAccess("1_10x10.jpg");

        _time.Advance(TimeSpan.FromMinutes(59));
        Assert.NotNull(cache.TryGet(1, 10, 10));
        Assert.Equal(put, _store.GetCacheEntryAccess("1_10x10.jpg"));

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.NotNull(cache.TryGet(1, 10, 10));
        Assert.Equal(_time.GetUtcNow(), _store.GetCacheEntryAccess("1_10x10.jpg"));
    }

    [Fact]
    public async Task Small_thumbnail_is_used_when_original_cannot_be_decoded()
    {
        var id = Seed();
        var thumb = MakeImage(400, 300);
        _graph.Thumbnails["item1"] = thumb;
        _graph.Contents["item1"] = "\0\0\0\u0018ftypheic....."u8.ToArray(); // HEIC: SkiaSharp cannot decode it
        var fetcher = NewFetcher(out _);

        var r = await fetcher.EnsureAsync(id, 1920, 1080, CancellationToken.None);

        Assert.NotNull(r);
        Assert.Equal(1, _graph.ContentCalls);
        Assert.Equal(thumb, File.ReadAllBytes(r.Path));
    }
}
