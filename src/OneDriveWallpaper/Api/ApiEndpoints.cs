// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using OneDriveWallpaper.Images;
using OneDriveWallpaper.Picking;
using OneDriveWallpaper.Slots;

namespace OneDriveWallpaper.Api;

public sealed record SlotStatus(string Id, long? PhotoId, DateTimeOffset LastSeen);

public sealed record StatusResponse(
    string Version,
    string AuthState,
    string? RootPath,
    bool Indexing,
    int IndexedCount,
    int EligibleCount,
    int ExcludedCount,
    DateTimeOffset? LastSync,
    string? LastError,
    IReadOnlyList<SlotStatus> Slots);

public sealed record ResetResponse(int Reset);

/// <summary>The localhost HTTP API used by the Plasma wallpaper plugin and the CLI.</summary>
internal static class ApiEndpoints
{
    public const string ActionHeader = "X-OneDrive-Wallpaper";

    private const int DefaultW = 1920, DefaultH = 1080, DefaultInterval = 1440;
    private const int MinSide = 256, MaxSide = 8192;
    private const int MaxSlotIdLength = 64;

    public static void Map(WebApplication app)
    {
        // Browser pages can send simple cross-origin POSTs but not custom headers (without a preflight we never answer).
        app.Use((ctx, next) =>
        {
            if (HttpMethods.IsPost(ctx.Request.Method) && ctx.Request.Headers[ActionHeader] != "1")
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            return next(ctx);
        });

        app.MapGet("/status", (ServiceDeps d, IndexerWorker worker) =>
        {
            var (indexed, excluded) = d.Store.GetCounts();
            var rules = EligibilityRules.From(d.Config);
            var eligible = d.Store.GetCandidates().Count(rules.IsEligible);
            var slots = d.Store.GetSlots().Select(s => new SlotStatus(s.Id, s.CurrentPhoto, s.LastSeen)).ToList();
            return new StatusResponse(VersionInfo.Display, d.Tokens.State.ToString(), d.Config.RootPath, worker.IsIndexing,
                indexed, eligible, excluded, worker.LastSync, worker.LastError, slots);
        });

        app.MapGet("/slot/{slotId}/current", async (string slotId, HttpRequest req, SlotService slots, CancellationToken ct) =>
        {
            if (!IsValidSlotId(slotId)) return Results.BadRequest();
            var w = Math.Clamp(Query(req, "w", DefaultW), MinSide, MaxSide);
            var h = Math.Clamp(Query(req, "h", DefaultH), MinSide, MaxSide);
            var interval = Math.Clamp(Query(req, "interval", DefaultInterval), 1, int.MaxValue);
            return Results.Ok(await slots.GetCurrentAsync(slotId, w, h, interval, ct));
        });

        app.MapPost("/slot/{slotId}/next", async (string slotId, SlotService slots, CancellationToken ct) =>
        {
            if (!IsValidSlotId(slotId)) return Results.BadRequest();
            try
            {
                return Results.Ok(await slots.NextAsync(slotId, ct));
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound();
            }
        });

        app.MapPost("/slots/next", async (SlotService slots, CancellationToken ct) =>
        {
            await slots.NextAllAsync(ct);
            return Results.NoContent();
        });

        app.MapPost("/photo/{photoId:long}/exclude", async (long photoId, SlotService slots, CancellationToken ct) =>
        {
            await slots.ExcludeAsync(photoId, ct);
            return Results.NoContent();
        });

        app.MapPost("/excluded/reset", (SlotService slots) => new ResetResponse(slots.ResetExclusions()));

        app.MapPost("/reindex", (IndexerWorker worker) =>
        {
            worker.RequestFullReindex();
            return Results.Accepted();
        });

        // Serves only what is already cached; never fetches.
        app.MapGet("/image/{photoId:long}", async (long photoId, HttpRequest req, HttpResponse resp, ImageCache cache, CancellationToken ct) =>
        {
            var w = Query(req, "w", 0);
            var h = Query(req, "h", 0);
            var path = (w > 0 && h > 0 ? cache.TryGet(photoId, w, h) : null) ?? cache.TryGetAny(photoId)?.Path;
            if (path is null) return Results.NotFound();
            byte[] bytes;
            try
            {
                bytes = await File.ReadAllBytesAsync(path, ct);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return Results.NotFound(); // evicted meanwhile
            }
            resp.Headers.CacheControl = "max-age=86400";
            return Results.Bytes(bytes, "image/jpeg");
        });
    }

    private static bool IsValidSlotId(string id) =>
        id.Length is > 0 and <= MaxSlotIdLength && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    /// <summary>Integer query value; missing or malformed → default; out-of-range for int → saturated.</summary>
    private static int Query(HttpRequest req, string name, int fallback)
    {
        if (!long.TryParse(req.Query[name].ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v))
            return fallback;
        return (int)Math.Clamp(v, int.MinValue, int.MaxValue);
    }
}
