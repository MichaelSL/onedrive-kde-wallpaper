// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using OneDriveWallpaper.Config;
using Xunit;

namespace OneDriveWallpaper.Tests;

public sealed class LiveConfigTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "odw-live-" + Guid.NewGuid().ToString("N"));

    private string ConfigFile => Path.Combine(_root, "onedrive-wallpaper", "config.json");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    /// <summary>Completes with the first value reported by the monitor that satisfies <paramref name="match"/>.</summary>
    private static Task<AppConfig> NextChange(LiveConfig config, Func<AppConfig, bool> match)
    {
        var tcs = new TaskCompletionSource<AppConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub = config.OnChange((c, _) =>
        {
            if (match(c)) tcs.TrySetResult(c);
        });
        return tcs.Task.ContinueWith(t => { sub?.Dispose(); return t.Result; }, TaskScheduler.Default);
    }

    [Fact]
    public async Task Creates_private_config_dir_and_reports_edits()
    {
        using var config = LiveConfig.Create(ConfigFile, new AppConfig(), TimeProvider.System, NullLogger.Instance);
        var dir = Path.GetDirectoryName(ConfigFile)!;
        Assert.True(Directory.Exists(dir));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));

        var changed = NextChange(config, c => c.RootPath == "Pictures");
        new ConfigStore(ConfigFile).Save(new AppConfig { RootPath = "Pictures", DeltaPollMinutes = 5 });

        var value = await changed.WaitAsync(Timeout);
        Assert.Equal(5, value.DeltaPollMinutes);
        Assert.Equal("Pictures", config.CurrentValue.RootPath);
    }

    [Fact]
    public async Task Atomic_rename_over_config_is_detected()
    {
        new ConfigStore(ConfigFile).Save(new AppConfig { RootPath = "Old" });
        using var config = LiveConfig.Create(ConfigFile, new ConfigStore(ConfigFile).Load(), TimeProvider.System, NullLogger.Instance);
        Assert.Equal("Old", config.CurrentValue.RootPath);

        var changed = NextChange(config, c => c.RootPath == "New");
        var temp = ConfigFile + ".tmp~";
        await File.WriteAllTextAsync(temp, """{ "rootPath": "New" }""");
        File.Move(temp, ConfigFile, overwrite: true);

        await changed.WaitAsync(Timeout);
        Assert.Equal("New", config.CurrentValue.RootPath);
    }

    [Fact]
    public async Task Invalid_json_keeps_last_good_and_logs_one_error()
    {
        new ConfigStore(ConfigFile).Save(new AppConfig { RootPath = "Good", Port = 1234 });
        var log = new ListLogger();
        using var config = LiveConfig.Create(ConfigFile, new ConfigStore(ConfigFile).Load(), TimeProvider.System, log);

        var changed = NextChange(config, _ => true);
        await File.WriteAllTextAsync(ConfigFile, "{ not json");
        var value = await changed.WaitAsync(Timeout);

        Assert.Equal("Good", value.RootPath);
        Assert.Equal(1234, config.CurrentValue.Port);
        var error = Assert.Single(log.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("Invalid JSON in config file", error.Message);
        Assert.Contains("keeping the previous configuration", error.Message);

        // A later valid edit applies again.
        changed = NextChange(config, c => c.RootPath == "Fixed");
        new ConfigStore(ConfigFile).Save(new AppConfig { RootPath = "Fixed" });
        await changed.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Json_null_keeps_last_good()
    {
        new ConfigStore(ConfigFile).Save(new AppConfig { RootPath = "Good" });
        var log = new ListLogger();
        using var config = LiveConfig.Create(ConfigFile, new ConfigStore(ConfigFile).Load(), TimeProvider.System, log);

        var changed = NextChange(config, _ => true);
        await File.WriteAllTextAsync(ConfigFile, "null");

        Assert.Equal("Good", (await changed.WaitAsync(Timeout)).RootPath);
        Assert.Single(log.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public void Watcher_failure_disables_live_reload_but_keeps_the_config()
    {
        var log = new ListLogger();
        var initial = new AppConfig { RootPath = "Pictures" };

        using var config = LiveConfig.Create(ConfigFile, initial, TimeProvider.System, log,
            _ => new FailingFileProvider());

        Assert.Equal("Pictures", config.CurrentValue.RootPath);
        var warning = Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("live config reload disabled", warning.Message);
    }

    private sealed class FailingFileProvider : Microsoft.Extensions.FileProviders.IFileProvider
    {
        public Microsoft.Extensions.FileProviders.IFileInfo GetFileInfo(string subpath) => throw new NotSupportedException();

        public Microsoft.Extensions.FileProviders.IDirectoryContents GetDirectoryContents(string subpath) =>
            throw new NotSupportedException();

        public IChangeToken Watch(string filter) =>
            throw new IOException("The configured user limit (128) on the number of inotify instances has been reached.");
    }

    [Fact]
    public void Listener_exceptions_do_not_escape_the_debounce_timer()
    {
        var time = new FakeTimeProvider();
        CancellationTokenSource? file = null;
        IChangeToken Watch()
        {
            file = new CancellationTokenSource();
            return new CancellationChangeToken(file.Token);
        }

        var log = new ListLogger();
        using var source = new DebouncedChangeTokenSource(Watch, time, TimeSpan.FromMilliseconds(500), log);
        var fired = 0;
        using var sub = ChangeToken.OnChange(source.GetChangeToken, () =>
        {
            fired++;
            throw new InvalidOperationException("listener bug");
        });

        file!.Cancel();
        time.Advance(TimeSpan.FromMilliseconds(500)); // would throw on the timer callback if not contained
        Assert.Equal(1, fired);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Error);

        // Still working afterwards.
        file!.Cancel();
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(2, fired);
    }

    [Fact]
    public async Task Deleted_file_keeps_last_good()
    {
        new ConfigStore(ConfigFile).Save(new AppConfig { RootPath = "Good" });
        using var config = LiveConfig.Create(ConfigFile, new ConfigStore(ConfigFile).Load(), TimeProvider.System, NullLogger.Instance);

        var changed = NextChange(config, _ => true);
        File.Delete(ConfigFile);

        Assert.Equal("Good", (await changed.WaitAsync(Timeout)).RootPath);
    }

    [Fact]
    public void Bursts_of_file_events_are_debounced()
    {
        var time = new FakeTimeProvider();
        CancellationTokenSource? file = null;
        IChangeToken Watch()
        {
            file = new CancellationTokenSource();
            return new CancellationChangeToken(file.Token);
        }

        using var source = new DebouncedChangeTokenSource(Watch, time, TimeSpan.FromMilliseconds(500), NullLogger.Instance);
        var fired = 0;
        using var sub = ChangeToken.OnChange(source.GetChangeToken, () => fired++);

        file!.Cancel();
        time.Advance(TimeSpan.FromMilliseconds(300));
        file!.Cancel(); // another write within the window restarts it
        time.Advance(TimeSpan.FromMilliseconds(300));
        Assert.Equal(0, fired);

        time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(1, fired);

        // The watch is re-armed: a later write fires again.
        file!.Cancel();
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(2, fired);
    }

    internal sealed class ListLogger : ILogger
    {
        private readonly object _lock = new();
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get { lock (_lock) return [.. _entries]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lock) _entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
