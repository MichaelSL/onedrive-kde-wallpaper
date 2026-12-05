// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Auth;

namespace OneDriveWallpaper.Tests.Fakes;

public sealed class FakeTokenProvider(string? token = "test-token", AuthState state = AuthState.SignedIn) : ITokenProvider
{
    public AuthState State { get; set; } = state;

    public string? Token { get; set; } = token;

    public Task<string?> GetAccessTokenAsync(CancellationToken ct) => Task.FromResult(Token);
}
