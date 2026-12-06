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

    private const UnixFileMode PrivateDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Creates the directory with mode 0700, or tightens an existing one to 0700 (only the owner can chmod, so a
    /// directory that is not ours is left alone). Use only for this app's own directories.
    /// </summary>
    public static void EnsurePrivateDirectory(string dir)
    {
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir, PrivateDir);
            return;
        }
        try
        {
            if (File.GetUnixFileMode(dir) != PrivateDir) File.SetUnixFileMode(dir, PrivateDir);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Not owned by us: nothing we may change.
        }
    }

    private static string Base(string variable, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        return string.IsNullOrEmpty(value) ? fallback : value;
    }
}
