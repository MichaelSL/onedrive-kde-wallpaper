// SPDX-License-Identifier: GPL-2.0-or-later
using System.Net;
using Xunit;
using OneDriveWallpaper.Auth;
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

    private sealed class FakeFlow : ILoginFlow
    {
        public AuthState State { get; set; } = AuthState.NotSignedIn;
        public Exception? LoginError { get; set; }
        public Func<string, Exception?> Resolve { get; set; } = _ => null;
        public List<string> Resolved { get; } = [];
        public Action? OnResolve { get; set; }

        public Action? OnLogin { get; set; }

        public Task LoginAsync(Func<string, Task> showMessage, CancellationToken ct)
        {
            OnLogin?.Invoke();
            return LoginError is null ? Task.CompletedTask : Task.FromException(LoginError);
        }

        public Task ResolveFolderAsync(string path, CancellationToken ct)
        {
            Resolved.Add(path);
            OnResolve?.Invoke();
            return Resolve(path) is { } e ? Task.FromException(e) : Task.CompletedTask;
        }
    }

    private static string TempConfig() =>
        Path.Combine(Path.GetTempPath(), "odw-cli-" + Guid.NewGuid().ToString("N"), "config.json");

    private static (CliEnv Env, StringWriter Out, StringWriter Err) MakeLoginEnv(
        FakeFlow flow, string input, string config, HttpMessageHandler? service = null)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var env = new CliEnv(
            new StringReader(input), o, e, new AppPaths(config, "/nonexistent/index.db", "/nonexistent/cache"),
            port => service is null
                ? throw new InvalidOperationException("no api")
                : new ServiceApiClient(new HttpClient(service) { BaseAddress = new Uri($"http://127.0.0.1:{port}") }),
            _ => Task.FromResult<ILoginFlow>(flow),
            () => throw new InvalidOperationException("no logout in tests"));
        return (env, o, e);
    }

    private static (CliEnv Env, StringWriter Out, StringWriter Err) MakeEnv(HttpMessageHandler handler)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var paths = new AppPaths("/nonexistent/config.json", "/nonexistent/index.db", "/nonexistent/cache");
        var env = new CliEnv(
            TextReader.Null, o, e, paths,
            _ => new ServiceApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:47833") }),
            _ => throw new InvalidOperationException("no login in tests"),
            () => throw new InvalidOperationException("no logout in tests"));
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
            .Enqueue(r =>
            {
                Assert.True(r.Headers.Contains("X-OneDrive-Wallpaper"));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            });
        var (env, _, _) = MakeEnv(handler);

        var code = await Run(env, "exclude-current");

        Assert.Equal(0, code);
        Assert.Equal("/photo/7/exclude", handler.Requests[1].Uri.AbsolutePath);
        Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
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
        Assert.Contains(
            "Service not reachable on port 47833. Start it with: systemctl --user start onedrive-wallpaper — " +
            "or, if you changed `port`, restart it: systemctl --user restart onedrive-wallpaper", err.ToString());
    }

    [Fact]
    public async Task Version_prints_display()
    {
        var (env, o, _) = MakeEnv(new StubHttpHandler());

        var code = await Run(env, "--version");

        Assert.Equal(0, code);
        Assert.Equal(VersionInfo.Display, o.ToString().Trim());
    }

    [Fact]
    public async Task Timeout_maps_to_service_not_running()
    {
        var handler = new StubHttpHandler().Enqueue(_ => throw new TaskCanceledException("timeout"));
        var (env, _, err) = MakeEnv(handler);

        Assert.Equal(3, await Run(env, "status"));
        Assert.Contains("Service not reachable on port 47833", err.ToString());
    }

    [Fact]
    public async Task Bad_body_maps_to_unexpected_response()
    {
        var handler = new StubHttpHandler().EnqueueJson("not json");
        var (env, _, err) = MakeEnv(handler);

        Assert.Equal(1, await Run(env, "status"));
        Assert.Contains("Unexpected response from service", err.ToString());
    }

    [Fact]
    public async Task Not_found_message_depends_on_endpoint()
    {
        var handler = new StubHttpHandler().Enqueue(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (env, _, err) = MakeEnv(handler);

        Assert.Equal(2, await Run(env, "next", "--slot", "zz"));
        Assert.Contains("Unknown slot.", err.ToString());

        var (env2, _, err2) = MakeEnv(new StubHttpHandler().Enqueue(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        Assert.Equal(2, await Run(env2, "reindex"));
        Assert.Contains("Not found.", err2.ToString());
    }

    [Fact]
    public async Task Exclude_current_fetches_status_once()
    {
        var handler = new StubHttpHandler().EnqueueJson(OneSlot).Enqueue(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var (env, _, _) = MakeEnv(handler);

        Assert.Equal(0, await Run(env, "exclude-current", "--slot", "a"));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Login_maps_msal_failure_to_exit_6()
    {
        var flow = new FakeFlow { LoginError = new Microsoft.Identity.Client.MsalClientException("code_expired", "The code expired.") };
        var (env, _, err) = MakeLoginEnv(flow, "client-id\n", TempConfig());

        Assert.Equal(6, await Run(env, "login"));
        Assert.Contains("Sign-in failed: ", err.ToString());
    }

    [Fact]
    public async Task Login_maps_network_failure_to_exit_6()
    {
        var flow = new FakeFlow { LoginError = new HttpRequestException("no network") };
        var (env, _, err) = MakeLoginEnv(flow, "client-id\n", TempConfig());

        Assert.Equal(6, await Run(env, "login"));
        Assert.Contains("Sign-in failed: no network", err.ToString());
    }

    [Fact]
    public async Task Login_keyring_locked_exits_5()
    {
        var flow = new FakeFlow { State = AuthState.KeyringLocked };
        var (env, _, err) = MakeLoginEnv(flow, "client-id\n", TempConfig());

        Assert.Equal(5, await Run(env, "login"));
        Assert.Contains("Keyring is locked", err.ToString());
    }

    [Fact]
    public async Task Login_folder_not_found_three_times_exits_4_but_keeps_client_id()
    {
        var flow = new FakeFlow { Resolve = p => new OneDriveWallpaper.Graph.FolderNotFoundException(p) };
        var config = TempConfig();
        var (env, o, _) = MakeLoginEnv(flow, "client-id\na\nb\nc\n", config);

        Assert.Equal(4, await Run(env, "login"));
        Assert.Equal(3, flow.Resolved.Count);
        Assert.Contains("Folder not found: b", o.ToString());
        Assert.Equal("client-id", new ConfigStore(config).Load().ClientId);
    }

    [Fact]
    public async Task Login_saves_folder_and_leaves_reload_to_the_running_service()
    {
        var flow = new FakeFlow();
        var config = TempConfig();
        var service = new StubHttpHandler().EnqueueJson(OneSlot);
        var (env, o, _) = MakeLoginEnv(flow, "client-id\nPictures/Camera Roll\n", config, service);

        Assert.Equal(0, await Run(env, "login"));
        var saved = new ConfigStore(config).Load();
        Assert.Equal("Pictures/Camera Roll", saved.RootPath);
        Assert.Equal("client-id", saved.ClientId);
        // Only a reachability check; no reindex (the service reloads the config and resyncs a new root itself).
        Assert.All(service.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.Contains("applies changes automatically", o.ToString());
        Assert.DoesNotContain("restart", o.ToString());
    }

    [Fact]
    public async Task Login_with_unchanged_folder_keeps_config_and_posts_nothing()
    {
        var flow = new FakeFlow();
        var config = TempConfig();
        new ConfigStore(config).Save(new AppConfig { ClientId = "client-id", RootPath = "Pictures" });
        var service = new StubHttpHandler().EnqueueJson(OneSlot);
        var (env, o, _) = MakeLoginEnv(flow, "\n", config, service);

        Assert.Equal(0, await Run(env, "login"));
        Assert.Equal("Pictures", new ConfigStore(config).Load().RootPath);
        Assert.DoesNotContain(service.Requests, r => r.Method == HttpMethod.Post);
        Assert.Contains("applies changes automatically", o.ToString());
    }

    [Fact]
    public async Task Login_when_service_is_not_running_prints_only_the_start_hint()
    {
        var flow = new FakeFlow();
        var config = TempConfig();
        var service = new StubHttpHandler().Enqueue(_ => throw new HttpRequestException("connection refused"));
        var (env, o, _) = MakeLoginEnv(flow, "client-id\nPictures\n", config, service);

        Assert.Equal(0, await Run(env, "login"));
        Assert.Equal("Pictures", new ConfigStore(config).Load().RootPath);
        Assert.Contains("systemctl --user start onedrive-wallpaper", o.ToString());
        Assert.Contains("systemctl --user restart onedrive-wallpaper", o.ToString());
        Assert.DoesNotContain("applies changes automatically", o.ToString());
    }

    [Fact]
    public async Task Not_reachable_hint_names_the_configured_port_and_the_restart_case()
    {
        var config = TempConfig();
        new ConfigStore(config).Save(new AppConfig { Port = 50123 });
        var ports = new List<int>();
        var o = new StringWriter();
        var e = new StringWriter();
        var env = new CliEnv(
            TextReader.Null, o, e, new AppPaths(config, "/nonexistent/index.db", "/nonexistent/cache"),
            port =>
            {
                ports.Add(port);
                return new ServiceApiClient(new HttpClient(new StubHttpHandler().Enqueue(_ => throw new HttpRequestException("refused")))
                    { BaseAddress = new Uri($"http://127.0.0.1:{port}") });
            },
            _ => throw new InvalidOperationException("no login in tests"),
            () => throw new InvalidOperationException("no logout in tests"));

        Assert.Equal(3, await Run(env, "status"));

        Assert.Equal([50123], ports);
        Assert.Equal(
            "Service not reachable on port 50123. Start it with: systemctl --user start onedrive-wallpaper — " +
            "or, if you changed `port`, restart it: systemctl --user restart onedrive-wallpaper",
            e.ToString().Trim());
    }

    [Fact]
    public async Task Login_cancelled_during_sign_in_exits_130()
    {
        using var cts = new CancellationTokenSource();
        var flow = new FakeFlow { LoginError = new TaskCanceledException(), OnLogin = cts.Cancel };
        var (env, _, err) = MakeLoginEnv(flow, "client-id\n", TempConfig());

        var code = await Commands.InvokeAsync(Commands.Build(env), ["login"], env, cts.Token);

        Assert.Equal(130, code);
        Assert.Contains("Cancelled.", err.ToString());
        Assert.DoesNotContain("Sign-in failed", err.ToString());
    }

    [Fact]
    public async Task Login_cancelled_during_folder_resolution_exits_130()
    {
        using var cts = new CancellationTokenSource();
        var flow = new FakeFlow { Resolve = _ => new TaskCanceledException(), OnResolve = cts.Cancel };
        var (env, _, err) = MakeLoginEnv(flow, "client-id\nPictures\n", TempConfig());

        var code = await Commands.InvokeAsync(Commands.Build(env), ["login"], env, cts.Token);

        Assert.Equal(130, code);
        Assert.Contains("Cancelled.", err.ToString());
        Assert.DoesNotContain("Could not reach OneDrive", err.ToString());
    }

    [Fact]
    public async Task Serve_with_invalid_config_exits_78_with_one_error_line()
    {
        var config = TempConfig();
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        await File.WriteAllTextAsync(config, "{ not json");
        try
        {
            var (env, _, err) = MakeLoginEnv(new FakeFlow(), "", config);

            var code = await Commands.InvokeAsync(Commands.Build(env), ["serve"], env);

            Assert.Equal(78, code);
            var line = Assert.Single(err.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Assert.StartsWith("error: Invalid JSON in config file", line);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(config)!, true);
        }
    }

    [Fact]
    public async Task Logout_wipes_keyring_without_reading_config()
    {
        var config = TempConfig();
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        await File.WriteAllTextAsync(config, "{ corrupt json");
        try
        {
            var logouts = 0;
            var (env, o, _) = MakeLoginEnv(new FakeFlow(), "", config);
            env = env with { Logout = () => { logouts++; return Task.CompletedTask; } };

            Assert.Equal(ExitCodes.Ok, await Run(env, "logout"));
            Assert.Equal(1, logouts);
            Assert.Contains("Signed out.", o.ToString());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(config)!, true);
        }
    }

    [Fact]
    public async Task Logout_reports_locked_keyring()
    {
        var (env, _, err) = MakeLoginEnv(new FakeFlow(), "", TempConfig());
        env = env with { Logout = () => throw new InvalidOperationException("locked") };

        Assert.Equal(ExitCodes.KeyringLocked, await Run(env, "logout"));
        Assert.Contains("Keyring is locked", err.ToString());
    }
}
