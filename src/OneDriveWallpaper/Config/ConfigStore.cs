// SPDX-License-Identifier: GPL-2.0-or-later
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OneDriveWallpaper.Config;

public sealed class ConfigStore(string path)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public AppConfig Load()
    {
        if (!File.Exists(path))
        {
            return new AppConfig();
        }

        try
        {
            return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), Options)
                ?? throw new InvalidOperationException(
                    $"Invalid JSON in config file '{path}': expected an object, found null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid JSON in config file '{path}': {ex.Message}", ex);
        }
    }

    public void Save(AppConfig config)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)!;
        AppPaths.EnsurePrivateDirectory(directory);

        const UnixFileMode privateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var json = JsonSerializer.Serialize(config, Options);
        var tmp = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = privateFile,
            };
            using (var stream = new StreamWriter(tmp, options))
            {
                stream.Write(json);
            }

            File.SetUnixFileMode(tmp, privateFile);
            File.Move(tmp, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
