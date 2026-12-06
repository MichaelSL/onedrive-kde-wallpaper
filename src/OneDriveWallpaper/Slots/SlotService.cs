// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Images;
using OneDriveWallpaper.Index;
using OneDriveWallpaper.Picking;

namespace OneDriveWallpaper.Slots;

/// <summary>What a slot should display. <c>State</c> is one of "ok", "indexing", "no_photos", "offline".</summary>
public sealed record SlotView(long? PhotoId, string? ImageUrl, string? TakenDate, bool IsOnThisDay, string? Caption, string State);

/// <summary>
/// Per-screen slots: persists each slot's current photo, rotates it when due, prefetches the next one in the
/// background and keeps the photos in use pinned in the image cache. Slot mutations are serialised.
/// </summary>
public sealed class SlotService(
    IndexStore store,
    Picker picker,
    ImageFetcher fetcher,
    ImageCache cache,
    Func<AppConfig> config,
    TimeProvider time,
    TimeZoneInfo tz,
    ILogger<SlotService>? log = null)
{
    private const int MaxRetryPicks = 5;
    private static readonly TimeSpan StaleSlotAge = TimeSpan.FromDays(7);

    private readonly ILogger _log = log ?? NullLogger<SlotService>.Instance;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _prefetchLock = new();
    private readonly HashSet<Task> _prefetches = [];

    /// <summary>Set by the host; reports whether an index sync is running (for the "indexing" state).</summary>
    public Func<bool> IsIndexing { get; set; } = () => false;

    /// <summary>Completes when every background prefetch started so far has finished. Never faults.</summary>
    public Task PendingPrefetch
    {
        get { lock (_prefetchLock) return Task.WhenAll(_prefetches); }
    }

    public async Task<SlotView> GetCurrentAsync(string slotId, int w, int h, int intervalMinutes, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ctx = NewContext();
            store.PruneSlots(ctx.Now - StaleSlotAge);
            var row = (store.GetSlot(slotId) ?? new SlotRow(slotId, intervalMinutes, w, h, null, false, null, null, ctx.Now))
                with { IntervalMin = intervalMinutes, Width = w, Height = h, LastSeen = ctx.Now };
            store.SaveSlot(row);

            if (row.CurrentPhoto is long current && ctx.Eligible.ContainsKey(current)
                && row.ShownSince is { } since && !Rotation.IsDue(since, ctx.Now, intervalMinutes, tz))
            {
                var (r, offline) = await RenditionOfCurrentAsync(row, ct).ConfigureAwait(false);
                if (r is not null) return View(row, r, offline, ctx);
                // Not even a cached copy of the current photo: try to replace it.
            }
            return await RotateAsync(row, ctx, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Rotates the slot now. Throws <see cref="KeyNotFoundException"/> for an unknown slot.</summary>
    public async Task<SlotView> NextAsync(string slotId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var row = store.GetSlot(slotId) ?? throw new KeyNotFoundException($"Unknown slot '{slotId}'.");
            return await RotateAsync(row, NewContext(), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task NextAllAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ctx = NewContext();
            foreach (var slot in store.GetSlots())
                if (store.GetSlot(slot.Id) is { } row) await RotateAsync(row, ctx, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Excludes the photo, then rotates every slot currently showing it.</summary>
    public async Task ExcludeAsync(long photoId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            store.Exclude(photoId);
            var ctx = NewContext();
            foreach (var slot in store.GetSlots().Where(s => s.CurrentPhoto == photoId))
                if (store.GetSlot(slot.Id) is { } row) await RotateAsync(row, ctx, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Clears all exclusions. Touches only the (thread-safe) store, so it does not take the gate.</summary>
    public int ResetExclusions() => store.ResetExclusions();

    private sealed record Context(
        EligibilityRules Rules,
        double POnThisDay,
        DateTimeOffset Now,
        DateOnly Today,
        DateTimeOffset StartOfToday,
        Dictionary<long, EligibleCandidate> Eligible);

    private Context NewContext()
    {
        var cfg = config();
        var rules = EligibilityRules.From(cfg);
        var now = time.GetUtcNow();
        var local = TimeZoneInfo.ConvertTime(now, tz);
        var midnight = local.Date;
        var startOfToday = new DateTimeOffset(midnight, tz.GetUtcOffset(midnight));
        var eligible = store.GetCandidates().Where(rules.IsEligible).ToDictionary(c => c.PhotoId);
        return new Context(rules, cfg.OnThisDayProbability, now, DateOnly.FromDateTime(midnight), startOfToday, eligible);
    }

    /// <summary>
    /// Replaces the slot's photo and returns the view. On failure keeps the current photo (shown_since unchanged)
    /// so the next poll retries.
    /// </summary>
    private async Task<SlotView> RotateAsync(SlotRow row, Context ctx, CancellationToken ct)
    {
        var chosen = await ChooseAsync(row, ctx, ct).ConfigureAwait(false);
        if (chosen is null)
        {
            if (row.CurrentPhoto is not long current) return Empty(ctx);
            if (!MayKeep(current, ctx))
            {
                // Never keep showing a photo the user excluded or that the rules now reject.
                store.SaveSlot(row with { CurrentPhoto = null, CurrentOnThisDay = false, ShownSince = null, NextPhoto = null });
                cache.Evict(Pinned());
                return Empty(ctx);
            }
            var (r, offline) = await RenditionOfCurrentAsync(row, ct).ConfigureAwait(false);
            return View(row, r, offline, ctx);
        }

        var (rendition, onThisDay, isOffline) = chosen.Value;
        store.RecordShown(rendition.PhotoId, row.Id, ctx.Now);
        var updated = row with
        {
            CurrentPhoto = rendition.PhotoId,
            CurrentOnThisDay = onThisDay,
            ShownSince = ctx.Now,
            NextPhoto = null,
        };
        store.SaveSlot(updated);
        if (!isOffline) StartPrefetch(updated.Id, rendition.PhotoId);
        cache.Evict(Pinned());
        return View(updated, rendition, isOffline, ctx);
    }

    /// <summary>
    /// Picks and fetches a replacement. The picker's on-this-day result wins; otherwise the prefetched next photo is
    /// used when still eligible and free; then the picker's random pick and up to five further distinct picks; then a
    /// random eligible photo that is already cached at any size (offline fallback).
    /// </summary>
    private async Task<(CachedRendition Rendition, bool OnThisDay, bool Offline)?> ChooseAsync(SlotRow row, Context ctx, CancellationToken ct)
    {
        var busy = BusyFor(row);
        var tried = new HashSet<long>();

        var first = Pick(ctx, ctx.POnThisDay, busy);
        if (first is null or { IsOnThisDay: false }
            && row.NextPhoto is long next && ctx.Eligible.ContainsKey(next) && !busy.Contains(next)
            && await TryFetchAsync(next, row, tried, ct).ConfigureAwait(false) is { } prefetched)
            return (prefetched, false, false);

        if (first is not null && await TryFetchAsync(first.PhotoId, row, tried, ct).ConfigureAwait(false) is { } r0)
            return (r0, first.IsOnThisDay, false);

        for (var i = 0; i < MaxRetryPicks; i++)
        {
            var pick = Pick(ctx, ctx.POnThisDay, new HashSet<long>(busy.Concat(tried)));
            if (pick is null) break;
            if (await TryFetchAsync(pick.PhotoId, row, tried, ct).ConfigureAwait(false) is { } r)
                return (r, pick.IsOnThisDay, false);
        }

        var cached = cache.All()
            .Where(c => ctx.Eligible.ContainsKey(c.PhotoId) && !busy.Contains(c.PhotoId))
            .GroupBy(c => c.PhotoId)
            .ToList();
        if (cached.Count == 0) return null;
        return (cached[Random.Shared.Next(cached.Count)].First(), false, true);
    }

    /// <summary>
    /// A current photo may stay after a failed rotation if it is still eligible, or if its items were deleted on
    /// OneDrive (its cached image is served until a replacement is found). Excluded or rule-rejected photos may not.
    /// </summary>
    private bool MayKeep(long photoId, Context ctx) =>
        ctx.Eligible.ContainsKey(photoId)
        || (!store.IsExcluded(photoId) && store.GetItemIdForPhoto(photoId) is null);

    private PickResult? Pick(Context ctx, double pOnThisDay, IReadOnlySet<long> busy) =>
        picker.Pick(ctx.Rules, pOnThisDay, ctx.Today, ctx.Now, ctx.StartOfToday, busy);

    private async Task<CachedRendition?> TryFetchAsync(long photoId, SlotRow row, HashSet<long> tried, CancellationToken ct)
    {
        if (!tried.Add(photoId)) return null;
        return await EnsureAsync(photoId, row.Width, row.Height, ct).ConfigureAwait(false);
    }

    private async Task<CachedRendition?> EnsureAsync(long photoId, int w, int h, CancellationToken ct)
    {
        try
        {
            return await fetcher.EnsureAsync(photoId, w, h, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Fetching photo {PhotoId} failed.", photoId);
            return null;
        }
    }

    /// <summary>The current photo at the slot's size, else any cached rendition of it (offline).</summary>
    private async Task<(CachedRendition? Rendition, bool Offline)> RenditionOfCurrentAsync(SlotRow row, CancellationToken ct)
    {
        var id = row.CurrentPhoto!.Value;
        if (await EnsureAsync(id, row.Width, row.Height, ct).ConfigureAwait(false) is { } r) return (r, false);
        return (cache.TryGetAny(id), true);
    }

    /// <summary>Photos other slots show or have prefetched, plus this slot's current photo (rotation must change it).</summary>
    private HashSet<long> BusyFor(SlotRow row)
    {
        var busy = new HashSet<long>();
        foreach (var s in store.GetSlots().Where(s => s.Id != row.Id))
        {
            if (s.CurrentPhoto is long c) busy.Add(c);
            if (s.NextPhoto is long n) busy.Add(n);
        }
        if (row.CurrentPhoto is long own) busy.Add(own);
        return busy;
    }

    private HashSet<long> Pinned()
    {
        var pinned = new HashSet<long>();
        foreach (var s in store.GetSlots())
        {
            if (s.CurrentPhoto is long c) pinned.Add(c);
            if (s.NextPhoto is long n) pinned.Add(n);
        }
        return pinned;
    }

    private void StartPrefetch(string slotId, long current)
    {
        var task = Task.Run(() => PrefetchAsync(slotId, current));
        lock (_prefetchLock) _prefetches.Add(task);
        task.ContinueWith(t => { lock (_prefetchLock) _prefetches.Remove(t); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Picks (under the gate), fetches (outside it), then records the slot's next photo (under the gate) unless the
    /// slot moved on meanwhile or another slot took the photo. Errors are logged and swallowed.
    /// </summary>
    private async Task PrefetchAsync(string slotId, long current)
    {
        try
        {
            PickResult? pick;
            int w, h;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var row = store.GetSlot(slotId);
                if (row is null || row.CurrentPhoto != current || row.NextPhoto is not null) return;
                // Next is a plain random pick; the on-this-day roll happens at rotation time for the actual day.
                pick = Pick(NewContext(), 0, Pinned());
                (w, h) = (row.Width, row.Height);
            }
            finally
            {
                _gate.Release();
            }
            if (pick is null) return;

            if (await EnsureAsync(pick.PhotoId, w, h, CancellationToken.None).ConfigureAwait(false) is null) return;

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var row = store.GetSlot(slotId);
                if (row is not null && row.CurrentPhoto == current && row.NextPhoto is null && !BusyFor(row).Contains(pick.PhotoId))
                    store.SaveSlot(row with { NextPhoto = pick.PhotoId });
                // The rendition just written (kept or not) may have pushed the cache over its cap.
                cache.Evict(Pinned());
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Prefetching the next photo for slot {SlotId} failed.", slotId);
        }
    }

    private SlotView Empty(Context ctx) => new(null, null, null, false, null,
        ctx.Eligible.Count > 0 ? "offline" : IsIndexing() ? "indexing" : "no_photos");

    private SlotView View(SlotRow row, CachedRendition? r, bool offline, Context ctx)
    {
        var id = row.CurrentPhoto!.Value;
        var taken = ctx.Eligible.TryGetValue(id, out var c) ? c.TakenDate : store.GetTakenDate(id);
        return new SlotView(
            id,
            r is null ? null : string.Create(CultureInfo.InvariantCulture, $"/image/{id}?w={r.W}&h={r.H}"),
            taken?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            row.CurrentOnThisDay,
            taken is { } t ? Caption.For(t, row.CurrentOnThisDay) : null,
            offline || r is null ? "offline" : "ok");
    }
}
