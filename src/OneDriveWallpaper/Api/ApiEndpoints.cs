// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using OneDriveWallpaper.Images;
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
    IReadOnlyList<SlotStatus> Slots,
    bool RestartRequired = false);

public sealed record ResetResponse(int Reset);

/// <summary>The localhost HTTP API used by the Plasma wallpaper plugin and the CLI.</summary>
internal static class ApiEndpoints
{
    public const string ActionHeader = "X-OneDrive-Wallpaper";

    private const int DefaultW = 1920, DefaultH = 1080, DefaultInterval = 1440;
    private const int MinSide = 256, MaxSide = 8192;
    private const int MaxSlotIdLength = 64;

    private static readonly string[] LoopbackHosts = ["127.0.0.1", "localhost", "[::1]"];

    public static void Map(WebApplication app, int port)
    {
        app.Use((ctx, next) =>
        {
            // DNS rebinding: a page on evil.example resolved to 127.0.0.1 still sends its own Host.
            if (!IsLoopbackHost(ctx.Request.Host, port, ctx.Connection.LocalPort))
            {
                ctx.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
                return Task.CompletedTask;
            }
            // Browser pages can send simple cross-origin POSTs but not custom headers (without a preflight we never answer).
            if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
                && ctx.Request.Headers[ActionHeader] != "1")
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            return next(ctx);
        });

        app.MapGet("/status", (ServiceDeps d, IndexerWorker worker, SlotService slotService, ConfigReactions reactions) =>
        {
            var (indexed, excluded) = d.Store.GetCounts();
            var eligible = slotService.EligibleCount();
            var slots = d.Store.GetSlots().Select(s => new SlotStatus(s.Id, s.CurrentPhoto, s.LastSeen)).ToList();
            return new StatusResponse(VersionInfo.Display, d.Tokens.State.ToString(), d.Config.CurrentValue.RootPath,
                worker.IsIndexing, indexed, eligible, excluded, worker.LastSync, worker.LastError, slots,
                reactions.RestartRequired);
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

        app.MapPost("/photo/{photoId:long}/exclude", async (long photoId, ServiceDeps d, SlotService slots, CancellationToken ct) =>
        {
            if (d.Store.PhotoExists(photoId)) await slots.ExcludeAsync(photoId, ct);
            return Results.NoContent();
        });

        app.MapPost("/excluded/reset", (SlotService slots) => new ResetResponse(slots.ResetExclusions()));

        app.MapPost("/reindex", (IndexerWorker worker) =>
        {
            worker.RequestFullReindex();
            return Results.Accepted();
        });

        // Serves only what is already cached; never fetches.
        app.MapGet("/image/{photoId:long}", (long photoId, HttpRequest req, HttpResponse resp, ImageCache cache) =>
        {
            var w = Query(req, "w", 0);
            var h = Query(req, "h", 0);
            var path = (w > 0 && h > 0 ? cache.TryGet(photoId, w, h) : null) ?? cache.TryGetAny(photoId)?.Path;
            if (path is null) return Results.NotFound();
            resp.Headers.CacheControl = "max-age=86400";
            return Results.File(path, "image/jpeg");
        });
    }

    /// <summary>
    /// Loopback names only. Port must be absent (TestServer sends a bare <c>localhost</c>), the configured port, or the
    /// port the connection actually arrived on (port 0 binds).
    /// </summary>
    private static bool IsLoopbackHost(HostString host, int configuredPort, int localPort) =>
        LoopbackHosts.Contains(host.Host, StringComparer.OrdinalIgnoreCase)
        && (host.Port is null || host.Port == configuredPort || host.Port == localPort);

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
