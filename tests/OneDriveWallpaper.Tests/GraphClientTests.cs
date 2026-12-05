// SPDX-License-Identifier: GPL-2.0-or-later
using System.Net;
using System.Net.Http.Headers;
using OneDriveWallpaper.Graph;
using OneDriveWallpaper.Tests.Fakes;
using Xunit;

namespace OneDriveWallpaper.Tests;

public class GraphClientTests
{
    private const string DeltaJson = """
    {
      "@odata.nextLink": "https://graph.microsoft.com/v1.0/me/drive/items/ROOT/delta?token=n2",
      "value": [
        { "id": "F1", "name": "Trips", "parentReference": { "id": "ROOT" }, "folder": { "childCount": 2 } },
        { "id": "P1", "name": "a.jpg", "size": 1234, "createdDateTime": "2020-01-02T03:04:05Z",
          "parentReference": { "id": "F1" },
          "file": { "mimeType": "image/jpeg", "hashes": { "quickXorHash": "QX", "sha1Hash": "S1" } },
          "image": { "width": 4000, "height": 3000 },
          "photo": { "takenDateTime": "2016-03-14T23:30:00Z", "cameraMake": "Canon" } },
        { "id": "P2", "name": "b.png", "parentReference": { "id": "F1" },
          "file": { "mimeType": "image/png", "hashes": { "sha256Hash": "S256" } } },
        { "id": "V1", "name": "c.mp4", "parentReference": { "id": "F1" }, "file": { "mimeType": "video/mp4" } },
        { "id": "D1", "deleted": { "state": "deleted" } }
      ]
    }
    """;

    private static (GraphClient client, StubHttpHandler handler, List<TimeSpan> delays) Make(string? token = "tok")
    {
        var handler = new StubHttpHandler();
        var delays = new List<TimeSpan>();
        var client = new GraphClient(new HttpClient(handler), new FakeTokenProvider(token), (d, _) =>
        {
            delays.Add(d);
            return Task.CompletedTask;
        });
        return (client, handler, delays);
    }

    [Fact]
    public async Task Delta_first_page_uses_folder_delta_url()
    {
        var (client, handler, _) = Make();
        handler.EnqueueJson("""{ "value": [], "@odata.deltaLink": "d" }""");

        await client.GetDeltaPageAsync(null, "ROOT", CancellationToken.None);

        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("https://graph.microsoft.com/v1.0/me/drive/items/ROOT/delta", req.Uri.ToString());
    }

    [Fact]
    public async Task Delta_with_link_requests_that_link()
    {
        var (client, handler, _) = Make();
        handler.EnqueueJson("""{ "value": [] }""");

        await client.GetDeltaPageAsync("https://graph.microsoft.com/v1.0/x?token=abc", "ROOT", CancellationToken.None);

        Assert.Equal("https://graph.microsoft.com/v1.0/x?token=abc", handler.Requests[0].Uri.ToString());
    }

    [Fact]
    public async Task Delta_parses_files_folders_deleted()
    {
        var (client, handler, _) = Make();
        handler.EnqueueJson(DeltaJson);

        var page = await client.GetDeltaPageAsync(null, "ROOT", CancellationToken.None);

        Assert.Equal(5, page.Entries.Count);

        var folder = page.Entries[0];
        Assert.Equal(new DeltaEntry("F1", "Trips", "ROOT", true, false, null), folder);

        var jpeg = page.Entries[1];
        Assert.False(jpeg.IsFolder);
        Assert.False(jpeg.IsDeleted);
        Assert.Equal("F1", jpeg.ParentId);
        var f = jpeg.File!;
        Assert.Equal("P1", f.Id);
        Assert.Equal("F1", f.ParentId);
        Assert.Equal("a.jpg", f.Name);
        Assert.Equal("QX", f.Hash);
        Assert.Equal("image/jpeg", f.MimeType);
        Assert.Equal(4000, f.Width);
        Assert.Equal(3000, f.Height);
        Assert.Equal(new DateOnly(2016, 3, 14), f.TakenDate);
        Assert.Equal(DateTimeOffset.Parse("2020-01-02T03:04:05Z"), f.CreatedAt);
        Assert.True(f.HasCamera);
        Assert.Equal(1234, f.Size);

        var png = page.Entries[2].File!;
        Assert.Equal("S256", png.Hash);
        Assert.Null(png.Width);
        Assert.Null(png.Height);
        Assert.Null(png.TakenDate);
        Assert.False(png.HasCamera);

        var video = page.Entries[3];
        Assert.Null(video.File);
        Assert.False(video.IsFolder);

        var deleted = page.Entries[4];
        Assert.True(deleted.IsDeleted);
        Assert.Null(deleted.File);
        Assert.Equal("D1", deleted.Id);
    }

