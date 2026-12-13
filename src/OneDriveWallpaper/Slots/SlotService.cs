// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Graph;
using OneDriveWallpaper.Images;
using OneDriveWallpaper.Index;
using OneDriveWallpaper.Picking;

namespace OneDriveWallpaper.Slots;

/// <summary>What a slot should display. <c>State</c> is one of "ok", "indexing", "no_photos", "offline".</summary>
public sealed record SlotView(long? PhotoId, string? ImageUrl, string? TakenDate, bool IsOnThisDay, string? Caption, string State);

/// <summary>
/// Per-screen slots: persists each slot's current photo, rotates it when due, prefetches the next one in the
/// background and keeps the photos in use pinned in the image cache. Slot mutations are serialised.
/// Rotations and prefetches run on the service lifetime, not on the caller's token: a request that gives up only
/// stops waiting, the rotation finishes and its result is kept. Concurrent polls of one slot share one run.
/// Every fetch is bounded by <see cref="FetchTimeout"/>, and a rotation stops trying the network after its first
/// network failure, so the gate is never held for long. Exclusions take effect for polls without waiting for the gate.
/// </summary>
public sealed class SlotService(
    IndexStore store,
    Picker picker,
    ImageFetcher fetcher,
    ImageCache cache,
    Func<AppConfig> config,
    TimeProvider time,
    TimeZoneInfo tz,
    ILogger<SlotService>? log = null) : IDisposable
{
    private const int MaxRetryPicks = 5;
    /// <summary>A single photo fetch (thumbnail plus, if needed, the original) gives up after this long.</summary>
    public static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(20);
    /// <summary>How long a poll whose current photo was just excluded waits for its replacement before hiding it.</summary>
    private static readonly TimeSpan ExcludedPollWait = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan StaleSlotAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan RecentlyShown = TimeSpan.FromDays(30);
    private static readonly TimeSpan PrefetchRetryInterval = TimeSpan.FromMinutes(1);
    /// <summary>How often a poll may refresh last_seen and prune stale slots (pruning is at 7 days, so hourly is plenty).</summary>
    private static readonly TimeSpan Housekeeping = TimeSpan.FromHours(1);

    private readonly ILogger _log = log ?? NullLogger<SlotService>.Instance;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _prefetchLock = new();
    private readonly HashSet<Task> _prefetches = [];
    private readonly Dictionary<string, Prefetch> _prefetchBySlot = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _pollLock = new();
    private readonly Dictionary<string, Task<SlotView>> _polls = [];
    private readonly object _eligibleLock = new();
    private EligibleSet? _eligible;
    private DateTimeOffset? _lastPrune;

    /// <summary>Cancels in-flight rotations and prefetches (service shutdown). Idempotent.</summary>
    public void Dispose() => _lifetime.Cancel();

    /// <summary>Set by the host; reports whether an index sync is running (for the "indexing" state).</summary>
    public Func<bool> IsIndexing { get; set; } = () => false;

    /// <summary>Completes when every background prefetch started so far has finished. Never faults.</summary>
    public Task PendingPrefetch
    {
        get { lock (_prefetchLock) return Task.WhenAll(_prefetches); }
    }

    /// <summary>
    /// The slot's view, rotating first when due. Joins a poll of the same slot that is already running;
    /// <paramref name="ct"/> only bounds the wait. Never returns an excluded photo: when the slot's current photo is
    /// excluded and its replacement is not ready within <see cref="ExcludedPollWait"/> (e.g. another rotation holds the
    /// gate), the view has no photo, and the replacement is picked up by a later poll.
    /// </summary>
    public async Task<SlotView> GetCurrentAsync(string slotId, int w, int h, int intervalMinutes, CancellationToken ct)
    {
        var work = StartPoll(slotId, w, h, intervalMinutes);
        SlotView view;
        if (store.GetSlot(slotId) is { CurrentPhoto: long shown } && store.IsExcluded(shown))
        {
            try
            {
                view = await work.WaitAsync(ExcludedPollWait, time, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return Hidden;
            }
        }
        else
        {
            view = await work.WaitAsync(ct).ConfigureAwait(false);
        }
        // An exclusion recorded while the poll ran.
        return view.PhotoId is long p && store.IsExcluded(p) ? Hidden : view;
    }

    private static readonly SlotView Hidden = new(null, null, null, false, null, "offline");

    private Task<SlotView> StartPoll(string slotId, int w, int h, int intervalMinutes)
    {
        Task<SlotView>? work;
        lock (_pollLock)
        {
            if (!_polls.TryGetValue(slotId, out work))
            {
                var token = _lifetime.Token;
                work = Task.Run(() => CurrentCoreAsync(slotId, w, h, intervalMinutes, token), token);
                _polls[slotId] = work;
                work.ContinueWith(t =>
                {
                    _ = t.Exception; // observed: every waiter may have given up
                    lock (_pollLock)
                        if (_polls.TryGetValue(slotId, out var cur) && cur == t) _polls.Remove(slotId);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        return work;
    }

    /// <summary>Rotates the slot now. Throws <see cref="KeyNotFoundException"/> for an unknown slot.</summary>
    public Task<SlotView> NextAsync(string slotId, CancellationToken ct) => Detached(t => NextCoreAsync(slotId, t), ct);

    public Task NextAllAsync(CancellationToken ct) => Detached(NextAllCoreAsync, ct);

    /// <summary>
    /// Excludes the photo, then rotates every slot currently showing it. The exclusion is recorded at once (polls stop
    /// returning the photo even while another rotation holds the gate); only the rotations wait for the gate.
    /// </summary>
    public Task ExcludeAsync(long photoId, CancellationToken ct)
    {
        store.Exclude(photoId);
        return Detached(t => RotateAwayFromAsync(photoId, t), ct);
    }

    private Task<T> Detached<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        var token = _lifetime.Token;
        var task = Task.Run(() => work(token), token);
        task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task.WaitAsync(ct);
    }

    private Task Detached(Func<CancellationToken, Task> work, CancellationToken ct) =>
        Detached(async t => { await work(t).ConfigureAwait(false); return true; }, ct);

    /// <summary>
    /// A poll. When the current photo is not due, this is the fast path: one slot row, one candidate row and the cache
    /// entry of the current photo — no candidate scan, and no writes unless something changed (last_seen is refreshed
    /// at most hourly). Otherwise the slot rotates.
    /// </summary>
    private async Task<SlotView> CurrentCoreAsync(string slotId, int w, int h, int intervalMinutes, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = time.GetUtcNow();
            if (_lastPrune is not { } pruned || now - pruned >= Housekeeping)
            {
                store.PruneSlots(now - StaleSlotAge);
                _lastPrune = now;
            }

            var stored = store.GetSlot(slotId);
            var row = (stored ?? new SlotRow(slotId, intervalMinutes, w, h, null, false, null, null, now))
                with { IntervalMin = intervalMinutes, Width = w, Height = h };
            if (stored is null || row != stored || now - stored.LastSeen >= Housekeeping)
            {
                row = row with { LastSeen = now };
                store.SaveSlot(row);
            }

            // One network-failure budget for the whole poll: after one failed fetch the rest of it uses only the cache.
            var fetch = new FetchState();
            if (row.CurrentPhoto is long current && row.ShownSince is { } since && !Rotation.IsDue(since, now, intervalMinutes, tz)
                && store.GetCandidate(current) is { } candidate && EligibilityRules.From(config()).IsEligible(candidate))
            {
                if (row.Provisional)
                {
                    // An offline pick: replace it as soon as a fetch succeeds, keeping the shown day.
                    if (await TryReplaceAsync(row, NewContext(fetch), upgrade: true, ct).ConfigureAwait(false) is { } upgraded)
                        return upgraded;
                    if (cache.TryGetAny(current) is { } any) return View(row, any, offline: true, candidate.TakenDate);
                }
                else
                {
                    var (r, offline) = await RenditionOfCurrentAsync(row, fetch, ct).ConfigureAwait(false);
                    if (r is not null)
                    {
                        if (row.NextPhoto is null) RetryPrefetch(row);
                        return View(row, r, offline, candidate.TakenDate);
                    }
                }
                // Not even a cached copy of the current photo: try to replace it.
            }
            return await RotateAsync(row, NewContext(fetch), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SlotView> NextCoreAsync(string slotId, CancellationToken ct)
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

    private async Task NextAllCoreAsync(CancellationToken ct)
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

    private async Task RotateAwayFromAsync(long photoId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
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

    /// <summary>Number of eligible photos (from the cached candidate list).</summary>
    public int EligibleCount() => GetEligible().List.Count;

    private sealed record EligibleSet(
        long Generation,
        EligibilityRules Rules,
        IReadOnlyList<EligibleCandidate> List,
        Dictionary<long, EligibleCandidate> ById);

    /// <summary>
    /// The eligible candidates, rescanned only when the index generation or the rules changed. The generation is read
    /// before scanning, so a change during the scan invalidates the result next time.
    /// </summary>
    private EligibleSet GetEligible()
    {
        var rules = EligibilityRules.From(config());
        lock (_eligibleLock)
        {
            var generation = store.Generation;
            if (_eligible is { } e && e.Generation == generation && e.Rules == rules) return e;
            var list = store.GetCandidates().Where(rules.IsEligible).ToList();
            return _eligible = new EligibleSet(generation, rules, list, list.ToDictionary(c => c.PhotoId));
        }
    }

    private sealed record Context(
        IReadOnlyList<EligibleCandidate> EligibleList,
        double POnThisDay,
        DateTimeOffset Now,
        DateOnly Today,
        DateTimeOffset StartOfToday,
        Dictionary<long, EligibleCandidate> Eligible,
        FetchState Fetch);

    /// <summary>Shared by the fetches of one operation: after a network failure the rest of it uses only the cache.</summary>
    private sealed class FetchState
    {
        public bool NetworkFailed { get; set; }
    }

    private Context NewContext(FetchState? fetch = null)
    {
        var eligible = GetEligible();
        var now = time.GetUtcNow();
        var local = TimeZoneInfo.ConvertTime(now, tz);
        var midnight = local.Date;
        var startOfToday = new DateTimeOffset(midnight, tz.GetUtcOffset(midnight));
        return new Context(eligible.List, config().OnThisDayProbability, now, DateOnly.FromDateTime(midnight), startOfToday,
            eligible.ById, fetch ?? new FetchState());
    }

    /// <summary>
    /// Replaces the slot's photo and returns the view. On failure keeps the current photo (shown_since unchanged)
    /// so the next poll retries.
    /// </summary>
    private async Task<SlotView> RotateAsync(SlotRow row, Context ctx, CancellationToken ct)
    {
        if (await TryReplaceAsync(row, ctx, upgrade: false, ct).ConfigureAwait(false) is { } view) return view;

        if (row.CurrentPhoto is not long current) return Empty(ctx);
        if (!MayKeep(current, ctx))
        {
            // Never keep showing a photo the user excluded or that the rules now reject.
            store.SaveSlot(row with { CurrentPhoto = null, CurrentOnThisDay = false, ShownSince = null, NextPhoto = null, Provisional = false });
            cache.Evict(Pinned());
            return Empty(ctx);
        }
        var (r, offline) = await RenditionOfCurrentAsync(row, ctx.Fetch, ct).ConfigureAwait(false);
        return View(row, r, offline, ctx);
    }

    /// <summary>
    /// Picks, fetches and records a replacement; null (slot untouched) when nothing could be fetched. An upgrade
    /// replaces a provisional offline pick: it never falls back to the cache, tries a single candidate (so an offline
    /// poll costs one request) and keeps <c>ShownSince</c>, so the calendar-aligned rotation is not pushed back.
    /// </summary>
    private async Task<SlotView?> TryReplaceAsync(SlotRow row, Context ctx, bool upgrade, CancellationToken ct)
    {
        var tried = new HashSet<long>();
        var rejected = new HashSet<long>();
        (CachedRendition Rendition, bool OnThisDay, bool Offline)? chosen;
        while (true)
        {
            chosen = await ChooseAsync(row, ctx, tried, rejected, upgrade, ct).ConfigureAwait(false);
            if (chosen is null) return null;
            // Excluded while this rotation ran (exclusions do not wait for the gate): a failed pick, try another.
            var id = chosen.Value.Rendition.PhotoId;
            if (!store.IsExcluded(id)) break;
            rejected.Add(id);
            tried.Add(id);
        }

        var (rendition, onThisDay, isOffline) = chosen.Value;
        store.RecordShown(rendition.PhotoId, row.Id, ctx.Now);
        // A prefetched next photo that this rotation neither used nor failed on stays for the next rotation.
        var keepNext = row.NextPhoto is long n && n != rendition.PhotoId && !tried.Contains(n) && ctx.Eligible.ContainsKey(n);
        var updated = row with
        {
            CurrentPhoto = rendition.PhotoId,
            CurrentOnThisDay = onThisDay,
            ShownSince = upgrade ? row.ShownSince : ctx.Now,
            NextPhoto = keepNext ? row.NextPhoto : null,
            Provisional = isOffline,
        };
        store.SaveSlot(updated);
        if (!isOffline && updated.NextPhoto is null) StartPrefetch(updated.Id, rendition.PhotoId);
        cache.Evict(Pinned());
        return View(updated, rendition, isOffline, ctx);
    }

    /// <summary>
    /// Picks and fetches a replacement, in order: the picker's on-this-day pick; the prefetched next photo (when still
    /// eligible and free); the picker's random pick and up to five further distinct picks; then (offline fallback) a
    /// cached eligible photo, preferring ones not shown in the current bag epoch or the last 30 days. After the first
    /// fetch that fails for a network reason (Graph unavailable or timed out) it goes straight to the cache fallback.
    /// </summary>
    private async Task<(CachedRendition Rendition, bool OnThisDay, bool Offline)?> ChooseAsync(
        SlotRow row, Context ctx, HashSet<long> tried, IReadOnlySet<long> rejected, bool upgrade, CancellationToken ct)
    {
        var busy = BusyFor(row);
        var down = ctx.Fetch;

        var first = Pick(ctx, ctx.POnThisDay, busy);
        if (first is null)
        {
            // Other slots' queued next photos are a soft reservation: taking one beats showing nothing (a small
            // library). The owner discards it at rotation, because the busy set there includes this slot's current.
            busy = BusyFor(row, includeQueued: false);
            first = Pick(ctx, ctx.POnThisDay, busy);
        }
        if (first is { IsOnThisDay: true } && !down.NetworkFailed)
        {
            if (await TryFetchAsync(first.PhotoId, row, tried, down, ct).ConfigureAwait(false) is { } otd) return (otd, true, false);
            if (upgrade) return null;
        }

        if (!down.NetworkFailed && row.NextPhoto is long next && ctx.Eligible.ContainsKey(next) && !busy.Contains(next)
            && await TryFetchAsync(next, row, tried, down, ct).ConfigureAwait(false) is { } prefetched)
            return (prefetched, false, false);
        if (upgrade && (tried.Count > 0 || down.NetworkFailed)) return null;

        if (!down.NetworkFailed && first is not null
            && await TryFetchAsync(first.PhotoId, row, tried, down, ct).ConfigureAwait(false) is { } r0)
            return (r0, first.IsOnThisDay, false);
        if (upgrade) return null;

        for (var i = 0; i < MaxRetryPicks && !down.NetworkFailed; i++)
        {
            var pick = Pick(ctx, ctx.POnThisDay, new HashSet<long>(busy.Concat(tried)));
            if (pick is null) break;
            if (await TryFetchAsync(pick.PhotoId, row, tried, down, ct).ConfigureAwait(false) is { } r)
                return (r, pick.IsOnThisDay, false);
        }

        var cached = cache.All()
            .Where(c => ctx.Eligible.ContainsKey(c.PhotoId) && !busy.Contains(c.PhotoId) && !rejected.Contains(c.PhotoId))
            .GroupBy(c => c.PhotoId)
            .ToList();
        if (cached.Count == 0) return null;
        var recent = new HashSet<long>(store.GetShownInEpoch());
        recent.UnionWith(store.GetShownSince(ctx.Now - RecentlyShown));
        var fresh = cached.Where(g => !recent.Contains(g.Key)).ToList();
        var pool = fresh.Count > 0 ? fresh : cached;
        return (pool[Random.Shared.Next(pool.Count)].First(), false, true);
    }

    /// <summary>
    /// A current photo may stay after a failed rotation if it is still eligible, or if its items were deleted on
    /// OneDrive (its cached image is served until a replacement is found). Excluded or rule-rejected photos may not.
    /// </summary>
    private bool MayKeep(long photoId, Context ctx) =>
        !store.IsExcluded(photoId) // checked live: the context's eligible snapshot may predate an exclusion
        && (ctx.Eligible.ContainsKey(photoId) || store.GetItemIdForPhoto(photoId) is null);

    private PickResult? Pick(Context ctx, double pOnThisDay, IReadOnlySet<long> busy) =>
        picker.Pick(ctx.EligibleList, pOnThisDay, ctx.Today, ctx.Now, ctx.StartOfToday, busy);

    private async Task<CachedRendition?> TryFetchAsync(
        long photoId, SlotRow row, HashSet<long> tried, FetchState state, CancellationToken ct)
    {
        if (!tried.Add(photoId)) return null;
        return await EnsureAsync(photoId, row.Width, row.Height, state, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches a rendition within <see cref="FetchTimeout"/>; null on any failure. A timeout or an unavailable Graph
    /// marks <paramref name="state"/> as network-failed. Only cancellation of <paramref name="ct"/> propagates.
    /// </summary>
    private async Task<CachedRendition?> EnsureAsync(long photoId, int w, int h, FetchState state, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(FetchTimeout, time);
        try
        {
            return await fetcher.EnsureAsync(photoId, w, h, ct, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("Fetching photo {PhotoId} timed out after {Timeout}.", photoId, FetchTimeout);
            state.NetworkFailed = true;
            return null;
        }
        catch (GraphUnavailableException ex)
        {
            _log.LogWarning(ex, "Fetching photo {PhotoId} failed: OneDrive unavailable.", photoId);
            state.NetworkFailed = true;
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Fetching photo {PhotoId} failed.", photoId);
            return null;
        }
    }

    /// <summary>
    /// The current photo at the slot's size, else any cached rendition of it (offline). Skips the network when this
    /// operation already had a network failure.
    /// </summary>
    private async Task<(CachedRendition? Rendition, bool Offline)> RenditionOfCurrentAsync(
        SlotRow row, FetchState state, CancellationToken ct)
    {
        var id = row.CurrentPhoto!.Value;
        if (!state.NetworkFailed && await EnsureAsync(id, row.Width, row.Height, state, ct).ConfigureAwait(false) is { } r)
            return (r, false);
        return (cache.TryGetAny(id), true);
    }

    /// <summary>
    /// Photos other slots show (and, with <paramref name="includeQueued"/>, have prefetched), plus this slot's current
    /// photo (rotation must change it).
    /// </summary>
    private HashSet<long> BusyFor(SlotRow row, bool includeQueued = true)
    {
        var busy = new HashSet<long>();
        foreach (var s in store.GetSlots().Where(s => s.Id != row.Id))
        {
            if (s.CurrentPhoto is long c) busy.Add(c);
            if (includeQueued && s.NextPhoto is long n) busy.Add(n);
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

    /// <param name="Superseded">Cancelled when a newer prefetch for the slot starts. Never disposed: it has no timer or handle.</param>
    private sealed record Prefetch(Task Task, DateTimeOffset StartedAt, CancellationTokenSource Superseded);

    /// <summary>
    /// Starts the slot's prefetch. At most one runs per slot: a newer one cancels the older (whose slot has moved on)
    /// and waits for it to finish before starting.
    /// </summary>
    private void StartPrefetch(string slotId, long current)
    {
        var superseded = new CancellationTokenSource();
        Task task;
        Prefetch? older;
        lock (_prefetchLock)
        {
            older = _prefetchBySlot.GetValueOrDefault(slotId);
            var olderTask = older?.Task ?? Task.CompletedTask;
            task = Task.Run(async () =>
            {
                await olderTask.ConfigureAwait(false); // never faults
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, superseded.Token);
                await PrefetchAsync(slotId, current, linked.Token).ConfigureAwait(false);
            }, CancellationToken.None);
            _prefetches.Add(task);
            _prefetchBySlot[slotId] = new Prefetch(task, time.GetUtcNow(), superseded);
        }
        older?.Superseded.Cancel();
        task.ContinueWith(t => { lock (_prefetchLock) _prefetches.Remove(t); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// A poll found no prefetched next photo (the last prefetch failed or was discarded): start another, unless one is
    /// still running for the slot or the last one started less than a minute ago.
    /// </summary>
    private void RetryPrefetch(SlotRow row)
    {
        lock (_prefetchLock)
        {
            if (_prefetchBySlot.TryGetValue(row.Id, out var last)
                && (!last.Task.IsCompleted || time.GetUtcNow() - last.StartedAt < PrefetchRetryInterval)) return;
        }
        StartPrefetch(row.Id, row.CurrentPhoto!.Value);
    }

    /// <summary>
    /// Picks (under the gate), fetches (outside it), then records the slot's next photo (under the gate) unless the
    /// slot moved on meanwhile or another slot took the photo. Errors are logged and swallowed.
    /// </summary>
    private async Task PrefetchAsync(string slotId, long current, CancellationToken ct)
    {
        try
        {
            PickResult? pick;
            int w, h;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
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

            if (await EnsureAsync(pick.PhotoId, w, h, new FetchState(), ct).ConfigureAwait(false) is null) return;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Service shutting down, or superseded by a newer prefetch for the slot.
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
        return View(row, r, offline, ctx.Eligible.TryGetValue(id, out var c) ? c.TakenDate : store.GetTakenDate(id));
    }

    private static SlotView View(SlotRow row, CachedRendition? r, bool offline, DateOnly? taken)
    {
        var id = row.CurrentPhoto!.Value;
        return new SlotView(
            id,
            r is null ? null : string.Create(CultureInfo.InvariantCulture, $"/image/{id}?w={r.W}&h={r.H}"),
            taken?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            row.CurrentOnThisDay,
            taken is { } t ? Caption.For(t, row.CurrentOnThisDay) : null,
            offline || r is null ? "offline" : "ok");
    }
}
