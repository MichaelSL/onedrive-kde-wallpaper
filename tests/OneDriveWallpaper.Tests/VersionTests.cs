// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper;
using Xunit;

namespace OneDriveWallpaper.Tests;

public class VersionTests
{
    [Theory]
    [InlineData("2026.12.05.1+abc123", "2026.12.05.1")]
    [InlineData("2026.12.05.1", "2026.12.05.1")]
    [InlineData(null, "0.0.0-dev")]
    public void Format_strips_metadata(string? input, string expected) =>
        Assert.Equal(expected, VersionInfo.Format(input));
}
