// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using OneDriveWallpaper.Auth;
using OneDriveWallpaper.Index;

namespace OneDriveWallpaper.Graph;

public sealed class GraphClient(
    HttpClient http,
    ITokenProvider tokens,
    Func<TimeSpan, CancellationToken, Task>? delay = null) : IGraphClient
{
    private const string BaseUrl = "https://graph.microsoft.com/v1.0";
    private const int MaxAttempts = 5;
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(5);

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public async Task<string> ResolveFolderIdAsync(string path, CancellationToken ct)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString);
        var escaped = string.Join('/', segments);
        var url = escaped.Length == 0
            ? $"{BaseUrl}/me/drive/root?select=id"
            : $"{BaseUrl}/me/drive/root:/{escaped}:?select=id";
        using var response = await SendAsync(url, bearer: true, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new FolderNotFoundException(path);
        }

        EnsureSuccess(response);
        using var doc = await ReadJsonAsync(response, ct);
        if (doc.RootElement.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } value)
        {
            return value;
        }

        throw new GraphUnavailableException($"Folder '{path}' response had no id.");
    }

    public async Task<DeltaPage> GetDeltaPageAsync(string? linkOrNull, string rootFolderId, CancellationToken ct)
    {
        var url = linkOrNull ?? $"{BaseUrl}/me/drive/items/{Uri.EscapeDataString(rootFolderId)}/delta";
        using var response = await SendAsync(url, bearer: true, ct);
        if (response.StatusCode == HttpStatusCode.Gone)
        {
            throw new ResyncRequiredException();
        }

        EnsureSuccess(response);
        DeltaResponseDto? dto;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            dto = await JsonSerializer.DeserializeAsync<DeltaResponseDto>(stream, cancellationToken: ct);
        }
        catch (JsonException ex)
        {
            throw new GraphUnavailableException("Malformed delta response.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new GraphUnavailableException("Network error reading delta response.", ex);
        }

        var entries = (dto?.Value ?? []).Where(i => !string.IsNullOrEmpty(i.Id)).Select(ToEntry).ToList();
        return new DeltaPage(entries, dto?.NextLink, dto?.DeltaLink);
    }

    public async Task<byte[]?> GetThumbnailAsync(string itemId, int width, int height, CancellationToken ct)
    {
        var key = $"c{width}x{height}";
        var url = $"{BaseUrl}/me/drive/items/{Uri.EscapeDataString(itemId)}/thumbnails?select={key}";
        using var response = await SendAsync(url, bearer: true, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureItemSuccess(response);
        using var doc = await ReadJsonAsync(response, ct);
        if (!doc.RootElement.TryGetProperty("value", out var list)
            || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() == 0
            || !list[0].TryGetProperty(key, out var thumb)
            || !thumb.TryGetProperty("url", out var urlProp)
            || urlProp.GetString() is not { Length: > 0 } thumbUrl)
        {
            return null;
        }

        // Pre-authenticated URL: no bearer.
        using var image = await SendAsync(thumbUrl, bearer: false, ct);
        EnsureItemSuccess(image);
        return await ReadBytesAsync(image, ct);
    }

    public async Task<byte[]> GetContentAsync(string itemId, CancellationToken ct)
    {
        var url = $"{BaseUrl}/me/drive/items/{Uri.EscapeDataString(itemId)}/content";
        using var response = await SendAsync(url, bearer: true, ct);
        EnsureItemSuccess(response);
        return await ReadBytesAsync(response, ct);
    }

    private static DeltaEntry ToEntry(DriveItemDto item)
    {
        var id = item.Id!;
        var name = item.Name ?? string.Empty;
        var parentId = item.ParentReference?.Id;
        var isDeleted = item.Deleted is not null;
        var isFolder = item.Folder is not null;
        DriveItemRecord? file = null;

        var mime = item.File?.MimeType;
        if (!isDeleted && !isFolder && mime is not null && mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            file = new DriveItemRecord(
                Id: id,
                ParentId: parentId ?? string.Empty,
                Name: name,
                Hash: PickHash(id, item.File?.Hashes),
                MimeType: mime,
                Width: item.Image?.Width,
                Height: item.Image?.Height,
                TakenDate: ParseTakenDate(item.Photo?.TakenDateTime),
                CreatedAt: item.CreatedDateTime ?? DateTimeOffset.UnixEpoch,
                HasCamera: !string.IsNullOrWhiteSpace(item.Photo?.CameraMake) || !string.IsNullOrWhiteSpace(item.Photo?.CameraModel),
                Size: item.Size ?? 0);
        }

        return new DeltaEntry(id, name, parentId, isFolder, isDeleted, file);
    }

    private static string PickHash(string id, HashesDto? h)
    {
        if (!string.IsNullOrEmpty(h?.QuickXorHash)) return h.QuickXorHash;
        if (!string.IsNullOrEmpty(h?.Sha1Hash)) return h.Sha1Hash;
        if (!string.IsNullOrEmpty(h?.Sha256Hash)) return h.Sha256Hash;
        return "id:" + id;
    }

    // EXIF is wall-clock: keep the calendar date as written, with no time-zone conversion.
    private static DateOnly? ParseTakenDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)
            ? DateOnly.FromDateTime(dto.DateTime)
            : null;
    }

    private async Task<HttpResponseMessage> SendAsync(string url, bool bearer, CancellationToken ct)
    {
        var uri = bearer ? RequireGraphUri(url) : RequireDownloadUri(url);
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (bearer)
            {
                var token = await tokens.GetAccessTokenAsync(ct)
                    ?? throw new GraphUnavailableException("No access token available (not signed in).");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            }
            catch (HttpRequestException ex)
            {
                throw new GraphUnavailableException("Network error contacting Microsoft Graph.", ex);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new GraphUnavailableException("Request to Microsoft Graph timed out.", ex);
            }
            catch (TimeoutException ex)
            {
                throw new GraphUnavailableException("Request to Microsoft Graph timed out.", ex);
            }

            if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable))
            {
                return response;
            }

            var wait = RetryAfter(response);
            var status = response.StatusCode;
            response.Dispose();
            if (attempt >= MaxAttempts)
            {
                throw new GraphUnavailableException($"Microsoft Graph kept responding {(int)status} after {MaxAttempts} attempts.");
            }

            await _delay(wait, ct);
        }
    }

    private static readonly string GraphAuthority = new Uri(BaseUrl).GetLeftPart(UriPartial.Authority);

    /// <summary>The bearer token may only go to the Graph endpoint itself (same scheme, host and port as <see cref="BaseUrl"/>).</summary>
    private static Uri RequireGraphUri(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && string.IsNullOrEmpty(uri.UserInfo)
        && uri.GetLeftPart(UriPartial.Authority).Equals(GraphAuthority, StringComparison.OrdinalIgnoreCase)
            ? uri
            : throw new GraphUnavailableException("Refusing to send bearer token to a non-Graph URL.");

    /// <summary>Pre-authenticated thumbnail URLs come from Graph and point at its CDNs (no token is sent): HTTPS only.</summary>
    private static Uri RequireDownloadUri(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && string.IsNullOrEmpty(uri.UserInfo)
            ? uri
            : throw new GraphUnavailableException("Refusing insecure or invalid download URL.");

    private static TimeSpan RetryAfter(HttpResponseMessage response)
    {
        var ra = response.Headers.RetryAfter;
        TimeSpan wait;
        if (ra?.Delta is { } delta) wait = delta;
        else if (ra?.Date is { } date) wait = date - DateTimeOffset.UtcNow;
        else wait = DefaultRetryAfter;

        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait > MaxRetryAfter ? MaxRetryAfter : wait;
    }

    /// <summary>
    /// For a download of one item: a client error about the item itself (4xx other than 401, 408 and 429, e.g. 403,
    /// 404 or 410) throws <see cref="GraphItemUnavailableException"/>; anything else as <see cref="EnsureSuccess"/>.
    /// </summary>
    private static void EnsureItemSuccess(HttpResponseMessage response)
    {
        var code = (int)response.StatusCode;
        if (code is >= 400 and < 500 && response.StatusCode is not (HttpStatusCode.Unauthorized
                or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests))
            throw new GraphItemUnavailableException($"Microsoft Graph returned {code} {response.ReasonPhrase} for the item.");
        EnsureSuccess(response);
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new GraphUnavailableException($"Microsoft Graph returned {(int)response.StatusCode} {response.ReasonPhrase}.");
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
        catch (JsonException ex)
        {
            throw new GraphUnavailableException("Malformed Graph response.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new GraphUnavailableException("Network error reading Graph response.", ex);
        }
    }

    private static async Task<byte[]> ReadBytesAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (HttpRequestException ex)
        {
            throw new GraphUnavailableException("Network error reading response body.", ex);
        }
    }
}
