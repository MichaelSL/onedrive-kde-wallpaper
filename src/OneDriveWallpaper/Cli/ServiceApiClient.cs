// SPDX-License-Identifier: GPL-2.0-or-later
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OneDriveWallpaper.Api;

namespace OneDriveWallpaper.Cli;

public sealed class ServiceNotRunningException(Exception inner)
    : Exception("The OneDrive Wallpaper service is not running.", inner);

public sealed class ServiceApiException(HttpStatusCode status, string path)
    : Exception(status == HttpStatusCode.NotFound
        ? (path.StartsWith("/slot/", StringComparison.Ordinal) ? "Unknown slot." : "Not found.")
        : $"The service answered {(int)status} {status}.")
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>Thin client for the localhost HTTP API; <see cref="HttpClient.BaseAddress"/> must be set by the caller.</summary>
public sealed class ServiceApiClient(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<StatusResponse> GetStatusAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, "/status", async r =>
            await r.Content.ReadFromJsonAsync<StatusResponse>(Json, ct)
            ?? throw new InvalidOperationException("Empty status response."), ct);

    /// <summary>Advances one slot, or every known slot when <paramref name="slot"/> is null.</summary>
    public Task NextAsync(string? slot, CancellationToken ct = default) =>
        PostAsync(slot is null ? "/slots/next" : $"/slot/{Uri.EscapeDataString(slot)}/next", ct);

    public Task ExcludePhotoAsync(long photoId, CancellationToken ct = default) =>
        PostAsync($"/photo/{photoId}/exclude", ct);

    public Task<int> ResetExclusionsAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "/excluded/reset", async r =>
            (await r.Content.ReadFromJsonAsync<ResetResponse>(Json, ct))?.Reset ?? 0, ct);

    public Task ReindexAsync(CancellationToken ct = default) => PostAsync("/reindex", ct);

    private Task PostAsync(string path, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, path, _ => Task.FromResult(0), ct);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, Func<HttpResponseMessage, Task<T>> read, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get)
        {
            request.Headers.Add(ApiEndpoints.ActionHeader, "1");
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ServiceNotRunningException(ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new ServiceApiException(response.StatusCode, path);
            }

            return await read(response);
        }
    }
}
