// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Authentication.InMemory;
using Headless.Encryption;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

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
        await _RunAsync(provider, async unit =>
        {
            var issueChallenge = () =>
                unit.Challenges.IssueAsync(
                    new ChallengeIssueRequest { Purpose = ChallengePurpose.SignInOtp, Target = "a@example.com" },
                    AbortToken
                );
            var verifyChallenge = () =>
                unit.Challenges.VerifyAsync(
                    new ChallengeVerifyRequest
                    {
                        ChallengeId = Guid.NewGuid(),
                        Purpose = ChallengePurpose.SignInOtp,
                        Secret = "123456",
                    },
                    AbortToken
                );
            var deleteChallenges = () =>
                unit.Challenges.DeleteForSubjectsAsync(
                    new ChallengeDeleteRequest { SubjectIds = ["user-1"] },
                    AbortToken
                );
            var revokeSession = () => unit.Sessions.RevokeAsync(Guid.NewGuid(), cancellationToken: AbortToken);
            var disableTotp = () => unit.Totp.DisableAsync("user", AbortToken);

            await issueChallenge
                .Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("*does not implement IEnlistableChallengeStore*");
            await verifyChallenge
                .Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("*does not implement IEnlistableChallengeStore*");
            await deleteChallenges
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

            await unit.RollbackAsync();
        });
    }

    [Fact]
    public async Task should_name_the_missing_registration()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddUnitOfWork();
        await using var provider = services.BuildServiceProvider();
        await _RunAsync(provider, async unit =>
        {
            var challenges = () => unit.Challenges;
            var sessions = () => unit.Sessions;
            var totp = () => unit.Totp;

            challenges.Should().Throw<InvalidOperationException>().WithMessage("*AddChallenges*");
            sessions.Should().Throw<InvalidOperationException>().WithMessage("*AddSessions*");
            totp.Should().Throw<InvalidOperationException>().WithMessage("*AddTotp*");

            await unit.RollbackAsync();
        });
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
        await _RunAsync(provider, async unit =>
        {
            var issued = await unit.Challenges.IssueAsync(
                new ChallengeIssueRequest { Purpose = ChallengePurpose.SignInOtp, Target = "a@example.com" },
                AbortToken
            );
            var sessions = () => unit.Sessions;

            issued.Secret.Should().NotBeNullOrEmpty();
            sessions.Should().Throw<InvalidOperationException>().WithMessage("*AddSessions*");

            await unit.RollbackAsync();
        });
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
        await _RunAsync(provider, async unit =>
        {
            var sessions = () => unit.Sessions;

            sessions
                .Should()
                .Throw<InvalidOperationException>()
                .WithMessage($"ISessionStore is registered as {lifetime}*");
            scope.ServiceProvider.GetRequiredService<ISessionManager>().Should().NotBeNull();

            await unit.RollbackAsync();
        });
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
        await _RunAsync(provider, async unit =>
        {
            var totp = () => unit.Totp;

            totp.Should().Throw<InvalidOperationException>().WithMessage($"ITotpStore is registered as {lifetime}*");
            scope.ServiceProvider.GetRequiredService<ITotpService>().Should().NotBeNull();

            await unit.RollbackAsync();
        });
    }

    [Fact]
    public async Task should_refuse_a_field_encryptor_that_is_not_a_singleton_for_unit_totp()
    {
        await using var provider = _CreateProvider(services =>
            services.Replace(ServiceDescriptor.Scoped<IFieldEncryptor, TestFieldEncryptor>())
        );
        await _RunAsync(provider, async unit =>
        {
            var totp = () => unit.Totp;

            totp.Should().Throw<InvalidOperationException>().WithMessage("IFieldEncryptor is registered as Scoped*");

            await unit.RollbackAsync();
        });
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

        await _RunAsync(provider, async unit =>
        {
            (await unit.Totp.ConfirmSetupAsync("confirming", code, AbortToken)).Succeeded.Should().BeTrue();
            var enrollAnother = () => totp.BeginSetupAsync(_MakeSetup("another"), AbortToken);
            await enrollAnother.Should().ThrowAsync<InvalidOperationException>().WithMessage("*capacity (1)*");
        });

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

        await _RunAsync(provider, async unit =>
        {
            await unit.Sessions.UpdateScopeAsync(
                new SessionScopeUpdateRequest { SessionId = sessionId, MetadataUpdates = updates },
                AbortToken
            );
            updates["store"] = "8";
        });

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

        SessionRefreshResult refreshed = null!;
        await _RunAsync(provider, async unit =>
        {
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
            refreshed = await sessions.RefreshAsync(
                new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
                AbortToken
            );
        });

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

        UnitOfWorkSessionRefreshResult refreshed = null!;
        await _RunAsync(provider, async unit =>
        {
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
            refreshed = await unit.Sessions.RefreshAsync(request, cancellationToken: AbortToken);
        });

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

        UnitOfWorkSessionRefreshResult result = null!;
        await _RunAsync(provider, async unit =>
        {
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

            result = await unit.Sessions.RefreshAsync(
                request,
                static (_, _) => throw new InvalidOperationException("The guard must not run."),
                AbortToken
            );
        });

        result
            .FailureReason.Should()
            .Be(revoke ? SessionRefreshFailureReason.Revoked : SessionRefreshFailureReason.TokenReuseDetected);
        (await sessions.IsActiveAsync(sessionId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_leave_a_replayed_session_alone_when_only_a_rehearsal_rolled_back()
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession("rehearsed-user"), AbortToken);
        var sessionId = issued.Session.SessionId;
        var request = new SessionRefreshRequest
        {
            RefreshToken = issued.RefreshToken,
            CustomGraceWindow = TimeSpan.Zero,
        };
        (await sessions.RefreshAsync(request, AbortToken)).Succeeded.Should().BeTrue();

        // A rollback for good keeps the revocation; the block of a rehearsal runs again and meets the token itself.
        await _RunAsync(provider, async unit =>
        {
            (await unit.Sessions.RefreshAsync(request, cancellationToken: AbortToken))
                .FailureReason.Should()
                .Be(SessionRefreshFailureReason.TokenReuseDetected);
            await ((UnitOfWorkHandle)unit).RollBackRehearsalAsync();
        });

        (await sessions.IsActiveAsync(sessionId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_not_recount_a_challenge_deleted_outside_an_in_memory_unit()
    {
        await using var provider = _CreateProvider();
        var challenges = provider.GetRequiredService<IChallengeService>();
        var store = provider.GetRequiredService<IChallengeStore>();
        var issued = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.SignInOtp,
                Target = "rebased@example.com",
                SubjectId = "s1",
            },
            AbortToken
        );

        await _RunAsync(provider, async unit =>
        {
            (
                await unit.Challenges.RevokeBySubjectAsync(
                    ChallengePurpose.SignInOtp,
                    "s1",
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .Be(1);
            (await challenges.DeleteForSubjectsAsync(new ChallengeDeleteRequest { SubjectIds = ["s1"] }, AbortToken))
                .Should()
                .Be(1);
            (
                await unit.Challenges.DeleteForSubjectsAsync(
                    new ChallengeDeleteRequest { SubjectIds = ["s1"] },
                    AbortToken
                )
            )
                .Should()
                .Be(0);
        });

        (await store.GetAsync(issued.ChallengeId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_not_erase_a_totp_replay_marker_reacquired_before_an_in_memory_unit_commits()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        await using var provider = _CreateProvider(services =>
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock))
        );
        var store = provider.GetRequiredService<IChallengeStore>();
        var markerId = Guid.CreateVersion7();

        (
            await store.TryAcquireReplayMarkerAsync(
                markerId,
                ChallengePurpose.TotpReplay,
                "code-digest",
                subjectId: "s1",
                TimeSpan.FromMinutes(1),
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        clock.Advance(TimeSpan.FromMinutes(2));

        await _RunAsync(provider, async unit =>
        {
            (
                await unit.Challenges.DeleteForSubjectsAsync(
                    new ChallengeDeleteRequest { SubjectIds = ["s1"] },
                    AbortToken
                )
            )
                .Should()
                .Be(1);

            // Re-acquired outside the unit while the staged delete is still uncommitted.
            (
                await store.TryAcquireReplayMarkerAsync(
                    markerId,
                    ChallengePurpose.TotpReplay,
                    "code-digest",
                    subjectId: "s1",
                    TimeSpan.FromMinutes(5),
                    AbortToken
                )
            )
                .Should()
                .BeTrue();
        });

        // The live marker survived commit and still blocks replay.
        (
            await store.TryAcquireReplayMarkerAsync(
                markerId,
                ChallengePurpose.TotpReplay,
                "code-digest",
                subjectId: "s1",
                TimeSpan.FromMinutes(5),
                AbortToken
            )
        )
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task should_not_count_a_failed_challenge_attempt_again_when_only_a_rehearsal_rolled_back()
    {
        await using var provider = _CreateProvider();
        var challenges = provider.GetRequiredService<IChallengeService>();
        var store = provider.GetRequiredService<IChallengeStore>();
        var issued = await challenges.IssueAsync(
            new ChallengeIssueRequest { Purpose = ChallengePurpose.SignInOtp, Target = "rehearsed@example.com" },
            AbortToken
        );
        var wrong = new ChallengeVerifyRequest
        {
            ChallengeId = issued.ChallengeId,
            Purpose = ChallengePurpose.SignInOtp,
            Secret = string.Equals(issued.Secret, "000000", StringComparison.Ordinal) ? "111111" : "000000",
        };

        // The block of a rehearsal runs again with the same code and counts it there.
        await _RunAsync(provider, async unit =>
        {
            (await unit.Challenges.VerifyAsync(wrong, AbortToken))
                .FailureReason.Should()
                .Be(ChallengeVerifyFailureReason.InvalidSecret);
            await ((UnitOfWorkHandle)unit).RollBackRehearsalAsync();
        });

        (await store.GetAsync(issued.ChallengeId, AbortToken))!.Attempts.Should().Be(0);
    }

    [Fact]
    public async Task should_leave_a_refused_session_alone_when_only_a_rehearsal_rolled_back()
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession("refused-user"), AbortToken);
        var sessionId = issued.Session.SessionId;
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };

        await _RunAsync(provider, async unit =>
        {
            (
                await unit.Sessions.RefreshAsync(
                    request,
                    static (_, _) =>
                        Task.FromResult(SessionRefreshValidationResult.Reject("blocked", revokeSession: true)),
                    AbortToken
                )
            )
                .FailureReason.Should()
                .Be(SessionRefreshFailureReason.ValidationRejected);
            await ((UnitOfWorkHandle)unit).RollBackRehearsalAsync();
        });

        (await sessions.IsActiveAsync(sessionId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_release_the_session_when_an_in_memory_unit_ends_without_completing()
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession("abandoned-user"), AbortToken);
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };

        Task<SessionRefreshResult> waiting = null!;
        await _RunAsync(provider, async unit =>
        {
            (await unit.Sessions.RefreshAsync(request, cancellationToken: AbortToken)).Succeeded.Should().BeTrue();
            waiting = sessions.RefreshAsync(request, AbortToken);
            waiting.IsCompleted.Should().BeFalse();

            await unit.RollbackAsync();
        });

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

        await _RunAsync(provider, async unit =>
        {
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
        });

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

        await _RunAsync(provider, async unit =>
        {
            (await unit.Sessions.UpdateScopeAsync(update, AbortToken))!.AccountType.Should().Be("staff");
            (await unit.Sessions.UpdateScopeAsync(update with { SessionId = Guid.NewGuid() }, AbortToken))
                .Should()
                .BeNull();
        });

        (await sessions.GetAsync(sessionId, AbortToken))!.AccountType.Should().Be("staff");
    }

    [Fact]
    public async Task should_refuse_a_challenge_lifetime_too_short_to_store()
    {
        await using var provider = _CreateProvider();
        await _RunAsync(provider, async unit =>
        {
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

            await unit.RollbackAsync();
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_revoke_session_whose_uncommitted_rotation_crosses_idle_deadline_without_waiting(
        bool commit
    )
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var hookEvents = new List<Guid>();
        await using var provider = _CreateProvider(services =>
        {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            services.AddSingleton<ISessionLifecycleHook>(
                new DelegateLifecycleHook(
                    (sessionId, _, _) =>
                    {
                        hookEvents.Add(sessionId);
                        return Task.CompletedTask;
                    }
                )
            );
        });
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        var issued = await sessions.IssueAsync(
            _MakeSession("idle-race-user") with
            {
                CustomIdleLifetime = TimeSpan.FromMinutes(10),
                CustomAbsoluteLifetime = TimeSpan.FromHours(1),
            },
            AbortToken
        );
        var sessionId = issued.Session.SessionId;

        // Rotate near idle expiry inside an open unit, then pass the committed idle deadline.
        clock.Advance(TimeSpan.FromMinutes(9));
        await using var unit = await factory.BeginAsync(AbortToken);
        var rotated = await unit.Sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            cancellationToken: AbortToken
        );
        rotated.Succeeded.Should().BeTrue();
        clock.Advance(TimeSpan.FromMinutes(2));

        // The in-memory store does not wait for the unit: the uncommitted rotation keeps the session live, so the
        // revoke applies at once and the rotation's commit no longer lands on the revoked row.
        var revoked = await sessions.RevokeAllForSubjectAsync(
            "idle-race-user",
            reason: SessionRevocationReason.SecurityStampChanged,
            revocationDetail: "password_change",
            cancellationToken: AbortToken
        );
        revoked.Should().ContainSingle().Which.SessionId.Should().Be(sessionId);
        hookEvents.Should().Equal(sessionId);

        if (commit)
        {
            await unit.CompleteAsync(AbortToken);
        }
        else
        {
            await unit.RollbackAsync();
        }

        // After a rollback the session had in fact expired; the in-memory store revokes it anyway (documented).
        var stored = await sessions.GetAsync(sessionId, AbortToken);
        stored!.IsRevoked.Should().BeTrue();
        stored.Generation.Should().Be(1);
        stored.RevocationReason.Should().Be(SessionRevocationReason.SecurityStampChanged);
        (await sessions.IsActiveAsync(sessionId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_count_a_failed_units_rotation_when_revoking()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        await using var provider = _CreateProvider(services =>
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock))
        );
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        var issued = await sessions.IssueAsync(
            _MakeSession("rolled-back-race-user") with
            {
                CustomIdleLifetime = TimeSpan.FromMinutes(10),
                CustomAbsoluteLifetime = TimeSpan.FromHours(1),
            },
            AbortToken
        );

        clock.Advance(TimeSpan.FromMinutes(9));
        await using (var unit = await factory.BeginAsync(AbortToken))
        {
            (
                await unit.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();
            await unit.RollbackAsync();
        }

        clock.Advance(TimeSpan.FromMinutes(2));

        (
            await sessions.RevokeAllForSubjectAsync(
                "rolled-back-race-user",
                reason: SessionRevocationReason.AdminRevoked,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeEmpty();
        (await sessions.RevokeByRefreshTokenAsync(issued.RefreshToken, cancellationToken: AbortToken))
            .Should()
            .BeNull();
        (await sessions.GetAsync(issued.Session.SessionId, AbortToken))!.RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task should_judge_a_committed_rotation_on_its_own_idle_deadline()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        await using var provider = _CreateProvider(services =>
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock))
        );
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        var issued = await sessions.IssueAsync(
            _MakeSession("committed-rotation-user") with
            {
                CustomIdleLifetime = TimeSpan.FromMinutes(10),
                CustomAbsoluteLifetime = TimeSpan.FromHours(1),
            },
            AbortToken
        );

        clock.Advance(TimeSpan.FromMinutes(5));
        await _RunAsync(provider, async unit =>
        {
            var refreshed = await unit.Sessions.RefreshAsync(
                new SessionRefreshRequest
                {
                    RefreshToken = issued.RefreshToken,
                    CustomIdleLifetime = TimeSpan.FromMinutes(10),
                },
                cancellationToken: AbortToken
            );
            refreshed.Succeeded.Should().BeTrue();
        });

        // Past the rotated idle deadline, the committed unit no longer keeps the session live.
        clock.Advance(TimeSpan.FromMinutes(11));
        (
            await sessions.RevokeAllForSubjectAsync(
                "committed-rotation-user",
                reason: SessionRevocationReason.AdminRevoked,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeEmpty();
        (await sessions.GetAsync(issued.Session.SessionId, AbortToken))!.RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task should_revoke_logout_and_impersonated_child_whose_uncommitted_rotation_crosses_idle_deadline()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        await using var provider = _CreateProvider(services =>
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock))
        );
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        // 1. RevokeByRefreshTokenAsync while an uncommitted refresh of the same session crosses the idle deadline.
        var user = await sessions.IssueAsync(
            _MakeSession("logout-race-user") with
            {
                CustomIdleLifetime = TimeSpan.FromMinutes(10),
                CustomAbsoluteLifetime = TimeSpan.FromHours(1),
            },
            AbortToken
        );
        clock.Advance(TimeSpan.FromMinutes(9));
        await using (var unit = await factory.BeginAsync(AbortToken))
        {
            (
                await unit.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = user.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();

            clock.Advance(TimeSpan.FromMinutes(2));
            var loggedOut = await sessions.RevokeByRefreshTokenAsync(
                user.RefreshToken,
                SessionRevocationReason.UserSignOut,
                cancellationToken: AbortToken
            );
            loggedOut.Should().NotBeNull();
            loggedOut!.SessionId.Should().Be(user.Session.SessionId);

            await unit.CompleteAsync(AbortToken);
        }

        (await sessions.IsActiveAsync(user.Session.SessionId, AbortToken)).Should().BeFalse();

        // 2. Bulk revoke of an impersonated target while the parent admin's uncommitted refresh crosses the idle deadline.
        var admin = await sessions.IssueAsync(
            _MakeSession("parent-race-admin") with
            {
                CustomIdleLifetime = TimeSpan.FromMinutes(10),
                CustomAbsoluteLifetime = TimeSpan.FromHours(1),
            },
            AbortToken
        );
        var imp = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = admin.Session.SessionId,
                    TargetSubject = new VerifiedSubject { SubjectId = "child-race-target", Proofs = [] },
                    Reason = "Support",
                    Duration = TimeSpan.FromMinutes(30),
                },
                AbortToken
            )
        ).Session!;

        clock.Advance(TimeSpan.FromMinutes(9));
        await using (var unit = await factory.BeginAsync(AbortToken))
        {
            (
                await unit.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = admin.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();

            clock.Advance(TimeSpan.FromMinutes(2));
            (
                await sessions.RevokeAllForSubjectAsync(
                    "child-race-target",
                    reason: SessionRevocationReason.AdminRevoked,
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .ContainSingle()
                .Which.SessionId.Should()
                .Be(imp.Session.SessionId);

            await unit.CompleteAsync(AbortToken);
        }

        (await sessions.IsActiveAsync(imp.Session.SessionId, AbortToken)).Should().BeFalse();
        (await sessions.IsActiveAsync(admin.Session.SessionId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_rebase_staged_rows_before_judging_expiry_in_enlisted_bulk_revoke()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        await using var provider = _CreateProvider(services =>
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock))
        );
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        var issued = await sessions.IssueAsync(
            _MakeSession("rebase-bulk-user") with
            {
                CustomIdleLifetime = TimeSpan.FromMinutes(10),
                CustomAbsoluteLifetime = TimeSpan.FromHours(1),
            },
            AbortToken
        );
        var sessionId = issued.Session.SessionId;

        await using var unit = await factory.BeginAsync(AbortToken);
        // Stage a scope update so the session enters this unit's staged copy with the original idle deadline.
        (
            await unit.Sessions.UpdateScopeAsync(
                new SessionScopeUpdateRequest
                {
                    SessionId = sessionId,
                    MetadataUpdates = new Dictionary<string, string>(StringComparer.Ordinal) { ["k"] = "v" },
                },
                AbortToken
            )
        )
            .Should()
            .NotBeNull();

        // Another caller refreshes the session and time passes the original idle deadline.
        clock.Advance(TimeSpan.FromMinutes(5));
        (await sessions.RefreshAsync(new SessionRefreshRequest { RefreshToken = issued.RefreshToken }, AbortToken))
            .Succeeded.Should()
            .BeTrue();
        clock.Advance(TimeSpan.FromMinutes(7));

        // Enlisted bulk revoke must rebase against committed rows, see the refreshed idle deadline, and revoke it.
        var revoked = await unit.Sessions.RevokeAllForSubjectAsync(
            "rebase-bulk-user",
            reason: SessionRevocationReason.AdminRevoked,
            cancellationToken: AbortToken
        );
        revoked.Should().ContainSingle().Which.SessionId.Should().Be(sessionId);

        await unit.CompleteAsync(AbortToken);
        (await sessions.IsActiveAsync(sessionId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_self_deadlock_when_early_unit_callbacks_or_hooks_revoke_pending_rotations()
    {
        // 1. OnFailed registered before RefreshAsync -> rollback must not hang.
        await using (var provider = _CreateProvider())
        await using (var scope = provider.CreateAsyncScope())
        {
            var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
            var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
            var issued = await sessions.IssueAsync(_MakeSession("cb-failed-user"), AbortToken);
            IReadOnlyList<SessionRecord>? callbackRevoked = null;

            await using var unit = await factory.BeginAsync(AbortToken);
            unit.OnFailed(async _ =>
            {
                callbackRevoked = await sessions.RevokeAllForSubjectAsync(
                    "cb-failed-user",
                    reason: SessionRevocationReason.AdminRevoked,
                    cancellationToken: AbortToken
                );
            });
            (
                await unit.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();

            await unit.RollbackAsync();

            callbackRevoked.Should().ContainSingle().Which.SessionId.Should().Be(issued.Session.SessionId);
            (await sessions.IsActiveAsync(issued.Session.SessionId, AbortToken)).Should().BeFalse();
        }

        // 2. OnCompleted registered before RefreshAsync -> commit settles staged writes and revokes without hanging.
        await using (var provider = _CreateProvider())
        await using (var scope = provider.CreateAsyncScope())
        {
            var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
            var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
            var issued = await sessions.IssueAsync(_MakeSession("cb-completed-user"), AbortToken);
            IReadOnlyList<SessionRecord>? callbackRevoked = null;

            await using var unit = await factory.BeginAsync(AbortToken);
            unit.OnCompleted(async () =>
            {
                callbackRevoked = await sessions.RevokeAllForSubjectAsync(
                    "cb-completed-user",
                    reason: SessionRevocationReason.AdminRevoked,
                    cancellationToken: AbortToken
                );
            });
            (
                await unit.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();

            await unit.CompleteAsync(AbortToken);

            callbackRevoked.Should().ContainSingle().Which.SessionId.Should().Be(issued.Session.SessionId);
            (await sessions.IsActiveAsync(issued.Session.SessionId, AbortToken)).Should().BeFalse();
        }

        // 3. OnIssuedAsync hook revoking other sessions when one unit issues a session and refreshes another.
        IServiceProvider? hookProvider = null;
        await using (
            var provider = _CreateProvider(services =>
                services.AddSingleton<ISessionLifecycleHook>(
                    new DelegateIssuedHook(
                        async (session, ct) =>
                        {
                            await using var hookScope = hookProvider!.CreateAsyncScope();
                            var mgr = hookScope.ServiceProvider.GetRequiredService<ISessionManager>();
                            await mgr.RevokeAllForSubjectAsync(
                                session.SubjectId,
                                reason: SessionRevocationReason.AdminRevoked,
                                exceptSessionId: session.SessionId,
                                cancellationToken: ct
                            );
                        }
                    )
                )
            )
        )
        {
            hookProvider = provider;
            await using var scope = provider.CreateAsyncScope();
            var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
            var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

            var first = await sessions.IssueAsync(_MakeSession("hook-cb-user"), AbortToken);
            UnitOfWorkSessionIssued second = null!;

            await factory.RunAsync(
                async (unit, ct) =>
                {
                    second = await unit.Sessions.IssueAsync(_MakeSession("hook-cb-user"), ct);
                    var refreshed = await unit.Sessions.RefreshAsync(
                        new SessionRefreshRequest { RefreshToken = first.RefreshToken },
                        cancellationToken: ct
                    );
                    refreshed.Succeeded.Should().BeTrue();
                },
                AbortToken
            );

            (await sessions.IsActiveAsync(first.Session.SessionId, AbortToken)).Should().BeFalse();
            (await sessions.IsActiveAsync(second.Session.SessionId, AbortToken)).Should().BeTrue();
        }
    }

    [Fact]
    public async Task should_let_an_early_completion_callback_refresh_the_session_its_unit_rotated()
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var issued = await sessions.IssueAsync(_MakeSession("cb-refresh-user"), AbortToken);
        string? rotatedToken = null;
        SessionRefreshResult? callbackRefresh = null;

        await using var unit = await factory.BeginAsync(AbortToken);

        // Registered before the unit's refresh joins the store, so it runs ahead of anything the store registers.
        unit.OnCompleted(async () =>
            callbackRefresh = await sessions.RefreshAsync(
                new SessionRefreshRequest { RefreshToken = rotatedToken! },
                cancellationToken: AbortToken
            )
        );
        var refreshed = await unit.Sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            cancellationToken: AbortToken
        );
        refreshed.Succeeded.Should().BeTrue();
        rotatedToken = refreshed.RefreshToken;

        await unit.CompleteAsync(AbortToken).Bounded();

        callbackRefresh.Should().NotBeNull();
        callbackRefresh!.Succeeded.Should().BeTrue("the unit's commit applied the rotation before its callbacks ran");
        callbackRefresh.Session!.SessionId.Should().Be(issued.Session.SessionId);
        (await sessions.IsActiveAsync(issued.Session.SessionId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_not_wait_when_revocations_race_uncommitted_rotations_in_other_units()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        // 1. Two devices each refresh their own session, the committed idle deadline passes, then each revokes the other.
        await using (
            var provider = _CreateProvider(services =>
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock))
            )
        )
        await using (var scope = provider.CreateAsyncScope())
        {
            var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
            var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
            var lifetime = _MakeSession("two-device-user") with
            {
                CustomIdleLifetime = TimeSpan.FromMinutes(10),
                CustomAbsoluteLifetime = TimeSpan.FromHours(1),
            };
            var s1 = await sessions.IssueAsync(lifetime, AbortToken);
            var s2 = await sessions.IssueAsync(lifetime, AbortToken);

            clock.Advance(TimeSpan.FromMinutes(9));
            await using var unitA = await factory.BeginAsync(AbortToken);
            await using var unitB = await factory.BeginAsync(AbortToken);
            (
                await unitA.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = s1.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();
            (
                await unitB.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = s2.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();
            clock.Advance(TimeSpan.FromMinutes(2));

            var revokedByA = await unitA.Sessions.RevokeAllForSubjectAsync(
                "two-device-user",
                reason: SessionRevocationReason.UserSignOut,
                exceptSessionId: s1.Session.SessionId,
                cancellationToken: AbortToken
            );
            var revokedByB = await unitB.Sessions.RevokeAllForSubjectAsync(
                "two-device-user",
                reason: SessionRevocationReason.UserSignOut,
                exceptSessionId: s2.Session.SessionId,
                cancellationToken: AbortToken
            );
            revokedByA.Should().ContainSingle().Which.SessionId.Should().Be(s2.Session.SessionId);
            revokedByB.Should().ContainSingle().Which.SessionId.Should().Be(s1.Session.SessionId);

            await unitA.CompleteAsync(AbortToken);
            await unitB.CompleteAsync(AbortToken);
            (await sessions.IsActiveAsync(s1.Session.SessionId, AbortToken)).Should().BeFalse();
            (await sessions.IsActiveAsync(s2.Session.SessionId, AbortToken)).Should().BeFalse();
        }

        // 2. Unit A holds X's rotation and waits on Y's, held by unit B, which then signs X out.
        await using (var provider = _CreateProvider())
        await using (var scope = provider.CreateAsyncScope())
        {
            var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
            var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
            var x = await sessions.IssueAsync(_MakeSession("lock-and-logout-user"), AbortToken);
            var y = await sessions.IssueAsync(_MakeSession("lock-and-logout-user"), AbortToken);

            await using var unitA = await factory.BeginAsync(AbortToken);
            await using var unitB = await factory.BeginAsync(AbortToken);
            (
                await unitA.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = x.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();
            (
                await unitB.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = y.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();

            var rotateAy = unitA.Sessions.RefreshAsync(
                new SessionRefreshRequest { RefreshToken = y.RefreshToken },
                cancellationToken: AbortToken
            );
            rotateAy.IsCompleted.Should().BeFalse();

            (
                await unitB.Sessions.RevokeByRefreshTokenAsync(
                    x.RefreshToken,
                    SessionRevocationReason.UserSignOut,
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .NotBeNull();
            await unitB.CompleteAsync(AbortToken);

            _ = await rotateAy;
            await unitA.CompleteAsync(AbortToken);
            (await sessions.IsActiveAsync(x.Session.SessionId, AbortToken)).Should().BeFalse();
        }

        // 3. A completed unit's early callback signs out other devices while another unit has a refresh in flight.
        await using (var provider = _CreateProvider())
        await using (var scope = provider.CreateAsyncScope())
        {
            var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
            var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
            var x = await sessions.IssueAsync(_MakeSession("callback-race-user"), AbortToken);
            var y = await sessions.IssueAsync(_MakeSession("callback-race-user"), AbortToken);
            IReadOnlyList<SessionRecord>? callbackRevoked = null;

            await using var unitA = await factory.BeginAsync(AbortToken);
            await using var unitB = await factory.BeginAsync(AbortToken);
            unitA.OnCompleted(async () =>
            {
                callbackRevoked = await sessions.RevokeAllForSubjectAsync(
                    "callback-race-user",
                    reason: SessionRevocationReason.UserSignOut,
                    exceptSessionId: x.Session.SessionId,
                    cancellationToken: AbortToken
                );
            });
            (
                await unitA.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = x.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();
            (
                await unitB.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = y.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();

            await unitA.CompleteAsync(AbortToken);
            callbackRevoked.Should().ContainSingle().Which.SessionId.Should().Be(y.Session.SessionId);

            await unitB.CompleteAsync(AbortToken);
            (await sessions.IsActiveAsync(x.Session.SessionId, AbortToken)).Should().BeTrue();
            (await sessions.IsActiveAsync(y.Session.SessionId, AbortToken)).Should().BeFalse();
        }
    }

    [Fact]
    public async Task should_revoke_impersonated_child_from_early_completion_callback_of_unit_that_issued_and_refreshed()
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        var admin = await sessions.IssueAsync(_MakeSession("callback-admin"), AbortToken);
        var child = await impersonation.StartAsync(
            new ImpersonationStartRequest
            {
                ImpersonatorSessionId = admin.Session.SessionId,
                TargetSubject = new VerifiedSubject { SubjectId = "callback-child-target", Proofs = [] },
                Reason = "Support",
                Duration = TimeSpan.FromMinutes(30),
                AllowRefresh = true,
            },
            AbortToken
        );
        IReadOnlyList<SessionRecord>? callbackRevoked = null;

        await using (var unit = await factory.BeginAsync(AbortToken))
        {
            unit.OnCompleted(async () =>
            {
                callbackRevoked = await sessions.RevokeAllForSubjectAsync(
                    "callback-admin",
                    reason: SessionRevocationReason.AdminRevoked,
                    cancellationToken: AbortToken
                );
            });
            _ = await unit.Sessions.IssueAsync(_MakeSession("callback-other-user"), AbortToken);
            (
                await unit.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = child.Session!.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();

            await unit.CompleteAsync(AbortToken);
        }

        callbackRevoked
            .Should()
            .Contain(s => s.SessionId == admin.Session.SessionId)
            .And.Contain(s => s.SessionId == child.Session!.Session.SessionId);
        (await sessions.IsActiveAsync(admin.Session.SessionId, AbortToken)).Should().BeFalse();
        (await sessions.IsActiveAsync(child.Session!.Session.SessionId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_revoke_session_rotated_by_another_writer_before_enlisted_bulk_revoke_commits()
    {
        await using var provider = _CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        var issued = await sessions.IssueAsync(_MakeSession("concurrent-write-user"), AbortToken);
        var sessionId = issued.Session.SessionId;

        await using var unit = await factory.BeginAsync(AbortToken);
        var revoked = await unit.Sessions.RevokeAllForSubjectAsync(
            "concurrent-write-user",
            reason: SessionRevocationReason.AdminRevoked,
            revocationDetail: "locked",
            cancellationToken: AbortToken
        );
        revoked.Should().ContainSingle().Which.SessionId.Should().Be(sessionId);

        // Another writer rotates the session before this unit commits.
        var rotated = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        rotated.Succeeded.Should().BeTrue();

        await unit.CompleteAsync(AbortToken);

        (await sessions.IsActiveAsync(sessionId, AbortToken)).Should().BeFalse();
        var stored = await sessions.GetAsync(sessionId, AbortToken);
        stored!.IsRevoked.Should().BeTrue();
        stored.Generation.Should().Be(2);
        stored.RevocationReason.Should().Be(SessionRevocationReason.AdminRevoked);
        stored.RevocationDetail.Should().Be("locked");
    }

    [Fact]
    public async Task should_isolate_throwing_lifecycle_hook_during_bulk_revocation()
    {
        var secondHookEvents = new List<(Guid SessionId, SessionRevocationReason Reason, string? Detail)>();
        var firstHookCalls = 0;

        await using var provider = _CreateProvider(services =>
        {
            services.AddSingleton<ISessionLifecycleHook>(
                new DelegateLifecycleHook(
                    (sessionId, _, _) =>
                    {
                        firstHookCalls++;
                        if (firstHookCalls == 1)
                        {
                            throw new InvalidOperationException("first hook boom");
                        }

                        return Task.CompletedTask;
                    }
                )
            );
            services.AddSingleton<ISessionLifecycleHook>(
                new DelegateLifecycleHook(
                    (sessionId, reason, detail) =>
                    {
                        secondHookEvents.Add((sessionId, reason, detail));
                        return Task.CompletedTask;
                    }
                )
            );
        });

        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var s1 = await sessions.IssueAsync(_MakeSession("hook-isolation-user"), AbortToken);
        var s2 = await sessions.IssueAsync(_MakeSession("hook-isolation-user"), AbortToken);

        var revoked = await sessions.RevokeAllForSubjectAsync(
            "hook-isolation-user",
            reason: SessionRevocationReason.SecurityStampChanged,
            revocationDetail: "password_reset",
            cancellationToken: AbortToken
        );

        revoked.Select(static s => s.SessionId).Should().BeEquivalentTo([s1.Session.SessionId, s2.Session.SessionId]);
        firstHookCalls.Should().Be(2);
        secondHookEvents
            .Should()
            .BeEquivalentTo([
                (s1.Session.SessionId, SessionRevocationReason.SecurityStampChanged, (string?)"password_reset"),
                (s2.Session.SessionId, SessionRevocationReason.SecurityStampChanged, (string?)"password_reset"),
            ]);
    }

    private sealed class DelegateLifecycleHook(Func<Guid, SessionRevocationReason, string?, Task> onRevoked)
        : ISessionLifecycleHook
    {
        public Task OnRevokedAsync(
            Guid sessionId,
            SessionRevocationReason reason,
            string? detail,
            CancellationToken cancellationToken
        ) => onRevoked(sessionId, reason, detail);
    }

    private sealed class DelegateIssuedHook(Func<SessionRecord, CancellationToken, Task> onIssued)
        : ISessionLifecycleHook
    {
        public Task OnIssuedAsync(SessionRecord session, CancellationToken cancellationToken) =>
            onIssued(session, cancellationToken);
    }

    private Task _RunAsync(IServiceProvider provider, Func<IUnitOfWork, Task> operation) =>
        provider.GetRequiredService<IUnitOfWorkFactory>().RunAsync((unit, _) => operation(unit), AbortToken);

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
