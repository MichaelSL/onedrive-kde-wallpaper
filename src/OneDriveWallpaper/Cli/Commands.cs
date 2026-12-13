// SPDX-License-Identifier: GPL-2.0-or-later
using System.CommandLine;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OneDriveWallpaper.Api;
using OneDriveWallpaper.Auth;
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Graph;
using OneDriveWallpaper.Index;
using OneDriveWallpaper.Picking;

namespace OneDriveWallpaper.Cli;

public sealed record CliEnv(
    TextReader In,
    TextWriter Out,
    TextWriter Err,
    AppPaths Paths,
    Func<int, ServiceApiClient> Api,
    Func<string?, Task<ILoginFlow>> Login);

/// <summary>Seam over MSAL + Graph used by <c>login</c>/<c>logout</c> so failures can be simulated offline.</summary>
public interface ILoginFlow
{
    AuthState State { get; }

    Task LoginAsync(Func<string, Task> showMessage, CancellationToken ct);

    Task ResolveFolderAsync(string path, CancellationToken ct);

    Task LogoutAsync();
}

internal sealed class MsalLoginFlow(MsalTokenProvider tokens, HttpClient http) : ILoginFlow
{
    public AuthState State => tokens.State;

    public Task LoginAsync(Func<string, Task> showMessage, CancellationToken ct) =>
        tokens.LoginWithDeviceCodeAsync(showMessage, ct);

    public async Task ResolveFolderAsync(string path, CancellationToken ct) =>
        await new GraphClient(http, tokens).ResolveFolderIdAsync(path, ct);

    public Task LogoutAsync() => tokens.LogoutAsync();
}

internal sealed class VersionAction(TextWriter output) : System.CommandLine.Invocation.SynchronousCommandLineAction
{
    public override int Invoke(ParseResult parseResult)
    {
        output.WriteLine(VersionInfo.Display);
        return 0;
    }
}

public static class ExitCodes
{
    public const int Ok = 0;
    public const int Usage = 2;
    public const int ServiceNotRunning = 3;
    public const int FolderNotFound = 4;
    public const int KeyringLocked = 5;
    public const int SignInFailed = 6;
    /// <summary>EX_CONFIG from sysexits.h; the systemd unit does not restart on it.</summary>
    public const int ConfigError = 78;
    public const int Cancelled = 130;
}

public static class Commands
{
    private const string ServiceName = "onedrive-wallpaper";
    private const int MaxFolderAttempts = 3;

    public static CliEnv DefaultEnv() => new(
        Console.In, Console.Out, Console.Error, AppPaths.FromEnvironment(),
        port => new ServiceApiClient(new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") }),
        async clientId =>
        {
            var tokens = await MsalTokenProvider.CreateAsync(clientId, TimeProvider.System, NullLogger.Instance);
            return new MsalLoginFlow(tokens, new HttpClient { Timeout = TimeSpan.FromMinutes(2) });
        });

    public static RootCommand Build(CliEnv env)
    {
        var root = new RootCommand("OneDrive photo wallpaper service and control CLI");
        root.Options.OfType<VersionOption>().Single().Action = new VersionAction(env.Out);

        root.Add(Serve(env));
        root.Add(Login(env));
        root.Add(Logout(env));
        root.Add(WithService("status", "Show service status", env, async (api, ct) =>
        {
            PrintStatus(env.Out, await api.GetStatusAsync(ct));
            return ExitCodes.Ok;
        }));

        var slotOption = new Option<string?>("--slot") { Description = "Slot id" };

        var next = new Command("next", "Show the next photo") { slotOption };
        next.SetAction((parse, ct) => RunAsync(env, ct, async api =>
        {
            await api.NextAsync(parse.GetValue(slotOption), ct);
            return ExitCodes.Ok;
        }));
        root.Add(next);

        var exclude = new Command("exclude-current", "Exclude the photo currently shown") { slotOption };
        exclude.SetAction((parse, ct) => RunAsync(env, ct, api => ExcludeCurrentAsync(env, api, parse.GetValue(slotOption), ct)));
        root.Add(exclude);

        var excluded = new Command("excluded", "Manage excluded photos");
        var reset = new Command("reset", "Clear all exclusions");
        reset.SetAction((_, ct) => RunAsync(env, ct, async api =>
        {
            var n = await api.ResetExclusionsAsync(ct);
            await env.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"Cleared {n} excluded photo(s)."));
            return ExitCodes.Ok;
        }));
        excluded.Add(reset);
        root.Add(excluded);

