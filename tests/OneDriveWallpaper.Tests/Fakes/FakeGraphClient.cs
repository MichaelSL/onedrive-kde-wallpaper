// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Graph;

namespace OneDriveWallpaper.Tests.Fakes;

/// <summary>Scripted Graph client. Delta pages are keyed by the requested link (null = start of enumeration).</summary>
public sealed class FakeGraphClient : IGraphClient
{
    private const string StartKey = "\0start";
    private readonly Dictionary<string, Queue<object>> _pages = [];

    public string ResolvedId { get; set; } = "root";
    public Exception? ResolveError { get; set; }
    public Dictionary<string, byte[]> Thumbnails { get; } = [];
    public Dictionary<string, byte[]> Contents { get; } = [];
    public List<string?> DeltaRequests { get; } = [];
    public bool Offline { get; set; }
    public int ResolveCalls { get; private set; }
    public int ThumbnailCalls { get; private set; }
    public int ContentCalls { get; private set; }

    /// <summary>Queues a response (DeltaPage or Exception) for the given link; later requests reuse the last one.</summary>
    public FakeGraphClient On(string? link, object pageOrException)
    {
        var key = link ?? StartKey;
        if (!_pages.TryGetValue(key, out var q)) _pages[key] = q = new Queue<object>();
        q.Enqueue(pageOrException);
        return this;
    }

    /// <summary>Replaces any scripted responses for the link.</summary>
    public FakeGraphClient Replace(string? link, object pageOrException)
    {
        _pages.Remove(link ?? StartKey);
        return On(link, pageOrException);
    }

    public Task<string> ResolveFolderIdAsync(string path, CancellationToken ct)
    {
        ResolveCalls++;
        return ResolveError is null ? Task.FromResult(ResolvedId) : Task.FromException<string>(ResolveError);
    }

    public Task<DeltaPage> GetDeltaPageAsync(string? linkOrNull, string rootFolderId, CancellationToken ct)
    {
        DeltaRequests.Add(linkOrNull);
        var key = linkOrNull ?? StartKey;
        if (!_pages.TryGetValue(key, out var q)) throw new InvalidOperationException($"No scripted page for link '{linkOrNull}'.");
        var next = q.Count > 1 ? q.Dequeue() : q.Peek();
        return next is Exception ex ? Task.FromException<DeltaPage>(ex) : Task.FromResult((DeltaPage)next);
    }

    public Task<byte[]?> GetThumbnailAsync(string itemId, int width, int height, CancellationToken ct)
    {
        ThumbnailCalls++;
        if (Offline) throw new GraphUnavailableException("offline");
        return Task.FromResult(Thumbnails.TryGetValue(itemId, out var b) ? b : null);
    }

    public Task<byte[]> GetContentAsync(string itemId, CancellationToken ct)
    {
        ContentCalls++;
        if (Offline) throw new GraphUnavailableException("offline");
        return Contents.TryGetValue(itemId, out var b) ? Task.FromResult(b) : throw new FileNotFoundException(itemId);
    }
}
