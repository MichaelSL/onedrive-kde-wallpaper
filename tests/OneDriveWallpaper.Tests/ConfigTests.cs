// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Config;
using Xunit;

namespace OneDriveWallpaper.Tests;

[CollectionDefinition("Environment", DisableParallelization = true)]
public sealed class EnvironmentCollection;

[Collection("Environment")]
public sealed class ConfigTests : IDisposable
{
    private static readonly string[] XdgVars = ["XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME"];
    private readonly Dictionary<string, string?> _savedEnv = XdgVars.ToDictionary(v => v, Environment.GetEnvironmentVariable);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "odw-config-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        foreach (var (name, value) in _savedEnv)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public void Load_missing_file_returns_defaults()
    {
        var config = new ConfigStore(Path.Combine(_root, "config.json")).Load();

        Assert.Equal(47833, config.Port);
        Assert.Equal(268435456L, config.CacheCapBytes);
        Assert.Equal(["*/Screenshots/*", "*/WhatsApp*/*"], config.ExcludedPathPatterns);
    }

    [Fact]
    public void Load_partial_file_keeps_defaults_for_missing_keys()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, """{"clientId":"abc"}""");

        var config = new ConfigStore(path).Load();

        Assert.Equal("abc", config.ClientId);
        Assert.Equal(1600, config.MinLongEdgePx);
    }

    [Fact]
    public void Load_invalid_json_throws_naming_file()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, "{ not json");

        var ex = Assert.Throws<InvalidOperationException>(() => new ConfigStore(path).Load());
        Assert.Contains(path, ex.Message);
    }

    [Fact]
    public void Load_json_null_is_invalid()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, "null");

        var ex = Assert.Throws<InvalidOperationException>(() => new ConfigStore(path).Load());
        Assert.StartsWith("Invalid JSON in config file", ex.Message);
        Assert.Contains(path, ex.Message);
    }

    [Fact]
    public void Save_then_load_roundtrips()
    {
        var store = new ConfigStore(Path.Combine(_root, "sub", "config.json"));
        var config = new AppConfig
        {
            ClientId = "id-1",
            RootPath = "/Pictures",
            Port = 5000,
            CacheCapBytes = 1234,
            OnThisDayProbability = 0.5,
            RequireCameraInfo = false,
            ExcludedPathPatterns = ["*/x/*"],
            MinLongEdgePx = 800,
            Orientation = OrientationFilter.Portrait,
            DeltaPollMinutes = 5,
        };

        store.Save(config);
        var loaded = store.Load();

        Assert.Equal(config with { ExcludedPathPatterns = [] }, loaded with { ExcludedPathPatterns = [] });
        Assert.Equal(config.ExcludedPathPatterns, loaded.ExcludedPathPatterns);
        Assert.Contains("\"orientation\": \"Portrait\"", File.ReadAllText(Path.Combine(_root, "sub", "config.json")));
    }

    [Fact]
    public void Save_creates_directory_with_0700_and_file_0600()
    {
        var dir = Path.Combine(_root, "newdir");
        var path = Path.Combine(dir, "config.json");

        new ConfigStore(path).Save(new AppConfig());

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void Save_tightens_existing_permissive_directory_and_file()
    {
        var dir = Path.Combine(_root, "permissive");
        Directory.CreateDirectory(dir,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, "{}");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        new ConfigStore(path).Save(new AppConfig { ClientId = "cid" });

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void FromEnvironment_honours_xdg_vars()
    {
        var config = Path.Combine(_root, "c");
        var data = Path.Combine(_root, "d");
        var cache = Path.Combine(_root, "k");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", config);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", data);
        Environment.SetEnvironmentVariable("XDG_CACHE_HOME", cache);

        var paths = AppPaths.FromEnvironment();

        Assert.Equal(Path.Combine(config, "onedrive-wallpaper", "config.json"), paths.ConfigFile);
        Assert.Equal(Path.Combine(data, "onedrive-wallpaper", "index.db"), paths.DatabaseFile);
        Assert.Equal(Path.Combine(cache, "onedrive-wallpaper"), paths.CacheDir);
    }

    [Fact]
    public void FromEnvironment_defaults_to_home_when_unset_or_empty()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", null);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", "");
        Environment.SetEnvironmentVariable("XDG_CACHE_HOME", null);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var paths = AppPaths.FromEnvironment();

        Assert.Equal(Path.Combine(home, ".config", "onedrive-wallpaper", "config.json"), paths.ConfigFile);
        Assert.Equal(Path.Combine(home, ".local", "share", "onedrive-wallpaper", "index.db"), paths.DatabaseFile);
        Assert.Equal(Path.Combine(home, ".cache", "onedrive-wallpaper"), paths.CacheDir);
    }

    [Fact]
    public void EnsurePrivateDirectory_creates_and_tightens_to_0700()
    {
        const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var created = Path.Combine(_root, "new", "dir");
        AppPaths.EnsurePrivateDirectory(created);
        Assert.Equal(Private, File.GetUnixFileMode(created));

        var existing = Path.Combine(_root, "existing");
        Directory.CreateDirectory(existing, Private | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        AppPaths.EnsurePrivateDirectory(existing);
        Assert.Equal(Private, File.GetUnixFileMode(existing));
    }
}
