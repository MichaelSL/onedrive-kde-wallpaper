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

    /// <summary>When set, the next thumbnail request waits for this task (one-shot), so tests can interleave work.</summary>
    public Task? HoldNextThumbnail { get; set; }

    /// <summary>Completes when a thumbnail request starts waiting on <see cref="HoldNextThumbnail"/>.</summary>
    public TaskCompletionSource ThumbnailHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>When set, every thumbnail request awaits this first (item id, request token), e.g. to hang or to count overlap.</summary>
    public Func<string, CancellationToken, Task>? OnThumbnail { get; set; }

    /// <summary>When set, every delta request awaits this first (link, request token), e.g. to block a sync mid-flight.</summary>
    public Func<string?, CancellationToken, Task>? OnDelta { get; set; }

    /// <summary>When set, content downloads throw this.</summary>
    public Exception? ContentError { get; set; }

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

    public async Task<DeltaPage> GetDeltaPageAsync(string? linkOrNull, string rootFolderId, CancellationToken ct)
    {
        DeltaRequests.Add(linkOrNull);
        if (OnDelta is { } hook) await hook(linkOrNull, ct);
        var key = linkOrNull ?? StartKey;
        if (!_pages.TryGetValue(key, out var q)) throw new InvalidOperationException($"No scripted page for link '{linkOrNull}'.");
        var next = q.Count > 1 ? q.Dequeue() : q.Peek();
        return next is Exception ex ? throw ex : (DeltaPage)next;
    }

    public async Task<byte[]?> GetThumbnailAsync(string itemId, int width, int height, CancellationToken ct)
    {
        ThumbnailCalls++;
        if (HoldNextThumbnail is { } hold)
        {
            HoldNextThumbnail = null;
            ThumbnailHeld.TrySetResult();
            await hold.WaitAsync(ct);
        }
        if (OnThumbnail is { } hook) await hook(itemId, ct);
        if (Offline) throw new GraphUnavailableException("offline");
        return Thumbnails.TryGetValue(itemId, out var b) ? b : null;
    }

    public Task<byte[]> GetContentAsync(string itemId, CancellationToken ct)
    {
        ContentCalls++;
        if (Offline) throw new GraphUnavailableException("offline");
        if (ContentError is { } error) throw error;
        return Contents.TryGetValue(itemId, out var b) ? Task.FromResult(b) : throw new FileNotFoundException(itemId);
    }
}
