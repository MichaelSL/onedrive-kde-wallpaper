// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OneDriveWallpaper.Auth;
using OneDriveWallpaper.Config;

namespace OneDriveWallpaper.Api;

/// <summary>
/// The config changes that reading <see cref="IOptionsMonitor{TOptions}.CurrentValue"/> alone does not cover: wakes the
/// indexer (cancelling a sync of the old root) when the root folder or poll interval changes or a new client id's token provider is ready, and flags a
/// port change (the listener cannot be rebound).
/// </summary>
public sealed class ConfigReactions : IDisposable
{
    private readonly IndexerWorker _worker;
    private readonly int _boundPort;
    private readonly ILogger _log;
    private readonly IDisposable? _subscription;
    private readonly ReloadingTokenProvider? _tokens;
    private readonly object _lock = new();
    private AppConfig _last;
    private volatile bool _restartRequired;

    public ConfigReactions(
        IOptionsMonitor<AppConfig> config, ITokenProvider tokens, IndexerWorker worker, int boundPort, ILogger<ConfigReactions> log)
    {
        _worker = worker;
        // The rebuild finishes after the config change; without this the worker would notice only at its 60 s recheck.
        _tokens = tokens as ReloadingTokenProvider;
        if (_tokens is not null) _tokens.Changed += worker.Wake;
        _boundPort = boundPort;
        _log = log;
        _last = config.CurrentValue;
        _subscription = config.OnChange(Apply);
    }

    /// <summary>The configured port differs from the one the service listens on.</summary>
    public bool RestartRequired => _restartRequired;

    private void Apply(AppConfig next)
    {
        AppConfig previous;
        bool wasRestartRequired;
        bool restartRequired;
        lock (_lock)
        {
            previous = _last;
            _last = next;
            wasRestartRequired = _restartRequired;
            _restartRequired = restartRequired = next.Port != _boundPort;
        }

        if (restartRequired && !wasRestartRequired)
            _log.LogWarning(
                "Port change requires `systemctl --user restart onedrive-wallpaper`; still serving on port {Port}.", _boundPort);

        if (previous.RootPath != next.RootPath) _worker.RootChanged();
        else if (previous.DeltaPollMinutes != next.DeltaPollMinutes) _worker.Wake();
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        if (_tokens is not null) _tokens.Changed -= _worker.Wake;
    }
}
