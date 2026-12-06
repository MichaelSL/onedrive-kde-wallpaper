// SPDX-License-Identifier: GPL-2.0-or-later
namespace OneDriveWallpaper.Index;

public sealed record DriveItemRecord(
    string Id,
    string ParentId,
    string Name,
    string Hash,
    string MimeType,
    int? Width,
    int? Height,
    DateOnly? TakenDate,
    DateTimeOffset CreatedAt,
    bool HasCamera,
    long Size);

public sealed record EligibleCandidate(
    long PhotoId,
    string ItemId,
    string RelPath,
    DateOnly TakenDate,
    int? Width,
    int? Height,
    bool HasCamera);

/// <summary>
/// A wallpaper slot (one screen's plugin instance). Times are instants; stored as UTC. <c>Provisional</c> marks an
/// offline (cache-fallback) pick that the next successful fetch replaces without moving <c>ShownSince</c>.
/// </summary>
public sealed record SlotRow(
    string Id,
    int IntervalMin,
    int Width,
    int Height,
    long? CurrentPhoto,
    bool CurrentOnThisDay,
    DateTimeOffset? ShownSince,
    long? NextPhoto,
    DateTimeOffset LastSeen,
    bool Provisional = false);
