// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Auth;

namespace OneDriveWallpaper.Tests.Fakes;

public sealed class FakeTokenProvider(string? token = "test-token", AuthState state = AuthState.SignedIn) : ITokenProvider
{
    public AuthState State { get; set; } = state;

    public string? Token { get; set; } = token;

    /// <summary>When set, the next token request switches <see cref="State"/> to it (like a keyring re-check).</summary>
    public AuthState? StateOnNextTokenRequest { get; set; }

    public int TokenRequests { get; private set; }

    public Task<string?> GetAccessTokenAsync(CancellationToken ct)
    {
        TokenRequests++;
        if (StateOnNextTokenRequest is { } next)
        {
            State = next;
            StateOnNextTokenRequest = null;
        }
        return Task.FromResult(Token);
    }
}
