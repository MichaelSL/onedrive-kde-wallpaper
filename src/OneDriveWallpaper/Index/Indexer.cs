// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Logging;
using OneDriveWallpaper.Graph;

namespace OneDriveWallpaper.Index;

public sealed record IndexResult(int Upserted, int Deleted, bool WasFull);

/// <summary>Synchronises the local index with the OneDrive folder via the Graph delta API.</summary>
public sealed class Indexer(IGraphClient graph, IndexStore store, ILogger<Indexer> log)
{
    public async Task<IndexResult> SyncAsync(string rootPath, bool full, CancellationToken ct)
    {
        var rootId = await graph.ResolveFolderIdAsync(rootPath, ct);
        var rootChanged = store.GetRoot() != rootId;
        if (rootChanged) log.LogInformation("Root folder changed; performing a full sync.");
        full |= rootChanged;

        try
        {
            return await RunAsync(rootId, full, ct);
        }
        catch (ResyncRequiredException)
        {
            log.LogWarning("Delta link expired; restarting with a full enumeration.");
            return await RunAsync(rootId, true, ct);
        }
    }

    private async Task<IndexResult> RunAsync(string rootId, bool full, CancellationToken ct)
    {
        if (full) store.ResetIndex();
        store.SetRoot(rootId);

        var link = full ? null : store.GetDeltaLink();
        int upserted = 0, deleted = 0;
        string? finalDelta = null;

        while (true)
        {
            var page = await graph.GetDeltaPageAsync(link, rootId, ct);

            // The batch holds the store lock and is thread-affine: apply synchronously, never await inside.
            using (var batch = store.BeginBatch())
            {
                foreach (var e in page.Entries)
                {
                    if (e.IsDeleted) { store.MarkDeleted(e.Id); deleted++; }
                    else if (e.Id == rootId) store.UpsertFolder(rootId, "", null);
                    else if (e.IsFolder) store.UpsertFolder(e.Id, e.Name, e.ParentId);
                    else if (e.File is not null) { store.UpsertItem(e.File); upserted++; }
                }
                batch.Commit();
            }

            if (page.NextLink is not null) { link = page.NextLink; continue; }
            finalDelta = page.DeltaLink;
            break;
        }

        if (finalDelta is null) log.LogWarning("Delta enumeration ended without a delta link; next sync will start over.");
        else store.SetDeltaLink(finalDelta);
        store.RebuildPaths();
        log.LogInformation("Index sync done: {Upserted} upserted, {Deleted} deleted (full: {Full}).", upserted, deleted, full);
        return new IndexResult(upserted, deleted, full);
    }
}
