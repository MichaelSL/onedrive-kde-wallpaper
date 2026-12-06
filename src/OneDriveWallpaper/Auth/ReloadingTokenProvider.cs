// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OneDriveWallpaper.Config;

namespace OneDriveWallpaper.Auth;

/// <summary>
/// Forwards to a token provider built for the configured client id, and rebuilds it when <see cref="AppConfig.ClientId"/>
/// changes. Until a rebuild completes (or if it fails) the previous provider keeps serving.
/// </summary>
public sealed class ReloadingTokenProvider : ITokenProvider, IDisposable
{
    private readonly Func<string?, Task<ITokenProvider>> _create;
    private readonly ILogger _log;
    private readonly object _lock = new();
    private IDisposable? _subscription;
    private volatile ITokenProvider _current = null!;
    private string? _clientId;
    private Task _pending;

    private ReloadingTokenProvider(Func<string?, Task<ITokenProvider>> create, Task startup, ILogger log)
    {
        _create = create;
        _log = log;
        _pending = startup;
    }

    /// <summary>Raised after a rebuild for a new client id completes (e.g. so the indexer re-checks auth now).</summary>
    public event Action? Changed;

    public static async Task<ReloadingTokenProvider> CreateAsync(
        IOptionsMonitor<AppConfig> config, Func<string?, Task<ITokenProvider>> create, ILogger log)
    {
        // Subscribe before building the first provider so an edit made meanwhile is not lost; rebuilds queue behind it.
        var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ReloadingTokenProvider(create, startup.Task, log);
        provider._subscription = config.OnChange(c => provider.Enqueue(Normalize(c.ClientId)));
        try
        {
            var clientId = Normalize(config.CurrentValue.ClientId);
            provider._current = await create(clientId).ConfigureAwait(false);
            provider._clientId = clientId;
        }
        catch
        {
            provider._subscription?.Dispose();
            throw;
        }
        finally
        {
            startup.SetResult();
        }

        // Covers a change whose notification raced the subscription.
        provider.Enqueue(Normalize(config.CurrentValue.ClientId));
        return provider;
    }

    public AuthState State => _current.State;

    public Task<string?> GetAccessTokenAsync(CancellationToken ct) => _current.GetAccessTokenAsync(ct);

    /// <summary>Completes when every rebuild requested so far has finished (test hook). Never faults.</summary>
    internal Task PendingSwap
    {
        get { lock (_lock) return _pending; }
    }

    private static string? Normalize(string? clientId) => string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim();

    private void Enqueue(string? clientId)
    {
        lock (_lock) _pending = SwapAsync(_pending, clientId);
    }

    /// <summary>Rebuilds run one at a time, in order, so the last requested client id wins.</summary>
    private async Task SwapAsync(Task previous, string? clientId)
    {
        await Task.Yield(); // never run the factory under _lock
        await previous.ConfigureAwait(false);
        if (clientId == _clientId) return;

        try
        {
            var next = await _create(clientId).ConfigureAwait(false);
            var old = _current;
            _current = next;
            _clientId = clientId;
            (old as IDisposable)?.Dispose();
            _log.LogInformation("Client ID changed; auth state is now {State}.", next.State);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not apply the new client ID; keeping the previous one.");
            return;
        }

        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "A token provider change handler failed.");
        }
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        (_current as IDisposable)?.Dispose();
    }
}
