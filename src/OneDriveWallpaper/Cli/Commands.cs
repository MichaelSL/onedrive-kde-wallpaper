// SPDX-License-Identifier: GPL-2.0-or-later
using System.CommandLine;
using System.Diagnostics;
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

/// <summary>Runs an external program and returns its exit code (injectable so tests never call systemctl).</summary>
public delegate Task<int> ProcessRunner(string fileName, IReadOnlyList<string> arguments, CancellationToken ct);

public sealed record CliEnv(
    TextReader In,
    TextWriter Out,
    TextWriter Err,
    AppPaths Paths,
    Func<int, ServiceApiClient> Api,
    ProcessRunner Run);

public static class ExitCodes
{
    public const int Ok = 0;
    public const int Usage = 2;
    public const int ServiceNotRunning = 3;
    public const int FolderNotFound = 4;
    public const int KeyringLocked = 5;
}

public static class Commands
{
    private const string ServiceName = "onedrive-wallpaper";
    private const int MaxFolderAttempts = 3;

    public static CliEnv DefaultEnv() => new(
        Console.In, Console.Out, Console.Error, AppPaths.FromEnvironment(),
        port => new ServiceApiClient(new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") }),
        RunProcessAsync);

    public static RootCommand Build(CliEnv env)
    {
        var root = new RootCommand("OneDrive photo wallpaper service and control CLI");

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

    private static async Task<int> RunAsync(CliEnv env, CancellationToken ct, Func<ServiceApiClient, Task<int>> body)
    {
        try
        {
            var port = LoadConfig(env).Port;
            return await body(env.Api(port));
        }
        catch (ServiceNotRunningException)
        {
            await env.Err.WriteLineAsync($"Service not running. Start it with: systemctl --user start {ServiceName}");
            return ExitCodes.ServiceNotRunning;
        }
        catch (ServiceApiException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
        {
            await env.Err.WriteLineAsync("Unknown slot.");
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
        if (slot is null)
        {
            var slots = (await api.GetStatusAsync(ct)).Slots;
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

        await api.ExcludeCurrentAsync(slot, ct);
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
            var config = LoadConfig(env);
            using var logs = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
            var log = logs.CreateLogger("onedrive-wallpaper");
            using var store = new IndexStore(env.Paths.DatabaseFile);
            using var http = new HttpClient();
            var tokens = await MsalTokenProvider.CreateAsync(config.ClientId, TimeProvider.System, log);
            var graph = new GraphClient(http, tokens);
            var deps = new ServiceDeps(
                config, store, graph, tokens, TimeProvider.System, TimeZoneInfo.Local, new SystemRandom(), env.Paths.CacheDir);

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

            var tokens = await MsalTokenProvider.CreateAsync(clientId, TimeProvider.System, NullLogger.Instance);
            if (tokens.State is AuthState.KeyringLocked)
            {
                return await KeyringLockedAsync(env);
            }

            try
            {
                await tokens.LoginWithDeviceCodeAsync(m => env.Out.WriteLineAsync(m), ct);
            }
            catch (InvalidOperationException)
            {
                return await KeyringLockedAsync(env);
            }

            using var http = new HttpClient();
            var graph = new GraphClient(http, tokens);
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
                    await graph.ResolveFolderIdAsync(path, ct);
                    chosen = path;
                }
                catch (FolderNotFoundException)
                {
                    await env.Out.WriteLineAsync($"Folder not found: {path}");
                }
            }

            if (chosen is null)
            {
                return ExitCodes.FolderNotFound;
            }

            store.Save(config with { ClientId = clientId, RootPath = chosen });
            await env.Out.WriteLineAsync($"Signed in. Photo folder: {chosen}");

            if (await env.Run("systemctl", ["--user", "is-active", "--quiet", ServiceName], ct) == 0)
            {
                await env.Run("systemctl", ["--user", "restart", ServiceName], ct);
                await env.Out.WriteLineAsync("Service restarted.");
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Logout(CliEnv env)
    {
        var command = new Command("logout", "Sign out and remove the stored token");
        command.SetAction(async (_, _) =>
        {
            var config = LoadConfig(env);
            if (string.IsNullOrWhiteSpace(config.ClientId))
            {
                await env.Out.WriteLineAsync("Not configured; nothing to sign out of.");
                return ExitCodes.Ok;
            }

            var tokens = await MsalTokenProvider.CreateAsync(config.ClientId, TimeProvider.System, NullLogger.Instance);
            if (tokens.State is AuthState.KeyringLocked)
            {
                return await KeyringLockedAsync(env);
            }

            try
            {
                await tokens.LogoutAsync();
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

    private static async Task<int> RunProcessAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var info = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in arguments)
        {
            info.ArgumentList.Add(a);
        }

        try
        {
            using var process = Process.Start(info);
            if (process is null)
            {
                return -1;
            }

            await process.WaitForExitAsync(ct);
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return -1;
        }
    }
}
