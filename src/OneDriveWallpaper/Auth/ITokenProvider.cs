// SPDX-License-Identifier: GPL-2.0-or-later
namespace OneDriveWallpaper.Auth;

public enum AuthState { NotConfigured, NotSignedIn, KeyringLocked, SignedIn }

public interface ITokenProvider
{
    AuthState State { get; }

    Task<string?> GetAccessTokenAsync(CancellationToken ct);
}
