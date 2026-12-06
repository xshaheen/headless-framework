// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using System.Text;
using Headless.Api.Identity;
using Headless.Security;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Identity.Authentication;

/// <summary>
/// Drives the real Basic and API-key handlers through ASP.NET Core Identity's real sign-in manager, password hasher,
/// and claims factory, counting the store calls each request makes, with the credential cache off and on.
/// </summary>
public sealed class CredentialAuthenticationCacheTests : TestBase
{
    private const string _UserId = "user-7";
    private const string _UserName = "carol";
    private const string _Password = "P@ssw0rd-for-cache-tests";
    private const string _ApiKey = "api-key-7";
    private const string _OtherApiKey = "api-key-8";
    private const string _VersionKey = "tests:credential-cache-version";
    private static readonly TimeSpan _Duration = TimeSpan.FromMinutes(5);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly CacheUser _user = new() { Id = _UserId, UserName = _UserName };
    private readonly CacheUser _otherUser = new() { Id = "user-8", UserName = "dave" };
    private readonly IUserPasswordStore<CacheUser> _userStore;
    private readonly IApiKeyStore<CacheUser, string> _apiKeyStore;

    private readonly IDistributedCache _versionStore = new MemoryDistributedCache(
        Options.Create(new MemoryDistributedCacheOptions())
    );

    public CredentialAuthenticationCacheTests()
    {
        _versionStore.Set(_VersionKey, Guid.NewGuid().ToByteArray(), new DistributedCacheEntryOptions());
        _user.PasswordHash = new PasswordHasher<CacheUser>().HashPassword(_user, _Password);

        _userStore = Substitute.For<IUserPasswordStore<CacheUser>, IUserRoleStore<CacheUser>>();
        _userStore
            .GetUserIdAsync(Arg.Any<CacheUser>(), Arg.Any<CancellationToken>())
            .Returns(c => c.Arg<CacheUser>().Id);
        _userStore
            .GetUserNameAsync(Arg.Any<CacheUser>(), Arg.Any<CancellationToken>())
            .Returns(c => c.Arg<CacheUser>().UserName);
        _userStore.FindByNameAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_user);
        _userStore.GetPasswordHashAsync(_user, Arg.Any<CancellationToken>()).Returns(_user.PasswordHash);
        ((IUserRoleStore<CacheUser>)_userStore)
            .GetRolesAsync(Arg.Any<CacheUser>(), Arg.Any<CancellationToken>())
            .Returns(["admin"]);

