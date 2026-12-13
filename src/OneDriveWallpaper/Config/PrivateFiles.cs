// SPDX-License-Identifier: GPL-2.0-or-later
namespace OneDriveWallpaper.Config;

/// <summary>Owner-only (0700/0600) file system access for this app's own directories and files.</summary>
public static class PrivateFiles
{
    public const UnixFileMode FilePermissions = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    public const UnixFileMode DirectoryPermissions = FilePermissions | UnixFileMode.UserExecute;

    /// <summary>Suffix of in-flight <see cref="WriteAtomic"/> temp files, for sweeping ones a crash left behind.</summary>
    public const string TempSuffix = ".tmp";

    /// <summary>
    /// Creates the directory with mode 0700, or tightens an existing one to 0700 (only the owner can chmod, so a
    /// directory that is not ours is left alone). Use only for this app's own directories.
    /// </summary>
    public static void EnsureDirectory(string dir)
    {
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir, DirectoryPermissions);
            return;
        }
        try
        {
            if (File.GetUnixFileMode(dir) != DirectoryPermissions) File.SetUnixFileMode(dir, DirectoryPermissions);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Not owned by us: nothing we may change.
        }
    }

    /// <summary>
    /// Replaces <paramref name="path"/> with <paramref name="content"/> via a fresh 0600 temp file renamed into place,
    /// so readers never see a partial file and the result is 0600 even if an older file was more permissive.
    /// </summary>
    public static void WriteAtomic(string path, ReadOnlySpan<byte> content)
    {
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath)!;
        var tmp = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}{TempSuffix}");
        try
        {
            using (var fs = new FileStream(tmp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = FilePermissions,
            }))
            {
                fs.Write(content);
            }

            File.Move(tmp, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
