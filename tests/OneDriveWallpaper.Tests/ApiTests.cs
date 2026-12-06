// SPDX-License-Identifier: GPL-2.0-or-later
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OneDriveWallpaper.Api;
using OneDriveWallpaper.Auth;
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Graph;
using OneDriveWallpaper.Index;
using OneDriveWallpaper.Tests.Fakes;
using SkiaSharp;
using Xunit;

namespace OneDriveWallpaper.Tests;

public sealed class ApiTests : IAsyncLifetime
{
    private const string Header = "X-OneDrive-Wallpaper";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset Created = new(2020, 5, 6, 7, 8, 9, TimeSpan.Zero);
    private static readonly byte[] Thumb = MakeImage(640, 480);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "odw-api-" + Guid.NewGuid().ToString("N"));
    private readonly IndexStore _store = IndexStore.OpenInMemory();
    private readonly FakeGraphClient _graph = new();
    private readonly FakeTokenProvider _tokens = new();
    // 12:00 in Berlin.
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 11, 0, 0, TimeSpan.Zero));
    private AppConfig _config = new() { RootPath = "Pictures" };
    private TestOptionsMonitor<AppConfig> _monitor = null!;
    private Func<TestOptionsMonitor<AppConfig>, Task<ITokenProvider>>? _tokensFactory;
    private WebApplication? _app;
    private HttpClient _http = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null) await _app.DisposeAsync();
        _store.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static byte[] MakeImage(int w, int h)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(SKColors.CornflowerBlue);
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(SKEncodedImageFormat.Jpeg, 80).ToArray();
    }

    private static DeltaEntry RootEntry() => new("root", "Pictures", null, true, false, null);

    private static DeltaEntry Photo(string id, bool camera = true) =>
        new(id, $"{id}.jpg", "root", false, false,
            new DriveItemRecord(id, "root", $"{id}.jpg", "h" + id, "image/jpeg", 4000, 3000, new DateOnly(2016, 3, 14), Created, camera, 100));

    /// <summary>Scripts the first full enumeration with the given photos (thumbnails available) and starts the host.</summary>
    private async Task<IndexerWorker> StartAsync(params DeltaEntry[] photos)
    {
        _graph.On(null, new DeltaPage([RootEntry(), .. photos], null, "d1"));
        foreach (var p in photos) _graph.Thumbnails[p.Id] = Thumb;

        _monitor = new TestOptionsMonitor<AppConfig>(_config);
        var tokens = _tokensFactory is null ? _tokens : await _tokensFactory(_monitor);
        var deps = new ServiceDeps(_monitor, _store, _graph, tokens, _time, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"),
            new FixedRandom(), Path.Combine(_root, "cache"));
        _app = ServiceHost.Build(deps, b => b.WebHost.UseTestServer());
        await _app.StartAsync();
        _http = _app.GetTestClient();
        var worker = _app.Services.GetRequiredService<IndexerWorker>();
        await worker.WaitForCyclesAsync(1).WaitAsync(Timeout);
        return worker;
    }

    private Task<HttpResponseMessage> Post(string url, string? header = "1")
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url);
        if (header is not null) req.Headers.Add(Header, header);
        return _http.SendAsync(req);
    }

    private async Task<JsonElement> GetJson(string url)
    {
        var resp = await _http.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("application/json", resp.Content.Headers.ContentType?.MediaType);
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    [Fact]
    public void Production_host_binds_loopback_only()
    {
        string? urls = null;
        var deps = new ServiceDeps(new TestOptionsMonitor<AppConfig>(_config with { Port = 12345 }), _store, _graph, _tokens, _time, TimeZoneInfo.Utc,
            new FixedRandom(), Path.Combine(_root, "cache"));
        _app = ServiceHost.Build(deps, b => urls = b.WebHost.GetSetting(WebHostDefaults.ServerUrlsKey));
        Assert.Equal("http://127.0.0.1:12345", urls);
    }

    [Fact]
    public async Task Kestrel_serves_on_loopback_without_server_header()
    {
        _tokens.State = AuthState.NotSignedIn; // no sync needed
        var deps = new ServiceDeps(new TestOptionsMonitor<AppConfig>(_config with { Port = 0 }), _store, _graph, _tokens, _time, TimeZoneInfo.Utc,
            new FixedRandom(), Path.Combine(_root, "cache"));
        _app = ServiceHost.Build(deps);
        await _app.StartAsync();
        var url = Assert.Single(_app.Urls);
        Assert.StartsWith("http://127.0.0.1:", url);

        using var http = new HttpClient { BaseAddress = new Uri(url) };
        var resp = await http.GetAsync("/status");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.False(resp.Headers.Contains("Server"));
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync("/reindex", null)).StatusCode);
    }

    private Task<HttpResponseMessage> GetWithHost(string url, string host)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Host = host;
        return _http.SendAsync(req);
    }

    [Theory]
    [InlineData("evil.example:47833")]
    [InlineData("evil.example")]
    [InlineData("127.0.0.1.evil.example:47833")]
    [InlineData("localhost:1234")]
    public async Task Foreign_host_header_is_rejected(string host)
    {
        await StartAsync(Photo("a"));
        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await GetWithHost("/status", host)).StatusCode);
        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await GetWithHost("/image/1", host)).StatusCode);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("localhost:47833")]
    [InlineData("LOCALHOST:47833")]
    [InlineData("127.0.0.1:47833")]
    [InlineData("[::1]:47833")]
    [InlineData("127.0.0.1")]
    public async Task Loopback_host_header_is_accepted(string host)
    {
        await StartAsync(Photo("a"));
        Assert.Equal(HttpStatusCode.OK, (await GetWithHost("/status", host)).StatusCode);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PATCH")]
    [InlineData("OPTIONS")]
    public async Task Non_get_methods_without_header_are_403(string method)
    {
        await StartAsync(Photo("a"));
        var resp = await _http.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/status"));
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/status")).StatusCode);
    }

    [Fact]
    public async Task Worker_recovers_from_keyring_locked_via_token_provider()
    {
        // State only changes when a token is requested (as MsalTokenProvider re-verifies the keyring).
        _tokens.State = AuthState.KeyringLocked;
        var worker = await StartAsync(Photo("a"));
        Assert.Equal("keyring locked", worker.LastError);
        Assert.Empty(_graph.DeltaRequests);
        var requests = _tokens.TokenRequests;
        Assert.True(requests >= 1);

        _tokens.StateOnNextTokenRequest = AuthState.SignedIn;
        _time.Advance(TimeSpan.FromSeconds(60));
        await worker.WaitForCyclesAsync(2).WaitAsync(Timeout);

        Assert.True(_tokens.TokenRequests > requests);
        Assert.Null(worker.LastError);
        Assert.Equal([null], _graph.DeltaRequests);
        Assert.Equal("SignedIn", (await GetJson("/status")).GetProperty("authState").GetString());
    }

    [Fact]
    public async Task Huge_delta_poll_interval_does_not_fault_the_worker()
    {
        _config = _config with { DeltaPollMinutes = int.MaxValue };
        var worker = await StartAsync(Photo("a"));
        Assert.Null(worker.LastError);

        // Capped at 24 h: the next delta poll happens a day later.
        _graph.On("d1", new DeltaPage([], null, "d2"));
        _time.Advance(TimeSpan.FromHours(24));
        await worker.WaitForCyclesAsync(2).WaitAsync(Timeout);
        Assert.Equal([null, "d1"], _graph.DeltaRequests);
    }

    [Fact]
    public async Task Post_without_header_is_403()
    {
        await StartAsync(Photo("a"));

        Assert.Equal(HttpStatusCode.Forbidden, (await Post("/reindex", header: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("/reindex", header: "0")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("/slots/next", header: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("/excluded/reset", header: null)).StatusCode);
        Assert.Equal(0, _store.GetCounts().Excluded);
        Assert.Equal(HttpStatusCode.NoContent, (await Post("/slots/next")).StatusCode);

        var resp = await _http.GetAsync("/status");
        Assert.False(resp.Headers.Contains("Server"));
        Assert.False(resp.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Status_reports_counts_and_auth_state()
    {
        await StartAsync(Photo("a"), Photo("b"), Photo("nocam", camera: false));
        var excluded = _store.GetCandidates().Single(c => c.ItemId == "b").PhotoId;
        Assert.Equal(HttpStatusCode.NoContent, (await Post($"/photo/{excluded}/exclude")).StatusCode);
        var current = await GetJson("/slot/screen-1/current?w=320&h=240");

        var s = await GetJson("/status");

        Assert.Equal(VersionInfo.Display, s.GetProperty("version").GetString());
        Assert.Equal("SignedIn", s.GetProperty("authState").GetString());
        Assert.Equal("Pictures", s.GetProperty("rootPath").GetString());
        Assert.False(s.GetProperty("indexing").GetBoolean());
        Assert.Equal(3, s.GetProperty("indexedCount").GetInt32());
        Assert.Equal(1, s.GetProperty("eligibleCount").GetInt32());
        Assert.Equal(1, s.GetProperty("excludedCount").GetInt32());
        Assert.Equal(_time.GetUtcNow(), s.GetProperty("lastSync").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, s.GetProperty("lastError").ValueKind);
        var slot = Assert.Single(s.GetProperty("slots").EnumerateArray());
        Assert.Equal("screen-1", slot.GetProperty("id").GetString());
        Assert.Equal(current.GetProperty("photoId").GetInt64(), slot.GetProperty("photoId").GetInt64());
        Assert.Equal(_time.GetUtcNow(), slot.GetProperty("lastSeen").GetDateTimeOffset());
    }

    [Fact]
    public async Task Status_reports_not_signed_in_and_worker_skips_sync()
    {
        _tokens.State = AuthState.NotSignedIn;
        var worker = await StartAsync(Photo("a"));

        var s = await GetJson("/status");
        Assert.Equal("NotSignedIn", s.GetProperty("authState").GetString());
        Assert.Equal("not signed in", s.GetProperty("lastError").GetString());
        Assert.Equal(JsonValueKind.Null, s.GetProperty("lastSync").ValueKind);
        Assert.Empty(_graph.DeltaRequests);

        // Rechecks every 60 s; once signed in, the next check syncs.
        _tokens.State = AuthState.SignedIn;
        var before = worker.CompletedCycles;
        _time.Advance(TimeSpan.FromSeconds(60));
        await worker.WaitForCyclesAsync(before + 1).WaitAsync(Timeout);
        Assert.Null(worker.LastError);
        Assert.Equal([null], _graph.DeltaRequests);
    }

    [Theory]
    [InlineData(AuthState.KeyringLocked, null, "keyring locked")]
    [InlineData(AuthState.NotConfigured, null, "not signed in")]
    [InlineData(AuthState.SignedIn, "no-root", "no root folder configured")]
    public async Task Worker_records_why_it_cannot_sync(AuthState state, string? flag, string expected)
    {
        _tokens.State = state;
        if (flag == "no-root") _config = _config with { RootPath = null };
        var worker = await StartAsync(Photo("a"));

        Assert.Equal(expected, worker.LastError);
        Assert.Empty(_graph.DeltaRequests);
    }

    [Fact]
    public async Task Worker_survives_sync_failures_and_polls_delta()
    {
        _graph.ResolveError = new FolderNotFoundException("Pictures");
        var worker = await StartAsync(Photo("a"));
        Assert.Equal("OneDrive folder not found: 'Pictures'.", worker.LastError);
        Assert.False(worker.IsIndexing);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/status")).StatusCode);

        // A full reindex recovers once the folder exists again.
        _graph.ResolveError = null;
        Assert.Equal(HttpStatusCode.Accepted, (await Post("/reindex")).StatusCode);
        await worker.WaitForCyclesAsync(2).WaitAsync(Timeout);
        Assert.Null(worker.LastError);
        Assert.NotNull(worker.LastSync);

        // Offline during a delta poll: recorded, not fatal.
        _graph.On("d1", new GraphUnavailableException("offline"));
        _time.Advance(TimeSpan.FromMinutes(30));
        await worker.WaitForCyclesAsync(3).WaitAsync(Timeout);
        Assert.Equal("offline", worker.LastError);
        Assert.Equal("d1", _graph.DeltaRequests[^1]);

        // Any other exception is also contained.
        _graph.Replace("d1", new InvalidOperationException("boom"));
        _time.Advance(TimeSpan.FromMinutes(30));
        await worker.WaitForCyclesAsync(4).WaitAsync(Timeout);
        Assert.Equal("boom", worker.LastError);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/status")).StatusCode);
    }

    [Fact]
    public async Task Current_returns_photo_and_image_is_served()
    {
        await StartAsync(Photo("a"));
        var photoId = _store.GetCandidates().Single().PhotoId;

        var v = await GetJson("/slot/screen-1/current?w=640&h=480&interval=60");
        Assert.Equal("ok", v.GetProperty("state").GetString());
        Assert.Equal(photoId, v.GetProperty("photoId").GetInt64());
        Assert.Equal("2016-03-14", v.GetProperty("takenDate").GetString());
        Assert.Equal("14 March 2016", v.GetProperty("caption").GetString());
        Assert.False(v.GetProperty("isOnThisDay").GetBoolean());
        var url = v.GetProperty("imageUrl").GetString()!;
        Assert.Equal($"/image/{photoId}?w=640&h=480", url);

        var img = await _http.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, img.StatusCode);
        Assert.Equal("image/jpeg", img.Content.Headers.ContentType?.MediaType);
        Assert.Equal(TimeSpan.FromSeconds(86400), img.Headers.CacheControl?.MaxAge);
        Assert.Equal(Thumb, await img.Content.ReadAsByteArrayAsync());

        // Another size falls back to any cached rendition.
        var other = await _http.GetAsync($"/image/{photoId}?w=1920&h=1080");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal(Thumb, await other.Content.ReadAsByteArrayAsync());

        // Next rotates (single photo: stays, still a valid view); unknown slot is 404.
        var next = await Post("/slot/screen-1/next");
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.Contains("\"photoId\"", await next.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/slot/unknown/next")).StatusCode);
    }

    [Fact]
    public async Task Image_not_cached_is_404()
    {
        await StartAsync(Photo("a"));
        var photoId = _store.GetCandidates().Single().PhotoId;

        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/image/{photoId}?w=320&h=240")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/image/999999")).StatusCode);
        Assert.Equal(0, _graph.ThumbnailCalls);
        Assert.Equal(0, _graph.ContentCalls);
    }

    [Fact]
    public async Task Exclude_then_reset_roundtrip()
    {
        await StartAsync(Photo("a"), Photo("b"));
        var first = (await GetJson("/slot/screen-1/current?w=320&h=240")).GetProperty("photoId").GetInt64();

        Assert.Equal(HttpStatusCode.NoContent, (await Post($"/photo/{first}/exclude")).StatusCode);
        Assert.True(_store.IsExcluded(first));
        var after = await GetJson("/slot/screen-1/current?w=320&h=240");
        Assert.NotEqual(first, after.GetProperty("photoId").GetInt64());
        Assert.Equal(1, (await GetJson("/status")).GetProperty("eligibleCount").GetInt32());

        // Unknown photo: still 204, but nothing is recorded.
        Assert.Equal(HttpStatusCode.NoContent, (await Post("/photo/424242/exclude")).StatusCode);
        Assert.False(_store.IsExcluded(424242));
        Assert.Equal(1, (await GetJson("/status")).GetProperty("excludedCount").GetInt32());

        var reset = await Post("/excluded/reset");
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        var body = JsonDocument.Parse(await reset.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(1, body.GetProperty("reset").GetInt32());
        Assert.False(_store.IsExcluded(first));
        Assert.Equal(2, (await GetJson("/status")).GetProperty("eligibleCount").GetInt32());
    }

    [Fact]
    public async Task Reindex_returns_202_and_triggers_full_sync()
    {
        var worker = await StartAsync(Photo("a"));
        Assert.Equal([null], _graph.DeltaRequests);
        // An incremental sync would request "d1" (unscripted → error); a full one starts over with null.
        Assert.Equal(HttpStatusCode.Accepted, (await Post("/reindex")).StatusCode);
        await worker.WaitForCyclesAsync(2).WaitAsync(Timeout);

        Assert.Equal([null, null], _graph.DeltaRequests);
        Assert.Null(worker.LastError);
        Assert.Single(_store.GetCandidates());
    }

    [Fact]
    public async Task Root_path_change_wakes_worker_for_a_full_sync_of_the_new_root()
    {
        var worker = await StartAsync(Photo("a"));
        Assert.Equal([null], _graph.DeltaRequests);

        // The new folder has a different id: the indexer starts over (null link) instead of polling "d1".
        _graph.ResolvedId = "other";
        _graph.Replace(null, new DeltaPage([new DeltaEntry("other", "Other", null, true, false, null), Photo("b")], null, "d9"));
        _graph.Thumbnails["b"] = Thumb;
        _monitor.Set(_config with { RootPath = "Other" });
        await worker.WaitForCyclesAsync(2).WaitAsync(Timeout);

        Assert.Equal([null, null], _graph.DeltaRequests);
        Assert.Null(worker.LastError);
        Assert.Equal("Other", (await GetJson("/status")).GetProperty("rootPath").GetString());
    }

    [Fact]
    public async Task Root_path_set_while_blocked_syncs_immediately()
    {
        _config = _config with { RootPath = null };
        var worker = await StartAsync(Photo("a"));
        Assert.Equal("no root folder configured", worker.LastError);

        _monitor.Set(_config with { RootPath = "Pictures" });
        await worker.WaitForCyclesAsync(2).WaitAsync(Timeout);

        Assert.Equal([null], _graph.DeltaRequests);
        Assert.Null(worker.LastError);
    }

    [Fact]
    public async Task Poll_interval_change_applies_to_the_next_wait()
    {
        var worker = await StartAsync(Photo("a"));
        _graph.On("d1", new DeltaPage([], null, "d1"));

        _monitor.Set(_config with { DeltaPollMinutes = 5 });
        await worker.WaitForCyclesAsync(2).WaitAsync(Timeout);
        var polls = _graph.DeltaRequests.Count;

        _time.Advance(TimeSpan.FromMinutes(5));
        await worker.WaitForCyclesAsync(3).WaitAsync(Timeout);
        Assert.Equal(polls + 1, _graph.DeltaRequests.Count);
    }

    [Fact]
    public async Task Client_id_and_root_edit_syncs_as_soon_as_the_new_provider_is_ready()
    {
        ReloadingTokenProvider? reloading = null;
        var release = new TaskCompletionSource<ITokenProvider>(TaskCreationOptions.RunContinuationsAsynchronously);
        _config = new AppConfig();
        _tokensFactory = async monitor => reloading = await ReloadingTokenProvider.CreateAsync(
            monitor,
            id => id is null ? Task.FromResult<ITokenProvider>(new FakeTokenProvider(null, AuthState.NotConfigured)) : release.Task,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var worker = await StartAsync(Photo("a"));
        Assert.Equal("not signed in", worker.LastError);

        // The RootPath wake runs while the new provider is still being built: still blocked.
        _monitor.Set(new AppConfig { ClientId = "client", RootPath = "Pictures" });
        await worker.WaitForCyclesAsync(2).WaitAsync(Timeout);
        Assert.Empty(_graph.DeltaRequests);

        // No clock advance: the finished rebuild wakes the worker instead of the 60 s recheck.
        release.SetResult(_tokens);
        await reloading!.PendingSwap.WaitAsync(Timeout);
        await worker.WaitForCyclesAsync(3).WaitAsync(Timeout);

        Assert.Equal([null], _graph.DeltaRequests);
        Assert.Null(worker.LastError);
        reloading.Dispose();
    }

    [Fact]
    public async Task Port_change_sets_restart_required_until_reverted()
    {
        await StartAsync(Photo("a"));
        Assert.False((await GetJson("/status")).GetProperty("restartRequired").GetBoolean());

        _monitor.Set(_config with { Port = 50000 });
        Assert.True((await GetJson("/status")).GetProperty("restartRequired").GetBoolean());

        _monitor.Set(_config);
        Assert.False((await GetJson("/status")).GetProperty("restartRequired").GetBoolean());
    }

    [Fact]
    public async Task Rule_changes_apply_without_restart()
    {
        await StartAsync(Photo("a"), Photo("nocam", camera: false));
        Assert.Equal(1, (await GetJson("/status")).GetProperty("eligibleCount").GetInt32());

        _monitor.Set(_config with { RequireCameraInfo = false });
        Assert.Equal(2, (await GetJson("/status")).GetProperty("eligibleCount").GetInt32());
    }

    [Fact]
    public async Task Bad_query_values_are_clamped()
    {
        await StartAsync(Photo("a"));

        await GetJson("/slot/s1/current?w=10&h=99999999999&interval=0");
        var s1 = _store.GetSlot("s1")!;
        Assert.Equal((256, 8192, 1), (s1.Width, s1.Height, s1.IntervalMin));

        await GetJson("/slot/s2/current?w=abc&interval=-5");
        var s2 = _store.GetSlot("s2")!;
        Assert.Equal((1920, 1080, 1), (s2.Width, s2.Height, s2.IntervalMin));

        await GetJson("/slot/s3/current");
        var s3 = _store.GetSlot("s3")!;
        Assert.Equal((1920, 1080, 1440), (s3.Width, s3.Height, s3.IntervalMin));
    }

    [Theory]
    [InlineData("has_underscore")]
    [InlineData("dot.dot")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")] // 65 chars
    public async Task Invalid_slot_ids_are_400(string slotId)
    {
        await StartAsync(Photo("a"));

        Assert.Equal(HttpStatusCode.BadRequest, (await _http.GetAsync($"/slot/{slotId}/current")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post($"/slot/{slotId}/next")).StatusCode);
        Assert.Null(_store.GetSlot(slotId));
    }

    [Fact]
    public async Task Slot_id_of_64_chars_is_accepted()
    {
        await StartAsync(Photo("a"));
        var id = new string('a', 63) + "-";
        await GetJson($"/slot/{id}/current");
        Assert.NotNull(_store.GetSlot(id));
    }
}
