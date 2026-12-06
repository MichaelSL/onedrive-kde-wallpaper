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
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(
            directory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var json = JsonSerializer.Serialize(config, Options);
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        using (var stream = new StreamWriter(path, options))
        {
            stream.Write(json);
        }

        // Mode is only applied on creation; enforce it when overwriting an existing file.
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
