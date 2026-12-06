// SPDX-License-Identifier: GPL-2.0-or-later
using System.Net;
using Xunit;
using OneDriveWallpaper.Cli;
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Tests.Fakes;

namespace OneDriveWallpaper.Tests;

public sealed class CliTests
{
    private const string TwoSlots = """
        {"version":"2026.12.05.1","authState":"SignedIn","rootPath":"Pictures/Camera Roll","indexing":true,
         "indexedCount":100,"eligibleCount":80,"excludedCount":3,"lastSync":"2026-12-05T10:00:00+00:00","lastError":"boom",
         "slots":[{"id":"a","photoId":7,"lastSeen":"2026-12-05T10:01:00+00:00"},{"id":"b","photoId":9,"lastSeen":"2026-12-05T10:02:00+00:00"}]}
        """;

    private const string OneSlot = """
        {"version":"v","authState":"SignedIn","rootPath":null,"indexing":false,"indexedCount":1,"eligibleCount":1,"excludedCount":0,
         "lastSync":null,"lastError":null,"slots":[{"id":"a","photoId":7,"lastSeen":"2026-12-05T10:01:00+00:00"}]}
        """;

    private static (CliEnv Env, StringWriter Out, StringWriter Err) MakeEnv(HttpMessageHandler handler)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var paths = new AppPaths("/nonexistent/config.json", "/nonexistent/index.db", "/nonexistent/cache");
        var env = new CliEnv(
            TextReader.Null, o, e, paths,
            _ => new ServiceApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:47833") }),
            (_, _, _) => throw new InvalidOperationException("no processes in tests"));
        return (env, o, e);
    }

    private static Task<int> Run(CliEnv env, params string[] args) =>
        Commands.InvokeAsync(Commands.Build(env), args, env);

    [Fact]
    public async Task Status_prints_human_summary()
    {
        var handler = new StubHttpHandler().EnqueueJson(TwoSlots);
        var (env, o, _) = MakeEnv(handler);

        var code = await Run(env, "status");

        Assert.Equal(0, code);
        var text = o.ToString();
        Assert.Contains("2026.12.05.1", text);
        Assert.Contains("SignedIn", text);
        Assert.Contains("Pictures/Camera Roll", text);
        Assert.Contains("100 indexed, 80 eligible, 3 excluded", text);
        Assert.Contains("Indexing:    yes", text);
        Assert.Contains("boom", text);
        Assert.Contains("a  photo 7", text);
        Assert.Contains("b  photo 9", text);
    }

    [Fact]
    public async Task Exclude_current_requires_slot_when_several()
    {
        var handler = new StubHttpHandler().EnqueueJson(TwoSlots);
        var (env, _, err) = MakeEnv(handler);

        var code = await Run(env, "exclude-current");

        Assert.Equal(2, code);
        Assert.Contains("a, b", err.ToString());
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Exclude_current_uses_only_slot_and_sends_header()
    {
        var handler = new StubHttpHandler()
            .EnqueueJson(OneSlot)
            .EnqueueJson(OneSlot)
            .Enqueue(r =>
            {
                Assert.True(r.Headers.Contains("X-OneDrive-Wallpaper"));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            });
        var (env, _, _) = MakeEnv(handler);

        var code = await Run(env, "exclude-current");

        Assert.Equal(0, code);
        Assert.Equal("/photo/7/exclude", handler.Requests[2].Uri.AbsolutePath);
        Assert.Equal(HttpMethod.Post, handler.Requests[2].Method);
    }

    [Fact]
    public async Task Next_without_slot_posts_slots_next()
    {
        var handler = new StubHttpHandler().Enqueue(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var (env, _, _) = MakeEnv(handler);

        Assert.Equal(0, await Run(env, "next"));
        Assert.Equal("/slots/next", handler.Requests[0].Uri.AbsolutePath);

        Assert.Equal(0, await Run(env, "next", "--slot", "a"));
        Assert.Equal("/slot/a/next", handler.Requests[1].Uri.AbsolutePath);
    }

    [Fact]
    public async Task Excluded_reset_reports_count()
    {
        var handler = new StubHttpHandler().EnqueueJson("""{"reset":4}""");
        var (env, o, _) = MakeEnv(handler);

        Assert.Equal(0, await Run(env, "excluded", "reset"));
        Assert.Contains("4", o.ToString());
    }

    [Fact]
    public async Task Service_down_exits_3_with_hint()
    {
        var handler = new StubHttpHandler().Enqueue(_ => throw new HttpRequestException("refused"));
        var (env, _, err) = MakeEnv(handler);

        var code = await Run(env, "reindex");

        Assert.Equal(3, code);
        Assert.Contains("Service not running. Start it with: systemctl --user start onedrive-wallpaper", err.ToString());
    }

    [Fact]
    public async Task Version_prints_display()
    {
        var (env, o, _) = MakeEnv(new StubHttpHandler());

        var code = await Run(env, "--version");

        Assert.Equal(0, code);
        // The built-in option reports the entry assembly (testhost here); the real binary is checked by running it.
        Assert.False(string.IsNullOrWhiteSpace(o.ToString()));
    }
}
