// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Graph;
using OneDriveWallpaper.Index;

namespace OneDriveWallpaper.Images;

/// <summary>Produces a screen-sized rendition for a photo: cache, then Graph thumbnail, then a local resize of the original.</summary>
public sealed class ImageFetcher(IGraphClient graph, IndexStore store, ImageCache cache)
{
    private const double MinCoverage = 0.9;

    public async Task<CachedRendition?> EnsureAsync(long photoId, int screenW, int screenH, CancellationToken ct)
    {
        var itemId = store.GetItemIdForPhoto(photoId);
        if (itemId is null) return null;

        var (pw, ph) = store.GetPhotoSize(photoId);
        var (rw, rh) = pw is > 0 && ph is > 0 ? ImageTools.CoverSize(pw.Value, ph.Value, screenW, screenH) : (screenW, screenH);

        if (cache.TryGet(photoId, rw, rh) is { } hit) return new CachedRendition(photoId, rw, rh, hit);

        try
        {
            var thumb = await graph.GetThumbnailAsync(itemId, rw, rh, ct).ConfigureAwait(false);
            if (thumb is not null && ImageTools.Probe(thumb) is { } size
                && size.W >= rw * MinCoverage && size.H >= rh * MinCoverage)
                return cache.Put(photoId, rw, rh, thumb);

            var content = await graph.GetContentAsync(itemId, ct).ConfigureAwait(false);
            if (ImageTools.Probe(content) is null) return null;
            return cache.Put(photoId, rw, rh, ImageTools.ResizeToJpeg(content, rw, rh));
        }
        catch (GraphUnavailableException)
        {
            return null;
        }
    }
}
