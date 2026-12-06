// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace OneDriveWallpaper.Config;

/// <summary>
/// <c>config.json</c> as an <see cref="IOptionsMonitor{TOptions}"/>: reloaded through <see cref="ConfigStore.Load"/>
/// whenever the file changes (debounced), keeping the last good value when a reload fails.
/// </summary>
public sealed class LiveConfig : IOptionsMonitor<AppConfig>, IDisposable
{
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(500);

    private readonly OptionsMonitor<AppConfig> _monitor;
    private readonly IDisposable? _source;
    private readonly IDisposable? _files;

    private LiveConfig(OptionsMonitor<AppConfig> monitor, IDisposable? source, IDisposable? files)
    {
        _monitor = monitor;
        _source = source;
        _files = files;
    }

    /// <summary>
    /// Watches <paramref name="configFile"/> (creating its directory 0700 if missing). <paramref name="initial"/> is the
    /// config already loaded at startup; it is what a failed reload falls back to until a good one succeeds. If the
    /// file cannot be watched (e.g. the inotify limit is reached) it logs a warning and serves <paramref name="initial"/>.
    /// </summary>
    public static LiveConfig Create(string configFile, AppConfig initial, TimeProvider time, ILogger log) =>
        Create(configFile, initial, time, log, dir => new PhysicalFileProvider(dir));

    internal static LiveConfig Create(
        string configFile, AppConfig initial, TimeProvider time, ILogger log, Func<string, IFileProvider> fileProvider)
    {
        var path = Path.GetFullPath(configFile);
        var dir = Path.GetDirectoryName(path)!;
        AppPaths.EnsurePrivateDirectory(dir);
        var factory = new ConfigFileOptionsFactory(path, initial, log);

        IFileProvider? files = null;
        DebouncedChangeTokenSource? source = null;
        try
        {
            files = fileProvider(dir);
            var name = Path.GetFileName(path);
            source = new DebouncedChangeTokenSource(() => files.Watch(name), time, Debounce, log);
        }
        catch (Exception ex)
        {
            log.LogWarning("Cannot watch '{Path}' ({Error}); live config reload disabled, restart the service after edits.",
                path, ex.Message);
            (files as IDisposable)?.Dispose();
            files = null;
        }

        IOptionsChangeTokenSource<AppConfig>[] sources = source is null ? [] : [source];
        var monitor = new OptionsMonitor<AppConfig>(factory, sources, new OptionsCache<AppConfig>());
        return new LiveConfig(monitor, source, files as IDisposable);
    }

    public AppConfig CurrentValue => _monitor.CurrentValue;

    public AppConfig Get(string? name) => _monitor.Get(name);

    public IDisposable? OnChange(Action<AppConfig, string?> listener) => _monitor.OnChange(listener);

    public void Dispose()
    {
        _monitor.Dispose();
        _source?.Dispose();
        _files?.Dispose();
    }
}

/// <summary>
/// Builds <see cref="AppConfig"/> with <see cref="ConfigStore.Load"/> (not the configuration binder, whose array
/// binding appends to the default arrays). A failed or missing reload logs once and returns the last good value, so
/// <see cref="IOptionsMonitor{TOptions}.CurrentValue"/> never throws.
/// </summary>
internal sealed class ConfigFileOptionsFactory(string path, AppConfig initial, ILogger log) : IOptionsFactory<AppConfig>
{
    private readonly ConfigStore _store = new(path);
    private readonly object _lock = new();
    private AppConfig _lastGood = initial;
    private bool _created;

    public AppConfig Create(string name)
    {
        lock (_lock)
        {
            var reload = _created;
            _created = true;
            if (!File.Exists(path))
            {
                if (reload) log.LogWarning("Config file '{Path}' was removed; keeping the previous configuration.", path);
                return _lastGood;
            }

            try
            {
                _lastGood = _store.Load();
                if (reload) log.LogInformation("Configuration reloaded from '{Path}'.", path);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                log.LogError("{Error}; keeping the previous configuration.", ex.Message);
            }
            return _lastGood;
        }
    }
}

/// <summary>
/// Change tokens for the options monitor that fire once a burst of file changes has been quiet for the debounce
/// delay (editors often write a file several times, or truncate before writing).
/// </summary>
internal sealed class DebouncedChangeTokenSource : IOptionsChangeTokenSource<AppConfig>, IDisposable
{
    private readonly TimeSpan _delay;
    private readonly ILogger _log;
    private readonly ITimer _timer;
    private readonly IDisposable _watch;
    private readonly object _lock = new();
    private CancellationTokenSource _cts = new();

    public DebouncedChangeTokenSource(Func<IChangeToken> watch, TimeProvider time, TimeSpan delay, ILogger log)
    {
        _delay = delay;
        _log = log;
        _timer = time.CreateTimer(_ => Fire(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try
        {
            // Re-registers on the fresh token after each change.
            _watch = ChangeToken.OnChange(watch, () => _timer.Change(_delay, Timeout.InfiniteTimeSpan));
        }
        catch
        {
            _timer.Dispose();
            throw;
        }
    }

    public string? Name => Options.DefaultName;

    public IChangeToken GetChangeToken()
    {
        lock (_lock) return new CancellationChangeToken(_cts.Token);
    }

    private void Fire()
    {
        CancellationTokenSource fired;
        lock (_lock)
        {
            fired = _cts;
            _cts = new CancellationTokenSource();
        }

        try
        {
            fired.Cancel();
        }
        catch (Exception ex)
        {
            // A failing listener must not take down the timer thread (and with it the process).
            _log.LogError(ex, "Applying the reloaded configuration failed.");
        }
        finally
        {
            fired.Dispose();
        }
    }

    public void Dispose()
    {
        _watch.Dispose();
        _timer.Dispose();
        lock (_lock) _cts.Dispose();
    }
}
