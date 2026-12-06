// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Options;

namespace OneDriveWallpaper.Tests.Fakes;

/// <summary>Options monitor whose value tests set directly; <see cref="Set"/> notifies listeners synchronously.</summary>
public sealed class TestOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    private readonly object _lock = new();
    private readonly List<Action<T, string?>> _listeners = [];

    public T CurrentValue { get; private set; } = value;

    public T Get(string? name) => CurrentValue;

    public void Set(T value)
    {
        Action<T, string?>[] listeners;
        lock (_lock)
        {
            CurrentValue = value;
            listeners = [.. _listeners];
        }
        foreach (var l in listeners) l(value, Options.DefaultName);
    }

    public IDisposable OnChange(Action<T, string?> listener)
    {
        lock (_lock) _listeners.Add(listener);
        return new Unsubscribe(() => { lock (_lock) _listeners.Remove(listener); });
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
