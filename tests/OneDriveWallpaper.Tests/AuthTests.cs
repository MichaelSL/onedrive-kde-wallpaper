// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Identity.Client.Extensions.Msal;
using OneDriveWallpaper.Auth;
using Xunit;

namespace OneDriveWallpaper.Tests;

public class AuthTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Null_client_id_is_NotConfigured_and_returns_no_token(string? clientId)
    {
        var provider = await MsalTokenProvider.CreateAsync(clientId, new FakeTimeProvider(), NullLogger.Instance);

        Assert.Equal(AuthState.NotConfigured, provider.State);
        Assert.Null(await provider.GetAccessTokenAsync(CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.LoginWithDeviceCodeAsync(_ => Task.CompletedTask, CancellationToken.None));
    }

    [Fact]
    public async Task Unavailable_keyring_yields_KeyringLocked_and_blocks_login()
    {
        var time = new FakeTimeProvider();
        var calls = 0;
        Task<MsalCacheHelper> Factory(string _)
        {
            calls++;
            throw new MsalCachePersistenceException("no keyring", new InvalidOperationException());
        }

        var provider = await MsalTokenProvider.CreateAsync(
            "client-id", time, NullLogger.Instance, Path.GetTempPath(), Factory);

        Assert.Equal(AuthState.KeyringLocked, provider.State);
        Assert.Equal(1, calls);

        Assert.Null(await provider.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal(1, calls); // throttled: less than 60 s since last attempt

        time.Advance(TimeSpan.FromSeconds(61));
        Assert.Null(await provider.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal(2, calls);
        Assert.Equal(AuthState.KeyringLocked, provider.State);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.LoginWithDeviceCodeAsync(_ => Task.CompletedTask, CancellationToken.None));
    }
}
