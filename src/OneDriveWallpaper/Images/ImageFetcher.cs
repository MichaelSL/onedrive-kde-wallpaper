// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Graph;
using OneDriveWallpaper.Index;

namespace OneDriveWallpaper.Images;

/// <summary>
/// Produces a screen-sized rendition for a photo: cache, then Graph thumbnail, then a local resize of the original.
/// Returns null when the photo cannot be rendered; throws <see cref="GraphUnavailableException"/> when Graph is
/// unreachable and nothing usable was obtained, so callers can tell a network failure from an unusable photo.
/// </summary>
public sealed class ImageFetcher(IGraphClient graph, IndexStore store, ImageCache cache)
{
    private const double MinCoverage = 0.9;

    public async Task<CachedRendition?> EnsureAsync(long photoId, int screenW, int screenH, CancellationToken ct)
    {
        if (screenW <= 0 || screenH <= 0) return null;
        var itemId = store.GetItemIdForPhoto(photoId);
        if (itemId is null) return null;

        var (pw, ph) = store.GetPhotoSize(photoId);
        var (rw, rh) = pw is > 0 && ph is > 0 ? ImageTools.CoverSize(pw.Value, ph.Value, screenW, screenH) : (screenW, screenH);

        if (cache.TryGet(photoId, rw, rh) is { } hit) return new CachedRendition(photoId, rw, rh, hit);

        var thumb = await graph.GetThumbnailAsync(itemId, rw, rh, ct).ConfigureAwait(false);
        var thumbSize = thumb is null ? null : ImageTools.Probe(thumb);
        if (thumbSize is { } size && size.W >= rw * MinCoverage && size.H >= rh * MinCoverage)
            return cache.Put(photoId, rw, rh, thumb!);

        byte[] content;
        try
        {
            content = await graph.GetContentAsync(itemId, ct).ConfigureAwait(false);
        }
        catch (GraphUnavailableException) when (thumbSize is not null)
        {
            // The original could not be downloaded: a smaller decodable thumbnail beats no photo.
            return cache.Put(photoId, rw, rh, thumb!);
        }
        // Resize from the decoded, oriented size so the aspect ratio is never distorted; store under the (rw, rh) key.
        if (ImageTools.Probe(content) is { } actual
            && ImageTools.CoverSize(actual.W, actual.H, screenW, screenH) is var (tw, th)
            && ImageTools.ResizeToJpeg(content, tw, th) is { } jpeg)
            return cache.Put(photoId, rw, rh, jpeg);
        // The original cannot be decoded here (e.g. HEIC): a smaller decodable thumbnail beats no photo.
        return thumbSize is not null ? cache.Put(photoId, rw, rh, thumb!) : null;
    }
}
