// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Authentication.InMemory;
using Headless.Encryption;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tests;

/// <summary>What the shared conformance suite cannot reach: custom stores, missing registrations, in-memory merges.</summary>
public sealed class UnitOfWorkAuthenticationTests : TestBase
{
    private const string _Pepper = "unit-of-work-pepper-at-least-32-chars-long-0001";

    [Fact]
    public async Task should_refuse_a_store_that_cannot_join_a_unit()
    {
        await using var provider = _CreateProvider(services =>
        {
            services.Replace(ServiceDescriptor.Singleton(Substitute.For<IChallengeStore>()));
            services.Replace(ServiceDescriptor.Singleton(Substitute.For<ISessionStore>()));
            services.Replace(ServiceDescriptor.Singleton(Substitute.For<ITotpStore>()));
        });
        await using var unit = await _BeginAsync(provider);

        var issueChallenge = () =>
            unit.Challenges.IssueAsync(
                new ChallengeIssueRequest { Purpose = ChallengePurpose.SignInOtp, Target = "a@example.com" },
                AbortToken
            );
        var revokeSession = () => unit.Sessions.RevokeAsync(Guid.NewGuid(), cancellationToken: AbortToken);
        var disableTotp = () => unit.Totp.DisableAsync("user", AbortToken);

        await issueChallenge
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*does not implement IEnlistableChallengeStore*");
        await revokeSession
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*does not implement IEnlistableSessionStore*");
        await disableTotp
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*does not implement IEnlistableTotpStore*");
    }

    [Fact]
    public async Task should_name_the_missing_registration()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddUnitOfWork();
        await using var provider = services.BuildServiceProvider();
        await using var unit = await _BeginAsync(provider);

        var challenges = () => unit.Challenges;
        var sessions = () => unit.Sessions;
        var totp = () => unit.Totp;