        root.Add(WithService("reindex", "Rebuild the photo index from scratch", env, async (api, ct) =>
        {
            await api.ReindexAsync(ct);
            await env.Out.WriteLineAsync("Reindex started.");
            return ExitCodes.Ok;
        }));

        return root;
    }

    public static async Task<int> InvokeAsync(RootCommand root, string[] args, CliEnv env, CancellationToken ct = default) =>
        await root.Parse(args).InvokeAsync(new InvocationConfiguration { Output = env.Out, Error = env.Err }, ct);

    private static Command WithService(string name, string description, CliEnv env, Func<ServiceApiClient, CancellationToken, Task<int>> body)
    {
        var command = new Command(name, description);
        command.SetAction((_, ct) => RunAsync(env, ct, api => body(api, ct)));
        return command;
    }

    internal static string NotReachableMessage(int port) =>
        $"Service not reachable on port {port}. Start it with: systemctl --user start {ServiceName} — " +
        $"or, if you changed `port`, restart it: systemctl --user restart {ServiceName}";

    private static async Task<int> RunAsync(CliEnv env, CancellationToken ct, Func<ServiceApiClient, Task<int>> body)
    {
        var port = 0;
        try
        {
            port = LoadConfig(env).Port;
            return await body(env.Api(port));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await CancelledAsync(env);
        }
        catch (ServiceNotRunningException)
        {
            await env.Err.WriteLineAsync(NotReachableMessage(port));
            return ExitCodes.ServiceNotRunning;
        }
        catch (Exception ex) when (ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            // HttpClient timeout: the service is hung or gone.
            await env.Err.WriteLineAsync(NotReachableMessage(port));
            return ExitCodes.ServiceNotRunning;
        }
        catch (System.Text.Json.JsonException)
        {
            await env.Err.WriteLineAsync("Unexpected response from service");
            return 1;
        }
        catch (ServiceApiException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
        {
            await env.Err.WriteLineAsync(ex.Message);
            return ExitCodes.Usage;
        }
        catch (Exception ex) when (ex is ServiceApiException or InvalidOperationException)
        {
            await env.Err.WriteLineAsync(ex.Message);
            return 1;
        }
    }

    private static AppConfig LoadConfig(CliEnv env) => new ConfigStore(env.Paths.ConfigFile).Load();

    private static async Task<int> ExcludeCurrentAsync(CliEnv env, ServiceApiClient api, string? slot, CancellationToken ct)
    {
        var slots = (await api.GetStatusAsync(ct)).Slots;
        if (slot is null)
        {
            if (slots.Count != 1)
            {
                var message = slots.Count == 0
                    ? "No slots are known yet; nothing to exclude."
                    : "Several slots are active; choose one with --slot: " + string.Join(", ", slots.Select(s => s.Id));
                await env.Err.WriteLineAsync(message);
                return ExitCodes.Usage;
            }

            slot = slots[0].Id;
        }

        var entry = slots.FirstOrDefault(x => x.Id == slot);
        if (entry is null)
        {
            await env.Err.WriteLineAsync("Unknown slot.");
            return ExitCodes.Usage;
        }

        if (entry.PhotoId is not { } photoId)
        {
            await env.Err.WriteLineAsync($"Slot {slot} has no current photo.");
            return 1;
        }

        await api.ExcludePhotoAsync(photoId, ct);
        await env.Out.WriteLineAsync($"Excluded the current photo of slot {slot}.");
        return ExitCodes.Ok;
    }

    private static void PrintStatus(TextWriter o, StatusResponse s)
    {
        o.WriteLine($"Version:     {s.Version}");
        o.WriteLine($"Auth:        {s.AuthState}");
        o.WriteLine($"Root path:   {s.RootPath ?? "(not set)"}");
        o.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Photos:      {s.IndexedCount} indexed, {s.EligibleCount} eligible, {s.ExcludedCount} excluded"));
        o.WriteLine($"Indexing:    {(s.Indexing ? "yes" : "no")}");
        o.WriteLine($"Last sync:   {(s.LastSync is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "never")}");
        if (!string.IsNullOrEmpty(s.LastError))
        {
            o.WriteLine($"Last error:  {s.LastError}");
        }

        if (s.RestartRequired)
        {
            o.WriteLine($"Restart required: systemctl --user restart {ServiceName} (the port changed)");
        }

        o.WriteLine("Slots:");
        foreach (var slot in s.Slots)
        {
            var seen = slot.LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            o.WriteLine($"  {slot.Id}  photo {(slot.PhotoId?.ToString(CultureInfo.InvariantCulture) ?? "-")}  last seen {seen}");
        }
    }

    private static Command Serve(CliEnv env)
    {
        var command = new Command("serve", "Run the wallpaper service (used by systemd)");
        command.SetAction(async (_, ct) =>
        {
            AppConfig config;
            try
            {
                config = LoadConfig(env);
            }
            catch (InvalidOperationException ex)
            {
                // One clear line in the journal instead of a stack trace; systemd does not restart on this code.
                await env.Err.WriteLineAsync($"error: {ex.Message}");
                return ExitCodes.ConfigError;
            }

            using var logs = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
            var log = logs.CreateLogger("onedrive-wallpaper");
            AppPaths.EnsurePrivateDirectory(Path.GetDirectoryName(Path.GetFullPath(env.Paths.DatabaseFile))!);
            AppPaths.EnsurePrivateDirectory(env.Paths.CacheDir);
            using var liveConfig = LiveConfig.Create(env.Paths.ConfigFile, config, TimeProvider.System, log);
            using var store = new IndexStore(env.Paths.DatabaseFile);
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            using var tokens = await ReloadingTokenProvider.CreateAsync(
                liveConfig,
                async clientId => await MsalTokenProvider.CreateAsync(clientId, TimeProvider.System, log),
                log);
            var graph = new GraphClient(http, tokens);
            var deps = new ServiceDeps(
                liveConfig, store, graph, tokens, TimeProvider.System, TimeZoneInfo.Local, new SystemRandom(), env.Paths.CacheDir);

            await using var app = ServiceHost.Build(deps);
            log.LogInformation("onedrive-wallpaper {Version} listening on http://127.0.0.1:{Port}", VersionInfo.Display, config.Port);
            await app.RunAsync(ct);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Login(CliEnv env)
    {
        var command = new Command("login", "Sign in to OneDrive and choose the photo folder");
        command.SetAction(async (_, ct) =>
        {
            var store = new ConfigStore(env.Paths.ConfigFile);
            var config = store.Load();

            var clientId = config.ClientId;
            if (string.IsNullOrWhiteSpace(clientId))
            {
                clientId = (await PromptAsync(env, "Azure app client ID: "))?.Trim();
                if (string.IsNullOrEmpty(clientId))
                {
                    await env.Err.WriteLineAsync("A client ID is required.");
                    return ExitCodes.Usage;
                }
            }

            var flow = await env.Login(clientId);
            if (flow.State is AuthState.KeyringLocked)
            {
                return await KeyringLockedAsync(env);
            }

            try
            {
                await flow.LoginAsync(m => env.Out.WriteLineAsync(m), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return await CancelledAsync(env);
            }
            catch (InvalidOperationException)
            {
                return await KeyringLockedAsync(env);
            }
            catch (Exception ex) when (ex is Microsoft.Identity.Client.MsalException or HttpRequestException or TaskCanceledException)
            {
                await env.Err.WriteLineAsync($"Sign-in failed: {ex.Message}");
                return ExitCodes.SignInFailed;
            }

            // Persist the client id now so a failed folder step does not force re-authentication.
            config = config with { ClientId = clientId };
            store.Save(config);

            string? chosen = null;
            for (var attempt = 1; attempt <= MaxFolderAttempts && chosen is null; attempt++)
            {
                var current = config.RootPath;
                var suffix = string.IsNullOrEmpty(current) ? "" : $" [{current}]";
                var answer = (await PromptAsync(env, $"OneDrive photo folder (e.g. Pictures/Camera Roll){suffix}: "))?.Trim();
                var path = string.IsNullOrEmpty(answer) ? current : answer;
                if (string.IsNullOrEmpty(path))
                {
                    await env.Out.WriteLineAsync("Folder not found: (empty)");
                    continue;
                }

                try
                {
                    await flow.ResolveFolderAsync(path, ct);
                    chosen = path;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return await CancelledAsync(env);
                }
                catch (FolderNotFoundException)
                {
                    await env.Out.WriteLineAsync($"Folder not found: {path}");
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or GraphUnavailableException)
                {
                    await env.Err.WriteLineAsync($"Could not reach OneDrive: {ex.Message}");
                    return ExitCodes.SignInFailed;
                }
            }

            if (chosen is null)
            {
                return ExitCodes.FolderNotFound;
            }

            store.Save(config with { RootPath = chosen });
            await env.Out.WriteLineAsync($"Signed in. Photo folder: {chosen}");

            // The service reloads config.json by itself (and resyncs a new root); only say whether it is running.
            await env.Out.WriteLineAsync(await IsServiceRunningAsync(env, config.Port, ct)
                ? "The running service applies changes automatically."
                : NotReachableMessage(config.Port));
            return ExitCodes.Ok;
        });
        return command;
    }

    private static async Task<bool> IsServiceRunningAsync(CliEnv env, int port, CancellationToken ct)
    {
        try
        {
            await env.Api(port).GetStatusAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is ServiceNotRunningException or ServiceApiException or System.Text.Json.JsonException
                                   || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }

    private static Command Logout(CliEnv env)
    {
        var command = new Command("logout", "Sign out and remove the stored token");
        command.SetAction(async (_, _) =>
        {
            string? clientId = null;
            try
            {
                clientId = LoadConfig(env).ClientId;
            }
            catch (InvalidOperationException)
            {
                // Corrupt config.json must not block removing the token from the keyring (e.g. during uninstall --purge).
            }

            var flow = await env.Login(clientId);
            if (flow.State is AuthState.KeyringLocked)
            {
                return await KeyringLockedAsync(env);
            }

            try
            {
                await flow.LogoutAsync();
            }
            catch (InvalidOperationException)
            {
                return await KeyringLockedAsync(env);
            }

            await env.Out.WriteLineAsync("Signed out.");
            return ExitCodes.Ok;
        });
        return command;
    }

    private static async Task<int> CancelledAsync(CliEnv env)
    {
        await env.Err.WriteLineAsync("Cancelled.");
        return ExitCodes.Cancelled;
    }

    private static async Task<int> KeyringLockedAsync(CliEnv env)
    {
        await env.Err.WriteLineAsync("Keyring is locked — unlock it (e.g. log in to your desktop keyring) and retry.");
        return ExitCodes.KeyringLocked;
    }

    private static async Task<string?> PromptAsync(CliEnv env, string prompt)
    {
        await env.Out.WriteAsync(prompt);
        await env.Out.FlushAsync();
        return await env.In.ReadLineAsync();
    }
}
