// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OneDriveWallpaper.Auth;
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Graph;
using OneDriveWallpaper.Index;

namespace OneDriveWallpaper.Api;

/// <summary>
/// Keeps the index in sync: syncs on start, then every <see cref="AppConfig.DeltaPollMinutes"/>. While not signed in
/// or without a root folder it records why and rechecks every 60 s. Sync failures are recorded and logged, never thrown.
/// </summary>
public sealed class IndexerWorker(
    Indexer indexer,
    ITokenProvider tokens,
    Func<AppConfig> config,
    TimeProvider time,
    ILogger<IndexerWorker> log) : BackgroundService
{
    private static readonly TimeSpan BlockedRecheck = TimeSpan.FromSeconds(60);
    private const int MaxPollMinutes = 24 * 60;

    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _lock = new();
    private readonly List<(long Count, TaskCompletionSource Tcs)> _cycleWaiters = [];
    private bool _fullRequested;
    private CancellationTokenSource? _syncCts;
    private long _cycles;
    private volatile bool _indexing;
    private DateTimeOffset? _lastSync;
    private string? _lastError;

    public bool IsIndexing => _indexing;

    public DateTimeOffset? LastSync { get { lock (_lock) return _lastSync; } }

    public string? LastError { get { lock (_lock) return _lastError; } }

    /// <summary>Number of loop iterations (sync attempts or skipped checks) completed so far.</summary>
    internal long CompletedCycles { get { lock (_lock) return _cycles; } }

    /// <summary>Asks for a full re-enumeration; wakes the loop immediately (or right after a running sync).</summary>
    public void RequestFullReindex()
    {
        lock (_lock)
        {
            _fullRequested = true;
            if (_wake.CurrentCount == 0) _wake.Release();
        }
    }

    /// <summary>
    /// Runs the loop now (or right after a running sync) instead of at the end of the current wait, e.g. after the
    /// root folder or poll interval changed. A changed root is fully resynced by the indexer.
    /// </summary>
    public void Wake()
    {
        lock (_lock)
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
    }

    /// <summary>
    /// The root folder changed: cancels a sync that is running on the old root (it records no error) and wakes the loop
    /// so the new root is synced right away.
    /// </summary>
    public void RootChanged()
    {
        lock (_lock)
        {
            try { _syncCts?.Cancel(); }
            catch (ObjectDisposedException) { /* sync just finished */ }
            if (_wake.CurrentCount == 0) _wake.Release();
        }
    }

    /// <summary>
    /// Test hook: completes once <paramref name="count"/> iterations have finished and the loop's next wait is armed
    /// (so advancing a fake clock afterwards reliably fires it).
    /// </summary>
    internal Task WaitForCyclesAsync(long count)
    {
        lock (_lock)
        {
            if (_cycles >= count) return Task.CompletedTask;
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _cycleWaiters.Add((count, tcs));
            return tcs.Task;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;
            if (!await RefreshAuthAsync(stoppingToken).ConfigureAwait(false)) return;
            if (BlockedReason() is { } reason)
            {
                if (SetError(reason)) log.LogInformation("Index sync skipped: {Reason}", reason);
                wait = BlockedRecheck;
            }
            else
            {
                if (!await SyncOnceAsync(stoppingToken).ConfigureAwait(false)) return;
                wait = TimeSpan.FromMinutes(Math.Clamp(config().DeltaPollMinutes, 1, MaxPollMinutes));
            }

            using var timer = new CancellationTokenSource(wait, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, timer.Token);
            CompleteCycle();
            try
            {
                await _wake.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // Poll interval elapsed.
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// The token provider only re-checks the keyring / account cache when a token is requested, so ask for one while
    /// blocked on auth. Returns false only when the host is stopping.
    /// </summary>
    private async Task<bool> RefreshAuthAsync(CancellationToken stoppingToken)
    {
        if (tokens.State is not (AuthState.KeyringLocked or AuthState.NotSignedIn)) return true;
        try
        {
            await tokens.GetAccessTokenAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Token refresh failed.");
        }
        return true;
    }

    private string? BlockedReason() => tokens.State switch
    {
        AuthState.KeyringLocked => "keyring locked",
        not AuthState.SignedIn => "not signed in",
        _ => config().RootPath is null ? "no root folder configured" : null,
    };

    /// <summary>Runs one sync; returns false only when the host is stopping.</summary>
    private async Task<bool> SyncOnceAsync(CancellationToken stoppingToken)
    {
        bool full;
        lock (_lock)
        {
            full = _fullRequested;
            _fullRequested = false;
        }

        using var syncCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        lock (_lock) _syncCts = syncCts;
        // Read after publishing the CTS: a root change from here on cancels this sync.
        var rootPath = config().RootPath!;
        _indexing = true;
        try
        {
            await indexer.SyncAsync(rootPath, full, syncCts.Token).ConfigureAwait(false);
            lock (_lock)
            {
                _lastSync = time.GetUtcNow();
                _lastError = null;
            }
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException) when (syncCts.IsCancellationRequested)
        {
            // RootChanged(): not a failure. Keep a pending full reindex; the loop syncs the new root next.
            if (full) lock (_lock) _fullRequested = true;
            log.LogInformation("Photo folder changed, restarting index.");
            return true;
        }
        catch (Exception ex)
        {
            if (full) lock (_lock) _fullRequested = true; // retry the full reindex on the next run
            SetError(ex.Message);
            if (ex is FolderNotFoundException or GraphUnavailableException)
                log.LogWarning("Index sync failed: {Error}", ex.Message);
            else
                log.LogError(ex, "Index sync failed.");
            return true;
        }
        finally
        {
            lock (_lock) _syncCts = null;
            _indexing = false;
        }
    }

    /// <summary>Records the error; returns whether it differs from the previous one.</summary>
    private bool SetError(string error)
    {
        lock (_lock)
        {
            var changed = _lastError != error;
            _lastError = error;
            return changed;
        }
    }

    private void CompleteCycle()
    {
        List<TaskCompletionSource> ready;
        lock (_lock)
        {
            _cycles++;
            ready = [.. _cycleWaiters.Where(w => w.Count <= _cycles).Select(w => w.Tcs)];
            _cycleWaiters.RemoveAll(w => w.Count <= _cycles);
        }
        foreach (var tcs in ready) tcs.TrySetResult();
    }

    public override void Dispose()
    {
        base.Dispose();
        _wake.Dispose();
    }
}
