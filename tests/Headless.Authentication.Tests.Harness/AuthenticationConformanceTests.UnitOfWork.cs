// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Authentication;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

// Relational engines hold row locks until the unit ends, so these tests read what a unit wrote only after it ended.
public abstract partial class AuthenticationConformanceTests<TFixture>
{
    [Fact]
    public async Task should_issue_a_challenge_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var existing = await challenges.IssueAsync(_MakeOtp("alice@example.com"), AbortToken);
        var request = _MakeOtp("alice@example.com") with { InvalidateExistingForTarget = true };

        ChallengeIssued rolledBack = null!;
        await _RunAsync(host, async unit =>
        {
            rolledBack = await unit.Challenges.IssueAsync(request, AbortToken);
            await unit.RollbackAsync();
        });

        (await store.GetAsync(rolledBack.ChallengeId, AbortToken)).Should().BeNull();
        (await store.GetAsync(existing.ChallengeId, AbortToken))!.RevokedAt.Should().BeNull();

        ChallengeIssued committed = null!;
        await _RunAsync(host, async unit =>
        {
            committed = await unit.Challenges.IssueAsync(request, AbortToken);
        });

        (await store.GetAsync(existing.ChallengeId, AbortToken))!.RevokedAt.Should().NotBeNull();
        (await _VerifyAsync(challenges, committed.ChallengeId, committed.Secret)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_roll_back_a_unit_that_is_disposed_without_completing()
    {
        await using var host = await CreateHostAsync();
        var store = host.Services.GetRequiredService<IChallengeStore>();

        ChallengeIssued issued;
        await using (var scope = await _BeginAsync(host))
        {
            issued = await scope.Unit.Challenges.IssueAsync(_MakeOtp("abandoned@example.com"), AbortToken);
        }

        (await store.GetAsync(issued.ChallengeId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_revoke_challenges_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var byTarget = await challenges.IssueAsync(_MakeOtp("target@example.com"), AbortToken);
        var bySubject = await challenges.IssueAsync(
            _MakeOtp("other@example.com") with
            {
                SubjectId = "subject-1",
            },
            AbortToken
        );

        await _RunAsync(host, async unit =>
        {
            (await _RevokeBothAsync(unit)).Should().Be((1, 1));
            await unit.RollbackAsync();
        });

        (await store.GetAsync(byTarget.ChallengeId, AbortToken))!.RevokedAt.Should().BeNull();
        (await store.GetAsync(bySubject.ChallengeId, AbortToken))!.RevokedAt.Should().BeNull();

        await _RunAsync(host, async unit =>
        {
            (await _RevokeBothAsync(unit)).Should().Be((1, 1));

            // The unit sees its own revocations, so a repeat finds nothing left to revoke.
            (await _RevokeBothAsync(unit)).Should().Be((0, 0));
        });

        (await store.GetAsync(byTarget.ChallengeId, AbortToken))!.RevokedAt.Should().NotBeNull();
        (await store.GetAsync(bySubject.ChallengeId, AbortToken))!.RevokedAt.Should().NotBeNull();

        static async Task<(int ByTarget, int BySubject)> _RevokeBothAsync(IUnitOfWork unit) =>
            (
                await unit.Challenges.RevokeByTargetAsync(
                    ChallengePurpose.SignInOtp,
                    "target@example.com",
                    cancellationToken: AbortToken
                ),
                await unit.Challenges.RevokeBySubjectAsync(
                    ChallengePurpose.SignInOtp,
                    "subject-1",
                    cancellationToken: AbortToken
                )
            );
    }

    [Fact]
    public async Task should_keep_a_failed_attempt_counted_when_the_callers_unit_rolls_back()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();
        var issued = await challenges.IssueAsync(_MakeOtp("attempts@example.com"), AbortToken);
        var wrongCode = string.Equals(issued.Secret, "000000", StringComparison.Ordinal) ? "111111" : "000000";

        await _RunAsync(host, async unit =>
        {
            await unit.Challenges.IssueAsync(_MakeOtp("unrelated@example.com"), AbortToken);
            var failed = await _VerifyAsync(challenges, issued.ChallengeId, wrongCode);
            failed.FailureReason.Should().Be(ChallengeVerifyFailureReason.InvalidSecret);
            await unit.RollbackAsync();
        });

        (await store.GetAsync(issued.ChallengeId, AbortToken))!.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task should_keep_a_reuse_revocation_when_the_callers_unit_rolls_back()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "reuse-user"), AbortToken);
        var refresh = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };
        (await sessions.RefreshAsync(refresh, AbortToken)).Succeeded.Should().BeTrue();
        await host.AdvanceAsync(TimeSpan.FromMinutes(1), AbortToken);

        await _RunAsync(host, async unit =>
        {
            await unit.Sessions.IssueAsync(_MakeSession(host, "unrelated-user"), AbortToken);
            var replayed = await sessions.RefreshAsync(refresh, AbortToken);
            replayed.FailureReason.Should().Be(SessionRefreshFailureReason.TokenReuseDetected);
            await unit.RollbackAsync();
        });

        (await sessions.IsActiveAsync(issued.Session.SessionId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_issue_a_session_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var tokens = services.ServiceProvider.GetRequiredService<IAccessTokenIssuer>();
        var request = _MakeSession(host, "new-user");

        UnitOfWorkSessionIssued rolledBack = null!;
        await _RunAsync(host, async unit =>
        {
            rolledBack = await unit.Sessions.IssueAsync(request, AbortToken);
            await unit.RollbackAsync();
        });

        (await sessions.GetAsync(rolledBack.Session.SessionId, AbortToken)).Should().BeNull();
        var refused = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = rolledBack.RefreshToken },
            AbortToken
        );
        refused.Succeeded.Should().BeFalse();

        UnitOfWorkSessionIssued committed = null!;
        await _RunAsync(host, async unit =>
        {
            committed = await unit.Sessions.IssueAsync(request, AbortToken);
        });

