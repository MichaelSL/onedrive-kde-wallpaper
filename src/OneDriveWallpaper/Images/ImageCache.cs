// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;
using OneDriveWallpaper.Index;

namespace OneDriveWallpaper.Images;

/// <summary>
/// A cached rendition. <c>W</c>/<c>H</c> are the cache key (the cover size computed from the index dimensions),
/// not necessarily the pixel size of the file; consumers only need a stable key.
/// </summary>
public sealed record CachedRendition(long PhotoId, int W, int H, string Path);

/// <summary>Bounded on-disk cache of screen-sized JPEG renditions, tracked in the index database. Thread-safe.</summary>
public sealed class ImageCache
{
    private const string TempSuffix = ".tmp";

    private static readonly TimeSpan StaleTemp = TimeSpan.FromHours(1);

    /// <summary>LRU resolution: a hit refreshes last_access at most this often, so polls do not write every time.</summary>
    private static readonly TimeSpan TouchInterval = TimeSpan.FromHours(1);

    private readonly string _dir;
    private readonly IndexStore _store;
    private readonly Func<long> _cap;
    private readonly TimeProvider _time;
    private readonly object _lock = new();

    public ImageCache(string dir, IndexStore store, long capBytes, TimeProvider? time = null)
        : this(dir, store, () => capBytes, time)
    {
    }

    /// <summary><paramref name="capBytes"/> is read at every eviction, so a reloaded config applies at the next one.</summary>
    public ImageCache(string dir, IndexStore store, Func<long> capBytes, TimeProvider? time = null)
    {
        _dir = dir;
        _store = store;
        _cap = capBytes;
        _time = time ?? TimeProvider.System;
        OneDriveWallpaper.Config.AppPaths.EnsurePrivateDirectory(dir);
    }

    private static string FileName(long photoId, int w, int h) =>
        string.Create(CultureInfo.InvariantCulture, $"{photoId}_{w}x{h}.jpg");

    private static bool TryParse(string file, out CachedRendition? r, string dir)
    {
        r = null;
        if (!file.EndsWith(".jpg", StringComparison.Ordinal)) return false;
        var parts = file[..^4].Split('_', 2);
        if (parts.Length != 2) return false;
        var dims = parts[1].Split('x');
        if (dims.Length != 2
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || !int.TryParse(dims[0], NumberStyles.None, CultureInfo.InvariantCulture, out var w)
            || !int.TryParse(dims[1], NumberStyles.None, CultureInfo.InvariantCulture, out var h)) return false;
        r = new CachedRendition(id, w, h, System.IO.Path.Combine(dir, file));
        return true;
    }

    public string? TryGet(long photoId, int w, int h)
    {
        lock (_lock)
        {
            var name = FileName(photoId, w, h);
            var path = System.IO.Path.Combine(_dir, name);
            if (_store.GetCacheEntryAccess(name) is not { } lastAccess || !File.Exists(path)) return null;
            var now = _time.GetUtcNow();
            if (now - lastAccess >= TouchInterval) _store.TouchCacheEntry(name, now);
            return path;
        }
    }

    public CachedRendition Put(long photoId, int w, int h, byte[] jpeg)
    {
        lock (_lock)
        {
            var name = FileName(photoId, w, h);
            var path = System.IO.Path.Combine(_dir, name);
            var tmp = System.IO.Path.Combine(_dir, $".{name}.{Guid.NewGuid():N}{TempSuffix}");
            const UnixFileMode privateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            try
            {
                using (var fs = new FileStream(tmp, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    UnixCreateMode = privateFile,
                }))
                {
                    fs.Write(jpeg);
                }

                File.SetUnixFileMode(tmp, privateFile);
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            _store.UpsertCacheEntry(name, photoId, jpeg.LongLength, _time.GetUtcNow());
            return new CachedRendition(photoId, w, h, path);
        }
    }

    /// <summary>The most recently accessed rendition of the photo, if any.</summary>
    public CachedRendition? TryGetAny(long photoId)
    {
        lock (_lock)
        {
            foreach (var e in _store.GetCacheEntries().Where(e => e.PhotoId == photoId).OrderByDescending(e => e.LastAccess))
                if (File.Exists(System.IO.Path.Combine(_dir, e.File)) && TryParse(e.File, out var r, _dir)) return r;
            return null;
        }
    }

    public IReadOnlyList<CachedRendition> All()
    {
        lock (_lock)
        {
            var list = new List<CachedRendition>();
            foreach (var e in _store.GetCacheEntries())
                if (File.Exists(System.IO.Path.Combine(_dir, e.File)) && TryParse(e.File, out var r, _dir)) list.Add(r!);
            return list;
        }
    }

    /// <summary>
    /// Reconciles disk and database (drops rows without files and files without rows), then removes the
    /// least-recently-accessed unpinned renditions until the total size is within the cap.
    /// </summary>
    public void Evict(IReadOnlySet<long> pinned)
    {
        lock (_lock)
        {
            var entries = _store.GetCacheEntries().ToList();
            var live = new List<(string File, long PhotoId, long Bytes, DateTimeOffset LastAccess)>();
            foreach (var e in entries)
            {
                if (File.Exists(System.IO.Path.Combine(_dir, e.File))) live.Add(e);
                else _store.DeleteCacheEntry(e.File);
            }

            var known = live.Select(e => e.File).ToHashSet(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(_dir))
            {
                var name = System.IO.Path.GetFileName(path);
                if (known.Contains(name)) continue;
                if (name.EndsWith(TempSuffix, StringComparison.Ordinal))
                {
                    // Temp files of in-flight writes are left alone; stale ones are leftovers from a crash.
                    if (_time.GetUtcNow() - File.GetLastWriteTimeUtc(path) > StaleTemp) TryDelete(path);
                    continue;
                }
                TryDelete(path);
            }

            var total = live.Sum(e => e.Bytes);
            var cap = _cap();
            foreach (var e in live.OrderBy(e => e.LastAccess).ThenBy(e => e.File, StringComparer.Ordinal))
            {
                if (total <= cap) break;
                if (pinned.Contains(e.PhotoId)) continue;
                TryDelete(System.IO.Path.Combine(_dir, e.File));
                _store.DeleteCacheEntry(e.File);
                total -= e.Bytes;
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
