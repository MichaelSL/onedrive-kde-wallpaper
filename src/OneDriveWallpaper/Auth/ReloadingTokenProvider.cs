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
    private readonly IDisposable? _subscription;
    private readonly object _lock = new();
    private volatile ITokenProvider _current;
    private string? _clientId;
    private Task _pending = Task.CompletedTask;

    private ReloadingTokenProvider(
        IOptionsMonitor<AppConfig> config, Func<string?, Task<ITokenProvider>> create, ITokenProvider initial,
        string? clientId, ILogger log)
    {
        _create = create;
        _log = log;
        _current = initial;
        _clientId = clientId;
        _subscription = config.OnChange(c => Enqueue(Normalize(c.ClientId)));
    }

    public static async Task<ReloadingTokenProvider> CreateAsync(
        IOptionsMonitor<AppConfig> config, Func<string?, Task<ITokenProvider>> create, ILogger log)
    {
        var clientId = Normalize(config.CurrentValue.ClientId);
        var initial = await create(clientId).ConfigureAwait(false);
        return new ReloadingTokenProvider(config, create, initial, clientId, log);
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
        }
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        (_current as IDisposable)?.Dispose();
    }
}
