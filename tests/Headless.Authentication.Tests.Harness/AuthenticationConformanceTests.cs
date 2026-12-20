// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// Shared provider conformance suite for Headless authentication challenge and session stores. Inherited by InMemory,
/// PostgreSQL, and SQL Server test suites so every provider proves identical semantics.
/// </summary>
public abstract class AuthenticationConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IAuthenticationFixture
{
    private const string _ActiveChallengePepper = "challenge-active-pepper-at-least-32-chars-long-001";
    private const string _PreviousChallengePepper = "challenge-previous-pepper-at-least-32-chars-long-000";
    private const string _ActiveSessionPepper = "session-active-pepper-at-least-32-chars-long-001";
    private const string _JwtSecret = "jwt-conformance-signing-key-at-least-32-bytes-long-001";

    protected TFixture Fixture { get; } = fixture;

    protected async Task<TestHostScope> CreateHostAsync(
        Action<SessionOptions>? configureSessions = null,
        Action<ChallengeOptions>? configureChallenges = null,
        FakeTimeProvider? clock = null
    )
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var challengesTable = $"auth_ch_{suffix}";
        var sessionsTable = $"auth_se_{suffix}";
        var timeProvider = clock ?? new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddHeadlessAuthentication(auth =>
        {
            Fixture.ConfigureStorage(auth, challengesTable, sessionsTable, timeProvider);
            auth.AddChallenges(c =>
            {
                c.ActiveKeyId = "v1";
                c.Pepper = _ActiveChallengePepper;
                c.DefaultTimeToLive = TimeSpan.FromMinutes(10);
                c.DefaultMaxAttempts = 5;
                configureChallenges?.Invoke(c);
            });
            auth.AddSessions(s =>
            {
                s.ActiveKeyId = "v1";
                s.Pepper = _ActiveSessionPepper;
                s.StandardIdleLifetime = TimeSpan.FromHours(1);
                s.StandardAbsoluteLifetime = TimeSpan.FromHours(4);
                s.PersistentIdleLifetime = TimeSpan.FromDays(7);
                s.PersistentAbsoluteLifetime = TimeSpan.FromDays(30);
                s.ShortLivedIdleLifetime = TimeSpan.FromMinutes(15);
                s.ShortLivedAbsoluteLifetime = TimeSpan.FromMinutes(30);
                s.GraceWindow = TimeSpan.FromSeconds(30);
                s.GracePolicy = SessionGracePolicy.Reissue;
                configureSessions?.Invoke(s);
            });
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.conformance.test";
                j.Audiences = ["conformance-api"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(15);
                j.AddSymmetricKey("k1", _JwtSecret);
            });
        });

        var provider = services.BuildServiceProvider();
        await Fixture.ProvisionSchemaAsync(provider, AbortToken);

        return new TestHostScope(provider, Fixture, challengesTable, sessionsTable, timeProvider);
    }

    [Fact]
    public async Task should_issue_verify_and_enforce_single_use_and_purpose_binding_on_challenges()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();

        var issued = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.SignInOtp,
                Target = "alice@example.com",
                TenantId = "tenant-a",
                SubjectId = "user-1",
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["channel"] = "email" },
            },
            AbortToken
        );

        issued.Secret.Should().HaveLength(6);

        // Wrong purpose must fail as NotFound and must not consume the challenge.
        var wrongPurpose = await challenges.VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = issued.ChallengeId,
                Purpose = ChallengePurpose.PasswordReset,
                Secret = issued.Secret,
            },
            AbortToken
        );
        wrongPurpose.Succeeded.Should().BeFalse();
        wrongPurpose.FailureReason.Should().Be(ChallengeVerifyFailureReason.NotFound);

        // Pre-tenant lookup (TenantId = null) succeeds and surfaces the stored tenant.
        var verified = await challenges.VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = issued.ChallengeId,
                Purpose = ChallengePurpose.SignInOtp,
                Secret = issued.Secret,
                TenantId = null,
            },
            AbortToken
        );
        verified.Succeeded.Should().BeTrue();
        verified.Challenge.Should().NotBeNull();
        verified.Challenge!.TenantId.Should().Be("tenant-a");
        verified.Challenge.SubjectId.Should().Be("user-1");
        verified.Challenge.Attempts.Should().Be(1);
        verified.Challenge.ConsumedAt.Should().NotBeNull();
        verified.Challenge.Metadata.Should().ContainKey("channel").WhoseValue.Should().Be("email");

        // Second verify of the same challenge fails as AlreadyConsumed.
        var replay = await challenges.VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = issued.ChallengeId,
                Purpose = ChallengePurpose.SignInOtp,
                Secret = issued.Secret,
            },
            AbortToken
        );
        replay.Succeeded.Should().BeFalse();
        replay.FailureReason.Should().Be(ChallengeVerifyFailureReason.AlreadyConsumed);
    }

    [Fact]
    public async Task should_expire_challenge_on_store_clock()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();

        var issued = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.EmailVerification,
                Target = "expire@example.com",
                TimeToLive = TimeSpan.FromMinutes(5),
            },
            AbortToken
        );

        await host.AdvanceAsync(TimeSpan.FromMinutes(6), AbortToken);

        var result = await challenges.VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = issued.ChallengeId,
                Purpose = ChallengePurpose.EmailVerification,
                Secret = issued.Secret,
            },
            AbortToken
        );

        result.Succeeded.Should().BeFalse();
        result.FailureReason.Should().Be(ChallengeVerifyFailureReason.Expired);
    }

    [Fact]
    public async Task should_increment_attempts_atomically_and_enforce_cap_under_concurrent_wrong_guesses()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();

        var issued = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.SignInOtp,
                Target = "race@example.com",
                MaxAttempts = 3,
            },
            AbortToken
        );

        var wrongCode = string.Equals(issued.Secret, "000000", StringComparison.Ordinal) ? "111111" : "000000";

        var tasks = Enumerable
            .Range(0, 15)
            .Select(_ =>
                challenges.VerifyAsync(
                    new ChallengeVerifyRequest
                    {
                        ChallengeId = issued.ChallengeId,
                        Purpose = ChallengePurpose.SignInOtp,
                        Secret = wrongCode,
                    },
                    AbortToken
                )
            )
            .ToArray();

        var results = await Task.WhenAll(tasks);

        results.Should().AllSatisfy(r => r.Succeeded.Should().BeFalse());
        results.Count(static r => r.FailureReason == ChallengeVerifyFailureReason.InvalidSecret).Should().Be(3);
        results.Count(static r => r.FailureReason == ChallengeVerifyFailureReason.MaxAttemptsExceeded).Should().Be(12);

        var stored = await store.GetAsync(issued.ChallengeId, AbortToken);
        stored.Should().NotBeNull();
        stored!.Attempts.Should().Be(3);
        stored.ConsumedAt.Should().BeNull();

        // Even the correct secret is now refused because attempts are exhausted.
        var afterCap = await challenges.VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = issued.ChallengeId,
                Purpose = ChallengePurpose.SignInOtp,
                Secret = issued.Secret,
            },
            AbortToken
        );
        afterCap.Succeeded.Should().BeFalse();
        afterCap.FailureReason.Should().Be(ChallengeVerifyFailureReason.MaxAttemptsExceeded);
    }

    [Fact]
    public async Task should_allow_strictly_one_winner_under_concurrent_valid_challenge_verifications()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();

        var issued = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.SignInMagicLink,
                Target = "winner@example.com",
                SecretKind = ChallengeSecretKind.OpaqueToken,
                MaxAttempts = 5,
            },
            AbortToken
        );

        var tasks = Enumerable
            .Range(0, 15)
            .Select(_ =>
                challenges.VerifyOpaqueTokenAsync(
                    ChallengePurpose.SignInMagicLink,
                    issued.Secret,
                    cancellationToken: AbortToken
                )
            )
            .ToArray();

        var results = await Task.WhenAll(tasks);

        results.Count(static r => r.Succeeded).Should().Be(1);
        results.Count(static r => r.FailureReason == ChallengeVerifyFailureReason.AlreadyConsumed).Should().Be(14);
    }

    [Fact]
    public async Task should_verify_by_target_invalidate_previous_and_purge_expired_challenges()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();

        var first = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.SignInOtp,
                Target = "target@example.com",
                TenantId = "tenant-b",
                InvalidateExistingForTarget = true,
            },
            AbortToken
        );

        var second = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.SignInOtp,
                Target = "target@example.com",
                TenantId = "tenant-b",
                InvalidateExistingForTarget = true,
            },
            AbortToken
        );

        // First challenge was invalidated by issuing the second.
        var firstVerify = await challenges.VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = first.ChallengeId,
                Purpose = ChallengePurpose.SignInOtp,
                Secret = first.Secret,
            },
            AbortToken
        );
        firstVerify.Succeeded.Should().BeFalse();
        firstVerify.FailureReason.Should().Be(ChallengeVerifyFailureReason.AlreadyConsumed);

        // VerifyByTarget without specifying tenant discovers and consumes the latest active challenge.
        var byTarget = await challenges.VerifyByTargetAsync(
            new ChallengeVerifyByTargetRequest
            {
                Purpose = ChallengePurpose.SignInOtp,
                Target = "target@example.com",
                Secret = second.Secret,
            },
            AbortToken
        );
        byTarget.Succeeded.Should().BeTrue();
        byTarget.Challenge!.ChallengeId.Should().Be(second.ChallengeId);
        byTarget.Challenge.TenantId.Should().Be("tenant-b");

        var purged = await challenges.PurgeExpiredAsync(100, AbortToken);
        purged.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task should_verify_challenge_across_pepper_key_rotation()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        await using var host = await CreateHostAsync(
            configureChallenges: c =>
            {
                c.ActiveKeyId = "v2";
                c.Pepper = _ActiveChallengePepper;
                c.PreviousPeppers["v1"] = _PreviousChallengePepper;
            },
            clock: clock
        );

        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var issued = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.Invitation,
                Target = "invitee@example.com",
                SecretKind = ChallengeSecretKind.OpaqueToken,
            },
            AbortToken
        );

        var verified = await challenges.VerifyOpaqueTokenAsync(
            ChallengePurpose.Invitation,
            issued.Secret,
            cancellationToken: AbortToken
        );
        verified.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_rotate_session_with_cas_and_reject_tampered_tokens_without_revoking()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var issued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("user-rot", "tenant-1", host.TimeProvider.GetUtcNow()),
                LifetimeClass = SessionLifetimeClass.Standard,
            },
            AbortToken
        );

        issued.Session.Generation.Should().Be(1);
        issued.RefreshToken.Should().StartWith("rt1.");

        // Tampered token must fail with InvalidToken and leave the live session untouched.
        var tampered = issued.RefreshToken[..^3] + "AAA";
        var tamperedResult = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = tampered },
            AbortToken
        );
        tamperedResult.Succeeded.Should().BeFalse();
        tamperedResult.FailureReason.Should().Be(SessionRefreshFailureReason.InvalidToken);
        (await sessions.IsActiveAsync(issued.Session.SessionId, AbortToken)).Should().BeTrue();

        // Legitimate rotation advances generation 1 -> 2 -> 3.
        var rot2 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        rot2.Succeeded.Should().BeTrue();
        rot2.ReusedWithinGrace.Should().BeFalse();
        rot2.Session!.Generation.Should().Be(2);
        rot2.Session.RotatedAt.Should().NotBeNull();
        rot2.RefreshToken.Should().NotBe(issued.RefreshToken);

        var rot3 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = rot2.RefreshToken! },
            AbortToken
        );
        rot3.Succeeded.Should().BeTrue();
        rot3.Session!.Generation.Should().Be(3);
    }

    [Fact]
    public async Task should_reissue_current_generation_inside_grace_window_under_reissue_policy()
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.GraceWindow = TimeSpan.FromSeconds(30);
            s.GracePolicy = SessionGracePolicy.Reissue;
        });
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var issued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("user-grace-reissue", "t1", host.TimeProvider.GetUtcNow()),
            },
            AbortToken
        );

        var rot2 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        rot2.Succeeded.Should().BeTrue();
        rot2.Session!.Generation.Should().Be(2);

        // Advance 10s (still within 30s grace window) and replay gen-1 token.
        await host.AdvanceAsync(TimeSpan.FromSeconds(10), AbortToken);

        var graceReplay = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        graceReplay.Succeeded.Should().BeTrue();
        graceReplay.ReusedWithinGrace.Should().BeTrue();
        graceReplay.Session!.Generation.Should().Be(2);
        graceReplay.RefreshToken.Should().Be(rot2.RefreshToken);

        // Advancing another 25s puts total elapsed since rotation at 35s > 30s (grace must NOT have been extended).
        await host.AdvanceAsync(TimeSpan.FromSeconds(25), AbortToken);

        var outsideGrace = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        outsideGrace.Succeeded.Should().BeFalse();
        outsideGrace.FailureReason.Should().Be(SessionRefreshFailureReason.TokenReuseDetected);

        // Whole chain is now revoked; even the gen-2 token fails.
        var afterRevoke = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = rot2.RefreshToken! },
            AbortToken
        );
        afterRevoke.Succeeded.Should().BeFalse();
        afterRevoke.FailureReason.Should().Be(SessionRefreshFailureReason.Revoked);
        (await sessions.IsActiveAsync(issued.Session.SessionId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_return_conflict_inside_grace_window_without_revoking_under_conflict_policy()
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.GraceWindow = TimeSpan.FromSeconds(30);
            s.GracePolicy = SessionGracePolicy.Conflict;
        });
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var issued = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("user-grace-409", "t1", host.TimeProvider.GetUtcNow()) },
            AbortToken
        );

        var rot2 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        rot2.Succeeded.Should().BeTrue();

        // Presenting gen-1 inside grace under Conflict returns ConcurrentRefreshConflict and keeps session alive.
        var conflict = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        conflict.Succeeded.Should().BeFalse();
        conflict.FailureReason.Should().Be(SessionRefreshFailureReason.ConcurrentRefreshConflict);
        (await sessions.IsActiveAsync(issued.Session.SessionId, AbortToken)).Should().BeTrue();

        // Presenting current gen-2 token still advances cleanly to gen-3.
        var rot3 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = rot2.RefreshToken! },
            AbortToken
        );
        rot3.Succeeded.Should().BeTrue();
        rot3.Session!.Generation.Should().Be(3);

        // Presenting gen-1 (now 2 behind) immediately triggers reuse revocation even inside grace window.
        var twoBehind = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        twoBehind.Succeeded.Should().BeFalse();
        twoBehind.FailureReason.Should().Be(SessionRefreshFailureReason.TokenReuseDetected);
        (await sessions.IsActiveAsync(issued.Session.SessionId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_handle_concurrent_refreshes_safely_without_revoking_session()
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.GraceWindow = TimeSpan.FromSeconds(30);
            s.GracePolicy = SessionGracePolicy.Conflict;
        });
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var issued = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("user-race", "t1", host.TimeProvider.GetUtcNow()) },
            AbortToken
        );

        var results = await Task.WhenAll(
            Enumerable
                .Range(0, 10)
                .Select(async _ =>
                {
                    await using var s = host.Services.CreateAsyncScope();
                    var mgr = s.ServiceProvider.GetRequiredService<ISessionManager>();
                    return await mgr.RefreshAsync(
                        new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
                        AbortToken
                    );
                })
        );

        results.Count(static r => r.Succeeded).Should().Be(1);
        results
            .Count(static r => r.FailureReason == SessionRefreshFailureReason.ConcurrentRefreshConflict)
            .Should()
            .Be(9);
        (await sessions.IsActiveAsync(issued.Session.SessionId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_preserve_absolute_deadline_and_lifetime_class_across_rotations()
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.StandardIdleLifetime = TimeSpan.FromHours(1);
            s.StandardAbsoluteLifetime = TimeSpan.FromHours(2);
            s.PersistentIdleLifetime = TimeSpan.FromDays(10);
            s.PersistentAbsoluteLifetime = TimeSpan.FromDays(30);
        });
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var issued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("user-abs", "t1", host.TimeProvider.GetUtcNow()),
                LifetimeClass = SessionLifetimeClass.Standard,
            },
            AbortToken
        );

        var originalSpan = issued.Session.AbsoluteExpiresAt - issued.Session.CreatedAt;
        originalSpan.Should().Be(TimeSpan.FromHours(2));

        // Refresh at +50m: idle slides by 1h (clamped to absolute), lifetime class stays Standard, absolute span unchanged.
        await host.AdvanceAsync(TimeSpan.FromMinutes(50), AbortToken);
        var rot2 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        rot2.Succeeded.Should().BeTrue();
        rot2.Session!.LifetimeClass.Should().Be(SessionLifetimeClass.Standard);
        (rot2.Session.AbsoluteExpiresAt - rot2.Session.CreatedAt).Should().Be(originalSpan);
        rot2.Session.IdleExpiresAt.Should().BeOnOrBefore(rot2.Session.AbsoluteExpiresAt);

        // Refresh again at +1h40m total: idle clamps tightly to AbsoluteExpiresAt without extending it.
        await host.AdvanceAsync(TimeSpan.FromMinutes(50), AbortToken);
        var rot3 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = rot2.RefreshToken! },
            AbortToken
        );
        rot3.Succeeded.Should().BeTrue();
        (rot3.Session!.AbsoluteExpiresAt - rot3.Session.CreatedAt).Should().Be(originalSpan);
        rot3.Session.IdleExpiresAt.Should().Be(rot3.Session.AbsoluteExpiresAt);

        // Past 2h absolute deadline -> AbsoluteExpired.
        await host.AdvanceAsync(TimeSpan.FromMinutes(25), AbortToken);
        var expired = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = rot3.RefreshToken! },
            AbortToken
        );
        expired.Succeeded.Should().BeFalse();
        expired.FailureReason.Should().Be(SessionRefreshFailureReason.AbsoluteExpired);
    }

    [Fact]
    public async Task should_expire_session_on_idle_timeout()
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.StandardIdleLifetime = TimeSpan.FromMinutes(30);
            s.StandardAbsoluteLifetime = TimeSpan.FromHours(5);
        });
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var issued = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("user-idle", "t1", host.TimeProvider.GetUtcNow()) },
            AbortToken
        );

        await host.AdvanceAsync(TimeSpan.FromMinutes(31), AbortToken);

        var expired = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        expired.Succeeded.Should().BeFalse();
        expired.FailureReason.Should().Be(SessionRefreshFailureReason.IdleExpired);
    }

    [Fact]
    public async Task should_carry_factor_proof_timestamps_across_rotation_and_merge_step_up()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var pwdProvedAt = host.TimeProvider.GetUtcNow();
        var issued = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("user-stepup", "t1", pwdProvedAt) },
            AbortToken
        );

        var totpProvedAt = pwdProvedAt.AddMinutes(5);
        var steppedUp = await sessions.StepUpAsync(
            new SessionStepUpRequest
            {
                SessionId = issued.Session.SessionId,
                Proofs =
                [
                    new AuthenticationMethodProof
                    {
                        Method = AuthenticationMethodNames.Totp,
                        AssuranceLevel = AssuranceLevel.Aal2,
                        ProvedAt = totpProvedAt,
                    },
                ],
            },
            AbortToken
        );

        steppedUp.Should().NotBeNull();
        steppedUp!.Session.AssuranceLevel.Should().Be(AssuranceLevel.Aal2);
        steppedUp.Session.GetFactorProvedAt(AuthenticationMethodNames.Password).Should().Be(pwdProvedAt);
        steppedUp.Session.GetFactorProvedAt(AuthenticationMethodNames.Totp).Should().Be(totpProvedAt);

        // Rotate the session and verify BOTH factor proof timestamps are preserved intact.
        var rotated = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        rotated.Succeeded.Should().BeTrue();
        rotated.Session!.AssuranceLevel.Should().Be(AssuranceLevel.Aal2);
        rotated.Session.GetFactorProvedAt(AuthenticationMethodNames.Password).Should().Be(pwdProvedAt);
        rotated.Session.GetFactorProvedAt(AuthenticationMethodNames.Totp).Should().Be(totpProvedAt);
    }

    [Fact]
    public async Task should_bind_impersonation_to_admin_chain_across_admin_rotations_and_cascade_on_admin_revoke()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();

        var adminIssued = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("admin-1", "t1", host.TimeProvider.GetUtcNow()) },
            AbortToken
        );

        var impIssued = await impersonation.StartAsync(
            new ImpersonationStartRequest
            {
                ImpersonatorSessionId = adminIssued.Session.SessionId,
                TargetSubject = _MakeSubject("customer-42", "t1", host.TimeProvider.GetUtcNow()),
                Reason = "Support ticket #100",
            },
            AbortToken
        );

        impIssued.Session.Impersonation.Should().NotBeNull();
        impIssued.Session.Impersonation!.ImpersonatorSessionId.Should().Be(adminIssued.Session.SessionId);
        impIssued.Session.Impersonation.ActorChain.SubjectId.Should().Be("admin-1");

        // Admin rotates their own session multiple times (gen 1 -> 2 -> 3); impersonation MUST stay active!
        var adminRot2 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = adminIssued.RefreshToken },
            AbortToken
        );
        adminRot2.Succeeded.Should().BeTrue();

        var adminRot3 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = adminRot2.RefreshToken! },
            AbortToken
        );
        adminRot3.Succeeded.Should().BeTrue();

        (await sessions.IsActiveAsync(impIssued.Session.SessionId, AbortToken)).Should().BeTrue();

        var impRot2 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = impIssued.RefreshToken },
            AbortToken
        );
        impRot2.Succeeded.Should().BeTrue();

        // Revoking the admin's session chain immediately ends the impersonation session.
        (await sessions.RevokeAsync(adminIssued.Session.SessionId, SessionRevocationReason.UserSignOut, AbortToken))
            .Should()
            .BeTrue();

        (await sessions.IsActiveAsync(impIssued.Session.SessionId, AbortToken)).Should().BeFalse();

        var impAfterAdminRevoke = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = impRot2.RefreshToken! },
            AbortToken
        );
        impAfterAdminRevoke.Succeeded.Should().BeFalse();
        impAfterAdminRevoke
            .FailureReason.Should()
            .BeOneOf(SessionRefreshFailureReason.Revoked, SessionRefreshFailureReason.ParentSessionInactive);
    }

    [Fact]
    public async Task should_list_revoke_all_except_current_and_purge_expired_sessions()
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.RevokedRetention = TimeSpan.FromMinutes(10);
        });
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var s1 = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("multi-user", "t1", host.TimeProvider.GetUtcNow()) },
            AbortToken
        );
        var s2 = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("multi-user", "t1", host.TimeProvider.GetUtcNow()) },
            AbortToken
        );

        var active = await sessions.ListActiveForSubjectAsync("multi-user", "t1", AbortToken);
        active.Should().HaveCount(2);

        var revokedCount = await sessions.RevokeAllForSubjectAsync(
            "multi-user",
            "t1",
            SessionRevocationReason.AdminRevoked,
            exceptSessionId: s1.Session.SessionId,
            AbortToken
        );
        revokedCount.Should().Be(1);
        (await sessions.IsActiveAsync(s1.Session.SessionId, AbortToken)).Should().BeTrue();
        (await sessions.IsActiveAsync(s2.Session.SessionId, AbortToken)).Should().BeFalse();

        // Revoked s2 stays retained until RevokedRetention elapses.
        (await sessions.PurgeExpiredAsync(100, AbortToken)).Should().Be(0);

        await host.AdvanceAsync(TimeSpan.FromMinutes(15), AbortToken);
        (await sessions.PurgeExpiredAsync(100, AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_reject_non_portable_keys_across_providers()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();

        var trailingSpace = () =>
            challenges.IssueAsync(
                new ChallengeIssueRequest { Purpose = ChallengePurpose.SignInOtp, Target = "alice@example.com " },
                AbortToken
            );
        await trailingSpace.Should().ThrowAsync<ArgumentException>();

        var nulChar = () =>
            challenges.IssueAsync(
                new ChallengeIssueRequest { Purpose = ChallengePurpose.SignInOtp, Target = "alice\0@example.com" },
                AbortToken
            );
        await nulChar.Should().ThrowAsync<ArgumentException>();
    }

    private static VerifiedSubject _MakeSubject(string subjectId, string? tenantId, DateTimeOffset provedAt) =>
        new()
        {
            SubjectId = subjectId,
            TenantId = tenantId,
            Proofs =
            [
                new AuthenticationMethodProof
                {
                    Method = AuthenticationMethodNames.Password,
                    AssuranceLevel = AssuranceLevel.Aal1,
                    ProvedAt = provedAt,
                },
            ],
        };

    protected sealed class TestHostScope(
        ServiceProvider services,
        TFixture fixture,
        string challengesTable,
        string sessionsTable,
        FakeTimeProvider timeProvider
    ) : IAsyncDisposable
    {
        public ServiceProvider Services { get; } = services;
        public FakeTimeProvider TimeProvider { get; } = timeProvider;

        public Task AdvanceAsync(TimeSpan by, CancellationToken cancellationToken) =>
            fixture.AdvanceStoreClockAsync(by, challengesTable, sessionsTable, TimeProvider, cancellationToken);

        public ValueTask DisposeAsync() => Services.DisposeAsync();
    }
}
