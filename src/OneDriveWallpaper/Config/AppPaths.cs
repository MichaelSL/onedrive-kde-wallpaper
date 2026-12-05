// SPDX-License-Identifier: GPL-2.0-or-later
namespace OneDriveWallpaper.Config;

public sealed record AppPaths(string ConfigFile, string DatabaseFile, string CacheDir)
{
    private const string AppDir = "onedrive-wallpaper";

    public static AppPaths FromEnvironment()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var config = Base("XDG_CONFIG_HOME", Path.Combine(home, ".config"));
        var data = Base("XDG_DATA_HOME", Path.Combine(home, ".local", "share"));
        var cache = Base("XDG_CACHE_HOME", Path.Combine(home, ".cache"));

        return new AppPaths(
            Path.Combine(config, AppDir, "config.json"),
            Path.Combine(data, AppDir, "index.db"),
            Path.Combine(cache, AppDir));
    }

    private static string Base(string variable, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        return string.IsNullOrEmpty(value) ? fallback : value;
    }
}