        challenges.Should().Throw<InvalidOperationException>().WithMessage("*AddChallenges*");
        sessions.Should().Throw<InvalidOperationException>().WithMessage("*AddSessions*");
        totp.Should().Throw<InvalidOperationException>().WithMessage("*AddTotp*");
    }

    [Fact]
    public async Task should_offer_challenges_on_a_host_without_sessions()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddChallenges(options =>
            {
                options.ActiveKeyId = "v1";
                options.Pepper = _Pepper;
            });
        });
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
        await using var unit = await _BeginAsync(provider);

        var issued = await unit.Challenges.IssueAsync(
            new ChallengeIssueRequest { Purpose = ChallengePurpose.SignInOtp, Target = "a@example.com" },
            AbortToken
        );
        var sessions = () => unit.Sessions;

        issued.Secret.Should().NotBeNullOrEmpty();
        sessions.Should().Throw<InvalidOperationException>().WithMessage("*AddSessions*");
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public async Task should_refuse_a_session_store_that_is_not_a_singleton(ServiceLifetime lifetime)
    {
        // Scope validation is off here, as in production, so only the framework's own check can refuse the store.
        await using var provider = _CreateProvider(services =>
            services.Replace(
                ServiceDescriptor.Describe(typeof(ISessionStore), _ => Substitute.For<ISessionStore>(), lifetime)
            )
        );
        await using var scope = provider.CreateAsyncScope();
        await using var unit = await _BeginAsync(provider);

        var sessions = () => unit.Sessions;

        sessions.Should().Throw<InvalidOperationException>().WithMessage($"ISessionStore is registered as {lifetime}*");
        scope.ServiceProvider.GetRequiredService<ISessionManager>().Should().NotBeNull();
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public async Task should_refuse_a_totp_store_that_is_not_a_singleton(ServiceLifetime lifetime)
    {
        await using var provider = _CreateProvider(services =>
            services.Replace(
                ServiceDescriptor.Describe(typeof(ITotpStore), _ => Substitute.For<ITotpStore>(), lifetime)
            )
        );
        await using var scope = provider.CreateAsyncScope();
        await using var unit = await _BeginAsync(provider);

        var totp = () => unit.Totp;

        totp.Should().Throw<InvalidOperationException>().WithMessage($"ITotpStore is registered as {lifetime}*");
        scope.ServiceProvider.GetRequiredService<ITotpService>().Should().NotBeNull();
    }

    [Fact]
    public async Task should_refuse_a_field_encryptor_that_is_not_a_singleton_for_unit_totp()
    {
        await using var provider = _CreateProvider(services =>
            services.Replace(ServiceDescriptor.Scoped<IFieldEncryptor, TestFieldEncryptor>())
        );
        await using var unit = await _BeginAsync(provider);

        var totp = () => unit.Totp;

        totp.Should().Throw<InvalidOperationException>().WithMessage("IFieldEncryptor is registered as Scoped*");
    }

    [Fact]
    public async Task should_not_evict_a_pending_setup_an_open_unit_is_confirming()
    {
        await using var provider = _CreateProvider(services =>
            services.Configure<InMemoryAuthenticationOptions>(options => options.MaxAuthenticators = 1)
        );
        await using var scope = provider.CreateAsyncScope();
        var totp = scope.ServiceProvider.GetRequiredService<ITotpService>();
        var setup = await totp.BeginSetupAsync(_MakeSetup("confirming"), AbortToken);
        // wall-clock: the host under test verifies codes on the system clock
        var code = TotpAlgorithm.ComputeCode(setup.SharedKey, TimeProvider.System.GetUtcNow());

        await using var unit = await _BeginAsync(provider);
        (await unit.Totp.ConfirmSetupAsync("confirming", code, AbortToken)).Succeeded.Should().BeTrue();
        var enrollAnother = () => totp.BeginSetupAsync(_MakeSetup("another"), AbortToken);
        await enrollAnother.Should().ThrowAsync<InvalidOperationException>().WithMessage("*capacity (1)*");
        await unit.CompleteAsync(AbortToken);

        (await totp.GetStatusAsync("confirming", AbortToken)).IsEnrolled.Should().BeTrue();
    }

    [Fact]
    public async Task should_evict_a_pending_setup_no_unit_holds_when_the_in_memory_store_is_full()
    {
        await using var provider = _CreateProvider(services =>
            services.Configure<InMemoryAuthenticationOptions>(options => options.MaxAuthenticators = 1)
        );
        await using var scope = provider.CreateAsyncScope();
        var totp = scope.ServiceProvider.GetRequiredService<ITotpService>();
        await totp.BeginSetupAsync(_MakeSetup("abandoned"), AbortToken);

        await totp.BeginSetupAsync(_MakeSetup("another"), AbortToken);

        (await totp.GetStatusAsync("abandoned", AbortToken)).HasPendingSetup.Should().BeFalse();
        (await totp.GetStatusAsync("another", AbortToken)).HasPendingSetup.Should().BeTrue();
    }

    [Fact]
    public async Task should_apply_the_scope_update_as_it_was_when_called()
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var sessionId = (await sessions.IssueAsync(_MakeSession("copy-user"), AbortToken)).Session.SessionId;
        var updates = new Dictionary<string, string>(StringComparer.Ordinal) { ["store"] = "7" };

        await using var unit = await _BeginAsync(provider);
        await unit.Sessions.UpdateScopeAsync(
            new SessionScopeUpdateRequest { SessionId = sessionId, MetadataUpdates = updates },
            AbortToken
        );
        updates["store"] = "8";
        await unit.CompleteAsync(AbortToken);

        (await sessions.GetAsync(sessionId, AbortToken))!.Metadata!["store"].Should().Be("7");
    }

    [Fact]
    public async Task should_keep_what_others_committed_when_an_in_memory_unit_commits()
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession("merge-user"), AbortToken);
        var sessionId = issued.Session.SessionId;

        await using var unit = await _BeginAsync(provider);
        await unit.Sessions.UpdateScopeAsync(
            new SessionScopeUpdateRequest
            {
                SessionId = sessionId,
                UpdateAccountId = true,
                AccountId = "account-2",
            },
            AbortToken
        );
        (await sessions.GetAsync(sessionId, AbortToken))!.AccountId.Should().BeNull();
        var refreshed = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        await unit.CompleteAsync(AbortToken);

        var stored = await sessions.GetAsync(sessionId, AbortToken);
        stored!.AccountId.Should().Be("account-2");
        stored.Generation.Should().Be(refreshed.Session!.Generation).And.Be(2);
    }

    [Fact]
    public async Task should_see_a_rotation_committed_after_an_in_memory_unit_staged_a_change()
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession("rebase-user"), AbortToken);
        var sessionId = issued.Session.SessionId;
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };

        await using var unit = await _BeginAsync(provider);
        await unit.Sessions.UpdateScopeAsync(
            new SessionScopeUpdateRequest
            {
                SessionId = sessionId,
                UpdateAccountId = true,
                AccountId = "account-2",
            },
            AbortToken
        );
        await sessions.RefreshAsync(request, AbortToken);
        var refreshed = await unit.Sessions.RefreshAsync(request, cancellationToken: AbortToken);
        await unit.CompleteAsync(AbortToken);

        refreshed.ReusedWithinGrace.Should().BeTrue();
        var stored = await sessions.GetAsync(sessionId, AbortToken);
        stored!.Generation.Should().Be(2);
        stored.AccountId.Should().Be("account-2");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_run_the_guard_on_a_stale_copy_of_a_session_the_unit_changed(bool revoke)
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession("stale-user"), AbortToken);
        var sessionId = issued.Session.SessionId;
        var request = new SessionRefreshRequest
        {
            RefreshToken = issued.RefreshToken,
            CustomGraceWindow = TimeSpan.Zero,
        };

        await using var unit = await _BeginAsync(provider);
        await unit.Sessions.UpdateScopeAsync(
            new SessionScopeUpdateRequest
            {
                SessionId = sessionId,
                UpdateAccountId = true,
                AccountId = "account-2",
            },
            AbortToken
        );

        if (revoke)
        {
            await sessions.RevokeAsync(sessionId, cancellationToken: AbortToken);
        }
        else
        {
            await sessions.RefreshAsync(request, AbortToken);
        }

        var result = await unit.Sessions.RefreshAsync(
            request,
            static (_, _) => throw new InvalidOperationException("The guard must not run."),
            AbortToken
        );
        await unit.CompleteAsync(AbortToken);

        result
            .FailureReason.Should()
            .Be(revoke ? SessionRefreshFailureReason.Revoked : SessionRefreshFailureReason.TokenReuseDetected);
        (await sessions.IsActiveAsync(sessionId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_release_the_session_when_an_in_memory_unit_ends_without_completing()
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession("abandoned-user"), AbortToken);
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };

        Task<SessionRefreshResult> waiting;
        await using (var unit = await _BeginAsync(provider))
        {
            (await unit.Sessions.RefreshAsync(request, cancellationToken: AbortToken)).Succeeded.Should().BeTrue();
            waiting = sessions.RefreshAsync(request, AbortToken);
            waiting.IsCompleted.Should().BeFalse();
        }

        var refreshed = await waiting;
        refreshed.ReusedWithinGrace.Should().BeFalse();
        refreshed.Session!.Generation.Should().Be(2);
    }

    [Fact]
    public async Task should_not_revive_a_session_revoked_while_an_in_memory_unit_was_open()
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var sessionId = (await sessions.IssueAsync(_MakeSession("revoked-user"), AbortToken)).Session.SessionId;

        await using var unit = await _BeginAsync(provider);
        await unit.Sessions.UpdateScopeAsync(
            new SessionScopeUpdateRequest
            {
                SessionId = sessionId,
                UpdateAccountId = true,
                AccountId = "account-2",
            },
            AbortToken
        );
        await sessions.RevokeAsync(sessionId, cancellationToken: AbortToken);
        await unit.CompleteAsync(AbortToken);

        (await sessions.IsActiveAsync(sessionId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_update_the_account_type_and_ignore_an_unknown_session()
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var sessionId = (await sessions.IssueAsync(_MakeSession("type-user"), AbortToken)).Session.SessionId;
        var update = new SessionScopeUpdateRequest
        {
            SessionId = sessionId,
            UpdateAccountType = true,
            AccountType = "staff",
        };

        await using var unit = await _BeginAsync(provider);
        (await unit.Sessions.UpdateScopeAsync(update, AbortToken))!.AccountType.Should().Be("staff");
        (await unit.Sessions.UpdateScopeAsync(update with { SessionId = Guid.NewGuid() }, AbortToken))
            .Should()
            .BeNull();
        await unit.CompleteAsync(AbortToken);

        (await sessions.GetAsync(sessionId, AbortToken))!.AccountType.Should().Be("staff");
    }

    [Fact]
    public async Task should_refuse_a_challenge_lifetime_too_short_to_store()
    {
        await using var provider = _CreateProvider();
        await using var unit = await _BeginAsync(provider);

        var issue = () =>
            unit.Challenges.IssueAsync(
                new ChallengeIssueRequest
                {
                    Purpose = ChallengePurpose.SignInOtp,
                    Target = "a@example.com",
                    TimeToLive = TimeSpan.FromTicks(1),
                },
                AbortToken
            );

        await issue.Should().ThrowAsync<ArgumentOutOfRangeException>().WithMessage("*at least 1 microsecond*");
    }

    private ValueTask<IUnitOfWork> _BeginAsync(IServiceProvider provider) =>
        provider.GetRequiredService<IUnitOfWorkFactory>().BeginAsync(cancellationToken: AbortToken);

    private static TotpSetupRequest _MakeSetup(string subjectId) =>
        new() { SubjectId = subjectId, AccountLabel = "unit@example.com" };

    private static SessionIssueRequest _MakeSession(string subjectId) =>
        new()
        {
            Subject = new VerifiedSubject
            {
                SubjectId = subjectId,
                Proofs =
                [
                    new AuthenticationMethodProof
                    {
                        Method = AuthenticationMethodNames.Password,
                        AssuranceLevel = AssuranceLevel.Aal1,
                        ProvedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                    },
                ],
            },
        };

    private static ServiceProvider _CreateProvider(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IFieldEncryptor, TestFieldEncryptor>();
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddTotp(options => options.Issuer = "UnitTests");
            auth.AddChallenges(options =>
            {
                options.ActiveKeyId = "v1";
                options.Pepper = _Pepper;
            });
            auth.AddSessions(options =>
            {
                options.ActiveKeyId = "v1";
                options.Pepper = _Pepper;
            });
            auth.AddJwtTokens(options =>
            {
                options.Issuer = "https://auth.example.test";
                options.Audiences = ["api"];
                options.AddSymmetricKey("k1", _Pepper);
            });
        });
        configure?.Invoke(services);

        return services.BuildServiceProvider();
    }
}