        _apiKeyStore = Substitute.For<IApiKeyStore<CacheUser, string>>();
        _apiKeyStore.GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>()).Returns(_user);
        _apiKeyStore.GetActiveApiKeyUserAsync(_OtherApiKey, Arg.Any<CancellationToken>()).Returns(_otherUser);
    }

    [Fact]
    public async Task should_check_password_on_every_basic_request_when_cache_is_off()
    {
        // given
        await using var provider = _BuildProvider(cacheDuration: null);

        // when
        var first = await _AuthenticateBasicAsync(provider, _Password);
        var second = await _AuthenticateBasicAsync(provider, _Password);

        // then
        first.Succeeded.Should().BeTrue();
        second.Succeeded.Should().BeTrue();
        await _userStore.Received(2).GetPasswordHashAsync(_user, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_look_up_key_on_every_request_when_cache_duration_is_zero()
    {
        // given
        await using var provider = _BuildProvider(cacheDuration: TimeSpan.Zero);

        // when
        var first = await _AuthenticateApiKeyAsync(provider, _ApiKey);
        var second = await _AuthenticateApiKeyAsync(provider, _ApiKey);

        // then
        first.Succeeded.Should().BeTrue();
        second.Succeeded.Should().BeTrue();
        await _apiKeyStore.Received(2).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_answer_repeated_basic_credentials_without_the_store_when_cache_is_on()
    {
        // given
        await using var provider = _BuildProvider(_Duration);
        await _AuthenticateBasicAsync(provider, _Password);
        _userStore.ClearReceivedCalls();

        // when
        var result = await _AuthenticateBasicAsync(provider, _Password);

        // then
        result.Succeeded.Should().BeTrue();
        result.Ticket!.AuthenticationScheme.Should().Be(BasicAuthenticationOptions.DefaultScheme);
        result.Principal!.FindFirst(UserClaimTypes.UserId)!.Value.Should().Be(_UserId);
        result.Principal.IsInRole("admin").Should().BeTrue();
        _StoreQueries().Should().BeEmpty();
    }

    [Fact]
    public async Task should_answer_repeated_api_key_without_the_store_when_cache_is_on()
    {
        // given
        await using var provider = _BuildProvider(_Duration);
        await _AuthenticateApiKeyAsync(provider, _ApiKey);
        _userStore.ClearReceivedCalls();
        _apiKeyStore.ClearReceivedCalls();

        // when
        var result = await _AuthenticateApiKeyAsync(provider, _ApiKey);

        // then
        result.Succeeded.Should().BeTrue();
        result.Ticket!.AuthenticationScheme.Should().Be(ApiKeyAuthenticationSchemeOptions.DefaultScheme);
        result.Principal!.FindFirst(UserClaimTypes.UserId)!.Value.Should().Be(_UserId);
        _apiKeyStore.ReceivedCalls().Should().BeEmpty();
        _StoreQueries().Should().BeEmpty();
    }

    [Fact]
    public async Task should_recheck_a_revoked_key_and_changed_password_on_each_host_after_invalidation()
    {
        // given
        await using var firstHost = _BuildProvider(_Duration);
        await using var secondHost = _BuildProvider(_Duration);
        (await _AuthenticateApiKeyAsync(firstHost, _ApiKey)).Succeeded.Should().BeTrue();
        (await _AuthenticateApiKeyAsync(secondHost, _ApiKey)).Succeeded.Should().BeTrue();
        (await _AuthenticateBasicAsync(firstHost, _Password)).Succeeded.Should().BeTrue();
        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeTrue();

        _apiKeyStore.GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>()).Returns((CacheUser?)null);
        const string newPassword = "New-password-for-cache-tests";
        _userStore
            .GetPasswordHashAsync(_user, Arg.Any<CancellationToken>())
            .Returns(new PasswordHasher<CacheUser>().HashPassword(_user, newPassword));

        // when
        await firstHost.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(AbortToken);

        // then
        (await _AuthenticateApiKeyAsync(firstHost, _ApiKey))
            .None.Should()
            .BeTrue();
        (await _AuthenticateApiKeyAsync(secondHost, _ApiKey)).None.Should().BeTrue();
        (await _AuthenticateBasicAsync(firstHost, _Password)).Succeeded.Should().BeFalse();
        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeFalse();
        (await _AuthenticateBasicAsync(secondHost, newPassword)).Succeeded.Should().BeTrue();
        _userStore.ClearReceivedCalls();
        (await _AuthenticateBasicAsync(secondHost, newPassword)).Succeeded.Should().BeTrue();
        _StoreQueries().Should().BeEmpty();

        _userStore
            .GetPasswordHashAsync(_user, Arg.Any<CancellationToken>())
            .Returns(new PasswordHasher<CacheUser>().HashPassword(_user, _Password));
        await firstHost.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(AbortToken);
        (await _AuthenticateBasicAsync(secondHost, newPassword)).Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task should_bypass_a_warm_entry_when_the_shared_version_is_missing()
    {
        // given
        await using var host = _BuildProvider(_Duration);
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
        await _versionStore.RemoveAsync(_VersionKey, AbortToken);
        _apiKeyStore.GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>()).Returns((CacheUser?)null);

        // when
        var result = await _AuthenticateApiKeyAsync(host, _ApiKey);

        // then
        result.None.Should().BeTrue();
        await _apiKeyStore.Received(2).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_bypass_a_warm_entry_when_the_version_read_fails()
    {
        // given
        var versionStore = Substitute.For<IDistributedCache>();
        var version = Guid.NewGuid().ToByteArray();
        versionStore.GetAsync(_VersionKey, Arg.Any<CancellationToken>()).Returns(version);
        await using var host = _BuildProvider(_Duration, versionStore: versionStore);
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
        versionStore
            .GetAsync(_VersionKey, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<byte[]?>(new TimeoutException()));
        _apiKeyStore.GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>()).Returns((CacheUser?)null);

        // when
        var result = await _AuthenticateApiKeyAsync(host, _ApiKey);

        // then
        result.None.Should().BeTrue();
        await _apiKeyStore.Received(2).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_propagate_request_cancellation_during_the_version_read()
    {
        using var requestAbort = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var cancellationToken = requestAbort.Token;
        var versionStore = Substitute.For<IDistributedCache>();
        versionStore
            .GetAsync(_VersionKey, cancellationToken)
            .Returns(_ =>
            {
                requestAbort.Cancel();
                return Task.FromCanceled<byte[]?>(cancellationToken);
            });
        await using var host = _BuildProvider(_Duration, versionStore: versionStore);

        Func<Task<AuthenticateResult>> authenticate = () =>
            _AuthenticateAsync(
                host,
                ApiKeyAuthenticationSchemeOptions.DefaultScheme,
                request =>
                {
                    request.Headers["X-Api-Key"] = _ApiKey;
                    request.HttpContext.RequestAborted = cancellationToken;
                }
            );

        await authenticate.Should().ThrowAsync<OperationCanceledException>();
        await _apiKeyStore.DidNotReceive().GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_keep_an_in_flight_result_under_the_version_read_before_revocation()
    {
        // given
        await using var host = _BuildProvider(_Duration);
        var invalidator = host.GetRequiredService<CredentialCacheInvalidator>();
        _apiKeyStore
            .GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>())
            .Returns(
                _ => new ValueTask<CacheUser?>(FinishPreRevocationLookupAsync()),
                _ => ValueTask.FromResult<CacheUser?>(null)
            );

        // when
        var overlappingRequest = await _AuthenticateApiKeyAsync(host, _ApiKey);
        var nextRequest = await _AuthenticateApiKeyAsync(host, _ApiKey);

        // then
        overlappingRequest.Succeeded.Should().BeTrue();
        nextRequest.None.Should().BeTrue();

        async Task<CacheUser?> FinishPreRevocationLookupAsync()
        {
            await invalidator.InvalidateAsync(AbortToken);
            return _user;
        }
    }

    [Fact]
    public async Task should_reuse_current_credentials_after_invalidation_when_the_cache_was_full()
    {
        await using var host = _BuildProvider(_Duration, maxEntries: 1);
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();

        await host.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(AbortToken);

        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
        await _apiKeyStore.Received(2).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_keep_the_current_cache_entry_when_an_older_lookup_finishes_after_it()
    {
        await using var host = _BuildProvider(_Duration);
        var invalidator = host.GetRequiredService<CredentialCacheInvalidator>();
        _apiKeyStore
            .GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>())
            .Returns(
                _ => new ValueTask<CacheUser?>(FinishPreInvalidationLookupAsync()),
                _ => ValueTask.FromResult<CacheUser?>(_user)
            );

        var olderRequest = await _AuthenticateApiKeyAsync(host, _ApiKey);
        var nextRequest = await _AuthenticateApiKeyAsync(host, _ApiKey);

        // The older lookup resolves a different user, so its result is visible if it replaces the current entry.
        olderRequest.Principal!.FindFirst(UserClaimTypes.UserId)!.Value.Should().Be(_otherUser.Id);
        nextRequest.Principal!.FindFirst(UserClaimTypes.UserId)!.Value.Should().Be(_UserId);
        await _apiKeyStore.Received(2).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());

        async Task<CacheUser?> FinishPreInvalidationLookupAsync()
        {
            await invalidator.InvalidateAsync(AbortToken);
            (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
            return _otherUser;
        }
    }

    [Fact]
    public async Task should_keep_the_current_cache_when_an_older_version_read_completes_late()
    {
        var versionStore = Substitute.For<IDistributedCache>();
        var oldVersion = Guid.NewGuid().ToByteArray();
        var currentVersion = Guid.NewGuid().ToByteArray();
        await using var host = _BuildProvider(_Duration, versionStore: versionStore);
        versionStore
            .GetAsync(_VersionKey, Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromResult<byte[]?>(oldVersion),
                _ => FinishPreviousReadAsync(),
                _ => Task.FromResult<byte[]?>(currentVersion)
            );

        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
        await _apiKeyStore.Received(3).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());

        async Task<byte[]?> FinishPreviousReadAsync()
        {
            (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
            return oldVersion;
        }
    }

    [Fact]
    public async Task should_bypass_a_malformed_version_and_resume_caching_after_invalidation()
    {
        await using var firstHost = _BuildProvider(_Duration);
        await using var secondHost = _BuildProvider(_Duration);
        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeTrue();
        await _versionStore.SetAsync(_VersionKey, [1], new DistributedCacheEntryOptions(), AbortToken);
        _userStore.ClearReceivedCalls();

        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeTrue();
        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeTrue();
        await _userStore.Received(2).GetPasswordHashAsync(_user, Arg.Any<CancellationToken>());

        await firstHost.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(AbortToken);
        _userStore.ClearReceivedCalls();
        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeTrue();
        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeTrue();
        await _userStore.Received(1).GetPasswordHashAsync(_user, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_keep_checking_credentials_when_version_storage_is_not_configured(bool registerInvalidator)
    {
        await using var host = _BuildProvider(
            _Duration,
            registerInvalidator: registerInvalidator,
            registerVersionStore: false
        );
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
        _apiKeyStore.GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>()).Returns((CacheUser?)null);

        (await _AuthenticateApiKeyAsync(host, _ApiKey)).None.Should().BeTrue();
        await _apiKeyStore.Received(2).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());

        if (registerInvalidator)
        {
            var invalidator = host.GetRequiredService<CredentialCacheInvalidator>();
            Func<Task> invalidate = () => invalidator.InvalidateAsync(AbortToken);
            await invalidate.Should().ThrowAsync<InvalidOperationException>();
        }
    }

    [Fact]
    public async Task should_propagate_invalidation_write_failures()
    {
        var versionStore = Substitute.For<IDistributedCache>();
        var failure = new TimeoutException();
        versionStore
            .SetAsync(_VersionKey, Arg.Any<byte[]>(), Arg.Any<DistributedCacheEntryOptions>(), AbortToken)
            .Returns(Task.FromException(failure));
        await using var host = _BuildProvider(_Duration, versionStore: versionStore);
        var invalidator = host.GetRequiredService<CredentialCacheInvalidator>();

        Func<Task> invalidate = () => invalidator.InvalidateAsync(AbortToken);
        (await invalidate.Should().ThrowAsync<TimeoutException>()).Which.Should().BeSameAs(failure);
    }

    [Theory]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    [InlineData("has\0nul")]
    public void should_reject_nonportable_version_keys(string versionKey)
    {
        var services = new ServiceCollection();
        var register = () => services.AddCredentialCacheInvalidation(versionKey);

        register.Should().Throw<ArgumentException>().WithParameterName(nameof(versionKey));
    }

    [Fact]
    public async Task should_run_the_full_check_again_after_the_entry_expires_even_when_hits_kept_coming()
    {
        // given
        await using var provider = _BuildProvider(_Duration);
        await _AuthenticateBasicAsync(provider, _Password);

        // when — hits inside the lifetime do not extend it
        _time.Advance(TimeSpan.FromMinutes(4));
        await _AuthenticateBasicAsync(provider, _Password);
        _time.Advance(TimeSpan.FromMinutes(1));
        var result = await _AuthenticateBasicAsync(provider, _Password);

        // then
        result.Succeeded.Should().BeTrue();
        await _userStore.Received(2).GetPasswordHashAsync(_user, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_not_cache_a_failed_basic_credential()
    {
        // given
        await using var provider = _BuildProvider(_Duration);

        // when
        var first = await _AuthenticateBasicAsync(provider, "wrong-password");
        var second = await _AuthenticateBasicAsync(provider, "wrong-password");

        // then — every failure reaches Identity, so it keeps counting toward lockout
        first.Succeeded.Should().BeFalse();
        second.Succeeded.Should().BeFalse();
        await _userStore.Received(2).GetPasswordHashAsync(_user, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_not_answer_a_wrong_password_from_the_entry_of_the_right_one()
    {
        // given
        await using var provider = _BuildProvider(_Duration);
        await _AuthenticateBasicAsync(provider, _Password);

        // when
        var result = await _AuthenticateBasicAsync(provider, _Password + "x");

        // then
        result.Succeeded.Should().BeFalse();
        result.Failure!.Message.Should().Be("Invalid user name or password.");
    }

    [Fact]
    public async Task should_give_each_api_key_its_own_principal()
    {
        // given
        await using var provider = _BuildProvider(_Duration);
        await _AuthenticateApiKeyAsync(provider, _ApiKey);
        await _AuthenticateApiKeyAsync(provider, _OtherApiKey);

        // when
        var first = await _AuthenticateApiKeyAsync(provider, _ApiKey);
        var other = await _AuthenticateApiKeyAsync(provider, _OtherApiKey);

        // then
        first.Principal!.FindFirst(UserClaimTypes.UserId)!.Value.Should().Be(_UserId);
        other.Principal!.FindFirst(UserClaimTypes.UserId)!.Value.Should().Be("user-8");
        await _apiKeyStore.Received(1).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
        await _apiKeyStore.Received(1).GetActiveApiKeyUserAsync(_OtherApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_hand_each_request_its_own_principal()
    {
        // given
        await using var provider = _BuildProvider(_Duration);
        var miss = await _AuthenticateApiKeyAsync(provider, _ApiKey);
        ((ClaimsIdentity)miss.Principal!.Identity!).AddClaim(new Claim("added_by_request", "1"));

        // when
        var firstHit = await _AuthenticateApiKeyAsync(provider, _ApiKey);
        firstHit.Principal!.Identities.First().AddClaim(new Claim("added_by_request", "2"));
        var secondHit = await _AuthenticateApiKeyAsync(provider, _ApiKey);

        // then
        firstHit.Principal.Should().NotBeSameAs(secondHit.Principal);
        secondHit
            .Principal!.HasClaim(c => string.Equals(c.Type, "added_by_request", StringComparison.Ordinal))
            .Should()
            .BeFalse();
        secondHit.Principal.FindFirst(UserClaimTypes.UserId)!.Value.Should().Be(_UserId);
    }

    [Fact]
    public void should_key_by_scheme_and_credential_and_never_by_the_raw_secret()
    {
        // given
        using var cache = new CredentialAuthenticationCache(_time);
        using var otherProcess = new CredentialAuthenticationCache(_time);

        // when
        var key = cache.ComputeKey("ApiKey", _ApiKey);

        // then
        cache.ComputeKey("ApiKey", _ApiKey).Should().Be(key);
        cache.ComputeKey("ApiKey", _OtherApiKey).Should().NotBe(key);
        cache.ComputeKey("Basic", _ApiKey).Should().NotBe(key);
        otherProcess.ComputeKey("ApiKey", _ApiKey).Should().NotBe(key, "each process draws its own HMAC key");
        key.Should().NotContain(_ApiKey);
        cache
            .ComputeKey("ApiKey", new string('k', 1024))
            .Should()
            .NotBe(key, "a long credential takes the pooled path");
    }

    [Theory]
    [InlineData(-1, 1000)]
    [InlineData(61, 1000)]
    [InlineData(5, 0)]
    public async Task should_reject_an_invalid_cache_setting(int minutes, int maxEntries)
    {
        // given
        await using var provider = _BuildProvider(TimeSpan.FromMinutes(minutes), maxEntries);

        // when
        var basic = () =>
            provider
                .GetRequiredService<IOptionsMonitor<BasicAuthenticationOptions>>()
                .Get(BasicAuthenticationOptions.DefaultScheme);
        var apiKey = () =>
            provider
                .GetRequiredService<IOptionsMonitor<ApiKeyAuthenticationSchemeOptions>>()
                .Get(ApiKeyAuthenticationSchemeOptions.DefaultScheme);

        // then
        basic.Should().Throw<OptionsValidationException>();
        apiKey.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(60)]
    public async Task should_accept_an_off_or_bounded_cache_setting(int? minutes)
    {
        // given
        await using var provider = _BuildProvider(minutes is null ? null : TimeSpan.FromMinutes(minutes.Value));

        // when
        var options = provider
            .GetRequiredService<IOptionsMonitor<BasicAuthenticationOptions>>()
            .Get(BasicAuthenticationOptions.DefaultScheme);

        // then
        options.CredentialCacheMaxEntries.Should().Be(1000);
    }

    // UserManager disposes its store with the request scope; every other call is a query a database would answer.
    private IEnumerable<string> _StoreQueries()
    {
        return _userStore
            .ReceivedCalls()
            .Select(call => call.GetMethodInfo().Name)
            .Where(name => !string.Equals(name, nameof(IDisposable.Dispose), StringComparison.Ordinal));
    }

    private ServiceProvider _BuildProvider(
        TimeSpan? cacheDuration,
        int maxEntries = 1000,
        IDistributedCache? versionStore = null,
        bool registerInvalidator = true,
        bool registerVersionStore = true
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (registerVersionStore)
        {
            services.AddSingleton(versionStore ?? _versionStore);
        }

        if (registerInvalidator)
        {
            services.AddCredentialCacheInvalidation(_VersionKey);
        }

        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton<IUserStore<CacheUser>>(_userStore);
        services.AddSingleton(Substitute.For<IRoleStore<IdentityRole>>());
        services.AddIdentityCore<CacheUser>().AddRoles<IdentityRole>().AddSignInManager();
        services
            .AddAuthentication()
            .AddApiKey<CacheUser, string, NoApiKeyStore>(configureOptions: options =>
            {
                options.CredentialCacheDuration = cacheDuration;
                options.CredentialCacheMaxEntries = maxEntries;
            })
            .AddBasicSchema<CacheUser, string>(configureOptions: options =>
            {
                options.CredentialCacheDuration = cacheDuration;
                options.CredentialCacheMaxEntries = maxEntries;
            });
        services.AddSingleton(_apiKeyStore);

        return services.BuildServiceProvider();
    }

    private static Task<AuthenticateResult> _AuthenticateBasicAsync(IServiceProvider provider, string password)
    {
        var header = $"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_UserName}:{password}"))}";

        return _AuthenticateAsync(
            provider,
            BasicAuthenticationOptions.DefaultScheme,
            request => request.Headers.Authorization = header
        );
    }

    private static Task<AuthenticateResult> _AuthenticateApiKeyAsync(IServiceProvider provider, string apiKey)
    {
        return _AuthenticateAsync(
            provider,
            ApiKeyAuthenticationSchemeOptions.DefaultScheme,
            request => request.Headers["X-Api-Key"] = apiKey
        );
    }

    private static async Task<AuthenticateResult> _AuthenticateAsync(
        IServiceProvider provider,
        string scheme,
        Action<HttpRequest> setCredential
    )
    {
        // Each request gets its own scope, as the host gives it: Identity's managers are scoped.
        await using var scope = provider.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = context;
        setCredential(context.Request);

        return await context.AuthenticateAsync(scheme);
    }

    public sealed class CacheUser : IdentityUser<string>;

    // AddApiKey registers its store type as transient; the test replaces it with the shared substitute above.
    private sealed class NoApiKeyStore : IApiKeyStore<CacheUser, string>
    {
        public ValueTask<CacheUser?> GetActiveApiKeyUserAsync(
            string apiKey,
            CancellationToken cancellationToken = default
        )
        {
            return ValueTask.FromResult<CacheUser?>(null);
        }
    }
}
