// SPDX-License-Identifier: GPL-2.0-or-later
using System.Reflection;

namespace OneDriveWallpaper;

public static class VersionInfo
{
    private const string DevVersion = "0.0.0-dev";

    public static string Display { get; } = Format(
        typeof(VersionInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public static string Format(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion))
        {
            return DevVersion;
        }

        var plus = informationalVersion.IndexOf('+', StringComparison.Ordinal);
        return plus >= 0 ? informationalVersion[..plus] : informationalVersion;
    }
}
