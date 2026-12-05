// SPDX-License-Identifier: GPL-2.0-or-later
using System.Text.Json.Serialization;

namespace OneDriveWallpaper.Graph;

internal sealed class DeltaResponseDto
{
    [JsonPropertyName("value")] public List<DriveItemDto>? Value { get; set; }
    [JsonPropertyName("@odata.nextLink")] public string? NextLink { get; set; }
    [JsonPropertyName("@odata.deltaLink")] public string? DeltaLink { get; set; }
}

internal sealed class DriveItemDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("size")] public long? Size { get; set; }
    [JsonPropertyName("createdDateTime")] public DateTimeOffset? CreatedDateTime { get; set; }
    [JsonPropertyName("parentReference")] public ParentReferenceDto? ParentReference { get; set; }
    [JsonPropertyName("folder")] public object? Folder { get; set; }
    [JsonPropertyName("deleted")] public object? Deleted { get; set; }
    [JsonPropertyName("file")] public FileDto? File { get; set; }
    [JsonPropertyName("image")] public ImageDto? Image { get; set; }
    [JsonPropertyName("photo")] public PhotoDto? Photo { get; set; }
}

internal sealed class ParentReferenceDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
}

internal sealed class FileDto
{
    [JsonPropertyName("mimeType")] public string? MimeType { get; set; }
    [JsonPropertyName("hashes")] public HashesDto? Hashes { get; set; }
}

internal sealed class HashesDto
{
    [JsonPropertyName("quickXorHash")] public string? QuickXorHash { get; set; }
    [JsonPropertyName("sha1Hash")] public string? Sha1Hash { get; set; }
    [JsonPropertyName("sha256Hash")] public string? Sha256Hash { get; set; }
}

internal sealed class ImageDto
{
    [JsonPropertyName("width")] public int? Width { get; set; }
    [JsonPropertyName("height")] public int? Height { get; set; }
}

internal sealed class PhotoDto
{
    [JsonPropertyName("takenDateTime")] public string? TakenDateTime { get; set; }
    [JsonPropertyName("cameraMake")] public string? CameraMake { get; set; }
    [JsonPropertyName("cameraModel")] public string? CameraModel { get; set; }
}
