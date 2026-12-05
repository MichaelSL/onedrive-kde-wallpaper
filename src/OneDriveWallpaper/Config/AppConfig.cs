// SPDX-License-Identifier: GPL-2.0-or-later
namespace OneDriveWallpaper.Config;

public enum OrientationFilter
{
    Any,
    Landscape,
    Portrait,
}

public sealed record AppConfig
{
    public string? ClientId { get; init; }
    public string? RootPath { get; init; }
    public int Port { get; init; } = 47833;
    public long CacheCapBytes { get; init; } = 268435456;
    public double OnThisDayProbability { get; init; } = 0.2;
    public bool RequireCameraInfo { get; init; } = true;
    public string[] ExcludedPathPatterns { get; init; } = ["*/Screenshots/*", "*/WhatsApp*/*"];
    public int MinLongEdgePx { get; init; } = 1600;
    public OrientationFilter Orientation { get; init; } = OrientationFilter.Any;
    public int DeltaPollMinutes { get; init; } = 30;
}
