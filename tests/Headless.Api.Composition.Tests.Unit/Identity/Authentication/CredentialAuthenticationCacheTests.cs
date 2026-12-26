// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using System.Text;
using Headless.Api.Identity;
using Headless.Hosting;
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
    private const string _KeyPrefix = "tests:credential-cache";
    private const string _UserVersionKey = _KeyPrefix + ":" + _UserId;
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
        await _WarmBasicAsync(provider, _Password);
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
        await _WarmApiKeyAsync(provider, _ApiKey);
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
    public async Task should_not_read_a_version_for_a_credential_that_has_no_entry()
    {
        // given
        var versionStore = Substitute.For<IDistributedCache>();
        await using var provider = _BuildProvider(_Duration, versionStore: versionStore);

        // when — an unknown key, a wrong password, and the first success of a valid key
        await _AuthenticateApiKeyAsync(provider, "unknown-key");
        await _AuthenticateBasicAsync(provider, "wrong-password");
        await _AuthenticateApiKeyAsync(provider, _ApiKey);

        // then
        versionStore.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_recheck_a_revoked_key_and_changed_password_on_each_host_after_invalidation()
    {
        // given
        await using var firstHost = _BuildProvider(_Duration);
        await using var secondHost = _BuildProvider(_Duration);
        await _WarmApiKeyAsync(firstHost, _ApiKey);
        await _WarmApiKeyAsync(secondHost, _ApiKey);
        await _WarmBasicAsync(firstHost, _Password);
        await _WarmBasicAsync(secondHost, _Password);

        _apiKeyStore.GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>()).Returns((CacheUser?)null);
        const string newPassword = "New-password-for-cache-tests";
        _userStore
            .GetPasswordHashAsync(_user, Arg.Any<CancellationToken>())
            .Returns(new PasswordHasher<CacheUser>().HashPassword(_user, newPassword));

        // when
        await firstHost.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(_UserId, AbortToken);

        // then
        (await _AuthenticateApiKeyAsync(firstHost, _ApiKey)).None.Should().BeTrue();
        (await _AuthenticateApiKeyAsync(secondHost, _ApiKey)).None.Should().BeTrue();
        (await _AuthenticateBasicAsync(firstHost, _Password)).Succeeded.Should().BeFalse();
        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeFalse();
        // The new password is first cached under no version, so its second request reads the published one and refills.
        await _WarmBasicAsync(secondHost, newPassword);
        await _WarmBasicAsync(secondHost, newPassword);
        _userStore.ClearReceivedCalls();
        (await _AuthenticateBasicAsync(secondHost, newPassword)).Succeeded.Should().BeTrue();
        _StoreQueries().Should().BeEmpty();

        _userStore
            .GetPasswordHashAsync(_user, Arg.Any<CancellationToken>())
            .Returns(new PasswordHasher<CacheUser>().HashPassword(_user, _Password));
        await firstHost.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(_UserId, AbortToken);
        (await _AuthenticateBasicAsync(secondHost, newPassword)).Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_other_users_cached_when_one_user_is_invalidated()
    {
        // given
        await using var host = _BuildProvider(_Duration);
        await _WarmApiKeyAsync(host, _ApiKey);
        await _WarmApiKeyAsync(host, _OtherApiKey);
        _apiKeyStore.ClearReceivedCalls();

        // when
        await host.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(_UserId, AbortToken);
        var invalidated = await _AuthenticateApiKeyAsync(host, _ApiKey);
        var untouched = await _AuthenticateApiKeyAsync(host, _OtherApiKey);

        // then
        invalidated.Succeeded.Should().BeTrue();
        untouched.Principal!.FindFirst(UserClaimTypes.UserId)!.Value.Should().Be(_otherUser.Id);
        await _apiKeyStore.Received(1).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
        await _apiKeyStore.DidNotReceive().GetActiveApiKeyUserAsync(_OtherApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_recheck_a_warm_entry_when_its_version_leaves_the_store()
    {
        // given — the entry is filled under a published version, which the store then loses
        await using var host = _BuildProvider(_Duration);
        await _WarmApiKeyAsync(host, _ApiKey);
        await host.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(_UserId, AbortToken);
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
        await _versionStore.RemoveAsync(_UserVersionKey, AbortToken);
        _apiKeyStore.GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>()).Returns((CacheUser?)null);

        // when
        var result = await _AuthenticateApiKeyAsync(host, _ApiKey);

        // then
        result.None.Should().BeTrue();
    }

    [Fact]
    public async Task should_bypass_a_warm_entry_when_the_version_read_fails()
    {
        // given
        var versionStore = Substitute.For<IDistributedCache>();
        versionStore.GetAsync(_UserVersionKey, Arg.Any<CancellationToken>()).Returns((byte[]?)null);
        await using var host = _BuildProvider(_Duration, versionStore: versionStore);
        await _WarmApiKeyAsync(host, _ApiKey);
        versionStore
            .GetAsync(_UserVersionKey, Arg.Any<CancellationToken>())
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
            .GetAsync(_UserVersionKey, cancellationToken)
            .Returns(_ =>
            {
                requestAbort.Cancel();
                return Task.FromCanceled<byte[]?>(cancellationToken);
            });
        await using var host = _BuildProvider(_Duration, versionStore: versionStore);
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();

        Func<Task<AuthenticateResult>> authenticate = () =>
            _AuthenticateAsync(host, ApiKeyAuthenticationSchemeOptions.DefaultScheme, request =>
            {
                request.Headers["X-Api-Key"] = _ApiKey;
                request.HttpContext.RequestAborted = cancellationToken;
            });

        await authenticate.Should().ThrowAsync<OperationCanceledException>();
        await _apiKeyStore.Received(1).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_not_reuse_an_in_flight_result_filled_under_the_version_read_before_revocation()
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
            await invalidator.InvalidateAsync(_UserId, AbortToken);
            return _user;
        }
    }

    [Fact]
    public async Task should_reuse_the_slot_of_an_invalidated_credential_when_the_cache_is_full()
    {
        await using var host = _BuildProvider(_Duration, maxEntries: 1);
        await _WarmApiKeyAsync(host, _ApiKey);

        await host.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(_UserId, AbortToken);

        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
        await _apiKeyStore.Received(2).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_cache_the_new_owner_under_no_version_when_a_key_changes_owner()
    {
        // given — the version read before the check belongs to the key's previous owner
        await using var host = _BuildProvider(_Duration);
        await _WarmApiKeyAsync(host, _ApiKey);
        await host.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(_UserId, AbortToken);
        _apiKeyStore.GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>()).Returns(_otherUser);
        _apiKeyStore.ClearReceivedCalls();

        // when
        await _AuthenticateApiKeyAsync(host, _ApiKey);
        var hit = await _AuthenticateApiKeyAsync(host, _ApiKey);

        // then — the new owner has no version, so an entry kept under the previous owner's would never match
        hit.Principal!.FindFirst(UserClaimTypes.UserId)!.Value.Should().Be(_otherUser.Id);
        await _apiKeyStore.Received(1).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_not_reuse_a_first_result_whose_check_outlasted_its_users_version()
    {
        // given — a first check starts before the user's revocation and finishes over an hour later
        await using var host = _BuildProvider(_Duration);
        var invalidator = host.GetRequiredService<CredentialCacheInvalidator>();
        _apiKeyStore
            .GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>())
            .Returns(
                _ => new ValueTask<CacheUser?>(FinishAfterRevocationAsync()),
                _ => ValueTask.FromResult<CacheUser?>(null)
            );
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();

        // the version expires from the store, so its read now matches an entry filled under no version
        await _versionStore.RemoveAsync(_UserVersionKey, AbortToken);

        // when
        var result = await _AuthenticateApiKeyAsync(host, _ApiKey);

        // then
        result.None.Should().BeTrue();

        async Task<CacheUser?> FinishAfterRevocationAsync()
        {
            await invalidator.InvalidateAsync(_UserId, AbortToken);
            _time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
            return _user;
        }
    }

    [Fact]
    public async Task should_run_the_full_check_when_an_entry_outlives_the_longest_lifetime_on_a_stalled_wall_clock()
    {
        // given — the wall clock that expires entries stands still while an hour passes
        var stalled = new AdjustableWallClock();
        await using var host = _BuildProvider(_Duration, timeProvider: stalled);
        await _WarmApiKeyAsync(host, _ApiKey);
        stalled.Elapsed = TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1);

        // when
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();

        // then
        await _apiKeyStore.Received(2).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_expire_cached_entry_after_configured_duration_when_wall_clock_jumps_backward()
    {
        // given — the wall clock steps backward by 10 minutes while monotonic time advances past the 5-minute lifetime
        var clock = new AdjustableWallClock();
        await using var host = _BuildProvider(_Duration, timeProvider: clock);
        await _WarmApiKeyAsync(host, _ApiKey);
        clock.UtcNow = clock.UtcNow.AddMinutes(-10);
        clock.Elapsed = _Duration;

        // when
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();

        // then
        await _apiKeyStore.Received(2).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_bypass_a_malformed_version_and_resume_caching_after_invalidation()
    {
        await using var firstHost = _BuildProvider(_Duration);
        await using var secondHost = _BuildProvider(_Duration);
        await _WarmBasicAsync(secondHost, _Password);
        await _versionStore.SetAsync(_UserVersionKey, [1], new DistributedCacheEntryOptions(), AbortToken);
        _userStore.ClearReceivedCalls();

        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeTrue();
        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeTrue();
        await _userStore.Received(2).GetPasswordHashAsync(_user, Arg.Any<CancellationToken>());

        await firstHost.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(_UserId, AbortToken);
        _userStore.ClearReceivedCalls();
        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeTrue();
        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeTrue();
        await _userStore.Received(1).GetPasswordHashAsync(_user, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_fail_validation_when_caching_is_on_without_an_invalidator()
    {
        // given
        await using var host = _BuildProvider(_Duration, registerInvalidator: false);

        // when
        var basic = () =>
            host.GetRequiredService<IOptionsMonitor<BasicAuthenticationOptions>>()
                .Get(BasicAuthenticationOptions.DefaultScheme);
        var apiKey = () =>
            host.GetRequiredService<IOptionsMonitor<ApiKeyAuthenticationSchemeOptions>>()
                .Get(ApiKeyAuthenticationSchemeOptions.DefaultScheme);

        // then
        basic.Should().Throw<OptionsValidationException>().WithMessage("*AddCredentialCacheInvalidation*");
        apiKey.Should().Throw<OptionsValidationException>().WithMessage("*AddCredentialCacheInvalidation*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task should_accept_a_cache_that_is_off_without_an_invalidator(int? minutes)
    {
        // given
        await using var host = _BuildProvider(
            minutes is null ? null : TimeSpan.FromMinutes(minutes.Value),
            registerInvalidator: false
        );
        _apiKeyStore.ClearReceivedCalls();

        // when
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();
        (await _AuthenticateApiKeyAsync(host, _ApiKey)).Succeeded.Should().BeTrue();

        // then
        await _apiKeyStore.Received(2).GetActiveApiKeyUserAsync(_ApiKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_fail_startup_validation_when_no_store_is_registered()
    {
        // given
        await using var host = _BuildProvider(_Duration, registerVersionStore: false);

        // when
        var validate = () => _RunStartupValidatorsAsync(host);

        // then
        await validate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*shared IDistributedCache*");
    }

    [Fact]
    public async Task should_fail_startup_validation_when_the_store_factory_returns_null()
    {
        // given
        await using var host = _BuildProvider(_Duration, storeFactory: _ => null!);

        // when
        var validate = () => _RunStartupValidatorsAsync(host);

        // then
        await validate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*store factory*returned null*");
    }

    [Fact]
    public async Task should_pass_startup_validation_without_contacting_the_store()
    {
        // given
        var versionStore = Substitute.For<IDistributedCache>();
        await using var host = _BuildProvider(_Duration, versionStore: versionStore);

        // when
        await _RunStartupValidatorsAsync(host);

        // then
        versionStore.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_revoke_across_hosts_through_the_store_the_factory_returns_when_the_default_is_local()
    {
        // given: each host's default IDistributedCache is its own process-local memory cache
        var firstLocal = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var secondLocal = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        await using var firstHost = _BuildProvider(_Duration, versionStore: firstLocal, storeFactory: _ =>
            _versionStore
        );
        await using var secondHost = _BuildProvider(_Duration, versionStore: secondLocal, storeFactory: _ =>
            _versionStore
        );
        await _WarmBasicAsync(secondHost, _Password);
        _userStore.ClearReceivedCalls();

        // when
        await firstHost.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(_UserId, AbortToken);
        (await _AuthenticateBasicAsync(secondHost, _Password)).Succeeded.Should().BeTrue();

        // then
        await _userStore.Received(1).GetPasswordHashAsync(_user, Arg.Any<CancellationToken>());
        (await _versionStore.GetAsync(_UserVersionKey, AbortToken)).Should().NotBeNull();
        (await firstLocal.GetAsync(_UserVersionKey, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_propagate_invalidation_write_failures()
    {
        var versionStore = Substitute.For<IDistributedCache>();
        var failure = new TimeoutException();
        versionStore
            .SetAsync(_UserVersionKey, Arg.Any<byte[]>(), Arg.Any<DistributedCacheEntryOptions>(), AbortToken)
            .Returns(Task.FromException(failure));
        await using var host = _BuildProvider(_Duration, versionStore: versionStore);
        var invalidator = host.GetRequiredService<CredentialCacheInvalidator>();

        Func<Task> invalidate = () => invalidator.InvalidateAsync(_UserId, AbortToken);
        (await invalidate.Should().ThrowAsync<TimeoutException>()).Which.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task should_keep_a_published_version_longer_than_any_entry_filled_before_it()
    {
        var versionStore = Substitute.For<IDistributedCache>();
        await using var host = _BuildProvider(_Duration, versionStore: versionStore);

        await host.GetRequiredService<CredentialCacheInvalidator>().InvalidateAsync(_UserId, AbortToken);

        await versionStore
            .Received(1)
            .SetAsync(
                _UserVersionKey,
                Arg.Is<byte[]>(version => version.Length == 16),
                Arg.Is<DistributedCacheEntryOptions>(options =>
                    options.AbsoluteExpirationRelativeToNow == TimeSpan.FromHours(2)
                ),
                AbortToken
            );
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task should_reject_a_blank_user_id(string userId)
    {
        await using var host = _BuildProvider(_Duration);
        var invalidator = host.GetRequiredService<CredentialCacheInvalidator>();

        Func<Task> invalidate = () => invalidator.InvalidateAsync(userId, AbortToken);

        (await invalidate.Should().ThrowAsync<ArgumentException>()).WithParameterName(nameof(userId));
    }

    [Theory]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    [InlineData("has\0nul")]
    public void should_reject_nonportable_key_prefixes(string keyPrefix)
    {
        var services = new ServiceCollection();
        var register = () => services.AddCredentialCacheInvalidation(keyPrefix);

        register.Should().Throw<ArgumentException>().WithParameterName(nameof(keyPrefix));
    }

    [Fact]
    public async Task should_run_the_full_check_again_after_the_entry_expires_even_when_hits_kept_coming()
    {
        // given
        await using var provider = _BuildProvider(_Duration);
        await _WarmBasicAsync(provider, _Password);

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
        await _WarmBasicAsync(provider, _Password);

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
        await _WarmApiKeyAsync(provider, _ApiKey);
        await _WarmApiKeyAsync(provider, _OtherApiKey);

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
    public async Task should_report_hits_and_misses_under_each_schemes_own_name()
    {
        // given
        await using var provider = _BuildProvider(_Duration);
        using var requests = new MemoryCacheRequestReader(provider);
        await _WarmApiKeyAsync(provider, _ApiKey);
        await _WarmBasicAsync(provider, _Password);

        // when
        await _AuthenticateApiKeyAsync(provider, _ApiKey);
        await _AuthenticateApiKeyAsync(provider, _ApiKey);
        await _AuthenticateApiKeyAsync(provider, _OtherApiKey);
        await _AuthenticateBasicAsync(provider, _Password);

        // then - the request that creates a scheme's cache looks nothing up in it, so it counts as neither
        requests
            .Read(CredentialAuthenticationCache.CacheNamePrefix + ApiKeyAuthenticationSchemeOptions.DefaultScheme)
            .Should()
            .Be(new MemoryCacheRequests(Hits: 2, Misses: 1));
        requests
            .Read(CredentialAuthenticationCache.CacheNamePrefix + BasicAuthenticationOptions.DefaultScheme)
            .Should()
            .Be(new MemoryCacheRequests(Hits: 1, Misses: 0));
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
        bool registerVersionStore = true,
        TimeProvider? timeProvider = null,
        Func<IServiceProvider, IDistributedCache>? storeFactory = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (registerVersionStore)
        {
            services.AddSingleton(versionStore ?? _versionStore);
        }

        if (registerInvalidator && storeFactory is null)
        {
            services.AddCredentialCacheInvalidation(_KeyPrefix);
        }
        else if (registerInvalidator)
        {
            services.AddCredentialCacheInvalidation(_KeyPrefix, storeFactory!);
        }

        services.AddSingleton(timeProvider ?? _time);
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
            .AddBasicScheme<CacheUser, string>(configureOptions: options =>
            {
                options.CredentialCacheDuration = cacheDuration;
                options.CredentialCacheMaxEntries = maxEntries;
            });
        services.AddKeyedSingleton(ApiKeyAuthenticationSchemeOptions.DefaultScheme, _apiKeyStore);

        return services.BuildServiceProvider();
    }

    private static async Task _RunStartupValidatorsAsync(IServiceProvider provider)
    {
        foreach (var validator in provider.GetServices<IHeadlessStartupValidator>())
        {
            await validator.ValidateAsync(AbortToken);
        }
    }

    private static async Task _WarmBasicAsync(IServiceProvider provider, string password)
    {
        (await _AuthenticateBasicAsync(provider, password)).Succeeded.Should().BeTrue();
    }

    private static async Task _WarmApiKeyAsync(IServiceProvider provider, string apiKey)
    {
        (await _AuthenticateApiKeyAsync(provider, apiKey)).Succeeded.Should().BeTrue();
    }

    private static Task<AuthenticateResult> _AuthenticateBasicAsync(IServiceProvider provider, string password)
    {
        var header = $"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_UserName}:{password}"))}";

        return _AuthenticateAsync(provider, BasicAuthenticationOptions.DefaultScheme, request =>
            request.Headers.Authorization = header
        );
    }

    private static Task<AuthenticateResult> _AuthenticateApiKeyAsync(IServiceProvider provider, string apiKey)
    {
        return _AuthenticateAsync(provider, ApiKeyAuthenticationSchemeOptions.DefaultScheme, request =>
            request.Headers["X-Api-Key"] = apiKey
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

    private sealed class AdjustableWallClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public TimeSpan Elapsed { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow()
        {
            return UtcNow;
        }

        public override long GetTimestamp()
        {
            return Elapsed.Ticks;
        }
    }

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