        var accessToken = await tokens.IssueAsync(
            new AccessTokenIssueRequest
            {
                Session = committed.Session,
                Subject = request.Subject,
                Realm = committed.Session.Realm,
            },
            AbortToken
        );
        accessToken.Should().NotBeNull();
        var refreshed = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = committed.RefreshToken },
            AbortToken
        );
        refreshed.Succeeded.Should().BeTrue();
        refreshed.Session!.SessionId.Should().Be(committed.Session.SessionId);
    }

    [Fact]
    public async Task should_refresh_a_session_only_when_the_unit_commits()
    {
        var log = new HookLog();
        await using var host = await _CreateRefreshHostAsync(log);
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "refresh-user"), AbortToken);
        var sessionId = issued.Session.SessionId;
        var request = new SessionRefreshRequest
        {
            RefreshToken = issued.RefreshToken,
            MetadataUpdates = new Dictionary<string, string>(StringComparer.Ordinal) { ["store"] = "7" },
        };
        log.Entries.Clear();

        await _RunAsync(host, async unit =>
        {
            var rolledBack = await unit.Sessions.RefreshAsync(request, _LogGuard(log), AbortToken);
            rolledBack.Succeeded.Should().BeTrue();
            rolledBack.Session!.Generation.Should().Be(2);
            await unit.RollbackAsync();
        });

        (await sessions.GetAsync(sessionId, AbortToken))!.Generation.Should().Be(1);
        log.Entries.Should().Equal($"validator {sessionId}", $"guard {sessionId}");
        log.Entries.Clear();

        UnitOfWorkSessionRefreshResult refreshed = null!;
        await _RunAsync(host, async unit =>
        {
            refreshed = await unit.Sessions.RefreshAsync(request, _LogGuard(log), AbortToken);
            log.Entries.Should().Equal($"validator {sessionId}", $"guard {sessionId}");
        });

        refreshed.Succeeded.Should().BeTrue();
        refreshed.ReusedWithinGrace.Should().BeFalse();
        refreshed.FailureReason.Should().BeNull();
        log.Entries.Should().Equal($"validator {sessionId}", $"guard {sessionId}", $"rotated {sessionId}");
        var stored = await sessions.GetAsync(sessionId, AbortToken);
        stored!.Generation.Should().Be(2);
        stored.Metadata.Should().ContainKey("store").WhoseValue.Should().Be("7");
        var next = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = refreshed.RefreshToken! },
            AbortToken
        );
        next.Succeeded.Should().BeTrue();
        next.Session!.Generation.Should().Be(3);
    }

    [Fact]
    public async Task should_keep_the_refresh_token_usable_when_the_guard_refuses()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "guarded-user"), AbortToken);
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };

        await _RunAsync(host, async unit =>
        {
            var refused = await unit.Sessions.RefreshAsync(
                request,
                static (_, _) => Task.FromResult(SessionRefreshValidationResult.Reject("suspended")),
                AbortToken
            );
            refused.Succeeded.Should().BeFalse();
            refused.FailureReason.Should().Be(SessionRefreshFailureReason.ValidationRejected);
            refused.RejectionDetail.Should().Be("suspended");
            refused.RefreshToken.Should().BeNull();
            refused.Session!.SubjectId.Should().Be("guarded-user");
        });

        var allowed = await sessions.RefreshAsync(request, AbortToken);
        allowed.Succeeded.Should().BeTrue();
        allowed.ReusedWithinGrace.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task should_revoke_for_a_refusal_whatever_the_unit_does(bool byGuard, bool commit)
    {
        var log = new HookLog { RevokeOnRefusal = true };
        await using var host = await _CreateRefreshHostAsync(log);
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "banned-user"), AbortToken);
        var sessionId = issued.Session.SessionId;
        log.Entries.Clear();
        log.Refuse = !byGuard;

        await _RunAsync(host, async unit =>
        {
            await _RefuseRefreshAsync(unit, issued.RefreshToken);
            log.Entries.Should().Equal($"validator {sessionId}");

            if (!commit)
            {
                await unit.RollbackAsync();
            }
        });

        var stored = await sessions.GetAsync(sessionId, AbortToken);
        stored!.RevocationReason.Should().Be(SessionRevocationReason.AdminRevoked);
        stored.RevocationDetail.Should().Be("banned");
        log.Entries.Should().Equal($"validator {sessionId}", $"revoked {sessionId}");
    }

    [Fact]
    public async Task should_report_a_refusals_revocation_once_when_the_commit_lands_but_its_outcome_is_unknown()
    {
        var log = new HookLog();
        await using var host = await _CreateRefreshHostAsync(log);
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "in-doubt-banned"), AbortToken);
        var sessionId = issued.Session.SessionId;
        log.Entries.Clear();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();

        // The observed unit only supplies the provider's transaction; the unit under test owns it.
        await using (var source = await Fixture.EnlistObservedUnitAsync(factory, AbortToken))
        {
            IUnitOfWorkResource resource = source.Unit.Resource is IRelationalUnitOfWorkResource relational
                ? new InDoubtRelationalResource(relational)
                : new InDoubtResource();
            await using var unit = factory.Enlist(resource);
            await _RefuseRefreshAsync(unit, issued.RefreshToken);

            var complete = () => unit.CompleteAsync(AbortToken).AsTask();
            await complete.Should().ThrowAsync<UnitOfWorkInDoubtException>();
        }

        var stored = await sessions.GetAsync(sessionId, AbortToken);
        stored!.RevocationReason.Should().Be(SessionRevocationReason.AdminRevoked);
        log.Entries.Should().Equal($"validator {sessionId}", $"revoked {sessionId}");
    }

    private static async Task _RefuseRefreshAsync(IUnitOfWork unit, string refreshToken)
    {
        var refused = await unit.Sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = refreshToken },
            static (_, _) => Task.FromResult(_Banned),
            AbortToken
        );
        refused.FailureReason.Should().Be(SessionRefreshFailureReason.ValidationRejected);
    }

    private static SessionRefreshValidationResult _Banned =>
        SessionRefreshValidationResult.Reject("banned", revokeSession: true, SessionRevocationReason.AdminRevoked);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_revoke_on_an_enlisted_replay_whatever_the_unit_does(bool commit)
    {
        var log = new HookLog();
        await using var host = await _CreateRefreshHostAsync(log);
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "replay-user"), AbortToken);
        var sessionId = issued.Session.SessionId;
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };
        (await sessions.RefreshAsync(request, AbortToken)).Succeeded.Should().BeTrue();
        await host.AdvanceAsync(TimeSpan.FromMinutes(1), AbortToken);
        log.Entries.Clear();

        await _RunAsync(host, async unit =>
        {
            var replayed = await unit.Sessions.RefreshAsync(request, _LogGuard(log), AbortToken);
            replayed.FailureReason.Should().Be(SessionRefreshFailureReason.TokenReuseDetected);
            replayed.Session!.SessionId.Should().Be(sessionId);

            // Neither the validator nor the guard ran, so neither could hide the replay behind its own refusal.
            log.Entries.Should().BeEmpty();

            if (!commit)
            {
                await unit.RollbackAsync();
            }
        });

        var stored = await sessions.GetAsync(sessionId, AbortToken);
        stored!.RevocationReason.Should().Be(SessionRevocationReason.TokenReuse);
        log.Entries.Should().Equal($"reuse {sessionId}");
    }

    [Fact]
    public async Task should_report_a_replay_once_when_the_commit_lands_but_its_outcome_is_unknown()
    {
        var log = new HookLog();
        await using var host = await _CreateRefreshHostAsync(log);
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "in-doubt-user"), AbortToken);
        var sessionId = issued.Session.SessionId;
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };
        (await sessions.RefreshAsync(request, AbortToken)).Succeeded.Should().BeTrue();
        await host.AdvanceAsync(TimeSpan.FromMinutes(1), AbortToken);
        log.Entries.Clear();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();

        // The observed unit only supplies the provider's transaction; the unit under test owns it.
        await using (var source = await Fixture.EnlistObservedUnitAsync(factory, AbortToken))
        {
            IUnitOfWorkResource resource = source.Unit.Resource is IRelationalUnitOfWorkResource relational
                ? new InDoubtRelationalResource(relational)
                : new InDoubtResource();
            await using var unit = factory.Enlist(resource);
            (await unit.Sessions.RefreshAsync(request, cancellationToken: AbortToken))
                .FailureReason.Should()
                .Be(SessionRefreshFailureReason.TokenReuseDetected);

            var complete = () => unit.CompleteAsync(AbortToken).AsTask();
            await complete.Should().ThrowAsync<UnitOfWorkInDoubtException>();
        }

        var stored = await sessions.GetAsync(sessionId, AbortToken);
        stored!.RevocationReason.Should().Be(SessionRevocationReason.TokenReuse);
        log.Entries.Should().Equal($"reuse {sessionId}");
    }

    [Fact]
    public async Task should_not_revoke_when_the_rotation_behind_a_replay_rolls_back_too()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "same-unit-user"), AbortToken);
        var request = new SessionRefreshRequest
        {
            RefreshToken = issued.RefreshToken,
            CustomGraceWindow = TimeSpan.Zero,
        };

        await _RunAsync(host, async unit =>
        {
            (await unit.Sessions.RefreshAsync(request, cancellationToken: AbortToken)).Succeeded.Should().BeTrue();
            (await unit.Sessions.RefreshAsync(request, cancellationToken: AbortToken))
                .FailureReason.Should()
                .Be(SessionRefreshFailureReason.TokenReuseDetected);
            await unit.RollbackAsync();
        });

        (await sessions.IsActiveAsync(issued.Session.SessionId, AbortToken)).Should().BeTrue();
        (await sessions.RefreshAsync(request, AbortToken)).Session!.Generation.Should().Be(2);
    }

    [Fact]
    public async Task should_rotate_one_refresh_token_once_across_two_open_units()
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.GraceWindow = TimeSpan.FromMinutes(5);
            s.GracePolicy = SessionGracePolicy.Conflict;
        });
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "race-user"), AbortToken);
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };

        await using var first = await _BeginAsync(host);
        await using var second = await _BeginAsync(host);
        (await first.Unit.Sessions.RefreshAsync(request, cancellationToken: AbortToken)).Succeeded.Should().BeTrue();

        var racing = second.Unit.Sessions.RefreshAsync(request, cancellationToken: AbortToken);
        racing.IsCompleted.Should().BeFalse();
        await first.CommitAsync(AbortToken);
        var loser = await racing;
        await second.CommitAsync(AbortToken);

        loser.FailureReason.Should().Be(SessionRefreshFailureReason.ConcurrentRefreshConflict);
        (await sessions.GetAsync(issued.Session.SessionId, AbortToken))!.Generation.Should().Be(2);
    }

    [Fact]
    public async Task should_not_revoke_on_rollback_when_the_token_is_within_grace_of_the_committed_session()
    {
        var log = new HookLog();
        await using var host = await CreateHostAsync(
            configureSessions: s => s.GraceWindow = TimeSpan.FromMinutes(5),
            configureServices: services => services.AddSingleton(log)
        );
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "grace-user"), AbortToken);
        var oldToken = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };
        var current = await sessions.RefreshAsync(oldToken, AbortToken);

        await _RunAsync(host, async unit =>
        {
            var rotated = await unit.Sessions.RefreshAsync(
                new SessionRefreshRequest { RefreshToken = current.RefreshToken! },
                cancellationToken: AbortToken
            );
            rotated.Succeeded.Should().BeTrue();

            // Two generations old only because of the rotation this unit is about to roll back.
            (await unit.Sessions.RefreshAsync(oldToken, cancellationToken: AbortToken))
                .FailureReason.Should()
                .Be(SessionRefreshFailureReason.TokenReuseDetected);
            await unit.RollbackAsync();
        });

        (await sessions.IsActiveAsync(issued.Session.SessionId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_not_rotate_a_session_whose_scope_changed_after_the_guard_read_it()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "switching-user"), AbortToken);
        var sessionId = issued.Session.SessionId;
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };

        await _RunAsync(host, async unit =>
        {
            var refused = await unit.Sessions.RefreshAsync(
                request,
                async (_, ct) =>
                {
                    await sessions.UpdateScopeAsync(
                        new SessionScopeUpdateRequest
                        {
                            SessionId = sessionId,
                            UpdateAccountId = true,
                            AccountId = "other-account",
                        },
                        ct
                    );

                    return SessionRefreshValidationResult.Allow();
                },
                AbortToken
            );
            refused.FailureReason.Should().Be(SessionRefreshFailureReason.ConcurrentRefreshConflict);
            refused.RefreshToken.Should().BeNull();
        });

        (await sessions.GetAsync(sessionId, AbortToken))!.Generation.Should().Be(1);
        var retried = await sessions.RefreshAsync(request, AbortToken);
        retried.Succeeded.Should().BeTrue();
        retried.Session!.AccountId.Should().Be("other-account");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_run_the_guard_before_reissuing_a_token_within_grace(bool allow)
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.GraceWindow = TimeSpan.FromMinutes(5);
            s.GracePolicy = SessionGracePolicy.Reissue;
        });
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "reissue-user"), AbortToken);
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };
        (await sessions.RefreshAsync(request, AbortToken)).Succeeded.Should().BeTrue();

        UnitOfWorkSessionRefreshResult result = null!;
        await _RunAsync(host, async unit =>
        {
            result = await unit.Sessions.RefreshAsync(
                request,
                (_, _) =>
                    Task.FromResult(
                        allow
                            ? SessionRefreshValidationResult.Allow()
                            : SessionRefreshValidationResult.Reject("suspended")
                    ),
                AbortToken
            );
        });

        result.Succeeded.Should().Be(allow);
        result.ReusedWithinGrace.Should().Be(allow);
        result.FailureReason.Should().Be(allow ? null : SessionRefreshFailureReason.ValidationRejected);
    }

    [Fact]
    public async Task should_refuse_an_enlisted_refresh_like_the_manager_does()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "refused-user"), AbortToken);
        var revoked = await sessions.IssueAsync(_MakeSession(host, "ended-user"), AbortToken);
        await sessions.RevokeAsync(revoked.Session.SessionId, cancellationToken: AbortToken);
        var tampered = issued.RefreshToken.Replace(".1.", ".2.", StringComparison.Ordinal);
        var unknown = issued.RefreshToken.Replace(
            issued.Session.SessionId.ToString("N"),
            Guid.NewGuid().ToString("N"),
            StringComparison.Ordinal
        );

        await _RunAsync(host, async unit =>
        {
            (await _RefreshAsync("garbage")).Should().Be(SessionRefreshFailureReason.InvalidToken);
            (await _RefreshAsync(tampered)).Should().Be(SessionRefreshFailureReason.InvalidToken);
            (await _RefreshAsync(issued.RefreshToken, "admin")).Should().Be(SessionRefreshFailureReason.InvalidToken);
            (await _RefreshAsync(unknown)).Should().Be(SessionRefreshFailureReason.NotFound);
            (await _RefreshAsync(revoked.RefreshToken)).Should().Be(SessionRefreshFailureReason.Revoked);

            async Task<SessionRefreshFailureReason?> _RefreshAsync(string token, string? realm = null) =>
                (
                    await unit.Sessions.RefreshAsync(
                        new SessionRefreshRequest { RefreshToken = token, Realm = realm },
                        static (_, _) => throw new InvalidOperationException("The guard must not run."),
                        AbortToken
                    )
                ).FailureReason;

            await unit.RollbackAsync();
        });
    }

    [Fact]
    public async Task should_refuse_an_enlisted_rotation_the_locked_session_does_not_permit()
    {
        await using var host = await CreateHostAsync();
        var store = (IEnlistableSessionStore)host.Services.GetRequiredService<ISessionStore>();
        var fixedLifetime = await _CreateAsync(allowRefresh: false);
        var expired = await _CreateAsync(lifetime: TimeSpan.FromMinutes(1));
        var orphan = await _CreateAsync(
            impersonation: new SessionImpersonation
            {
                ImpersonatorSessionId = Guid.NewGuid(),
                ImpersonatorSubjectId = "admin-1",
                Reason = "support",
                ActorChain = new ActorClaim { SubjectId = "admin-1", SessionId = Guid.NewGuid() },
            }
        );
        await host.AdvanceAsync(TimeSpan.FromMinutes(2), AbortToken);

        await _RunAsync(host, async unit =>
        {
            (await _RotateAsync(unit, Guid.NewGuid())).Should().Be(SessionRefreshFailureReason.NotFound);
            (await _RotateAsync(unit, fixedLifetime)).Should().Be(SessionRefreshFailureReason.RefreshNotAllowed);
            (await _RotateAsync(unit, expired)).Should().Be(SessionRefreshFailureReason.AbsoluteExpired);
            (await _RotateAsync(unit, orphan)).Should().Be(SessionRefreshFailureReason.ParentSessionInactive);
        });

        (await store.GetAsync(orphan, AbortToken))!
            .Session.RevocationReason.Should()
            .Be(SessionRevocationReason.ParentSessionRevoked);
        (await store.GetAsync(expired, AbortToken))!.Session.Generation.Should().Be(1);

        async Task<Guid> _CreateAsync(
            bool allowRefresh = true,
            TimeSpan? lifetime = null,
            SessionImpersonation? impersonation = null
        )
        {
            var stored = await store.CreateAsync(
                new SessionStoreCreateRequest
                {
                    SessionId = Guid.NewGuid(),
                    SubjectId = "store-user",
                    LifetimeClass = SessionLifetimeClass.Standard,
                    AllowRefresh = allowRefresh,
                    SessionSalt = new byte[32],
                    KeyId = "v1",
                    IdleLifetime = lifetime ?? TimeSpan.FromHours(1),
                    AbsoluteLifetime = lifetime ?? TimeSpan.FromHours(1),
                    FactorProofs = [],
                    Impersonation = impersonation,
                },
                AbortToken
            );

            return stored.Session.SessionId;
        }

        async Task<SessionRefreshFailureReason?> _RotateAsync(IUnitOfWork unit, Guid sessionId)
        {
            var rotated = await store.RotateEnlistedAsync(
                unit,
                new SessionStoreRotateRequest
                {
                    SessionId = sessionId,
                    PresentedGeneration = 1,
                    IdleLifetime = TimeSpan.FromHours(1),
                    GraceWindow = TimeSpan.Zero,
                    GracePolicy = SessionGracePolicy.Conflict,
                },
                AbortToken
            );
            rotated.Succeeded.Should().BeFalse();

            return rotated.FailureReason;
        }
    }

    [Fact]
    public async Task should_change_factor_proofs_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var sessionId = (await sessions.IssueAsync(_MakeSession(host, "factor-user"), AbortToken)).Session.SessionId;
        var before = (await sessions.GetAsync(sessionId, AbortToken))!.FactorProofs.Select(p => p.Method).ToArray();
        var proof = new AuthenticationMethodProof
        {
            Method = AuthenticationMethodNames.Totp,
            AssuranceLevel = AssuranceLevel.Aal2,
            ProvedAt = host.TimeProvider.GetUtcNow(),
        };
        var stepUp = new SessionStepUpRequest { SessionId = sessionId, Proofs = [proof] };

        await _RunAsync(host, async unit =>
        {
            (await unit.Sessions.StepUpAsync(stepUp, AbortToken))!
                .FactorProofs.Should()
                .Contain(p => p.Method == AuthenticationMethodNames.Totp);
            await unit.RollbackAsync();
        });

        (await _MethodsAsync()).Should().Equal(before);

        await _RunAsync(host, async unit =>
        {
            (await unit.Sessions.StepUpAsync(stepUp with { Realm = "admin" }, AbortToken)).Should().BeNull();
            (await unit.Sessions.StepUpAsync(stepUp, AbortToken)).Should().NotBeNull();
        });

        (await _MethodsAsync()).Should().BeEquivalentTo([.. before, AuthenticationMethodNames.Totp]);

        await _RunAsync(host, async unit =>
        {
            (await unit.Sessions.ReplaceFactorProofsAsync(sessionId, [], AbortToken))!.FactorProofs.Should().BeEmpty();
            await unit.RollbackAsync();
        });

        (await _MethodsAsync()).Should().Contain(AuthenticationMethodNames.Totp);

        await _RunAsync(host, async unit =>
        {
            (await unit.Sessions.ReplaceFactorProofsAsync(Guid.NewGuid(), [proof], AbortToken)).Should().BeNull();
            await unit.Sessions.ReplaceFactorProofsAsync(sessionId, [proof], AbortToken);
        });

        (await _MethodsAsync()).Should().Equal(AuthenticationMethodNames.Totp);

        async Task<string[]> _MethodsAsync() =>
            [.. (await sessions.GetAsync(sessionId, AbortToken))!.FactorProofs.Select(p => p.Method)];
    }

    [Fact]
    public async Task should_detect_a_replay_that_a_validator_would_refuse()
    {
        var log = new HookLog();
        await using var host = await _CreateRefreshHostAsync(log);
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "suspended-user"), AbortToken);
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };
        var rotated = await sessions.RefreshAsync(request, AbortToken);
        log.Refuse = true;

        // Within the grace window the token is still the client's own, so the validator decides.
        (await sessions.RefreshAsync(request, AbortToken))
            .FailureReason.Should()
            .Be(SessionRefreshFailureReason.ValidationRejected);

        await host.AdvanceAsync(TimeSpan.FromMinutes(1), AbortToken);
        log.Entries.Clear();
        (await sessions.RefreshAsync(request, AbortToken))
            .FailureReason.Should()
            .Be(SessionRefreshFailureReason.TokenReuseDetected);

        log.Entries.Should().Equal($"reuse {issued.Session.SessionId}");
        (await sessions.RefreshAsync(new SessionRefreshRequest { RefreshToken = rotated.RefreshToken! }, AbortToken))
            .FailureReason.Should()
            .Be(SessionRefreshFailureReason.Revoked);
    }

    [Fact]
    public async Task should_revoke_a_subjects_sessions_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var kept = (await sessions.IssueAsync(_MakeSession(host, "multi-user"), AbortToken)).Session.SessionId;
        var other = (await sessions.IssueAsync(_MakeSession(host, "multi-user"), AbortToken)).Session.SessionId;
        var stranger = (await sessions.IssueAsync(_MakeSession(host, "stranger"), AbortToken)).Session.SessionId;

        await _RunAsync(host, async unit =>
        {
            (await _RevokeAllAsync(unit)).Should().ContainSingle().Which.SessionId.Should().Be(other);
            await unit.RollbackAsync();
        });

        (await sessions.IsActiveAsync(other, AbortToken)).Should().BeTrue();

        IReadOnlyList<SessionRecord> committedRevoked = null!;
        await _RunAsync(host, async unit =>
        {
            committedRevoked = await _RevokeAllAsync(unit);
            committedRevoked.Should().ContainSingle().Which.SessionId.Should().Be(other);
        });

        (await sessions.IsActiveAsync(kept, AbortToken)).Should().BeTrue();
        (await sessions.IsActiveAsync(stranger, AbortToken)).Should().BeTrue();
        var revoked = await sessions.GetAsync(other, AbortToken);
        revoked!.RevokedAt.Should().NotBeNull();
        revoked.RevocationReason.Should().Be(SessionRevocationReason.AdminRevoked);
        revoked.RevocationDetail.Should().Be("suspended");
        revoked.RevokedBySubjectId.Should().Be("admin-1");
        committedRevoked[0].RevokedAt.Should().Be(revoked.RevokedAt);
        committedRevoked[0].RevocationReason.Should().Be(SessionRevocationReason.AdminRevoked);
        committedRevoked[0].RevocationDetail.Should().Be("suspended");
        committedRevoked[0].RevokedBySubjectId.Should().Be("admin-1");

        Task<IReadOnlyList<SessionRecord>> _RevokeAllAsync(IUnitOfWork unit) =>
            unit.Sessions.RevokeAllForSubjectAsync(
                "multi-user",
                exceptSessionId: kept,
                revocationDetail: "suspended",
                revokedBySubjectId: "admin-1",
                cancellationToken: AbortToken
            );
    }

    [Fact]
    public async Task should_return_revoked_records_skip_expired_and_fire_hooks_only_after_commit_on_enlisted_bulk_revocation()
    {
        var log = new HookLog();
        await using var host = await CreateHostAsync(
            configureSessions: s =>
            {
                s.StandardIdleLifetime = TimeSpan.FromMinutes(10);
                s.StandardAbsoluteLifetime = TimeSpan.FromMinutes(30);
            },
            configureExtra: auth => auth.AddLifecycleHook<LoggingLifecycleHook>(),
            configureServices: services => services.AddSingleton(log)
        );
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = services.ServiceProvider.GetRequiredService<IImpersonationManager>();
        var now = host.TimeProvider.GetUtcNow();

        var expired = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("uow-bulk", "t1", now) with { AccountId = "acc-1", AccountType = "member" },
                CustomIdleLifetime = TimeSpan.FromMinutes(5),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(60),
            },
            AbortToken
        );

        await host.AdvanceAsync(TimeSpan.FromMinutes(15), AbortToken);
        var later = host.TimeProvider.GetUtcNow();

        var alreadyRevoked = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("uow-bulk", "t1", later) with { AccountId = "acc-1", AccountType = "member" },
            },
            AbortToken
        );
        await sessions.RevokeAsync(alreadyRevoked.Session.SessionId, cancellationToken: AbortToken);

        var primary = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("uow-bulk", "t1", later) with { AccountId = "acc-1", AccountType = "member" },
            },
            AbortToken
        );
        var kept = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("uow-bulk", "t1", later) with { AccountId = "acc-1", AccountType = "member" },
            },
            AbortToken
        );
        var otherAccount = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("uow-bulk", "t1", later) with { AccountId = "acc-2", AccountType = "member" },
            },
            AbortToken
        );
        var child = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = primary.Session.SessionId,
                    TargetSubject = _MakeSubject("uow-child-target", "t2", later) with
                    {
                        AccountId = "acc-child",
                        AccountType = "customer",
                    },
                    Reason = "Support impersonation",
                },
                AbortToken
            )
        ).Session!;

        log.Entries.Clear();
        log.RevokedEvents.Clear();

        // Rollback returns the matching rows inside the unit, leaves them active, and fires no hooks.
        await _RunAsync(host, async unit =>
        {
            var rolledBack = await unit.Sessions.RevokeAllForSubjectAsync(
                subjectId: "uow-bulk",
                tenantId: "t1",
                reason: SessionRevocationReason.SecurityStampChanged,
                exceptSessionId: kept.Session.SessionId,
                accountId: "acc-1",
                revocationDetail: "password_change",
                revokedBySubjectId: "uow-bulk",
                cancellationToken: AbortToken
            );

            rolledBack
                .Select(static s => s.SessionId)
                .Should()
                .BeEquivalentTo([primary.Session.SessionId, child.Session.SessionId]);
            log.RevokedEvents.Should().BeEmpty();
            await unit.RollbackAsync();
        });

        log.RevokedEvents.Should().BeEmpty();
        (await sessions.IsActiveAsync(primary.Session.SessionId, AbortToken)).Should().BeTrue();
        (await sessions.IsActiveAsync(child.Session.SessionId, AbortToken)).Should().BeTrue();

        // Commit returns the exact records, skips expired/already-revoked, and notifies hooks only after commit.
        IReadOnlyList<SessionRecord> committed = null!;
        await _RunAsync(host, async unit =>
        {
            committed = await unit.Sessions.RevokeAllForSubjectAsync(
                subjectId: "uow-bulk",
                tenantId: "t1",
                reason: SessionRevocationReason.SecurityStampChanged,
                exceptSessionId: kept.Session.SessionId,
                accountId: "acc-1",
                revocationDetail: "password_change",
                revokedBySubjectId: "uow-bulk",
                cancellationToken: AbortToken
            );

            // A repeat inside the same unit sees nothing left to revoke.
            (
                await unit.Sessions.RevokeAllForSubjectAsync(
                    subjectId: "uow-bulk",
                    tenantId: "t1",
                    reason: SessionRevocationReason.SecurityStampChanged,
                    exceptSessionId: kept.Session.SessionId,
                    accountId: "acc-1",
                    revocationDetail: "password_change",
                    revokedBySubjectId: "uow-bulk",
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .BeEmpty();

            // Hooks must not fire before commit.
            log.RevokedEvents.Should().BeEmpty();
        });

        committed.Should().HaveCount(2);
        var byId = committed.ToDictionary(static s => s.SessionId);
        var primaryRevoked = byId[primary.Session.SessionId];
        primaryRevoked.SubjectId.Should().Be("uow-bulk");
        primaryRevoked.TenantId.Should().Be("t1");
        primaryRevoked.AccountId.Should().Be("acc-1");
        primaryRevoked.AccountType.Should().Be("member");
        primaryRevoked.RevocationReason.Should().Be(SessionRevocationReason.SecurityStampChanged);
        primaryRevoked.RevocationDetail.Should().Be("password_change");
        primaryRevoked.RevokedBySubjectId.Should().Be("uow-bulk");
        primaryRevoked.RevokedAt.Should().NotBeNull();

        var childRevoked = byId[child.Session.SessionId];
        childRevoked.SubjectId.Should().Be("uow-child-target");
        childRevoked.TenantId.Should().Be("t2");
        childRevoked.AccountId.Should().Be("acc-child");
        childRevoked.AccountType.Should().Be("customer");
        childRevoked.RevocationReason.Should().Be(SessionRevocationReason.ParentSessionRevoked);
        childRevoked.RevocationDetail.Should().BeNull();
        childRevoked.RevokedBySubjectId.Should().Be("uow-bulk");
        childRevoked.RevokedAt.Should().NotBeNull();

        byId.Keys.Should().NotContain([expired.Session.SessionId, alreadyRevoked.Session.SessionId]);
        var expiredRow = await sessions.GetAsync(expired.Session.SessionId, AbortToken);
        expiredRow.Should().NotBeNull();
        expiredRow!.RevokedAt.Should().BeNull();
        expiredRow.RevocationReason.Should().BeNull();
        expiredRow.RevocationDetail.Should().BeNull();
        expiredRow.RevokedBySubjectId.Should().BeNull();
        (await sessions.IsActiveAsync(kept.Session.SessionId, AbortToken)).Should().BeTrue();
        (await sessions.IsActiveAsync(otherAccount.Session.SessionId, AbortToken)).Should().BeTrue();
        (await sessions.IsActiveAsync(primary.Session.SessionId, AbortToken)).Should().BeFalse();
        (await sessions.IsActiveAsync(child.Session.SessionId, AbortToken)).Should().BeFalse();

        log.RevokedEvents.Should()
            .BeEquivalentTo([
                (primary.Session.SessionId, SessionRevocationReason.SecurityStampChanged, (string?)"password_change"),
                (child.Session.SessionId, SessionRevocationReason.ParentSessionRevoked, (string?)null),
            ]);
    }

    [Fact]
    public async Task should_revoke_a_session_whose_rotation_is_uncommitted_during_outside_bulk_revocation()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "race-rotate-user"), AbortToken);
        var sessionId = issued.Session.SessionId;
        var refreshRequest = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };

        await using var unitScope = await _BeginAsync(host);
        var rotated = await unitScope.Unit.Sessions.RefreshAsync(refreshRequest, cancellationToken: AbortToken);
        rotated.Succeeded.Should().BeTrue();

        var outsideRevoke = sessions.RevokeAllForSubjectAsync(
            "race-rotate-user",
            reason: SessionRevocationReason.SecurityStampChanged,
            revocationDetail: "password_change",
            cancellationToken: AbortToken
        );

        await unitScope.CommitAsync(AbortToken);
        var revoked = await outsideRevoke;

        revoked.Should().ContainSingle().Which.SessionId.Should().Be(sessionId);
        (await sessions.IsActiveAsync(sessionId, AbortToken)).Should().BeFalse();
        var stored = await sessions.GetAsync(sessionId, AbortToken);
        stored!.IsRevoked.Should().BeTrue();
        stored.RevocationReason.Should().Be(SessionRevocationReason.SecurityStampChanged);
    }

    [Fact]
    public async Task should_return_revoked_record_and_fire_hook_when_session_created_and_bulk_revoked_in_same_unit()
    {
        var log = new HookLog();
        await using var host = await CreateHostAsync(
            configureExtra: auth => auth.AddLifecycleHook<LoggingLifecycleHook>(),
            configureServices: services => services.AddSingleton(log)
        );
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();

        Guid issuedId = Guid.Empty;
        IReadOnlyList<SessionRecord> revoked = null!;
        await _RunAsync(host, async unit =>
        {
            var issued = await unit.Sessions.IssueAsync(_MakeSession(host, "same-unit-bulk"), AbortToken);
            issuedId = issued.Session.SessionId;
            revoked = await unit.Sessions.RevokeAllForSubjectAsync(
                "same-unit-bulk",
                reason: SessionRevocationReason.AdminRevoked,
                revocationDetail: "immediate_revoke",
                cancellationToken: AbortToken
            );
            log.RevokedEvents.Should().BeEmpty();
        });

        revoked.Should().ContainSingle().Which.SessionId.Should().Be(issuedId);
        (await sessions.IsActiveAsync(issuedId, AbortToken)).Should().BeFalse();
        log.RevokedEvents.Should().Equal((issuedId, SessionRevocationReason.AdminRevoked, (string?)"immediate_revoke"));
    }

    [Fact]
    public async Task should_cascade_an_enlisted_revocation_to_impersonation_sessions()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonations = services.ServiceProvider.GetRequiredService<IImpersonationManager>();
        var admin = await sessions.IssueAsync(_MakeSession(host, "admin-1"), AbortToken);
        var child = await impersonations.StartAsync(
            new ImpersonationStartRequest
            {
                ImpersonatorSessionId = admin.Session.SessionId,
                TargetSubject = _MakeSubject("customer-1", "t1", host.TimeProvider.GetUtcNow()),
                Reason = "support",
            },
            AbortToken
        );

        await _RunAsync(host, async unit =>
        {
            (await unit.Sessions.RevokeAsync(admin.Session.SessionId, cancellationToken: AbortToken)).Should().BeTrue();
            await unit.RollbackAsync();
        });

        (await sessions.IsActiveAsync(admin.Session.SessionId, AbortToken)).Should().BeTrue();
        (await sessions.IsActiveAsync(child.Session!.Session.SessionId, AbortToken)).Should().BeTrue();

        await _RunAsync(host, async unit =>
        {
            (await unit.Sessions.RevokeAsync(admin.Session.SessionId, cancellationToken: AbortToken)).Should().BeTrue();
        });

        (await sessions.IsActiveAsync(admin.Session.SessionId, AbortToken)).Should().BeFalse();
        (await sessions.IsActiveAsync(child.Session!.Session.SessionId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_revoke_by_refresh_token_only_when_the_unit_commits()
    {
        var log = new HookLog();
        await using var host = await CreateHostAsync(
            configureSessions: s =>
            {
                s.StandardIdleLifetime = TimeSpan.FromMinutes(10);
                s.StandardAbsoluteLifetime = TimeSpan.FromMinutes(30);
            },
            configureExtra: auth => auth.AddLifecycleHook<LoggingLifecycleHook>(),
            configureServices: services => services.AddSingleton(log)
        );
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var now = host.TimeProvider.GetUtcNow();

        var expired = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("uow-rt-user", "t1", now),
                CustomIdleLifetime = TimeSpan.FromMinutes(5),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(60),
            },
            AbortToken
        );
        await host.AdvanceAsync(TimeSpan.FromMinutes(15), AbortToken);

        var issued = await sessions.IssueAsync(_MakeSession(host, "uow-rt-user"), AbortToken);
        var sessionId = issued.Session.SessionId;
        var tampered = issued.RefreshToken[..^1] + (issued.RefreshToken[^1] == 'A' ? 'B' : 'A');
        log.RevokedEvents.Clear();

        // Rollback leaves session active and fires no hook.
        await _RunAsync(host, async unit =>
        {
            var rolledBack = await unit.Sessions.RevokeByRefreshTokenAsync(
                issued.RefreshToken,
                SessionRevocationReason.UserSignOut,
                revocationDetail: "rolled_back_logout",
                revokedBySubjectId: "uow-rt-user",
                cancellationToken: AbortToken
            );
            rolledBack.Should().NotBeNull();
            rolledBack!.SessionId.Should().Be(sessionId);
            rolledBack.IsRevoked.Should().BeTrue();
            rolledBack.RevocationReason.Should().Be(SessionRevocationReason.UserSignOut);
            rolledBack.RevocationDetail.Should().Be("rolled_back_logout");
            log.RevokedEvents.Should().BeEmpty();
            await unit.RollbackAsync();
        });

        log.RevokedEvents.Should().BeEmpty();
        (await sessions.IsActiveAsync(sessionId, AbortToken)).Should().BeTrue();
        (await sessions.GetAsync(sessionId, AbortToken))!.RevokedAt.Should().BeNull();

        // Commit persists revocation, ignores invalid/expired/repeat tokens, and fires hook only after commit.
        SessionRecord? committed = null;
        await _RunAsync(host, async unit =>
        {
            (await unit.Sessions.RevokeByRefreshTokenAsync("not-a-token", cancellationToken: AbortToken))
                .Should()
                .BeNull();
            (await unit.Sessions.RevokeByRefreshTokenAsync(tampered, cancellationToken: AbortToken)).Should().BeNull();
            (await unit.Sessions.RevokeByRefreshTokenAsync(expired.RefreshToken, cancellationToken: AbortToken))
                .Should()
                .BeNull();

            committed = await unit.Sessions.RevokeByRefreshTokenAsync(
                issued.RefreshToken,
                SessionRevocationReason.UserSignOut,
                revocationDetail: "committed_logout",
                revokedBySubjectId: "uow-rt-user",
                cancellationToken: AbortToken
            );

            // Repeat inside the same unit sees the session already revoked.
            (await unit.Sessions.RevokeByRefreshTokenAsync(issued.RefreshToken, cancellationToken: AbortToken))
                .Should()
                .BeNull();

            // Hook must not fire before commit.
            log.RevokedEvents.Should().BeEmpty();
        });

        committed.Should().NotBeNull();
        committed!.SessionId.Should().Be(sessionId);
        committed.RevocationReason.Should().Be(SessionRevocationReason.UserSignOut);
        committed.RevocationDetail.Should().Be("committed_logout");
        committed.RevokedBySubjectId.Should().Be("uow-rt-user");
        (await sessions.IsActiveAsync(sessionId, AbortToken)).Should().BeFalse();
        (await sessions.GetAsync(expired.Session.SessionId, AbortToken))!.RevokedAt.Should().BeNull();
        log.RevokedEvents.Should().Equal((sessionId, SessionRevocationReason.UserSignOut, (string?)"committed_logout"));

        // Same-unit issue + revoke by refresh token commits cleanly and fires hook once.
        log.RevokedEvents.Clear();
        Guid sameUnitId = Guid.Empty;
        await _RunAsync(host, async unit =>
        {
            var fresh = await unit.Sessions.IssueAsync(_MakeSession(host, "uow-rt-same"), AbortToken);
            sameUnitId = fresh.Session.SessionId;
            var revokedSame = await unit.Sessions.RevokeByRefreshTokenAsync(
                fresh.RefreshToken,
                SessionRevocationReason.UserSignOut,
                cancellationToken: AbortToken
            );
            revokedSame.Should().NotBeNull();
            revokedSame!.SessionId.Should().Be(sameUnitId);
        });

        (await sessions.IsActiveAsync(sameUnitId, AbortToken)).Should().BeFalse();
        log.RevokedEvents.Should().Equal((sameUnitId, SessionRevocationReason.UserSignOut, (string?)null));
    }

    [Fact]
    public async Task should_revoke_child_and_logout_racing_uncommitted_rotation_and_leave_expired_untouched_after_refused_refresh()
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.StandardIdleLifetime = TimeSpan.FromMinutes(10);
            s.StandardAbsoluteLifetime = TimeSpan.FromHours(1);
        });
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = services.ServiceProvider.GetRequiredService<IImpersonationManager>();

        // 1. Refused IdleExpired refresh inside a unit followed by bulk revoke leaves the expired session untouched.
        var expired = await sessions.IssueAsync(
            _MakeSession(host, "refused-refresh-user") with
            {
                CustomIdleLifetime = TimeSpan.FromMinutes(5),
                CustomAbsoluteLifetime = TimeSpan.FromHours(1),
            },
            AbortToken
        );
        await host.AdvanceAsync(TimeSpan.FromMinutes(10), AbortToken);

        await _RunAsync(host, async unit =>
        {
            var refused = await unit.Sessions.RefreshAsync(
                new SessionRefreshRequest { RefreshToken = expired.RefreshToken },
                cancellationToken: AbortToken
            );
            refused.FailureReason.Should().Be(SessionRefreshFailureReason.IdleExpired);

            (
                await unit.Sessions.RevokeAllForSubjectAsync(
                    "refused-refresh-user",
                    reason: SessionRevocationReason.SecurityStampChanged,
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .BeEmpty();
        });

        var expiredAfter = await sessions.GetAsync(expired.Session.SessionId, AbortToken);
        expiredAfter.Should().NotBeNull();
        expiredAfter!.RevokedAt.Should().BeNull();
        expiredAfter.RevocationReason.Should().BeNull();

        // 2. Bulk revoke on an impersonated target revokes the child while the parent admin's refresh is uncommitted. The
        // relational stores wait for the parent's row lock; the in-memory store does not wait and revokes at once.
        var admin = await sessions.IssueAsync(_MakeSession(host, "parent-lock-admin"), AbortToken);
        var child = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = admin.Session.SessionId,
                    TargetSubject = _MakeSubject("child-lock-target", "t1", host.TimeProvider.GetUtcNow()),
                    Reason = "Support",
                    Duration = TimeSpan.FromMinutes(30),
                },
                AbortToken
            )
        ).Session!;

        await using (var adminUnit = await _BeginAsync(host))
        {
            (
                await adminUnit.Unit.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = admin.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();

            var childRevoke = sessions.RevokeAllForSubjectAsync(
                "child-lock-target",
                reason: SessionRevocationReason.AdminRevoked,
                cancellationToken: AbortToken
            );
            if (!_IsInMemory)
            {
                childRevoke.IsCompleted.Should().BeFalse();
            }

            await adminUnit.CommitAsync(AbortToken);
            var revokedChildren = await childRevoke;
            revokedChildren.Should().ContainSingle().Which.SessionId.Should().Be(child.Session.SessionId);
        }

        (await sessions.IsActiveAsync(child.Session.SessionId, AbortToken)).Should().BeFalse();

        // 3. Outside RevokeByRefreshTokenAsync revokes a session whose refresh is uncommitted. The relational stores wait
        // and revoke the rotated row; the in-memory store revokes the committed row at once, so the rotation never lands.
        var logoutTarget = await sessions.IssueAsync(_MakeSession(host, "logout-lock-user"), AbortToken);
        await using (var refreshUnit = await _BeginAsync(host))
        {
            (
                await refreshUnit.Unit.Sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = logoutTarget.RefreshToken },
                    cancellationToken: AbortToken
                )
            )
                .Succeeded.Should()
                .BeTrue();

            var outsideLogout = sessions.RevokeByRefreshTokenAsync(
                logoutTarget.RefreshToken,
                SessionRevocationReason.UserSignOut,
                cancellationToken: AbortToken
            );
            if (!_IsInMemory)
            {
                outsideLogout.IsCompleted.Should().BeFalse();
            }

            await refreshUnit.CommitAsync(AbortToken);
            var loggedOut = await outsideLogout;
            loggedOut.Should().NotBeNull();
            loggedOut!.SessionId.Should().Be(logoutTarget.Session.SessionId);
            loggedOut.Generation.Should().Be(_IsInMemory ? 1 : 2);
        }

        (await sessions.IsActiveAsync(logoutTarget.Session.SessionId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_update_a_sessions_scope_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync(configureExtra: auth => auth.AddJwtRealm("admin", j =>
            {
                j.Issuer = "https://admin.conformance.test";
                j.Audiences = ["admin-api"];
                j.AddSymmetricKey("admin-k1", _JwtSecret);
            }));
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "scope-user") with { Realm = "admin" }, AbortToken);
        var update = new SessionScopeUpdateRequest
        {
            SessionId = issued.Session.SessionId,
            UpdateTenantId = true,
            TenantId = "t2",
            MetadataUpdates = new Dictionary<string, string>(StringComparer.Ordinal) { ["store"] = "7" },
            Realm = "admin",
        };

        await _RunAsync(host, async unit =>
        {
            (await unit.Sessions.UpdateScopeAsync(update, AbortToken))!.TenantId.Should().Be("t2");
            await unit.RollbackAsync();
        });

        (await sessions.GetAsync(issued.Session.SessionId, AbortToken))!.TenantId.Should().Be("t1");

        await _RunAsync(host, async unit =>
        {
            (await unit.Sessions.UpdateScopeAsync(update with { Realm = "customer" }, AbortToken)).Should().BeNull();
            (await unit.Sessions.UpdateScopeAsync(update, AbortToken)).Should().NotBeNull();
        });

        var stored = await sessions.GetAsync(issued.Session.SessionId, AbortToken);
        stored!.TenantId.Should().Be("t2");
        stored.Metadata.Should().ContainKey("store").WhoseValue.Should().Be("7");
    }

    [Fact]
    public async Task should_see_a_session_issued_earlier_in_the_same_unit()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();

        Guid scoped = Guid.Empty;
        Guid revoked = Guid.Empty;
        await _RunAsync(host, async unit =>
        {
            scoped = (await unit.Sessions.IssueAsync(_MakeSession(host, "same-1"), AbortToken)).Session.SessionId;
            revoked = (await unit.Sessions.IssueAsync(_MakeSession(host, "same-2"), AbortToken)).Session.SessionId;
            await unit.Sessions.UpdateScopeAsync(
                new SessionScopeUpdateRequest
                {
                    SessionId = scoped,
                    UpdateAccountId = true,
                    AccountId = "account-9",
                },
                AbortToken
            );
            (await unit.Sessions.RevokeAllForSubjectAsync("same-2", cancellationToken: AbortToken))
                .Should()
                .ContainSingle()
                .Which.SessionId.Should()
                .Be(revoked);
        });

        (await sessions.GetActiveAsync(scoped, AbortToken))!.AccountId.Should().Be("account-9");
        (await sessions.IsActiveAsync(revoked, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_make_unrelated_autonomous_writes_wait_for_an_open_unit()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var challenges = services.ServiceProvider.GetRequiredService<IChallengeService>();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = services.ServiceProvider.GetRequiredService<IImpersonationManager>();
        var otp = _MakeOtp("free@example.com") with { SubjectId = "free-user", InvalidateExistingForTarget = true };
        await challenges.IssueAsync(otp, AbortToken);
        var first = (await sessions.IssueAsync(_MakeSession(host, "free-user"), AbortToken)).Session.SessionId;
        await sessions.IssueAsync(_MakeSession(host, "free-user"), AbortToken);

        // A wait here lasts until the unit ends, which is after these calls: it surfaces as a command timeout.
        await _RunAsync(host, async unit =>
        {
            await unit.Challenges.IssueAsync(_MakeOtp("held@example.com") with { SubjectId = "held" }, AbortToken);
            await unit.Sessions.IssueAsync(_MakeSession(host, "held"), AbortToken);

            await challenges.IssueAsync(otp, AbortToken);
            (await challenges.RevokeBySubjectAsync(otp.Purpose, "free-user", cancellationToken: AbortToken))
                .Should()
                .Be(1);
            (
                await challenges.DeleteForSubjectsAsync(
                    new ChallengeDeleteRequest { SubjectIds = ["free-user"], Purpose = otp.Purpose },
                    AbortToken
                )
            )
                .Should()
                .Be(2);
            await challenges.IssueAsync(otp with { Purpose = "other" }, AbortToken);
            (
                await challenges.DeleteForSubjectsAsync(
                    new ChallengeDeleteRequest { SubjectIds = ["free-user"] },
                    AbortToken
                )
            )
                .Should()
                .Be(1);
            var child = await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = first,
                    TargetSubject = _MakeSubject("customer-1", "t1", host.TimeProvider.GetUtcNow()),
                    Reason = "support",
                },
                AbortToken
            );
            (await sessions.IsActiveAsync(child.Session!.Session.SessionId, AbortToken)).Should().BeTrue();
            (await sessions.GetActiveIdsAsync([first, child.Session!.Session.SessionId], AbortToken))
                .Should()
                .BeEquivalentTo([first, child.Session!.Session.SessionId]);
            (await sessions.GetActiveAsync(first, AbortToken)).Should().NotBeNull();
            (await sessions.RevokeAsync(first, cancellationToken: AbortToken)).Should().BeTrue();
            (await sessions.RevokeAllForSubjectAsync("free-user", cancellationToken: AbortToken))
                .Should()
                .ContainSingle();

            await unit.RollbackAsync();
        });
    }

    [Fact]
    public async Task should_run_session_hooks_only_after_the_unit_commits()
    {
        var log = new HookLog();
        await using var host = await CreateHostAsync(
            configureExtra: auth => auth.AddLifecycleHook<LoggingLifecycleHook>(),
            configureServices: services => services.AddSingleton(log)
        );

        await _RunAsync(host, async unit =>
        {
            var issued = await unit.Sessions.IssueAsync(_MakeSession(host, "hook-user"), AbortToken);
            await unit.Sessions.RevokeAsync(issued.Session.SessionId, cancellationToken: AbortToken);
            await unit.RollbackAsync();
        });

        log.Entries.Should().BeEmpty();

        Guid sessionId = Guid.Empty;
        await _RunAsync(host, async unit =>
        {
            var issued = await unit.Sessions.IssueAsync(_MakeSession(host, "hook-user"), AbortToken);
            sessionId = issued.Session.SessionId;
            await unit.Sessions.RevokeAsync(sessionId, cancellationToken: AbortToken);

            // A second revoke changes nothing, so it notifies no one.
            (await unit.Sessions.RevokeAsync(sessionId, cancellationToken: AbortToken)).Should().BeFalse();
            log.Entries.Should().BeEmpty();
        });

        log.Entries.Should().Equal($"issued {sessionId}", $"revoked {sessionId}");
    }

    [Fact]
    public async Task should_confirm_a_totp_setup_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var totp = services.ServiceProvider.GetRequiredService<ITotpService>();
        var recovery = services.ServiceProvider.GetRequiredService<ICredentialVerifier<RecoveryCodeCredential>>();
        const string subjectId = "totp-unit-confirm";
        var setup = await totp.BeginSetupAsync(_MakeSetup(subjectId), AbortToken);
        var code = _CodeNow(host, setup.SharedKey);

        await _RunAsync(host, async unit =>
        {
            (await unit.Totp.ConfirmSetupAsync(subjectId, code, AbortToken)).Succeeded.Should().BeTrue();

            // The unit sees its own confirmation.
            (await unit.Totp.ConfirmSetupAsync(subjectId, code, AbortToken))
                .FailureReason.Should()
                .Be(TotpConfirmFailureReason.AlreadyConfirmed);
            await unit.RollbackAsync();
        });

        var pending = await totp.GetStatusAsync(subjectId, AbortToken);
        pending.IsEnrolled.Should().BeFalse();
        pending.HasPendingSetup.Should().BeTrue();

        TotpConfirmResult confirmed = null!;
        await _RunAsync(host, async unit =>
        {
            confirmed = await unit.Totp.ConfirmSetupAsync(subjectId, code, AbortToken);
        });

        var status = await totp.GetStatusAsync(subjectId, AbortToken);
        status.IsEnrolled.Should().BeTrue();
        status.RemainingRecoveryCodes.Should().Be(confirmed.RecoveryCodes.Count).And.Be(10);
        (await _UseRecoveryCodeAsync(recovery, subjectId, confirmed.RecoveryCodes[0])).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_record_a_totp_code_as_used_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var verifier = services.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
        const string subjectId = "totp-unit-verify";
        var (sharedKey, _) = await _EnrollAsync(host, services.ServiceProvider, subjectId);
        var credential = new TotpCredential { SubjectId = subjectId, Code = _CodeNow(host, sharedKey) };

        await _RunAsync(host, async unit =>
        {
            var used = await unit.Totp.VerifyAsync(credential, cancellationToken: AbortToken);
            used.Succeeded.Should().BeTrue();
            used.Subject!.TenantId.Should().Be("t1");
            used.Subject.Proofs.Should().ContainSingle(x => x.Method == AuthenticationMethodNames.Totp);

            // The same code cannot approve two actions in one unit.
            (await unit.Totp.VerifyAsync(credential, cancellationToken: AbortToken))
                .FailureReason.Should()
                .Be(CredentialVerificationFailureReason.ReplayDetected);
            await unit.RollbackAsync();
        });

        await _RunAsync(host, async unit =>
        {
            (await unit.Totp.VerifyAsync(credential, cancellationToken: AbortToken)).Succeeded.Should().BeTrue();
        });

        (await verifier.VerifyAsync(credential, new CredentialVerificationContext(), AbortToken))
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.ReplayDetected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_let_a_waiting_unit_use_a_totp_code_only_after_a_rollback(bool firstCommits)
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        const string subjectId = "totp-unit-race";
        var (sharedKey, _) = await _EnrollAsync(host, services.ServiceProvider, subjectId);
        var credential = new TotpCredential { SubjectId = subjectId, Code = _CodeNow(host, sharedKey) };

        await using var first = await _BeginAsync(host);
        await using var second = await _BeginAsync(host);
        (await first.Unit.Totp.VerifyAsync(credential, cancellationToken: AbortToken)).Succeeded.Should().BeTrue();

        // The first unit still holds the row, so its outcome decides this call.
        var waiting = second.Unit.Totp.VerifyAsync(credential, cancellationToken: AbortToken);
        waiting.IsCompleted.Should().BeFalse();
        await _EndAsync(first, firstCommits);

        var result = await waiting;
        result.Succeeded.Should().Be(!firstCommits);
        result.FailureReason.Should().Be(firstCommits ? CredentialVerificationFailureReason.ReplayDetected : null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_let_a_waiting_unit_use_a_recovery_code_only_after_a_rollback(bool firstCommits)
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        const string subjectId = "totp-unit-recovery-race";
        var (_, recoveryCodes) = await _EnrollAsync(host, services.ServiceProvider, subjectId);
        var credential = new RecoveryCodeCredential { SubjectId = subjectId, Code = recoveryCodes[0] };

        await using var first = await _BeginAsync(host);
        await using var second = await _BeginAsync(host);
        (await first.Unit.Totp.VerifyAsync(credential, cancellationToken: AbortToken)).Succeeded.Should().BeTrue();

        var waiting = second.Unit.Totp.VerifyAsync(credential, cancellationToken: AbortToken);
        waiting.IsCompleted.Should().BeFalse();
        await _EndAsync(first, firstCommits);

        (await waiting).Succeeded.Should().Be(!firstCommits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_hold_an_authenticator_until_the_unit_ends_even_after_a_wrong_code(bool recoveryCode)
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var totp = services.ServiceProvider.GetRequiredService<ITotpService>();
        const string subjectId = "totp-unit-wrong-code";
        var (sharedKey, _) = await _EnrollAsync(host, services.ServiceProvider, subjectId);
        var code = _CodeNow(host, sharedKey);

        Task<bool> disabling = null!;
        await _RunAsync(host, async unit =>
        {
            var wrong = recoveryCode
                ? await unit.Totp.VerifyAsync(
                    new RecoveryCodeCredential { SubjectId = subjectId, Code = "AAAA-AAAA-AAAA-AAAA" },
                    cancellationToken: AbortToken
                )
                : await unit.Totp.VerifyAsync(
                    new TotpCredential { SubjectId = subjectId, Code = _WrongCode(host, sharedKey) },
                    cancellationToken: AbortToken
                );
            wrong.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);

            // Without the unit's lock the authenticator would be gone before the unit tries the right code.
            disabling = totp.DisableAsync(subjectId, AbortToken);
            disabling.IsCompleted.Should().BeFalse();
            var right = new TotpCredential { SubjectId = subjectId, Code = code };
            (await unit.Totp.VerifyAsync(right, cancellationToken: AbortToken)).Succeeded.Should().BeTrue();
        });

        (await disabling).Should().BeTrue();
    }

    [Fact]
    public async Task should_not_make_other_subjects_wait_for_a_unit_that_checked_a_subject_without_totp()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var totp = services.ServiceProvider.GetRequiredService<ITotpService>();

        // The keys are neighbors: an engine that locks the gap of an absent key also locks the next row and refuses
        // inserts between them.
        const string missing = "totp-unit-gap-1";
        const string newcomer = "totp-unit-gap-2";
        const string enrolled = "totp-unit-gap-3";
        await _EnrollAsync(host, services.ServiceProvider, enrolled);

        Func<IUnitOfWork, Task>[] checks =
        [
            async unit =>
                (
                    await unit.Totp.VerifyAsync(
                        new TotpCredential { SubjectId = missing, Code = "123456" },
                        cancellationToken: AbortToken
                    )
                )
                    .Succeeded.Should()
                    .BeFalse(),
            async unit =>
                (
                    await unit.Totp.VerifyAsync(
                        new RecoveryCodeCredential { SubjectId = missing, Code = "AAAA-AAAA-AAAA-AAAA" },
                        cancellationToken: AbortToken
                    )
                )
                    .Succeeded.Should()
                    .BeFalse(),
            async unit => (await unit.Totp.RegenerateRecoveryCodesAsync(missing, AbortToken)).Should().BeNull(),
            async unit => (await unit.Totp.DisableAsync(missing, AbortToken)).Should().BeFalse(),
        ];

        foreach (var check in checks)
        {
            await _RunAsync(host, async unit =>
            {
                await check(unit);

                // A wait here lasts until the unit ends, which is after these calls: it surfaces as a command timeout.
                await totp.BeginSetupAsync(_MakeSetup(newcomer), AbortToken);
                (await totp.RegenerateRecoveryCodesAsync(enrolled, AbortToken)).Should().HaveCount(10);
                (await totp.DisableAsync(newcomer, AbortToken)).Should().BeTrue();
                await unit.RollbackAsync();
            });
        }
    }

    [Fact]
    public async Task should_keep_an_observed_unit_replayable_until_totp_writes()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        const string subjectId = "totp-unit-observed";
        var (sharedKey, _) = await _EnrollAsync(host, services.ServiceProvider, subjectId);
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        await using var observed = await Fixture.EnlistObservedUnitAsync(factory, AbortToken);
        var totp = observed.Unit.Totp;

        var invalid = () => totp.DisableAsync(" ", AbortToken);
        await invalid.Should().ThrowAsync<ArgumentException>();
        var malformed = new TotpCredential { SubjectId = subjectId, Code = "not-a-code" };
        (await totp.VerifyAsync(malformed, cancellationToken: AbortToken)).Succeeded.Should().BeFalse();
        observed.Unit.IsRetryPrevented.Should().BeFalse();

        var valid = new TotpCredential { SubjectId = subjectId, Code = _CodeNow(host, sharedKey) };
        (await totp.VerifyAsync(valid, cancellationToken: AbortToken)).Succeeded.Should().BeTrue();
        observed.Unit.IsRetryPrevented.Should().BeTrue();
    }

    [Fact]
    public async Task should_refuse_invalid_totp_store_arguments_before_an_enlisted_write()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        const string subjectId = "totp-unit-arguments";
        await _EnrollAsync(host, services.ServiceProvider, subjectId);
        var store = (IEnlistableTotpStore)host.Services.GetRequiredService<ITotpStore>();

        await _RunAsync(host, async unit =>
        {
            Func<Task>[] calls =
            [
                async () => await store.ReplaceRecoveryCodesEnlistedAsync(unit, subjectId, null!, AbortToken),
                async () =>
                    await store.TryConfirmEnlistedAsync(
                        unit,
                        subjectId,
                        Guid.NewGuid(),
                        1,
                        null!,
                        TimeSpan.FromMinutes(1),
                        AbortToken
                    ),
                async () => await store.TryAdvanceStepEnlistedAsync(unit, subjectId, Guid.Empty, 1, AbortToken),
                async () => await store.TryConsumeRecoveryCodeEnlistedAsync(unit, " ", new byte[32], AbortToken),
                async () => await store.GetEnlistedAsync(unit, " ", AbortToken),
                async () => await store.DisableEnlistedAsync(unit, " ", AbortToken),
            ];

            foreach (var call in calls)
            {
                await call.Should().ThrowAsync<ArgumentException>();
            }
        });

        (await store.CountRecoveryCodesAsync(subjectId, AbortToken)).Should().Be(10);
    }

    [Fact]
    public async Task should_consume_a_recovery_code_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var totp = services.ServiceProvider.GetRequiredService<ITotpService>();
        const string subjectId = "totp-unit-recovery";
        var (_, recoveryCodes) = await _EnrollAsync(host, services.ServiceProvider, subjectId);
        var credential = new RecoveryCodeCredential { SubjectId = subjectId, Code = recoveryCodes[0] };

        await _RunAsync(host, async unit =>
        {
            (await unit.Totp.VerifyAsync(credential, cancellationToken: AbortToken)).Succeeded.Should().BeTrue();
            (await unit.Totp.VerifyAsync(credential, cancellationToken: AbortToken)).Succeeded.Should().BeFalse();
            await unit.RollbackAsync();
        });

        (await totp.GetStatusAsync(subjectId, AbortToken)).RemainingRecoveryCodes.Should().Be(10);

        await _RunAsync(host, async unit =>
        {
            var used = await unit.Totp.VerifyAsync(credential, cancellationToken: AbortToken);
            used.Subject!.Proofs.Should().ContainSingle(x => x.Method == AuthenticationMethodNames.RecoveryCode);
        });

        (await totp.GetStatusAsync(subjectId, AbortToken)).RemainingRecoveryCodes.Should().Be(9);
    }

    [Fact]
    public async Task should_regenerate_recovery_codes_and_disable_totp_only_when_the_unit_commits()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var totp = services.ServiceProvider.GetRequiredService<ITotpService>();
        var recovery = services.ServiceProvider.GetRequiredService<ICredentialVerifier<RecoveryCodeCredential>>();
        const string subjectId = "totp-unit-disable";
        var (_, oldCodes) = await _EnrollAsync(host, services.ServiceProvider, subjectId);

        await _RunAsync(host, async unit =>
        {
            (await unit.Totp.RegenerateRecoveryCodesAsync(subjectId, AbortToken)).Should().HaveCount(10);
            (await unit.Totp.DisableAsync(subjectId, AbortToken)).Should().BeTrue();

            // The unit sees its own delete.
            (await unit.Totp.DisableAsync(subjectId, AbortToken)).Should().BeFalse();
            (await unit.Totp.RegenerateRecoveryCodesAsync(subjectId, AbortToken)).Should().BeNull();
            await unit.RollbackAsync();
        });

        (await _UseRecoveryCodeAsync(recovery, subjectId, oldCodes[0])).Succeeded.Should().BeTrue();

        IReadOnlyList<string>? newCodes = null;
        await _RunAsync(host, async unit =>
        {
            newCodes = await unit.Totp.RegenerateRecoveryCodesAsync(subjectId, AbortToken);
        });

        (await _UseRecoveryCodeAsync(recovery, subjectId, oldCodes[1])).Succeeded.Should().BeFalse();
        (await _UseRecoveryCodeAsync(recovery, subjectId, newCodes![0])).Succeeded.Should().BeTrue();

        await _RunAsync(host, async unit =>
        {
            (await unit.Totp.DisableAsync(subjectId, AbortToken)).Should().BeTrue();
        });

        (await totp.GetStatusAsync(subjectId, AbortToken)).IsEnrolled.Should().BeFalse();
    }

    [Fact]
    public async Task should_refuse_a_unit_the_store_cannot_join()
    {
        await using var host = await CreateHostAsync();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        await using var scope = await Fixture.BeginIncompatibleUnitAsync(factory, AbortToken);

        var issueChallenge = () => scope.Unit.Challenges.IssueAsync(_MakeOtp("wrong@example.com"), AbortToken);
        var verifyChallenge = () =>
            scope.Unit.Challenges.VerifyOpaqueTokenAsync(
                ChallengePurpose.SignInOtp,
                "malformed",
                cancellationToken: AbortToken
            );
        var revokeSessions = () =>
            scope.Unit.Sessions.RevokeAllForSubjectAsync("wrong-user", cancellationToken: AbortToken);
        var disableTotp = () => scope.Unit.Totp.DisableAsync("wrong-user", AbortToken);

        // The message names the package whose configuration the unit does not match.
        await issueChallenge.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Headless.Authentication.*");
        await verifyChallenge
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*Headless.Authentication.*");
        await revokeSessions.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Headless.Authentication.*");
        await disableTotp.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Headless.Authentication.*");
        scope.Unit.IsRetryPrevented.Should().BeFalse();
    }

    [Fact]
    public async Task should_refuse_a_binding_kept_after_its_unit_ended()
    {
        await using var host = await CreateHostAsync();
        var (challenges, sessions, totp) = await host
            .Services.GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync((unit, _) => Task.FromResult((unit.Challenges, unit.Sessions, unit.Totp)), AbortToken);

        var issueChallenge = () => challenges.IssueAsync(_MakeOtp("late@example.com"), AbortToken);
        var issueSession = () => sessions.IssueAsync(_MakeSession(host, "late-user"), AbortToken);
        var disableTotp = () => totp.DisableAsync("late-user", AbortToken);

        await issueChallenge.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Completed*");
        await issueSession.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Completed*");
        await disableTotp.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Completed*");
    }

    [Fact]
    public async Task should_prevent_the_replay_of_an_observed_unit_only()
    {
        await using var host = await CreateHostAsync();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var store = host.Services.GetRequiredService<IChallengeStore>();

        await _RunAsync(host, async unit =>
        {
            await unit.Challenges.IssueAsync(_MakeOtp("owned@example.com"), AbortToken);
            unit.IsRetryPrevented.Should().BeFalse();

            await unit.RollbackAsync();
        });

        await using var observed = await Fixture.EnlistObservedUnitAsync(factory, AbortToken);
        var issued = await observed.Unit.Challenges.IssueAsync(_MakeOtp("observed@example.com"), AbortToken);
        observed.Unit.IsRetryPrevented.Should().BeTrue();
        await observed.CommitAsync(AbortToken);

        (await store.GetAsync(issued.ChallengeId, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_refuse_to_refresh_in_an_observed_unit()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        var sessions = services.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(_MakeSession(host, "observed-user"), AbortToken);
        var request = new SessionRefreshRequest { RefreshToken = issued.RefreshToken };
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();

        await using (var observed = await Fixture.EnlistObservedUnitAsync(factory, AbortToken))
        {
            var refresh = () => observed.Unit.Sessions.RefreshAsync(request, cancellationToken: AbortToken);
            await refresh.Should().ThrowAsync<InvalidOperationException>().WithMessage("*owns its transaction*");
            observed.Unit.IsRetryPrevented.Should().BeFalse();
        }

        (await sessions.RefreshAsync(request, AbortToken)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_validate_an_enlisted_request_like_the_service_does()
    {
        await using var host = await CreateHostAsync();
        await _RunAsync(host, async unit =>
        {
            var issueChallenge = () => unit.Challenges.IssueAsync(_MakeOtp(" padded "), AbortToken);
            var issueSession = () => unit.Sessions.IssueAsync(_MakeSession(host, " padded "), AbortToken);
            var disableTotp = () => unit.Totp.DisableAsync(" ", AbortToken);

            await issueChallenge.Should().ThrowAsync<ArgumentException>();
            await issueSession.Should().ThrowAsync<ArgumentException>();
            await disableTotp.Should().ThrowAsync<ArgumentException>();

            await unit.RollbackAsync();
        });
    }

    [Fact]
    public async Task should_isolate_throwing_session_lifecycle_hooks_after_unit_commit()
    {
        var log = new HookLog();
        await using var host = await CreateHostAsync(
            configureExtra: auth =>
            {
                auth.AddLifecycleHook<ThrowingLifecycleHook>();
                auth.AddLifecycleHook<LoggingLifecycleHook>();
            },
            configureServices: services => services.AddSingleton(log)
        );

        Guid sessionId;
        await using (var scope = await _BeginAsync(host))
        {
            var issued = await scope.Unit.Sessions.IssueAsync(_MakeSession(host, "uow-hook-user"), AbortToken);
            sessionId = issued.Session.SessionId;
            await scope.Unit.Sessions.RevokeAsync(sessionId, cancellationToken: AbortToken);
            await scope.CommitAsync(AbortToken);
        }

        log.Entries.Should().Equal($"issued {sessionId}", $"revoked {sessionId}");
    }

    [Fact]
    public async Task should_keep_an_observed_unit_replayable_when_enlisted_call_is_refused_or_cancelled()
    {
        await using var host = await CreateHostAsync();
        await using var services = host.Services.CreateAsyncScope();
        const string subjectId = "observed-refused-user";
        await _EnrollAsync(host, services.ServiceProvider, subjectId);

        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        await using var observed = await Fixture.EnlistObservedUnitAsync(factory, AbortToken);

        // Expired AbsoluteExpiresAtCap throws without writing, so the observed unit must stay replayable.
        var expiredCap = () =>
            observed.Unit.Sessions.IssueAsync(
                _MakeSession(host, "observed-cap") with
                {
                    CustomAbsoluteExpiresAt = host.TimeProvider.GetUtcNow().AddMinutes(-1),
                },
                AbortToken
            );
        await expiredCap.Should().ThrowAsync<ArgumentOutOfRangeException>();
        observed.Unit.IsRetryPrevented.Should().BeFalse();

        // Already-cancelled calls must throw OperationCanceledException without marking the unit non-retryable.
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var cancelledSession = () => observed.Unit.Sessions.IssueAsync(_MakeSession(host, "c1"), cts.Token);
        var cancelledRevokeSession = () =>
            observed.Unit.Sessions.RevokeAsync(Guid.NewGuid(), cancellationToken: cts.Token);
        var cancelledChallenge = () => observed.Unit.Challenges.IssueAsync(_MakeOtp("c@example.com"), cts.Token);
        var cancelledRevokeChallenge = () =>
            observed.Unit.Challenges.RevokeByTargetAsync(
                ChallengePurpose.SignInOtp,
                "c@example.com",
                cancellationToken: cts.Token
            );
        var cancelledTotp = () => observed.Unit.Totp.DisableAsync(subjectId, cts.Token);

        await cancelledSession.Should().ThrowAsync<OperationCanceledException>();
        await cancelledRevokeSession.Should().ThrowAsync<OperationCanceledException>();
        await cancelledChallenge.Should().ThrowAsync<OperationCanceledException>();
        await cancelledRevokeChallenge.Should().ThrowAsync<OperationCanceledException>();
        await cancelledTotp.Should().ThrowAsync<OperationCanceledException>();
        observed.Unit.IsRetryPrevented.Should().BeFalse();
    }

    [Fact]
    public async Task should_validate_enlisted_refresh_realm_before_store_lookup_on_invalid_token()
    {
        await using var host = await CreateHostAsync();
        await using var scope = await _BeginAsync(host);

        var act = () =>
            scope.Unit.Sessions.RefreshAsync(
                new SessionRefreshRequest { RefreshToken = "garbage", Realm = " admin " },
                cancellationToken: AbortToken
            );
        await act.Should().ThrowAsync<ArgumentException>();
    }

    private Task<TestHostScope> _CreateRefreshHostAsync(HookLog log) =>
        CreateHostAsync(
            configureSessions: s => s.GraceWindow = TimeSpan.FromSeconds(10),
            configureExtra: auth =>
            {
                auth.AddRefreshValidator<LoggingRefreshValidator>();
                auth.AddLifecycleHook<LoggingLifecycleHook>();
            },
            configureServices: services => services.AddSingleton(log)
        );

    private static Func<
        SessionRefreshValidationContext,
        CancellationToken,
        Task<SessionRefreshValidationResult>
    > _LogGuard(HookLog log) =>
        (context, _) =>
        {
            log.Entries.Add($"guard {context.Session.SessionId}");
            return Task.FromResult(SessionRefreshValidationResult.Allow());
        };

    private static async Task<(string SharedKey, IReadOnlyList<string> RecoveryCodes)> _EnrollAsync(
        TestHostScope host,
        IServiceProvider services,
        string subjectId
    )
    {
        var totp = services.GetRequiredService<ITotpService>();
        var setup = await totp.BeginSetupAsync(_MakeSetup(subjectId), AbortToken);
        var confirmed = await totp.ConfirmSetupAsync(subjectId, _CodeNow(host, setup.SharedKey), AbortToken);
        confirmed.Succeeded.Should().BeTrue();

        // Confirming used the current time step, so move on for the next code to be acceptable.
        await host.AdvanceAsync(TimeSpan.FromMinutes(1), AbortToken);

        return (setup.SharedKey, confirmed.RecoveryCodes);
    }

    private static TotpSetupRequest _MakeSetup(string subjectId) =>
        new()
        {
            SubjectId = subjectId,
            AccountLabel = "unit@example.com",
            TenantId = "t1",
        };

    private static string _CodeNow(TestHostScope host, string sharedKey) =>
        TotpAlgorithm.ComputeCode(sharedKey, host.TimeProvider.GetUtcNow());

    private static string _WrongCode(TestHostScope host, string sharedKey)
    {
        var now = host.TimeProvider.GetUtcNow();
        string[] accepted =
        [
            TotpAlgorithm.ComputeCode(sharedKey, now.AddSeconds(-30)),
            TotpAlgorithm.ComputeCode(sharedKey, now),
            TotpAlgorithm.ComputeCode(sharedKey, now.AddSeconds(30)),
        ];

        return new[] { "000000", "111111", "222222", "333333" }.First(code => !accepted.Contains(code));
    }

    private static Task<CredentialVerificationResult> _UseRecoveryCodeAsync(
        ICredentialVerifier<RecoveryCodeCredential> verifier,
        string subjectId,
        string code
    ) =>
        verifier.VerifyAsync(
            new RecoveryCodeCredential { SubjectId = subjectId, Code = code },
            new CredentialVerificationContext(),
            AbortToken
        );

    private static async Task _EndAsync(TestUnit scope, bool commit)
    {
        if (commit)
        {
            await scope.CommitAsync(AbortToken);
        }
        else
        {
            await scope.Unit.RollbackAsync();
        }
    }

    private Task<TestUnit> _BeginAsync(TestHostScope host) =>
        Fixture.BeginUnitAsync(host.Services.GetRequiredService<IUnitOfWorkFactory>(), AbortToken);

    private bool _IsInMemory =>
        string.Equals(Fixture.GetType().Name, "InMemoryAuthenticationFixture", StringComparison.Ordinal);

    private Task _RunAsync(TestHostScope host, Func<IUnitOfWork, Task> operation) =>
        Fixture.RunUnitAsync(host.Services.GetRequiredService<IUnitOfWorkFactory>(), operation, AbortToken);

    private Task<ChallengeVerifyResult> _VerifyAsync(IChallengeService challenges, Guid challengeId, string secret) =>
        challenges.VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = challengeId,
                Purpose = ChallengePurpose.SignInOtp,
                Secret = secret,
            },
            AbortToken
        );

    private static ChallengeIssueRequest _MakeOtp(string target) =>
        new() { Purpose = ChallengePurpose.SignInOtp, Target = target };

    private static SessionIssueRequest _MakeSession(TestHostScope host, string subjectId) =>
        new() { Subject = _MakeSubject(subjectId, "t1", host.TimeProvider.GetUtcNow()) };

    private class InDoubtResource : IUnitOfWorkResource
    {
        public bool IsOwned => true;

        public bool IsTransactionCompleted { get; private set; }

        public async ValueTask CommitAsync(CancellationToken cancellationToken)
        {
            await CommitCoreAsync(cancellationToken);
            IsTransactionCompleted = true;

            throw new UnitOfWorkInDoubtException("The connection dropped before the commit was acknowledged.");
        }

        public ValueTask RollbackAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        protected virtual Task CommitCoreAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class InDoubtRelationalResource(IRelationalUnitOfWorkResource inner)
        : InDoubtResource,
            IRelationalUnitOfWorkResource
    {
        public DbConnection Connection => inner.Connection;

        public DbTransaction Transaction => inner.Transaction;

        protected override Task CommitCoreAsync(CancellationToken cancellationToken) =>
            Transaction.CommitAsync(cancellationToken);
    }

    private sealed class HookLog
    {
        public List<string> Entries { get; } = [];
        public List<(Guid SessionId, SessionRevocationReason Reason, string? Detail)> RevokedEvents { get; } = [];

        public bool Refuse { get; set; }

        public bool RevokeOnRefusal { get; init; }
    }

    private sealed class LoggingRefreshValidator(HookLog log) : ISessionRefreshValidator
    {
        public Task<SessionRefreshValidationResult> ValidateAsync(
            SessionRefreshValidationContext context,
            CancellationToken cancellationToken
        )
        {
            log.Entries.Add($"validator {context.Session.SessionId}");
            return Task.FromResult(
                !log.Refuse ? SessionRefreshValidationResult.Allow()
                : log.RevokeOnRefusal ? _Banned
                : SessionRefreshValidationResult.Reject()
            );
        }
    }

    private sealed class LoggingLifecycleHook(HookLog log) : ISessionLifecycleHook
    {
        public Task OnIssuedAsync(SessionRecord session, CancellationToken cancellationToken)
        {
            log.Entries.Add($"issued {session.SessionId}");
            return Task.CompletedTask;
        }

        public Task OnRotatedAsync(SessionRecord session, bool reusedWithinGrace, CancellationToken cancellationToken)
        {
            log.Entries.Add($"rotated {session.SessionId}");
            return Task.CompletedTask;
        }

        public Task OnReuseDetectedAsync(SessionRecord session, CancellationToken cancellationToken)
        {
            log.Entries.Add($"reuse {session.SessionId}");
            return Task.CompletedTask;
        }

        public Task OnRevokedAsync(
            Guid sessionId,
            SessionRevocationReason reason,
            string? detail,
            CancellationToken cancellationToken
        )
        {
            log.Entries.Add($"revoked {sessionId}");
            log.RevokedEvents.Add((sessionId, reason, detail));
            return Task.CompletedTask;
        }
    }
}
