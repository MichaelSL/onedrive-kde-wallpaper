// SPDX-License-Identifier: GPL-2.0-or-later
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;
using OneDriveWallpaper.Auth;
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Tests.Fakes;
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
        Task<ICacheBinding> Factory(string _)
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

    private sealed class ThrowingBinding : ICacheBinding
    {
        public void VerifyPersistence()
        {
        }

        public void RegisterCache(ITokenCache cache) =>
            cache.SetBeforeAccess(_ => throw new MsalCachePersistenceException("locked", new IOException()));

        public void Clear() => throw new MsalCachePersistenceException("locked", new IOException());
    }

    [Fact]
    public async Task Cache_access_failure_maps_to_KeyringLocked_without_throwing()
    {
        var provider = await MsalTokenProvider.CreateAsync(
            "client-id", new FakeTimeProvider(), NullLogger.Instance, Path.GetTempPath(),
            _ => Task.FromResult<ICacheBinding>(new ThrowingBinding()));

        Assert.Equal(AuthState.KeyringLocked, provider.State);
        Assert.Null(await provider.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal(AuthState.KeyringLocked, provider.State);
        await Assert.ThrowsAsync<InvalidOperationException>(provider.LogoutAsync);
    }

    /// <summary>Stands in for the keyring: every cache access reloads <see cref="Blob"/> (as MsalCacheHelper does).</summary>
    private sealed class SharedCacheBinding : ICacheBinding
    {
        public byte[]? Blob { get; set; }
        public int Reads { get; private set; }
        public int Clears { get; private set; }

        public void VerifyPersistence()
        {
        }

        public void RegisterCache(ITokenCache cache) => cache.SetBeforeAccess(args =>
        {
            Reads++;
            args.TokenCache.DeserializeMsalV3(Blob, shouldClearExistingCache: true);
        });

        public void Clear()
        {
            Clears++;
            Blob = null;
        }
    }

    /// <summary>
    /// A token cache as written by another process's device-code sign-in: account, refresh token and a valid access
    /// token (realm "consumers", as MSAL looks it up for the consumers authority), so no network is needed.
    /// </summary>
    private static byte[] SignedInCache(string clientId)
    {
        const string Tenant = "9188040d-6c67-4c5b-b112-36a304b66dad";
        const string Home = "uid." + Tenant;
        const string Env = "login.microsoftonline.com";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var exp = now + 3600;
        var json = $$"""
            {
              "Account": {
                "{{Home}}-{{Env}}-{{Tenant}}": {
                  "home_account_id": "{{Home}}", "environment": "{{Env}}", "realm": "{{Tenant}}",
                  "local_account_id": "uid", "username": "user@example.com", "authority_type": "MSSTS"
                }
              },
              "AccessToken": {
                "{{Home}}-{{Env}}-accesstoken-{{clientId}}-consumers-files.read": {
                  "home_account_id": "{{Home}}", "environment": "{{Env}}", "client_id": "{{clientId}}",
                  "secret": "fresh-token", "credential_type": "AccessToken", "realm": "consumers", "target": "Files.Read",
                  "cached_at": "{{now}}", "expires_on": "{{exp}}", "extended_expires_on": "{{exp}}", "token_type": "Bearer"
                }
              },
              "RefreshToken": {
                "{{Home}}-{{Env}}-refreshtoken-{{clientId}}--": {
                  "home_account_id": "{{Home}}", "environment": "{{Env}}", "client_id": "{{clientId}}",
                  "secret": "refresh", "credential_type": "RefreshToken"
                }
              },
              "IdToken": {},
              "AppMetadata": {}
            }
            """;
        return Encoding.UTF8.GetBytes(json);
    }

    /// <summary>Fails every MSAL HTTP request, so a test can never reach Microsoft's endpoints.</summary>
    private sealed class OfflineHttpFactory : IMsalHttpClientFactory
    {
        public HttpClient GetHttpClient() => new(new OfflineHandler());

        private sealed class OfflineHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                throw new HttpRequestException("offline test: " + request.RequestUri);
        }
    }

    [Fact]
    public async Task Not_signed_in_rechecks_shared_cache_at_most_once_per_minute()
    {
        var time = new FakeTimeProvider();
        var binding = new SharedCacheBinding();
        var provider = await MsalTokenProvider.CreateAsync(
            "client-id", time, NullLogger.Instance, Path.GetTempPath(), _ => Task.FromResult<ICacheBinding>(binding),
            b => b.WithHttpClientFactory(new OfflineHttpFactory()));
        Assert.Equal(AuthState.NotSignedIn, provider.State);
        var reads = binding.Reads;

        // Another process (the login CLI) signs in.
        binding.Blob = SignedInCache("client-id");
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Null(await provider.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal(reads, binding.Reads); // throttled: no keyring access
        Assert.Equal(AuthState.NotSignedIn, provider.State);

        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal("fresh-token", await provider.GetAccessTokenAsync(CancellationToken.None)); // served from the cache
        Assert.Equal(AuthState.SignedIn, provider.State);
    }

    [Fact]
    public async Task Reloading_provider_rebuilds_inner_provider_when_client_id_changes()
    {
        var config = new TestOptionsMonitor<AppConfig>(new AppConfig { ClientId = "a" });
        var created = new List<string?>();
        Task<ITokenProvider> Create(string? id)
        {
            created.Add(id);
            return Task.FromResult<ITokenProvider>(new FakeTokenProvider(
                token: "token-" + id, state: id is null ? AuthState.NotConfigured : AuthState.SignedIn));
        }

        using var provider = await ReloadingTokenProvider.CreateAsync(config, Create, NullLogger.Instance);
        Assert.Equal(AuthState.SignedIn, provider.State);
        Assert.Equal("token-a", await provider.GetAccessTokenAsync(CancellationToken.None));

        // Unrelated edits keep the provider.
        config.Set(config.CurrentValue with { RootPath = "Pictures" });
        await provider.PendingSwap;
        Assert.Equal(["a"], created);

        config.Set(config.CurrentValue with { ClientId = "b" });
        await provider.PendingSwap;
        Assert.Equal(["a", "b"], created);
        Assert.Equal("token-b", await provider.GetAccessTokenAsync(CancellationToken.None));

        config.Set(config.CurrentValue with { ClientId = null });
        await provider.PendingSwap;
        Assert.Equal(AuthState.NotConfigured, provider.State);
    }

    [Fact]
    public async Task Reloading_provider_applies_a_client_id_edited_during_startup()
    {
        var config = new TestOptionsMonitor<AppConfig>(new AppConfig { ClientId = "a" });
        var created = new List<string?>();
        Task<ITokenProvider> Create(string? id)
        {
            created.Add(id);
            if (id == "a") config.Set(new AppConfig { ClientId = "b" }); // edited while the first provider is built
            return Task.FromResult<ITokenProvider>(new FakeTokenProvider("token-" + id));
        }

        using var provider = await ReloadingTokenProvider.CreateAsync(config, Create, NullLogger.Instance);
        await provider.PendingSwap;

        Assert.Equal(["a", "b"], created);
        Assert.Equal("token-b", await provider.GetAccessTokenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Reloading_provider_raises_Changed_after_a_rebuild()
    {
        var config = new TestOptionsMonitor<AppConfig>(new AppConfig { ClientId = "a" });
        using var provider = await ReloadingTokenProvider.CreateAsync(
            config, id => Task.FromResult<ITokenProvider>(new FakeTokenProvider("token-" + id)), NullLogger.Instance);
        var changed = 0;
        provider.Changed += () => changed++;

        config.Set(new AppConfig { ClientId = "a", RootPath = "x" });
        await provider.PendingSwap;
        Assert.Equal(0, changed);

        config.Set(new AppConfig { ClientId = "b" });
        await provider.PendingSwap;
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task Reloading_provider_keeps_current_provider_when_rebuild_fails()
    {
        var config = new TestOptionsMonitor<AppConfig>(new AppConfig { ClientId = "a" });
        Task<ITokenProvider> Create(string? id) => id == "a"
            ? Task.FromResult<ITokenProvider>(new FakeTokenProvider("token-a"))
            : Task.FromException<ITokenProvider>(new InvalidOperationException("boom"));

        using var provider = await ReloadingTokenProvider.CreateAsync(config, Create, NullLogger.Instance);
        config.Set(new AppConfig { ClientId = "b" });
        await provider.PendingSwap;

        Assert.Equal("token-a", await provider.GetAccessTokenAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("client-id")]
    [InlineData(null)]
    public async Task Logout_clears_keyring_cache_even_without_client_id(string? clientId)
    {
        var binding = new SharedCacheBinding { Blob = SignedInCache("old-client-id") };
        var provider = await MsalTokenProvider.CreateAsync(
            clientId, new FakeTimeProvider(), NullLogger.Instance, Path.GetTempPath(),
            _ => Task.FromResult<ICacheBinding>(binding),
            b => b.WithHttpClientFactory(new OfflineHttpFactory()));

        await provider.LogoutAsync();

        Assert.Equal(1, binding.Clears);
        Assert.Null(binding.Blob);
        Assert.Equal(clientId is null ? AuthState.NotConfigured : AuthState.NotSignedIn, provider.State);
    }
}
