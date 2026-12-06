// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Index;

namespace OneDriveWallpaper.Graph;

/// <summary>One item from a delta page. <see cref="File"/> is set only for image files.</summary>
public sealed record DeltaEntry(string Id, string Name, string? ParentId, bool IsFolder, bool IsDeleted, DriveItemRecord? File);

public sealed record DeltaPage(IReadOnlyList<DeltaEntry> Entries, string? NextLink, string? DeltaLink);

/// <summary>The delta link is no longer valid; a full resync is required.</summary>
public sealed class ResyncRequiredException : Exception
{
    public ResyncRequiredException() : base("Delta link expired; resync required.") { }
}

/// <summary>Network or authentication failure talking to Microsoft Graph.</summary>
public sealed class GraphUnavailableException : Exception
{
    public GraphUnavailableException(string message) : base(message) { }
    public GraphUnavailableException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Graph answered, but this item cannot be downloaded (e.g. 403/404/410: deleted or no longer shared). Says nothing about
/// the network: other items may still work.
/// </summary>
public sealed class GraphItemUnavailableException : Exception
{
    public GraphItemUnavailableException(string message) : base(message) { }
}

/// <summary>The configured OneDrive folder does not exist.</summary>
public sealed class FolderNotFoundException : Exception
{
    public FolderNotFoundException(string path) : base($"OneDrive folder not found: '{path}'.") { }
}

public interface IGraphClient
{
    Task<string> ResolveFolderIdAsync(string path, CancellationToken ct);

    Task<DeltaPage> GetDeltaPageAsync(string? linkOrNull, string rootFolderId, CancellationToken ct);

    Task<byte[]?> GetThumbnailAsync(string itemId, int width, int height, CancellationToken ct);

    Task<byte[]> GetContentAsync(string itemId, CancellationToken ct);
}
