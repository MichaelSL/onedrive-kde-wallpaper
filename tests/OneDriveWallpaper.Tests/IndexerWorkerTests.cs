// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OneDriveWallpaper.Api;
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Graph;
using OneDriveWallpaper.Index;
using OneDriveWallpaper.Tests.Fakes;
using Xunit;

namespace OneDriveWallpaper.Tests;

public sealed class IndexerWorkerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed class Capture : ILogger<IndexerWorker>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public async Task Root_change_cancels_the_running_sync_and_syncs_the_new_root_without_an_error()
    {
        var graph = new FakeGraphClient { ResolvedId = "old-id" };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedCalls = 0;
        graph.OnDelta = async (_, ct) =>
        {
            // Only the first delta request (old root) blocks, until the sync is cancelled.
            if (Interlocked.Increment(ref blockedCalls) != 1) return;
            started.TrySetResult();
            await Task.Delay(Timeout, ct);
        };
        graph.On(null, new DeltaPage([new DeltaEntry("new-id", "New", null, true, false, null)], null, "d-new"));

        using var store = IndexStore.OpenInMemory();
        var monitor = new TestOptionsMonitor<AppConfig>(new AppConfig { RootPath = "Old" });
        var log = new Capture();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 11, 0, 0, TimeSpan.Zero));
        using var worker = new IndexerWorker(
            new Indexer(graph, store, NullLogger<Indexer>.Instance), new FakeTokenProvider(), () => monitor.CurrentValue, time, log);
        using var reactions = new ConfigReactions(monitor, new FakeTokenProvider(), worker, 47833, NullLogger<ConfigReactions>.Instance);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(Timeout);
            Assert.True(worker.IsIndexing);

            graph.ResolvedId = "new-id";
            monitor.Set(new AppConfig { RootPath = "New" });

            // The blocked sync is cancelled (no 10 s wait), then the loop completes a sync of the new root.
            await worker.WaitForCyclesAsync(2).WaitAsync(Timeout);
            Assert.Equal("new-id", store.GetRoot());
            Assert.Null(worker.LastError);
            Assert.NotNull(worker.LastSync);
            Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);
            Assert.Contains(log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("folder changed"));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }
}
