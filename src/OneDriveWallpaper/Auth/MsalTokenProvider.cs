// SPDX-License-Identifier: GPL-2.0-or-later
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;
using OneDriveWallpaper.Config;

namespace OneDriveWallpaper.Auth;

/// <summary>
/// MSAL device-code auth. The token cache is persisted only in the Linux Secret Service
/// keyring; if the keyring is unavailable the provider reports <see cref="AuthState.KeyringLocked"/>
/// and never falls back to a plaintext file.
/// </summary>
public sealed class MsalTokenProvider : ITokenProvider
{
    internal const string Authority = "https://login.microsoftonline.com/consumers";
    internal static readonly string[] Scopes = ["Files.Read", "offline_access"];

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(60);

    private readonly IPublicClientApplication? _app;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly string _dataDir;
    private readonly Func<string, Task<MsalCacheHelper>> _cacheFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile AuthState _state;
    private MsalCacheHelper? _helper;
    private bool _cacheRegistered;
    private DateTimeOffset _lastVerifyAttempt;

    private MsalTokenProvider(
        IPublicClientApplication? app, TimeProvider time, ILogger log, string dataDir,
        Func<string, Task<MsalCacheHelper>> cacheFactory)
    {
        _app = app;
        _time = time;
        _log = log;
        _dataDir = dataDir;
        _cacheFactory = cacheFactory;
        _state = app is null ? AuthState.NotConfigured : AuthState.KeyringLocked;
    }

    public AuthState State => _state;

    public static Task<MsalTokenProvider> CreateAsync(string? clientId, TimeProvider time, ILogger log) =>
        CreateAsync(
            clientId, time, log,
            Path.GetDirectoryName(AppPaths.FromEnvironment().DatabaseFile)!,
            CreateKeyringCacheAsync);

    internal static async Task<MsalTokenProvider> CreateAsync(
        string? clientId, TimeProvider time, ILogger log, string dataDir,
        Func<string, Task<MsalCacheHelper>> cacheFactory)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return new MsalTokenProvider(null, time, log, dataDir, cacheFactory);
        }

        var app = PublicClientApplicationBuilder.Create(clientId)
            .WithAuthority(Authority)
            .WithDefaultRedirectUri()
            .Build();
        var provider = new MsalTokenProvider(app, time, log, dataDir, cacheFactory);
        await provider.EnsureCacheAsync(force: true);
        return provider;
    }

    public async Task<string?> GetAccessTokenAsync(CancellationToken ct)
    {
        if (_app is null)
        {
            return null;
        }

        await _gate.WaitAsync(ct);
        try
        {
            await EnsureCacheLockedAsync(force: false);
            if (_state is AuthState.KeyringLocked)
            {
                return null;
            }

            var accounts = (await _app.GetAccountsAsync()).ToList();
            if (accounts.Count == 0)
            {
                _state = AuthState.NotSignedIn;
                return null;
            }

            try
            {
                var result = await _app.AcquireTokenSilent(Scopes, accounts[0]).ExecuteAsync(ct);
                _state = AuthState.SignedIn;
                return result.AccessToken;
            }
            catch (MsalUiRequiredException ex)
            {
                _log.LogInformation(ex, "Interactive sign-in required");
                _state = AuthState.NotSignedIn;
                return null;
            }
            catch (Exception ex) when (ex is MsalException or HttpRequestException)
            {
                _log.LogWarning(ex, "Transient token acquisition failure; keeping current auth state");
                return null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task LoginWithDeviceCodeAsync(Func<string, Task> showMessage, CancellationToken ct)
    {
        if (_app is null)
        {
            throw new InvalidOperationException("No client id is configured.");
        }

        await _gate.WaitAsync(ct);
        try
        {
            await EnsureCacheLockedAsync(force: false);
            if (_state is AuthState.KeyringLocked)
            {
                throw new InvalidOperationException(
                    "The Secret Service keyring is unavailable or locked; refusing to sign in without secure token storage.");
            }

            await _app.AcquireTokenWithDeviceCode(Scopes, result => showMessage(result.Message)).ExecuteAsync(ct);
            _state = AuthState.SignedIn;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task LogoutAsync()
    {
        if (_app is null)
        {
            return;
        }

        await _gate.WaitAsync();
        try
        {
            await EnsureCacheLockedAsync(force: false);
            if (_state is AuthState.KeyringLocked)
            {
                return;
            }

            foreach (var account in await _app.GetAccountsAsync())
            {
                await _app.RemoveAsync(account);
            }

            _state = AuthState.NotSignedIn;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureCacheAsync(bool force)
    {
        await _gate.WaitAsync();
        try
        {
            await EnsureCacheLockedAsync(force);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Caller holds _gate. Verifies keyring persistence (throttled) and registers the cache once.
    private async Task EnsureCacheLockedAsync(bool force)
    {
        if (_cacheRegistered || _app is null)
        {
            return;
        }

        var now = _time.GetUtcNow();
        if (!force && now - _lastVerifyAttempt < RetryInterval)
        {
            return;
        }

        _lastVerifyAttempt = now;
        try
        {
            _helper ??= await _cacheFactory(_dataDir);
            _helper.VerifyPersistence();
            _helper.RegisterCache(_app.UserTokenCache);
            _cacheRegistered = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Secret Service keyring unavailable; token cache disabled");
            _state = AuthState.KeyringLocked;
            return;
        }

        var accounts = await _app.GetAccountsAsync();
        _state = accounts.Any() ? AuthState.SignedIn : AuthState.NotSignedIn;
    }

    private static Task<MsalCacheHelper> CreateKeyringCacheAsync(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var props = new StorageCreationPropertiesBuilder("msal.cache", dataDir)
            .WithLinuxKeyring(
                schemaName: "io.github.michaelsl.onedrive-wallpaper",
                collection: MsalCacheHelper.LinuxKeyRingDefaultCollection,
                secretLabel: "OneDrive Wallpaper token cache",
                attribute1: new KeyValuePair<string, string>("Version", "1"),
                attribute2: new KeyValuePair<string, string>("Product", "onedrive-wallpaper"))
            .Build();
        return MsalCacheHelper.CreateAsync(props);
    }
}
