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
