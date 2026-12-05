// SPDX-License-Identifier: GPL-2.0-or-later
namespace OneDriveWallpaper.Picking;

public interface IRandomSource
{
    double NextDouble();

    int Next(int maxExclusive);
}

public sealed class SystemRandom : IRandomSource
{
    public double NextDouble() => Random.Shared.NextDouble();

    public int Next(int maxExclusive) => Random.Shared.Next(maxExclusive);
}
