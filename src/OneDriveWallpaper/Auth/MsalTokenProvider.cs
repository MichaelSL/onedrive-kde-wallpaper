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
    private readonly Func<string, Task<ICacheBinding>> _cacheFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile AuthState _state;
    private ICacheBinding? _binding;
    private bool _cacheRegistered;
    private DateTimeOffset _lastVerifyAttempt;
    private DateTimeOffset _lastAccountCheck;

    private MsalTokenProvider(
        IPublicClientApplication? app, TimeProvider time, ILogger log, string dataDir,
        Func<string, Task<ICacheBinding>> cacheFactory)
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

    /// <param name="configure">Test seam: adjusts the MSAL app (e.g. an offline HTTP factory).</param>
    internal static async Task<MsalTokenProvider> CreateAsync(
        string? clientId, TimeProvider time, ILogger log, string dataDir,
        Func<string, Task<ICacheBinding>> cacheFactory, Action<PublicClientApplicationBuilder>? configure = null)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return new MsalTokenProvider(null, time, log, dataDir, cacheFactory);
        }

        var builder = PublicClientApplicationBuilder.Create(clientId)
            .WithAuthority(Authority)
            .WithDefaultRedirectUri();
        configure?.Invoke(builder);
        var app = builder.Build();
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

            // The login CLI signs in from another process into the shared keyring cache; look for its account
            // at most once per interval instead of reading the keyring on every request.
            var now = _time.GetUtcNow();
            if (_state is AuthState.NotSignedIn && now - _lastAccountCheck < RetryInterval)
            {
                return null;
            }

            List<IAccount> accounts;
            try
            {
                _lastAccountCheck = now;
                accounts = (await _app.GetAccountsAsync()).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MarkKeyringLocked(ex);
                return null;
            }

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
                _log.LogInformation("Interactive sign-in required ({ErrorCode}).", ex.ErrorCode);
                _state = AuthState.NotSignedIn;
                return null;
            }
            catch (Exception ex) when (ex is MsalCachePersistenceException or IOException)
            {
                MarkKeyringLocked(ex);
                return null;
            }
            catch (MsalException ex)
            {
                _log.LogWarning("Transient token acquisition failure ({ErrorCode}); keeping current auth state.", ex.ErrorCode);
                return null;
            }
            catch (HttpRequestException ex)
            {
                _log.LogWarning("Transient token acquisition failure ({Error}); keeping current auth state.", ex.Message);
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
            await EnsureCacheLockedAsync(force: true);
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
        await _gate.WaitAsync();
        try
        {
            if (_app is not null)
            {
                await EnsureCacheLockedAsync(force: false);
                if (_state is AuthState.KeyringLocked)
                {
                    throw new InvalidOperationException("Keyring locked - unlock it and retry.");
                }
            }
            else
            {
                try
                {
                    _binding ??= await _cacheFactory(_dataDir);
                    _binding.VerifyPersistence();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    MarkKeyringLocked(ex);
                    throw new InvalidOperationException("Keyring locked - unlock it and retry.", ex);
                }
            }

            try
            {
                if (_app is not null)
                {
                    foreach (var account in await _app.GetAccountsAsync())
                    {
                        await _app.RemoveAsync(account);
                    }
                }

                _binding!.Clear();
            }
            catch (Exception ex) when (ex is MsalCachePersistenceException or IOException)
            {
                MarkKeyringLocked(ex);
                throw new InvalidOperationException("Keyring locked - unlock it and retry.", ex);
            }

            _state = _app is null ? AuthState.NotConfigured : AuthState.NotSignedIn;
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

    // Caller holds _gate. Verifies keyring persistence (throttled), registers the cache once,
    // and evaluates accounts. Never throws except for cancellation.
    private async Task EnsureCacheLockedAsync(bool force)
    {
        if (_app is null || (_cacheRegistered && _state is not AuthState.KeyringLocked))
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
            _binding ??= await _cacheFactory(_dataDir);
            _binding.VerifyPersistence();
            if (!_cacheRegistered)
            {
                _binding.RegisterCache(_app.UserTokenCache);
                _cacheRegistered = true;
            }

            _lastAccountCheck = now;
            var accounts = await _app.GetAccountsAsync();
            _state = accounts.Any() ? AuthState.SignedIn : AuthState.NotSignedIn;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MarkKeyringLocked(ex);
        }
    }

    private void MarkKeyringLocked(Exception ex)
    {
        _log.LogWarning("Secret Service keyring unavailable ({Error}); token cache disabled.", ex.Message);
        _state = AuthState.KeyringLocked;
    }

    private static async Task<ICacheBinding> CreateKeyringCacheAsync(string dataDir)
    {
        AppPaths.EnsurePrivateDirectory(dataDir);
        var props = new StorageCreationPropertiesBuilder("msal.cache", dataDir)
            .WithLinuxKeyring(
                schemaName: "io.github.michaelsl.onedrive-wallpaper",
                collection: MsalCacheHelper.LinuxKeyRingDefaultCollection,
                secretLabel: "OneDrive Wallpaper token cache",
                attribute1: new KeyValuePair<string, string>("Version", "1"),
                attribute2: new KeyValuePair<string, string>("Product", "onedrive-wallpaper"))
            .Build();
        return new HelperBinding(await MsalCacheHelper.CreateAsync(props));
    }

    private sealed class HelperBinding(MsalCacheHelper helper) : ICacheBinding
    {
        public void VerifyPersistence() => helper.VerifyPersistence();

        public void RegisterCache(ITokenCache cache) => helper.RegisterCache(cache);

        // This keyring schema belongs solely to onedrive-wallpaper: wipe the secret completely on logout/purge.
#pragma warning disable CS0618
        public void Clear() => helper.Clear();
#pragma warning restore CS0618
    }
}

/// <summary>Seam over <see cref="MsalCacheHelper"/> so keyring failures can be simulated offline.</summary>
internal interface ICacheBinding
{
    void VerifyPersistence();

    void RegisterCache(ITokenCache cache);

    void Clear();
}