    [Fact]
    public async Task Hash_falls_back_to_sha1_then_item_id()
    {
        var (client, handler, _) = Make();
        handler.EnqueueJson("""
        { "value": [
          { "id": "A", "name": "a.jpg", "file": { "mimeType": "image/jpeg", "hashes": { "sha1Hash": "S1" } } },
          { "id": "B", "name": "b.jpg", "file": { "mimeType": "image/jpeg" } }
        ] }
        """);

        var page = await client.GetDeltaPageAsync(null, "ROOT", CancellationToken.None);

        Assert.Equal("S1", page.Entries[0].File!.Hash);
        Assert.Equal("id:B", page.Entries[1].File!.Hash);
        Assert.Equal(string.Empty, page.Entries[1].File!.ParentId);
    }

    [Fact]
    public async Task Taken_date_has_no_timezone_shift()
    {
        var (client, handler, _) = Make();
        handler.EnqueueJson("""
        { "value": [
          { "id": "A", "name": "a.jpg", "file": { "mimeType": "image/jpeg" },
            "photo": { "takenDateTime": "2016-03-14T23:30:00+05:00", "cameraModel": "X100" } }
        ] }
        """);

        var page = await client.GetDeltaPageAsync(null, "ROOT", CancellationToken.None);

        Assert.Equal(new DateOnly(2016, 3, 14), page.Entries[0].File!.TakenDate);
        Assert.True(page.Entries[0].File!.HasCamera);
    }

    [Fact]
    public async Task Delta_returns_next_and_delta_links()
    {
        var (client, handler, _) = Make();
        handler.EnqueueJson(DeltaJson);
        handler.EnqueueJson("""{ "value": [], "@odata.deltaLink": "https://graph.microsoft.com/v1.0/delta?token=final" }""");

        var first = await client.GetDeltaPageAsync(null, "ROOT", CancellationToken.None);
        Assert.Equal("https://graph.microsoft.com/v1.0/me/drive/items/ROOT/delta?token=n2", first.NextLink);
        Assert.Null(first.DeltaLink);

        var last = await client.GetDeltaPageAsync(first.NextLink, "ROOT", CancellationToken.None);
        Assert.Null(last.NextLink);
        Assert.Equal("https://graph.microsoft.com/v1.0/delta?token=final", last.DeltaLink);
    }

    [Fact]
    public async Task Delta_410_throws_ResyncRequired()
    {
        var (client, handler, _) = Make();
        handler.EnqueueJson("""{ "error": { "code": "resyncRequired" } }""", HttpStatusCode.Gone);

        await Assert.ThrowsAsync<ResyncRequiredException>(() =>
            client.GetDeltaPageAsync("https://graph.microsoft.com/v1.0/x?token=old", "ROOT", CancellationToken.None));
    }

    [Fact]
    public async Task Throttled_429_waits_retry_after_and_retries()
    {
        var (client, handler, delays) = Make();
        handler.Enqueue(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return r;
        });
        handler.EnqueueJson("""{ "value": [] }""");

        var page = await client.GetDeltaPageAsync(null, "ROOT", CancellationToken.None);

