// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Picking;

namespace OneDriveWallpaper.Tests.Fakes;

/// <summary>Deterministic random: NextDouble returns a constant; Next dequeues scripted values (then 0), clamped to range.</summary>
public sealed class FixedRandom(double nextDouble = 0.99, params int[] ints) : IRandomSource
{
    private readonly Queue<int> _ints = new(ints);

    public double NextDouble() => nextDouble;

    public int Next(int maxExclusive) => _ints.Count > 0 ? Math.Min(_ints.Dequeue(), maxExclusive - 1) : 0;
}
