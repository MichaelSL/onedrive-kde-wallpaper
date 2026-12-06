// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Graph;
using OneDriveWallpaper.Index;

namespace OneDriveWallpaper.Images;

/// <summary>
/// Produces a screen-sized rendition for a photo: cache, then Graph thumbnail, then a local resize of the original.
/// Returns null when the photo cannot be rendered (including <see cref="GraphItemUnavailableException"/>); throws
/// <see cref="GraphUnavailableException"/> when Graph is unreachable and nothing usable was obtained, so callers can tell
/// a network failure from an unusable photo.
/// </summary>
public sealed class ImageFetcher(IGraphClient graph, IndexStore store, ImageCache cache)
{
    private const double MinCoverage = 0.9;

    /// <param name="ct">Cancels the fetch (e.g. service shutdown); propagates.</param>
    /// <param name="deadline">
    /// The caller's fetch budget. When it expires during the original's download after a small but decodable thumbnail
    /// was obtained, that thumbnail is used; otherwise the <see cref="OperationCanceledException"/> propagates.
    /// </param>
    public async Task<CachedRendition?> EnsureAsync(
        long photoId, int screenW, int screenH, CancellationToken ct, CancellationToken deadline = default)
    {
        if (screenW <= 0 || screenH <= 0) return null;
        var itemId = store.GetItemIdForPhoto(photoId);
        if (itemId is null) return null;

        var (pw, ph) = store.GetPhotoSize(photoId);
        var (rw, rh) = pw is > 0 && ph is > 0 ? ImageTools.CoverSize(pw.Value, ph.Value, screenW, screenH) : (screenW, screenH);

        if (cache.TryGet(photoId, rw, rh) is { } hit) return new CachedRendition(photoId, rw, rh, hit);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline);
        var token = linked.Token;

        byte[]? thumb;
        try
        {
            thumb = await graph.GetThumbnailAsync(itemId, rw, rh, token).ConfigureAwait(false);
        }
        catch (GraphItemUnavailableException)
        {
            thumb = null; // the original may still be downloadable
        }
        var thumbSize = thumb is null ? null : ImageTools.Probe(thumb);
        if (thumbSize is { } size && size.W >= rw * MinCoverage && size.H >= rh * MinCoverage)
            return cache.Put(photoId, rw, rh, thumb!);

        byte[] content;
        try
        {
            content = await graph.GetContentAsync(itemId, token).ConfigureAwait(false);
        }
        catch (GraphItemUnavailableException)
        {
            // This item cannot be downloaded (e.g. deleted since the last sync): unusable, not a network failure.
            return thumbSize is not null ? cache.Put(photoId, rw, rh, thumb!) : null;
        }
        catch (Exception ex) when (thumbSize is not null
            && (ex is GraphUnavailableException || (ex is OperationCanceledException && !ct.IsCancellationRequested)))
        {
            // The original could not be downloaded (unavailable, or timed out): a smaller decodable thumbnail beats no photo.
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