        Assert.Empty(page.Entries);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal([TimeSpan.FromSeconds(7)], delays);
    }

    [Fact]
    public async Task Throttled_without_retry_after_waits_five_seconds()
    {
        var (client, handler, delays) = Make();
        handler.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        handler.EnqueueJson("""{ "value": [] }""");

        await client.GetDeltaPageAsync(null, "ROOT", CancellationToken.None);

        Assert.Equal([TimeSpan.FromSeconds(5)], delays);
    }

    [Fact]
    public async Task Gives_up_after_5_attempts()
    {
        var (client, handler, delays) = Make();
        handler.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        await Assert.ThrowsAsync<GraphUnavailableException>(() =>
            client.GetDeltaPageAsync(null, "ROOT", CancellationToken.None));

        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal(4, delays.Count);
    }

    [Fact]
    public async Task Http_request_exception_becomes_GraphUnavailable()
    {
        var (client, handler, _) = Make();
        handler.Enqueue(_ => throw new HttpRequestException("boom"));

        await Assert.ThrowsAsync<GraphUnavailableException>(() =>
            client.GetDeltaPageAsync(null, "ROOT", CancellationToken.None));
    }

    [Fact]
    public async Task Thumbnail_requests_custom_size()
    {
        var (client, handler, _) = Make();
        handler.EnqueueJson("""
        { "value": [ { "c800x600": { "url": "https://cdn.example/thumb/abc", "width": 800, "height": 600 } } ] }
        """);
        byte[] jpg = [1, 2, 3, 4];
        handler.EnqueueBytes(jpg);

        var bytes = await client.GetThumbnailAsync("ITEM1", 800, 600, CancellationToken.None);

        Assert.Equal(jpg, bytes);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("https://graph.microsoft.com/v1.0/me/drive/items/ITEM1/thumbnails?select=c800x600", handler.Requests[0].Uri.ToString());
        Assert.Equal("Bearer tok", handler.Requests[0].Authorization);
        Assert.Equal("https://cdn.example/thumb/abc", handler.Requests[1].Uri.ToString());
        Assert.Null(handler.Requests[1].Authorization);
    }

    [Fact]
    public async Task Thumbnail_missing_returns_null()
    {
        var (client, handler, _) = Make();
        handler.EnqueueJson("""{ "value": [] }""");

        Assert.Null(await client.GetThumbnailAsync("ITEM1", 800, 600, CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Content_downloads_with_bearer()
    {
        var (client, handler, _) = Make();
        byte[] data = [9, 8, 7];
        handler.EnqueueBytes(data);

        var bytes = await client.GetContentAsync("ITEM1", CancellationToken.None);

        Assert.Equal(data, bytes);
        Assert.Equal("https://graph.microsoft.com/v1.0/me/drive/items/ITEM1/content", handler.Requests[0].Uri.ToString());
        Assert.Equal("Bearer tok", handler.Requests[0].Authorization);
    }

    [Fact]
    public async Task No_token_throws_GraphUnavailable()
    {
        var (client, handler, _) = Make(token: null);

        await Assert.ThrowsAsync<GraphUnavailableException>(() =>
            client.GetDeltaPageAsync(null, "ROOT", CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Bearer_header_set()
    {
        var (client, handler, _) = Make();
        handler.EnqueueJson("""{ "value": [] }""");

        await client.GetDeltaPageAsync(null, "ROOT", CancellationToken.None);

        Assert.Equal("Bearer tok", handler.Requests[0].Authorization);
    }

    [Fact]
    public async Task ResolveFolderId_url_encodes_path()
    {
        var (client, handler, _) = Make();
        handler.EnqueueJson("""{ "id": "FOLDER42" }""");

        var id = await client.ResolveFolderIdAsync("Pictures/Camera Roll", CancellationToken.None);

        Assert.Equal("FOLDER42", id);
        Assert.Equal(
            "https://graph.microsoft.com/v1.0/me/drive/root:/Pictures/Camera%20Roll:?select=id",
            handler.Requests[0].Uri.OriginalString);
    }
}
