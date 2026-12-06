// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OneDriveWallpaper.Auth;
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Graph;
using OneDriveWallpaper.Images;
using OneDriveWallpaper.Index;
using OneDriveWallpaper.Picking;
using OneDriveWallpaper.Slots;

namespace OneDriveWallpaper.Api;

/// <summary>Everything the service host needs from the outside; the caller owns (and disposes) the store.</summary>
public sealed record ServiceDeps(
    AppConfig Config,
    IndexStore Store,
    IGraphClient Graph,
    ITokenProvider Tokens,
    TimeProvider Time,
    TimeZoneInfo Zone,
    IRandomSource Random,
    string CacheDir);

/// <summary>Builds the localhost HTTP API with the background indexer.</summary>
public static class ServiceHost
{
    /// <summary>
    /// Builds the app bound to <c>http://127.0.0.1:{Port}</c>. <paramref name="configure"/> runs last, so tests can
    /// swap the server (e.g. <c>b =&gt; b.WebHost.UseTestServer()</c>).
    /// </summary>
    public static WebApplication Build(ServiceDeps deps, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });

        builder.Logging.ClearProviders();
        // journald adds its own timestamps.
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);

        builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false);
        builder.WebHost.UseUrls(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{deps.Config.Port}"));

        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);

        var s = builder.Services;
        s.AddSingleton(deps);
        s.AddSingleton(_ => new ImageCache(deps.CacheDir, deps.Store, deps.Config.CacheCapBytes, deps.Time));
        s.AddSingleton(sp => new ImageFetcher(deps.Graph, deps.Store, sp.GetRequiredService<ImageCache>()));
        s.AddSingleton(sp => new Indexer(deps.Graph, deps.Store, sp.GetRequiredService<ILogger<Indexer>>()));
        s.AddSingleton(sp => new IndexerWorker(
            sp.GetRequiredService<Indexer>(), deps.Tokens, () => deps.Config, deps.Time,
            sp.GetRequiredService<ILogger<IndexerWorker>>()));
        s.AddHostedService(sp => sp.GetRequiredService<IndexerWorker>());
        s.AddSingleton(sp =>
        {
            var worker = sp.GetRequiredService<IndexerWorker>();
            return new SlotService(
                deps.Store, new Picker(deps.Store, deps.Random), sp.GetRequiredService<ImageFetcher>(),
                sp.GetRequiredService<ImageCache>(), () => deps.Config, deps.Time, deps.Zone,
                sp.GetRequiredService<ILogger<SlotService>>())
            {
                IsIndexing = () => worker.IsIndexing,
            };
        });

        configure?.Invoke(builder);

        var app = builder.Build();
        // In-flight rotations run on the service lifetime, not on requests; stop them when the host stops.
        var slots = app.Services.GetRequiredService<SlotService>();
        app.Lifetime.ApplicationStopping.Register(slots.Dispose);
        ApiEndpoints.Map(app, deps.Config.Port);
        return app;
    }
}
