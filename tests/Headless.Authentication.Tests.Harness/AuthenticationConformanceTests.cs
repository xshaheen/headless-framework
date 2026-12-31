// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.Authentication;
using Headless.Authentication.AspNetCore;
using Headless.Encryption;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using SetCookieHeaderValue = Microsoft.Net.Http.Headers.SetCookieHeaderValue;

namespace Tests;

/// <summary>
/// Shared provider conformance suite for Headless authentication challenge and session stores. Inherited by InMemory,
/// PostgreSQL, and SQL Server test suites so every provider proves identical semantics.
/// </summary>
public abstract partial class AuthenticationConformanceTests<TFixture>(TFixture fixture) : TestBase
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
        Action<HeadlessAuthenticationSetupBuilder>? configureExtra = null,
        FakeTimeProvider? clock = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var challengesTable = $"auth_ch_{suffix}";
        var sessionsTable = $"auth_se_{suffix}";
        var authenticatorsTable = $"auth_au_{suffix}";
        var recoveryCodesTable = $"auth_rc_{suffix}";
        var timeProvider = clock ?? new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton<IFieldEncryptor, TestFieldEncryptor>();
        services.AddHeadlessAuthentication(auth =>
        {
            Fixture.ConfigureStorage(
                auth,
                challengesTable,
                sessionsTable,
                authenticatorsTable,
                recoveryCodesTable,
                timeProvider
            );
            auth.AddTotp(t =>
            {
                t.Issuer = "ConformanceAuth";
                t.SetupLifetime = TimeSpan.FromMinutes(15);
                t.AllowedDriftSteps = 1;
                t.RecoveryCodeCount = 10;
            });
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
            configureExtra?.Invoke(auth);
        });
        configureServices?.Invoke(services);

        var provider = services.BuildServiceProvider();
        await Fixture.ProvisionSchemaAsync(provider, AbortToken);

        return new TestHostScope(
            provider,
            Fixture,
            challengesTable,
            sessionsTable,
            authenticatorsTable,
            recoveryCodesTable,
            timeProvider
        );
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

        // First challenge was invalidated (revoked) by issuing the second.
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
        firstVerify.FailureReason.Should().Be(ChallengeVerifyFailureReason.Revoked);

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

        var impStart = await impersonation.StartAsync(
            new ImpersonationStartRequest
            {
                ImpersonatorSessionId = adminIssued.Session.SessionId,
                TargetSubject = _MakeSubject("customer-42", "t1", host.TimeProvider.GetUtcNow()),
                Reason = "Support ticket #100",
                AllowRefresh = true,
            },
            AbortToken
        );

        impStart.Succeeded.Should().BeTrue();
        var impIssued = impStart.Session!;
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
        (
            await sessions.RevokeAsync(
                adminIssued.Session.SessionId,
                SessionRevocationReason.UserSignOut,
                cancellationToken: AbortToken
            )
        )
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

        var active = await sessions.ListActiveForSubjectAsync("multi-user", "t1", cancellationToken: AbortToken);
        active.Should().HaveCount(2);

        var revoked = await sessions.RevokeAllForSubjectAsync(
            "multi-user",
            "t1",
            SessionRevocationReason.AdminRevoked,
            exceptSessionId: s1.Session.SessionId,
            cancellationToken: AbortToken
        );
        revoked.Should().ContainSingle().Which.SessionId.Should().Be(s2.Session.SessionId);
        (await sessions.IsActiveAsync(s1.Session.SessionId, AbortToken)).Should().BeTrue();
        (await sessions.IsActiveAsync(s2.Session.SessionId, AbortToken)).Should().BeFalse();

        // Revoked s2 stays retained until RevokedRetention elapses.
        (await sessions.PurgeExpiredAsync(100, AbortToken)).Should().Be(0);

        await host.AdvanceAsync(TimeSpan.FromMinutes(15), AbortToken);
        (await sessions.PurgeExpiredAsync(100, AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_preserve_requested_reason_and_detail_on_matching_descendant_during_revoke_all()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();
        var now = host.TimeProvider.GetUtcNow();

        // Chain: root (same-subject) -> selfChild (same-subject)
        //        root (same-subject) -> hop1 (other-subject) -> hop2 (same-subject) -> hop3 (leaf-subject)
        var root = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("same-subject", "t1", now) },
            AbortToken
        );
        var selfChild = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = root.Session.SessionId,
                    TargetSubject = _MakeSubject("same-subject", "t1", now),
                    Reason = "Direct descendant with matching subject",
                },
                AbortToken
            )
        ).Session!;
        var hop1 = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = root.Session.SessionId,
                    TargetSubject = _MakeSubject("other-subject", "t1", now),
                    Reason = "Intermediate non-matching subject",
                },
                AbortToken
            )
        ).Session!;
        var hop2 = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = hop1.Session.SessionId,
                    TargetSubject = _MakeSubject("same-subject", "t1", now),
                    Reason = "Multi-hop descendant with matching subject",
                },
                AbortToken
            )
        ).Session!;
        var hop3 = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = hop2.Session.SessionId,
                    TargetSubject = _MakeSubject("leaf-subject", "t1", now),
                    Reason = "Non-matching leaf under matching descendant",
                },
                AbortToken
            )
        ).Session!;

        var revoked = await sessions.RevokeAllForSubjectAsync(
            "same-subject",
            "t1",
            SessionRevocationReason.AdminRevoked,
            revocationDetail: "Account compromised",
            revokedBySubjectId: "sec-ops",
            cancellationToken: AbortToken
        );

        revoked.Should().HaveCount(5);
        revoked
            .Select(static s => s.SessionId)
            .Should()
            .BeEquivalentTo([
                root.Session.SessionId,
                selfChild.Session.SessionId,
                hop1.Session.SessionId,
                hop2.Session.SessionId,
                hop3.Session.SessionId,
            ]);

        var revokedById = revoked.ToDictionary(static s => s.SessionId);

        foreach (
            var matchingId in new[] { root.Session.SessionId, selfChild.Session.SessionId, hop2.Session.SessionId }
        )
        {
            var returned = revokedById[matchingId];
            returned.IsRevoked.Should().BeTrue();
            returned.RevocationReason.Should().Be(SessionRevocationReason.AdminRevoked);
            returned.RevocationDetail.Should().Be("Account compromised");
            returned.RevokedBySubjectId.Should().Be("sec-ops");

            var row = await sessions.GetAsync(matchingId, AbortToken);
            row.Should().NotBeNull();
            row!.IsRevoked.Should().BeTrue();
            row.RevocationReason.Should().Be(SessionRevocationReason.AdminRevoked);
            row.RevocationDetail.Should().Be("Account compromised");
            row.RevokedBySubjectId.Should().Be("sec-ops");
        }

        foreach (var cascadedId in new[] { hop1.Session.SessionId, hop3.Session.SessionId })
        {
            var returned = revokedById[cascadedId];
            returned.IsRevoked.Should().BeTrue();
            returned.RevocationReason.Should().Be(SessionRevocationReason.ParentSessionRevoked);
            returned.RevocationDetail.Should().BeNull();
            returned.RevokedBySubjectId.Should().Be("sec-ops");

            var row = await sessions.GetAsync(cascadedId, AbortToken);
            row.Should().NotBeNull();
            row!.IsRevoked.Should().BeTrue();
            row.RevocationReason.Should().Be(SessionRevocationReason.ParentSessionRevoked);
            row.RevocationDetail.Should().BeNull();
            row.RevokedBySubjectId.Should().Be("sec-ops");
        }

        // Excluding a child session still cascades ParentSessionRevoked when its parent is revoked.
        var root2 = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("except-subject", "t1", now) },
            AbortToken
        );
        var child2 = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = root2.Session.SessionId,
                    TargetSubject = _MakeSubject("except-subject", "t1", now),
                    Reason = "Excluded descendant",
                },
                AbortToken
            )
        ).Session!;

        var revokedExcept = await sessions.RevokeAllForSubjectAsync(
            "except-subject",
            "t1",
            SessionRevocationReason.AdminRevoked,
            revocationDetail: "Parent revoked",
            revokedBySubjectId: "sec-ops",
            exceptSessionId: child2.Session.SessionId,
            cancellationToken: AbortToken
        );

        revokedExcept.Should().HaveCount(2);
        var revokedExceptById = revokedExcept.ToDictionary(static s => s.SessionId);
        revokedExceptById[root2.Session.SessionId].RevocationReason.Should().Be(SessionRevocationReason.AdminRevoked);
        revokedExceptById[root2.Session.SessionId].RevocationDetail.Should().Be("Parent revoked");
        revokedExceptById[child2.Session.SessionId]
            .RevocationReason.Should()
            .Be(SessionRevocationReason.ParentSessionRevoked);
        revokedExceptById[child2.Session.SessionId].RevocationDetail.Should().BeNull();

        var root2Row = await sessions.GetAsync(root2.Session.SessionId, AbortToken);
        root2Row!.RevocationReason.Should().Be(SessionRevocationReason.AdminRevoked);
        root2Row.RevocationDetail.Should().Be("Parent revoked");
        var child2Row = await sessions.GetAsync(child2.Session.SessionId, AbortToken);
        child2Row!.RevocationReason.Should().Be(SessionRevocationReason.ParentSessionRevoked);
        child2Row.RevocationDetail.Should().BeNull();
    }

    [Fact]
    public async Task should_return_only_active_session_ids_in_batch_get_active_ids()
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.StandardIdleLifetime = TimeSpan.FromMinutes(10);
            s.StandardAbsoluteLifetime = TimeSpan.FromMinutes(30);
        });
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var store = host.Services.GetRequiredService<ISessionStore>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();
        var now = host.TimeProvider.GetUtcNow();

        // Empty input returns empty immediately on both manager and store.
        (await sessions.GetActiveIdsAsync([], AbortToken)).Should().BeEmpty();
        (await store.GetActiveIdsAsync([], AbortToken)).Should().BeEmpty();

        // Sessions that will become idle-expired and absolute-expired after advancing 15 minutes.
        var idleExpired = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("batch-idle", "t1", now),
                CustomIdleLifetime = TimeSpan.FromMinutes(5),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(60),
            },
            AbortToken
        );
        var absoluteExpired = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("batch-abs", "t1", now),
                CustomIdleLifetime = TimeSpan.FromMinutes(10),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(10),
            },
            AbortToken
        );
        var expiredAdmin = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("batch-expired-admin", "t1", now),
                CustomIdleLifetime = TimeSpan.FromMinutes(5),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(60),
            },
            AbortToken
        );
        var orphanedImpersonation = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = expiredAdmin.Session.SessionId,
                    TargetSubject = _MakeSubject("batch-orphan-target", "t1", now),
                    Reason = "Parent expires before child",
                    Duration = TimeSpan.FromMinutes(30),
                },
                AbortToken
            )
        ).Session!;

        await host.AdvanceAsync(TimeSpan.FromMinutes(15), AbortToken);

        // Fresh active sessions (direct + active impersonation) and one explicitly revoked session.
        var later = host.TimeProvider.GetUtcNow();
        var active1 = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("batch-active-1", "t1", later) },
            AbortToken
        );
        var active2 = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("batch-active-2", "t1", later) },
            AbortToken
        );
        var activeImpersonation = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = active1.Session.SessionId,
                    TargetSubject = _MakeSubject("batch-imp-target", "t1", later),
                    Reason = "Active impersonation",
                },
                AbortToken
            )
        ).Session!;
        var revoked = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("batch-revoked", "t1", later) },
            AbortToken
        );
        (await sessions.RevokeAsync(revoked.Session.SessionId, cancellationToken: AbortToken)).Should().BeTrue();

        var unknownId = Guid.NewGuid();
        Guid[] candidates =
        [
            active1.Session.SessionId,
            active1.Session.SessionId, // duplicate
            active2.Session.SessionId,
            activeImpersonation.Session.SessionId,
            revoked.Session.SessionId,
            idleExpired.Session.SessionId,
            absoluteExpired.Session.SessionId,
            expiredAdmin.Session.SessionId,
            orphanedImpersonation.Session.SessionId,
            unknownId,
            Guid.Empty,
        ];

        var activeFromManager = await sessions.GetActiveIdsAsync(candidates, AbortToken);
        var activeFromStore = await store.GetActiveIdsAsync(candidates, AbortToken);

        Guid[] expected = [active1.Session.SessionId, active2.Session.SessionId, activeImpersonation.Session.SessionId];
        activeFromManager.Should().BeEquivalentTo(expected);
        activeFromStore.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task should_return_exact_revoked_records_skip_expired_and_fire_hooks_on_bulk_revocation()
    {
        await using var host = await CreateHostAsync(
            configureSessions: s =>
            {
                s.StandardIdleLifetime = TimeSpan.FromMinutes(10);
                s.StandardAbsoluteLifetime = TimeSpan.FromMinutes(30);
            },
            configureExtra: auth => auth.AddLifecycleHook<RecordingLifecycleHook>()
        );
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();
        var hook = (RecordingLifecycleHook)scope.ServiceProvider.GetServices<ISessionLifecycleHook>().Single();
        var now = host.TimeProvider.GetUtcNow();

        // Issue sessions that will expire before bulk revocation.
        var idleExpired = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("bulk-user", "t1", now) with { AccountId = "acc-1", AccountType = "member" },
                CustomIdleLifetime = TimeSpan.FromMinutes(5),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(60),
            },
            AbortToken
        );
        var absExpired = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("bulk-user", "t1", now) with { AccountId = "acc-1", AccountType = "member" },
                CustomIdleLifetime = TimeSpan.FromMinutes(10),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(10),
            },
            AbortToken
        );
        var expiredAdmin = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("bulk-expired-admin", "t1", now),
                CustomIdleLifetime = TimeSpan.FromMinutes(5),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(60),
            },
            AbortToken
        );
        var expiredParentImp = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = expiredAdmin.Session.SessionId,
                    TargetSubject = _MakeSubject("bulk-user", "t1", now) with
                    {
                        AccountId = "acc-1",
                        AccountType = "member",
                    },
                    Reason = "Parent expires before child",
                    Duration = TimeSpan.FromMinutes(30),
                },
                AbortToken
            )
        ).Session!;

        // An active matching admin whose impersonation child expires first: the cascade must skip the expired child.
        var activeAdmin = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("bulk-user", "t1", now) with { AccountId = "acc-1", AccountType = "member" },
                CustomIdleLifetime = TimeSpan.FromMinutes(60),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(120),
            },
            AbortToken
        );
        var expiredChildImp = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = activeAdmin.Session.SessionId,
                    TargetSubject = _MakeSubject("expired-child-target", "t1", now),
                    Reason = "Child expires before parent",
                    Duration = TimeSpan.FromMinutes(5),
                },
                AbortToken
            )
        ).Session!;

        await host.AdvanceAsync(TimeSpan.FromMinutes(15), AbortToken);
        var later = host.TimeProvider.GetUtcNow();

        // Already-revoked session should not be returned again.
        var alreadyRevoked = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("bulk-user", "t1", later) with { AccountId = "acc-1", AccountType = "member" },
            },
            AbortToken
        );
        await sessions.RevokeAsync(
            alreadyRevoked.Session.SessionId,
            SessionRevocationReason.UserSignOut,
            cancellationToken: AbortToken
        );

        // Active sessions across tenants/accounts + excluded session + cascaded impersonation child.
        var matching1 = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("bulk-user", "t1", later) with { AccountId = "acc-1", AccountType = "member" },
            },
            AbortToken
        );
        var matching2 = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("bulk-user", "t1", later) with { AccountId = "acc-1", AccountType = "member" },
            },
            AbortToken
        );
        var kept = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("bulk-user", "t1", later) with { AccountId = "acc-1", AccountType = "member" },
            },
            AbortToken
        );
        var otherAccount = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("bulk-user", "t1", later) with { AccountId = "acc-2", AccountType = "member" },
            },
            AbortToken
        );
        var otherTenant = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("bulk-user", "t2", later) with { AccountId = "acc-1", AccountType = "member" },
            },
            AbortToken
        );
        var childImp = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = matching1.Session.SessionId,
                    TargetSubject = _MakeSubject("impersonated-target", "t2", later) with
                    {
                        AccountId = "acc-target",
                        AccountType = "customer",
                    },
                    Reason = "Support impersonation",
                },
                AbortToken
            )
        ).Session!;

        hook.RevokedEvents.Clear();

        var revoked = await sessions.RevokeAllForSubjectAsync(
            subjectId: "bulk-user",
            tenantId: "t1",
            reason: SessionRevocationReason.SecurityStampChanged,
            exceptSessionId: kept.Session.SessionId,
            accountId: "acc-1",
            revocationDetail: "password_change",
            revokedBySubjectId: "bulk-user",
            cancellationToken: AbortToken
        );

        revoked.Should().HaveCount(4);
        var byId = revoked.ToDictionary(static s => s.SessionId);
        byId.Keys.Should()
            .BeEquivalentTo([
                matching1.Session.SessionId,
                matching2.Session.SessionId,
                activeAdmin.Session.SessionId,
                childImp.Session.SessionId,
            ]);

        foreach (
            var rootId in new[]
            {
                matching1.Session.SessionId,
                matching2.Session.SessionId,
                activeAdmin.Session.SessionId,
            }
        )
        {
            var r = byId[rootId];
            r.SubjectId.Should().Be("bulk-user");
            r.TenantId.Should().Be("t1");
            r.AccountId.Should().Be("acc-1");
            r.AccountType.Should().Be("member");
            r.RevocationReason.Should().Be(SessionRevocationReason.SecurityStampChanged);
            r.RevocationDetail.Should().Be("password_change");
            r.RevokedBySubjectId.Should().Be("bulk-user");
            r.RevokedAt.Should().NotBeNull();
        }

        var childRevoked = byId[childImp.Session.SessionId];
        childRevoked.SubjectId.Should().Be("impersonated-target");
        childRevoked.TenantId.Should().Be("t2");
        childRevoked.AccountId.Should().Be("acc-target");
        childRevoked.AccountType.Should().Be("customer");
        childRevoked.RevocationReason.Should().Be(SessionRevocationReason.ParentSessionRevoked);
        childRevoked.RevocationDetail.Should().BeNull();
        childRevoked.RevokedBySubjectId.Should().Be("bulk-user");
        childRevoked.RevokedAt.Should().NotBeNull();

        // Already-revoked and expired sessions must not be returned or notified.
        byId.Keys.Should()
            .NotContain([
                alreadyRevoked.Session.SessionId,
                idleExpired.Session.SessionId,
                absExpired.Session.SessionId,
                expiredParentImp.Session.SessionId,
                expiredChildImp.Session.SessionId,
            ]);

        // Already-expired sessions must remain untouched in storage (RevokedAt stays null, original expiry preserved).
        foreach (
            var expiredId in new[]
            {
                idleExpired.Session.SessionId,
                absExpired.Session.SessionId,
                expiredParentImp.Session.SessionId,
                expiredChildImp.Session.SessionId,
            }
        )
        {
            var expiredRow = await sessions.GetAsync(expiredId, AbortToken);
            expiredRow.Should().NotBeNull();
            expiredRow!.RevokedAt.Should().BeNull();
            expiredRow.RevocationReason.Should().BeNull();
            expiredRow.RevocationDetail.Should().BeNull();
            expiredRow.RevokedBySubjectId.Should().BeNull();
        }

        var listedWithEnded = await sessions.ListForSubjectAsync(
            new SessionListQuery
            {
                SubjectId = "bulk-user",
                TenantId = "t1",
                AccountId = "acc-1",
                IncludeEnded = true,
                Limit = 50,
            },
            AbortToken
        );
        listedWithEnded
            .Items.Where(s =>
                s.SessionId == idleExpired.Session.SessionId
                || s.SessionId == absExpired.Session.SessionId
                || s.SessionId == expiredParentImp.Session.SessionId
            )
            .Should()
            .HaveCount(3)
            .And.OnlyContain(static s => s.RevokedAt == null && s.RevocationReason == null);

        // Non-matching / excluded sessions stay active.
        (await sessions.IsActiveAsync(kept.Session.SessionId, AbortToken)).Should().BeTrue();
        (await sessions.IsActiveAsync(otherAccount.Session.SessionId, AbortToken)).Should().BeTrue();
        (await sessions.IsActiveAsync(otherTenant.Session.SessionId, AbortToken)).Should().BeTrue();

        // Lifecycle hook fired for each revoked session with its effective reason and detail.
        hook.RevokedEvents.Should()
            .BeEquivalentTo([
                (matching1.Session.SessionId, SessionRevocationReason.SecurityStampChanged, (string?)"password_change"),
                (matching2.Session.SessionId, SessionRevocationReason.SecurityStampChanged, (string?)"password_change"),
                (
                    activeAdmin.Session.SessionId,
                    SessionRevocationReason.SecurityStampChanged,
                    (string?)"password_change"
                ),
                (childImp.Session.SessionId, SessionRevocationReason.ParentSessionRevoked, (string?)null),
            ]);
    }

    [Fact]
    public async Task should_revoke_active_session_by_refresh_token_and_ignore_invalid_revoked_or_expired_tokens()
    {
        const string rotatedPepper = "session-rotated-pepper-for-revoke-token-test-002";
        var monitor = new MutableSessionOptionsMonitor(
            new SessionOptions
            {
                ActiveKeyId = "v1",
                Pepper = _ActiveSessionPepper,
                StandardIdleLifetime = TimeSpan.FromMinutes(10),
                StandardAbsoluteLifetime = TimeSpan.FromMinutes(30),
                GraceWindow = TimeSpan.Zero,
            }
        );

        await using var host = await CreateHostAsync(
            configureExtra: auth => auth.AddLifecycleHook<RecordingLifecycleHook>(),
            configureServices: services =>
                services.Replace(ServiceDescriptor.Singleton<IOptionsMonitor<SessionOptions>>(monitor))
        );
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();
        var hook = (RecordingLifecycleHook)scope.ServiceProvider.GetServices<ISessionLifecycleHook>().Single();
        var now = host.TimeProvider.GetUtcNow();

        // 1. Expired sessions (idle and absolute) must return null and remain untouched.
        var idleExpired = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("rt-revoke-user", "t1", now),
                CustomIdleLifetime = TimeSpan.FromMinutes(5),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(60),
            },
            AbortToken
        );
        var absExpired = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("rt-revoke-user", "t1", now),
                CustomIdleLifetime = TimeSpan.FromMinutes(10),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(10),
            },
            AbortToken
        );

        await host.AdvanceAsync(TimeSpan.FromMinutes(15), AbortToken);
        var later = host.TimeProvider.GetUtcNow();

        var active = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("rt-revoke-user", "t1", later) },
            AbortToken
        );
        var activeChild = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = active.Session.SessionId,
                    TargetSubject = _MakeSubject("rt-revoke-child", "t1", later),
                    Reason = "Active child",
                },
                AbortToken
            )
        ).Session!;

        hook.RevokedEvents.Clear();
        hook.ReuseDetectedIds.Clear();
        hook.RotatedIds.Clear();

        // 2. Malformed, unknown, and tampered tokens return null without mutating or rotating the session.
        var unknownToken = active.RefreshToken.Replace(
            active.Session.SessionId.ToString("N"),
            Guid.NewGuid().ToString("N"),
            StringComparison.Ordinal
        );
        var tamperedGeneration = active.RefreshToken.Replace(".1.", ".2.", StringComparison.Ordinal);
        var tamperedMac = active.RefreshToken[..^1] + (active.RefreshToken[^1] == 'A' ? 'B' : 'A');

        foreach (
            var bad in new[] { "", "   ", "not-a-token", "rt2.invalid", unknownToken, tamperedGeneration, tamperedMac }
        )
        {
            (await sessions.RevokeByRefreshTokenAsync(bad, cancellationToken: AbortToken)).Should().BeNull();
        }

        // Expired tokens return null and leave RevokedAt untouched.
        (await sessions.RevokeByRefreshTokenAsync(idleExpired.RefreshToken, cancellationToken: AbortToken))
            .Should()
            .BeNull();
        (await sessions.RevokeByRefreshTokenAsync(absExpired.RefreshToken, cancellationToken: AbortToken))
            .Should()
            .BeNull();
        (await sessions.GetAsync(idleExpired.Session.SessionId, AbortToken))!.RevokedAt.Should().BeNull();
        (await sessions.GetAsync(absExpired.Session.SessionId, AbortToken))!.RevokedAt.Should().BeNull();

        // Active session is completely unaffected by bad/expired attempts.
        (await sessions.GetAsync(active.Session.SessionId, AbortToken))!.Generation.Should().Be(1);
        (await sessions.IsActiveAsync(active.Session.SessionId, AbortToken)).Should().BeTrue();
        hook.RevokedEvents.Should().BeEmpty();
        hook.ReuseDetectedIds.Should().BeEmpty();
        hook.RotatedIds.Should().BeEmpty();

        // Invalid revocation metadata throws before parsing.
        var badMeta = () =>
            sessions.RevokeByRefreshTokenAsync(
                "not-a-token",
                revokedBySubjectId: " bad ",
                cancellationToken: AbortToken
            );
        await badMeta.Should().ThrowAsync<ArgumentException>();

        // 3. Valid active token revokes session + active descendant, fires OnRevokedAsync, returns populated record.
        var revoked = await sessions.RevokeByRefreshTokenAsync(
            active.RefreshToken,
            SessionRevocationReason.UserSignOut,
            revocationDetail: "browser_logout",
            revokedBySubjectId: "rt-revoke-user",
            cancellationToken: AbortToken
        );

        revoked.Should().NotBeNull();
        revoked!.SessionId.Should().Be(active.Session.SessionId);
        revoked.Generation.Should().Be(1);
        revoked.IsRevoked.Should().BeTrue();
        revoked.RevokedAt.Should().NotBeNull();
        revoked.RevocationReason.Should().Be(SessionRevocationReason.UserSignOut);
        revoked.RevocationDetail.Should().Be("browser_logout");
        revoked.RevokedBySubjectId.Should().Be("rt-revoke-user");
        (await sessions.IsActiveAsync(active.Session.SessionId, AbortToken)).Should().BeFalse();
        (await sessions.IsActiveAsync(activeChild.Session.SessionId, AbortToken)).Should().BeFalse();
        hook.RevokedEvents.Should()
            .Equal((active.Session.SessionId, SessionRevocationReason.UserSignOut, (string?)"browser_logout"));
        hook.ReuseDetectedIds.Should().BeEmpty();
        hook.RotatedIds.Should().BeEmpty();

        // 4. Presenting the already-revoked token again returns null without re-firing hooks.
        (await sessions.RevokeByRefreshTokenAsync(active.RefreshToken, cancellationToken: AbortToken))
            .Should()
            .BeNull();
        hook.RevokedEvents.Should().ContainSingle();

        // 5. Pepper rotation + older valid generation revokes cleanly without triggering reuse detection.
        var rotatedSession = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("rt-rotate-logout", "t1", later) },
            AbortToken
        );
        var gen1Token = rotatedSession.RefreshToken;

        monitor.Set(
            new SessionOptions
            {
                ActiveKeyId = "v2",
                Pepper = rotatedPepper,
                PreviousPeppers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["v1"] = _ActiveSessionPepper,
                },
                StandardIdleLifetime = TimeSpan.FromMinutes(10),
                StandardAbsoluteLifetime = TimeSpan.FromMinutes(30),
                GraceWindow = TimeSpan.Zero,
            }
        );

        var refreshed = await sessions.RefreshAsync(new SessionRefreshRequest { RefreshToken = gen1Token }, AbortToken);
        refreshed.Succeeded.Should().BeTrue();
        hook.RevokedEvents.Clear();
        hook.ReuseDetectedIds.Clear();

        var revokedWithOldGen = await sessions.RevokeByRefreshTokenAsync(
            gen1Token,
            SessionRevocationReason.UserSignOut,
            revocationDetail: "stale_tab_logout",
            cancellationToken: AbortToken
        );

        revokedWithOldGen.Should().NotBeNull();
        revokedWithOldGen!.SessionId.Should().Be(rotatedSession.Session.SessionId);
        revokedWithOldGen.Generation.Should().Be(2);
        revokedWithOldGen.RevocationReason.Should().Be(SessionRevocationReason.UserSignOut);
        revokedWithOldGen.RevocationDetail.Should().Be("stale_tab_logout");
        hook.ReuseDetectedIds.Should().BeEmpty();
        hook.RevokedEvents.Should()
            .Equal(
                (rotatedSession.Session.SessionId, SessionRevocationReason.UserSignOut, (string?)"stale_tab_logout")
            );
    }

    [Fact]
    public async Task should_issue_access_token_when_time_provider_leads_store_clock_and_clamp_remaining_lifetime()
    {
        var leadingClock = new FakeTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var host = await CreateHostAsync(
            configureSessions: s =>
            {
                s.StandardIdleLifetime = TimeSpan.FromHours(12);
                s.StandardAbsoluteLifetime = TimeSpan.FromDays(1);
            },
            clock: leadingClock
        );
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var issuer = scope.ServiceProvider.GetRequiredService<IAccessTokenIssuer>();
        var now = leadingClock.GetUtcNow();
        var subject = _MakeSubject("skew-user", "t1", now);

        // 1. Standard 1-day session issued via ISessionManager succeeds when TimeProvider is +3 days ahead of DB clock.
        var issued = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = subject, LifetimeClass = SessionLifetimeClass.Standard },
            AbortToken
        );
        issued.AccessToken.IssuedAt.Should().Be(now);
        issued.AccessToken.ExpiresAt.Should().BeOnOrBefore(now.AddDays(1));
        issued.AccessToken.ExpiresAt.Should().BeAfter(now);

        // 2. Direct IAccessTokenIssuer.IssueAsync on a unit-issued short-lived session clamps exp <= now + remaining.
        UnitOfWorkSessionIssued unitIssued = null!;
        await _RunAsync(host, async unit =>
        {
            unitIssued = await unit.Sessions.IssueAsync(
                new SessionIssueRequest
                {
                    Subject = subject,
                    CustomIdleLifetime = TimeSpan.FromMinutes(5),
                    CustomAbsoluteLifetime = TimeSpan.FromMinutes(5),
                },
                AbortToken
            );
        });

        var directToken = await issuer.IssueAsync(
            new AccessTokenIssueRequest { Session = unitIssued.Session, Subject = subject },
            AbortToken
        );
        directToken.IssuedAt.Should().Be(now);
        directToken.ExpiresAt.Should().BeOnOrBefore(now.AddMinutes(5));
        directToken.ExpiresAt.Should().BeAfter(now.AddMinutes(4));

        // 3. Refresh and StepUp also produce valid access tokens under leading TimeProvider.
        var refreshed = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        refreshed.Succeeded.Should().BeTrue();
        refreshed.AccessToken!.ExpiresAt.Should().BeAfter(now);
        refreshed.AccessToken.ExpiresAt.Should().BeOnOrBefore(now.AddDays(1));

        var steppedUp = await sessions.StepUpAsync(
            new SessionStepUpRequest
            {
                SessionId = issued.Session.SessionId,
                Proofs =
                [
                    new AuthenticationMethodProof
                    {
                        Method = AuthenticationMethodNames.Totp,
                        AssuranceLevel = AssuranceLevel.Aal1,
                        ProvedAt = now,
                    },
                ],
            },
            AbortToken
        );
        steppedUp.Should().NotBeNull();
        steppedUp!.AccessToken!.ExpiresAt.Should().BeAfter(now);

        // 4. Shortening AbsoluteExpiresAt via `with` on a store-returned session is still refused.
        var shortenedCall = () =>
            issuer.IssueAsync(
                new AccessTokenIssueRequest
                {
                    Session = issued.Session with { AbsoluteExpiresAt = issued.Session.CreatedAt.AddSeconds(-1) },
                    Subject = subject,
                },
                AbortToken
            );
        await shortenedCall.Should().ThrowAsync<InvalidOperationException>();

        // 5. Advancing TimeProvider past the session's lifetime refuses minting from the stale snapshot.
        leadingClock.Advance(TimeSpan.FromDays(2));
        var staleCall = () =>
            issuer.IssueAsync(new AccessTokenIssueRequest { Session = issued.Session, Subject = subject }, AbortToken);
        await staleCall.Should().ThrowAsync<InvalidOperationException>();

        // 6. Genuinely expiring the session on the store clock also refuses minting after re-reading via GetAsync.
        await host.AdvanceAsync(TimeSpan.FromDays(2), AbortToken);
        var expiredFromStore = await sessions.GetAsync(issued.Session.SessionId, AbortToken);
        expiredFromStore.Should().NotBeNull();
        var expiredCall = () =>
            issuer.IssueAsync(
                new AccessTokenIssueRequest { Session = expiredFromStore!, Subject = subject },
                AbortToken
            );
        await expiredCall.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(2100)]
    [InlineData(2020)]
    public async Task should_write_refresh_cookie_for_live_session_when_time_provider_and_store_clock_differ(
        int hostYear
    )
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(hostYear, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var host = await CreateHostAsync(
            configureSessions: s =>
            {
                s.StandardIdleLifetime = TimeSpan.FromDays(1);
                s.StandardAbsoluteLifetime = TimeSpan.FromDays(2);
            },
            configureExtra: auth => auth.AddRefreshTokenCookie(),
            clock: clock
        );
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var cookie = scope.ServiceProvider.GetRequiredService<IRefreshTokenCookie>();
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();

        // Sign-in, then refresh: each returned session is live on the store clock, so its cookie must be written.
        var issued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("cookie-skew-user", "t1", clock.GetUtcNow()),
                LifetimeClass = SessionLifetimeClass.Standard,
            },
            AbortToken
        );
        writeCookie(issued.RefreshToken, issued.Session).Should().Be(toWholeSeconds(issued.Session.IdleExpiresAt));

        var refreshed = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        refreshed.Succeeded.Should().BeTrue();
        writeCookie(refreshed.RefreshToken!, refreshed.Session!)
            .Should()
            .Be(toWholeSeconds(refreshed.Session!.IdleExpiresAt));

        // A second tab that replays the old token inside the grace window gets a reissued token for the same session.
        var reissued = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        reissued.Succeeded.Should().BeTrue();
        writeCookie(reissued.RefreshToken!, reissued.Session!)
            .Should()
            .Be(toWholeSeconds(reissued.Session!.IdleExpiresAt));

        // A session committed by the caller's own unit of work carries the same store-clock expiry.
        UnitOfWorkSessionIssued unitIssued = null!;
        await _RunAsync(host, async unit =>
            unitIssued = await unit.Sessions.IssueAsync(_MakeSession(host, "cookie-skew-unit-user"), AbortToken)
        );
        writeCookie(unitIssued.RefreshToken, unitIssued.Session)
            .Should()
            .Be(toWholeSeconds(unitIssued.Session.IdleExpiresAt));

        // Once the session's lifetime has passed, the same snapshot is refused.
        clock.Advance(TimeSpan.FromDays(3));
        var stale = () => writeCookie(refreshed.RefreshToken!, refreshed.Session!);
        stale.Should().Throw<InvalidOperationException>().WithMessage("*already-expired session*");

        DateTimeOffset? writeCookie(string token, SessionRecord session)
        {
            var context = new DefaultHttpContext();
            accessor.HttpContext = context;
            cookie.Write(token, session, persistent: true);
            return SetCookieHeaderValue.Parse(context.Response.Headers.SetCookie.ToString()).Expires;
        }

        // The Expires attribute has no fraction of a second.
        static DateTimeOffset toWholeSeconds(DateTimeOffset value) =>
            DateTimeOffset.FromUnixTimeSeconds(value.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task should_allow_refresh_custom_idle_lifetime_above_class_default_up_to_session_absolute_expiry()
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.StandardIdleLifetime = TimeSpan.FromDays(7);
            s.StandardAbsoluteLifetime = TimeSpan.FromDays(30);
        });
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var issued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("extended-idle-user", "t1", host.TimeProvider.GetUtcNow()),
                LifetimeClass = SessionLifetimeClass.Standard,
                CustomIdleLifetime = TimeSpan.FromDays(10),
                CustomAbsoluteLifetime = TimeSpan.FromDays(60),
            },
            AbortToken
        );

        // CustomIdleLifetime between static class default (30d) and the session's actual AbsoluteExpiresAt (60d).
        var refreshed = await sessions.RefreshAsync(
            new SessionRefreshRequest
            {
                RefreshToken = issued.RefreshToken,
                CustomIdleLifetime = TimeSpan.FromDays(45),
            },
            AbortToken
        );

        refreshed.Succeeded.Should().BeTrue();
        refreshed.Session.Should().NotBeNull();
        refreshed.Session!.RotatedAt.Should().NotBeNull();
        (refreshed.Session.IdleExpiresAt - refreshed.Session.RotatedAt!.Value).Should().Be(TimeSpan.FromDays(45));
        refreshed.Session.IdleExpiresAt.Should().BeBefore(refreshed.Session.AbsoluteExpiresAt);

        // CustomIdleLifetime exceeding the session's actual AbsoluteExpiresAt is still clamped by the store.
        var clamped = await sessions.RefreshAsync(
            new SessionRefreshRequest
            {
                RefreshToken = refreshed.RefreshToken!,
                CustomIdleLifetime = TimeSpan.FromDays(90),
            },
            AbortToken
        );

        clamped.Succeeded.Should().BeTrue();
        clamped.Session!.IdleExpiresAt.Should().Be(clamped.Session.AbsoluteExpiresAt);

        // Omitting CustomIdleLifetime still uses the class default idle lifetime.
        var defaultIdle = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = clamped.RefreshToken! },
            AbortToken
        );

        defaultIdle.Succeeded.Should().BeTrue();
        (defaultIdle.Session!.IdleExpiresAt - defaultIdle.Session.RotatedAt!.Value).Should().Be(TimeSpan.FromDays(7));
    }

    [Fact]
    public async Task should_clamp_idle_expires_at_to_absolute_expires_at_on_direct_store_create_without_cap()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionStore>();

        var clamped = await store.CreateAsync(
            new SessionStoreCreateRequest
            {
                SessionId = Guid.NewGuid(),
                TenantId = "t1",
                SubjectId = "direct-store-user",
                LifetimeClass = SessionLifetimeClass.Standard,
                AllowRefresh = true,
                SessionSalt = new byte[32],
                KeyId = "v1",
                IdleLifetime = TimeSpan.FromHours(2),
                AbsoluteLifetime = TimeSpan.FromHours(1),
                AbsoluteExpiresAtCap = null,
                FactorProofs = [],
            },
            AbortToken
        );

        clamped.Session.IdleExpiresAt.Should().Be(clamped.Session.AbsoluteExpiresAt);

        var unclamped = await store.CreateAsync(
            new SessionStoreCreateRequest
            {
                SessionId = Guid.NewGuid(),
                TenantId = "t1",
                SubjectId = "direct-store-user",
                LifetimeClass = SessionLifetimeClass.Standard,
                AllowRefresh = true,
                SessionSalt = new byte[32],
                KeyId = "v1",
                IdleLifetime = TimeSpan.FromMinutes(30),
                AbsoluteLifetime = TimeSpan.FromHours(1),
                AbsoluteExpiresAtCap = null,
                FactorProofs = [],
            },
            AbortToken
        );

        unclamped.Session.IdleExpiresAt.Should().BeBefore(unclamped.Session.AbsoluteExpiresAt);
    }

    [Fact]
    public async Task should_keep_a_revocation_and_a_challenge_when_a_callers_transaction_scope_rolls_back()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var challenges = scope.ServiceProvider.GetRequiredService<IChallengeService>();
        var session = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("user-scope", "t1", host.TimeProvider.GetUtcNow()) },
            AbortToken
        );
        ChallengeIssued challenge;

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            (await sessions.IsActiveAsync(session.Session.SessionId, AbortToken)).Should().BeTrue();
            var revoked = await sessions.RevokeAsync(
                session.Session.SessionId,
                SessionRevocationReason.AdminRevoked,
                cancellationToken: AbortToken
            );
            revoked.Should().BeTrue();
            challenge = await challenges.IssueAsync(
                new ChallengeIssueRequest { Purpose = ChallengePurpose.SignInOtp, Target = "alice@example.com" },
                AbortToken
            );
        }

        (await sessions.IsActiveAsync(session.Session.SessionId, AbortToken)).Should().BeFalse();
        var verified = await challenges.VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = challenge.ChallengeId,
                Purpose = ChallengePurpose.SignInOtp,
                Secret = challenge.Secret,
            },
            AbortToken
        );
        verified.Succeeded.Should().BeTrue();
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

    [Fact]
    public async Task should_peek_challenges_check_expected_target_revoke_across_tenants_and_by_subject_and_respect_consumed_retention()
    {
        await using var host = await CreateHostAsync(configureChallenges: c =>
        {
            c.ConsumedRetention = TimeSpan.FromMinutes(10);
        });
        var challenges = host.Services.GetRequiredService<IChallengeService>();

        var invite = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.Invitation,
                Target = "invitee@acme.test",
                TenantId = "tenant-a",
                SubjectId = "sub-inv",
                SecretKind = ChallengeSecretKind.OpaqueToken,
                MaxAttempts = 2,
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["role"] = "member" },
            },
            AbortToken
        );

        // Peek succeeds without consuming or incrementing attempts.
        var peek1 = await challenges.PeekOpaqueTokenAsync(
            ChallengePurpose.Invitation,
            invite.Secret,
            expectedTarget: "invitee@acme.test",
            cancellationToken: AbortToken
        );
        peek1.Succeeded.Should().BeTrue();
        peek1.Challenge!.Attempts.Should().Be(0);
        peek1.Challenge.ConsumedAt.Should().BeNull();
        peek1.Challenge.Metadata.Should().ContainKey("role").WhoseValue.Should().Be("member");

        // Wrong ExpectedTarget fails with TargetMismatch and does NOT consume or increment attempts!
        var wrongTarget = await challenges.VerifyOpaqueTokenAsync(
            ChallengePurpose.Invitation,
            invite.Secret,
            expectedTarget: "other@acme.test",
            cancellationToken: AbortToken
        );
        wrongTarget.Succeeded.Should().BeFalse();
        wrongTarget.FailureReason.Should().Be(ChallengeVerifyFailureReason.TargetMismatch);

        // Real verification with matching ExpectedTarget succeeds.
        var consumed = await challenges.VerifyOpaqueTokenAsync(
            ChallengePurpose.Invitation,
            invite.Secret,
            expectedTarget: "invitee@acme.test",
            cancellationToken: AbortToken
        );
        consumed.Succeeded.Should().BeTrue();
        consumed.Challenge!.Attempts.Should().Be(1);

        // RevokeByTargetAsync with tenantId = null revokes across ALL tenants!
        var t1 = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.PasswordReset,
                Target = "shared@example.test",
                TenantId = "tenant-1",
                InvalidateExistingForTarget = false,
            },
            AbortToken
        );
        var t2 = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.PasswordReset,
                Target = "shared@example.test",
                TenantId = "tenant-2",
                InvalidateExistingForTarget = false,
            },
            AbortToken
        );

        var revokedTarget = await challenges.RevokeByTargetAsync(
            ChallengePurpose.PasswordReset,
            "shared@example.test",
            tenantId: null,
            cancellationToken: AbortToken
        );
        revokedTarget.Should().Be(2);

        var verifyRevoked = await challenges.VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = t1.ChallengeId,
                Purpose = ChallengePurpose.PasswordReset,
                Secret = t1.Secret,
            },
            AbortToken
        );
        verifyRevoked.FailureReason.Should().Be(ChallengeVerifyFailureReason.Revoked);

        // RevokeBySubjectAsync revokes active challenges for that subject.
        var bySub = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.EmailVerification,
                Target = "subj@example.test",
                SubjectId = "subject-42",
                TenantId = "tenant-1",
            },
            AbortToken
        );
        (
            await challenges.RevokeBySubjectAsync(
                ChallengePurpose.EmailVerification,
                "subject-42",
                cancellationToken: AbortToken
            )
        )
            .Should()
            .Be(1);
        var afterSubRevoke = await challenges.PeekAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = bySub.ChallengeId,
                Purpose = ChallengePurpose.EmailVerification,
                Secret = bySub.Secret,
            },
            AbortToken
        );
        afterSubRevoke.FailureReason.Should().Be(ChallengeVerifyFailureReason.Revoked);

        // ConsumedRetention retains recently consumed/revoked rows until retention elapses.
        (await challenges.PurgeExpiredAsync(100, AbortToken)).Should().Be(0);

        await host.AdvanceAsync(TimeSpan.FromMinutes(15), AbortToken);
        (await challenges.PurgeExpiredAsync(100, AbortToken)).Should().BeGreaterThanOrEqualTo(4);
        _ = t2;
    }

    [Fact]
    public async Task should_enforce_multi_hop_impersonation_ancestors_default_non_refreshable_and_empty_factor_proofs()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();

        var now = host.TimeProvider.GetUtcNow();
        var admin = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "root-admin",
                    TenantId = "t1",
                    Proofs =
                    [
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Password,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = now,
                        },
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Totp,
                            AssuranceLevel = AssuranceLevel.Aal2,
                            ProvedAt = now,
                        },
                    ],
                },
            },
            AbortToken
        );

        // Default impersonation: AllowRefresh = false and FactorProofs = empty (even though admin has AAL2!).
        var defaultImp = await impersonation.StartAsync(
            new ImpersonationStartRequest
            {
                ImpersonatorSessionId = admin.Session.SessionId,
                TargetSubject = _MakeSubject("hop-1", "t1", now),
                Reason = "Tier-1 support",
            },
            AbortToken
        );
        defaultImp.Succeeded.Should().BeTrue();
        defaultImp.Session!.Session.AllowRefresh.Should().BeFalse();
        defaultImp.Session.Session.FactorProofs.Should().BeEmpty();
        defaultImp.Session.Session.AssuranceLevel.Should().Be(AssuranceLevel.None);

        var refreshDisallowed = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = defaultImp.Session.RefreshToken },
            AbortToken
        );
        refreshDisallowed.Succeeded.Should().BeFalse();
        refreshDisallowed.FailureReason.Should().Be(SessionRefreshFailureReason.RefreshNotAllowed);
        (await sessions.IsActiveAsync(defaultImp.Session.Session.SessionId, AbortToken)).Should().BeTrue();

        // StopAsync with wrong impersonatorSubjectId returns false; matching succeeds.
        (
            await impersonation.StopAsync(
                defaultImp.Session.Session.SessionId,
                impersonatorSubjectId: "wrong-admin",
                AbortToken
            )
        )
            .Should()
            .BeFalse();
        (
            await impersonation.StopAsync(
                defaultImp.Session.Session.SessionId,
                impersonatorSubjectId: "root-admin",
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        // Multi-hop chain: root-admin -> hop1 -> hop2 -> hop3 (with CopyImpersonatorFactorProofs = true on hop1).
        var hop1 = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = admin.Session.SessionId,
                    TargetSubject = _MakeSubject("hop-1", "t1", now),
                    Reason = "Hop 1",
                    AllowRefresh = true,
                    CopyImpersonatorFactorProofs = true,
                },
                AbortToken
            )
        ).Session!;
        hop1.Session.AssuranceLevel.Should().Be(AssuranceLevel.Aal2);

        var hop2 = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = hop1.Session.SessionId,
                    TargetSubject = _MakeSubject("hop-2", "t1", now),
                    Reason = "Hop 2",
                    AllowRefresh = true,
                },
                AbortToken
            )
        ).Session!;

        var hop3 = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = hop2.Session.SessionId,
                    TargetSubject = _MakeSubject("hop-3", "t1", now),
                    Reason = "Hop 3",
                    AllowRefresh = true,
                },
                AbortToken
            )
        ).Session!;

        // Single-query GetActiveAsync verifies the full ancestor chain.
        (await sessions.GetActiveAsync(hop3.Session.SessionId, AbortToken)).Should().NotBeNull();

        // Revoking root-admin cascades ParentSessionRevoked through hop1, hop2, AND hop3!
        (
            await sessions.RevokeAsync(
                admin.Session.SessionId,
                SessionRevocationReason.AdminRevoked,
                revocationDetail: "Compromised workstation",
                revokedBySubjectId: "sec-ops",
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();

        (await sessions.IsActiveAsync(hop3.Session.SessionId, AbortToken)).Should().BeFalse();
        (await sessions.GetActiveAsync(hop3.Session.SessionId, AbortToken)).Should().BeNull();

        var rootRow = await sessions.GetAsync(admin.Session.SessionId, AbortToken);
        rootRow!.RevocationReason.Should().Be(SessionRevocationReason.AdminRevoked);
        rootRow.RevocationDetail.Should().Be("Compromised workstation");
        rootRow.RevokedBySubjectId.Should().Be("sec-ops");

        var hop3Row = await sessions.GetAsync(hop3.Session.SessionId, AbortToken);
        hop3Row!.RevocationReason.Should().Be(SessionRevocationReason.ParentSessionRevoked);
        hop3Row.RevokedBySubjectId.Should().Be("sec-ops");
    }

    [Fact]
    public async Task should_update_session_scope_replace_factor_proofs_merge_device_metadata_and_paginate_session_history()
    {
        await using var host = await CreateHostAsync(configureSessions: s =>
        {
            s.RevokedRetention = TimeSpan.FromMinutes(15);
        });
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var now = host.TimeProvider.GetUtcNow();
        var issued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "scope-user",
                    TenantId = "tenant-old",
                    AccountId = "acct-1",
                    AccountType = "member",
                    Proofs =
                    [
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Password,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = now,
                        },
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Totp,
                            AssuranceLevel = AssuranceLevel.Aal2,
                            ProvedAt = now,
                        },
                    ],
                },
                DeviceMetadata = new SessionDeviceMetadata
                {
                    IpAddress = "10.0.0.1",
                    DeviceName = "MacBook",
                    Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["os"] = "macOS",
                        ["app"] = "web",
                    },
                },
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["security_stamp"] = "v1",
                    ["temp_flag"] = "1",
                },
            },
            AbortToken
        );

        issued.Session.AccountId.Should().Be("acct-1");
        issued.Session.Metadata.Should().ContainKey("security_stamp").WhoseValue.Should().Be("v1");

        // Switch tenant/account scope and update/remove metadata while preserving AbsoluteExpiresAt and FactorProofs.
        var switched = await sessions.UpdateScopeAsync(
            new SessionScopeUpdateRequest
            {
                SessionId = issued.Session.SessionId,
                UpdateTenantId = true,
                TenantId = "tenant-new",
                UpdateAccountId = true,
                AccountId = "acct-2",
                MetadataUpdates = new Dictionary<string, string>(StringComparer.Ordinal) { ["workspace"] = "hq" },
                MetadataKeysToRemove = ["temp_flag"],
                MintAccessToken = true,
            },
            AbortToken
        );
        switched.Should().NotBeNull();
        switched!.Session.TenantId.Should().Be("tenant-new");
        switched.Session.AccountId.Should().Be("acct-2");
        switched.Session.AbsoluteExpiresAt.Should().Be(issued.Session.AbsoluteExpiresAt);
        switched.Session.AssuranceLevel.Should().Be(AssuranceLevel.Aal2);
        switched.Session.Metadata.Should().ContainKey("workspace").WhoseValue.Should().Be("hq");
        switched.Session.Metadata.Should().ContainKey("security_stamp");
        switched.Session.Metadata.Should().NotContainKey("temp_flag");
        switched.AccessToken.Should().NotBeNull();

        // ReplaceFactorProofsAsync removes MFA proof when 2FA is disabled.
        var downgraded = await sessions.ReplaceFactorProofsAsync(
            issued.Session.SessionId,
            [
                new AuthenticationMethodProof
                {
                    Method = AuthenticationMethodNames.Password,
                    AssuranceLevel = AssuranceLevel.Aal1,
                    ProvedAt = now,
                },
            ],
            AbortToken
        );
        downgraded.Should().NotBeNull();
        downgraded!.AssuranceLevel.Should().Be(AssuranceLevel.Aal1);
        downgraded.GetFactorProvedAt(AuthenticationMethodNames.Totp).Should().BeNull();

        // Refresh merges DeviceMetadata.Properties instead of wiping existing ones.
        var refreshed = await sessions.RefreshAsync(
            new SessionRefreshRequest
            {
                RefreshToken = issued.RefreshToken,
                DeviceMetadata = new SessionDeviceMetadata
                {
                    IpAddress = "10.0.0.2",
                    Properties = new Dictionary<string, string>(StringComparer.Ordinal) { ["geo"] = "EG" },
                },
            },
            AbortToken
        );
        refreshed.Succeeded.Should().BeTrue();
        refreshed.Session!.DeviceMetadata!.IpAddress.Should().Be("10.0.0.2");
        refreshed.Session.DeviceMetadata.DeviceName.Should().Be("MacBook");
        refreshed.Session.DeviceMetadata.Properties.Should().ContainKey("os").WhoseValue.Should().Be("macOS");
        refreshed.Session.DeviceMetadata.Properties.Should().ContainKey("geo").WhoseValue.Should().Be("EG");

        // Second session under another accountId, revoked for history pagination test.
        var otherAcct = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "scope-user",
                    TenantId = "tenant-new",
                    AccountId = "acct-other",
                    Proofs =
                    [
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Password,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = now,
                        },
                    ],
                },
            },
            AbortToken
        );
        await sessions.RevokeAsync(
            otherAcct.Session.SessionId,
            SessionRevocationReason.UserSignOut,
            cancellationToken: AbortToken
        );

        var filteredActive = await sessions.ListActiveForSubjectAsync(
            "scope-user",
            tenantId: "tenant-new",
            accountId: "acct-2",
            cancellationToken: AbortToken
        );
        filteredActive.Should().ContainSingle(s => s.SessionId == issued.Session.SessionId);

        var historyPage = await sessions.ListForSubjectAsync(
            new SessionListQuery
            {
                SubjectId = "scope-user",
                IncludeEnded = true,
                Offset = 0,
                Limit = 1,
            },
            AbortToken
        );
        historyPage.TotalCount.Should().Be(2);
        historyPage.Items.Should().ContainSingle();
    }

    [Fact]
    public async Task should_run_refresh_validators_lifecycle_hooks_and_populate_session_on_reuse_failure()
    {
        await using var host = await CreateHostAsync(
            configureSessions: s =>
            {
                s.GraceWindow = TimeSpan.FromSeconds(5);
                s.GracePolicy = SessionGracePolicy.Conflict;
            },
            configureExtra: auth =>
            {
                auth.AddRefreshValidator<ToggleRefreshValidator>();
                auth.AddLifecycleHook<RecordingLifecycleHook>();
            }
        );

        await using var scope = host.Services.CreateAsyncScope();
        var registeredValidator = (ToggleRefreshValidator)
            scope.ServiceProvider.GetServices<ISessionRefreshValidator>().Single();
        var registeredHook = (RecordingLifecycleHook)
            scope.ServiceProvider.GetServices<ISessionLifecycleHook>().Single();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var issued = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("hook-user", "t1", host.TimeProvider.GetUtcNow()) },
            AbortToken
        );
        registeredHook.IssuedIds.Should().Contain(issued.Session.SessionId);

        // Validator rejects without advancing generation or revoking.
        registeredValidator.NextResult = SessionRefreshValidationResult.Reject("Account temporarily suspended");
        var rejected = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        rejected.Succeeded.Should().BeFalse();
        rejected.FailureReason.Should().Be(SessionRefreshFailureReason.ValidationRejected);
        rejected.RejectionDetail.Should().Be("Account temporarily suspended");
        rejected.Session.Should().NotBeNull();
        rejected.Session!.Generation.Should().Be(1);

        // Once validator allows again, gen-1 token still works cleanly!
        registeredValidator.NextResult = SessionRefreshValidationResult.Allow();
        var rot2 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        rot2.Succeeded.Should().BeTrue();
        rot2.Session!.Generation.Should().Be(2);
        registeredHook.RotatedIds.Should().Contain(issued.Session.SessionId);

        // Advance past grace window and replay gen-1 -> TokenReuseDetected populates Session & fires OnReuseDetectedAsync.
        await host.AdvanceAsync(TimeSpan.FromSeconds(10), AbortToken);
        var reuse = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        reuse.Succeeded.Should().BeFalse();
        reuse.FailureReason.Should().Be(SessionRefreshFailureReason.TokenReuseDetected);
        reuse.Session.Should().NotBeNull();
        reuse.Session!.SessionId.Should().Be(issued.Session.SessionId);
        reuse.Session.SubjectId.Should().Be("hook-user");
        registeredHook.ReuseDetectedIds.Should().Contain(issued.Session.SessionId);
    }

    [Fact]
    public async Task should_enforce_realm_isolation_atomic_replay_markers_and_store_clock_absolute_cap()
    {
        await using var host = await CreateHostAsync(configureExtra: auth =>
        {
            auth.AddJwtRealm("admin", j =>
            {
                j.Issuer = "https://admin.conformance.test";
                j.Audiences = ["admin-api"];
                j.AddSymmetricKey("admin-k1", "admin-conformance-signing-key-at-least-32-bytes-001");
            });
        });

        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var challengeStore = scope.ServiceProvider.GetRequiredService<IChallengeStore>();

        // 1. Cross-realm session isolation: default-realm session cannot refresh, step up, or update scope in "admin".
        var tenantIssued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("tenant-user", "t1", host.TimeProvider.GetUtcNow()),
                Realm = null,
            },
            AbortToken
        );
        tenantIssued.Session.Realm.Should().BeNull();

        var crossRealmRefresh = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = tenantIssued.RefreshToken, Realm = "admin" },
            AbortToken
        );
        crossRealmRefresh.Succeeded.Should().BeFalse();
        crossRealmRefresh.FailureReason.Should().Be(SessionRefreshFailureReason.InvalidToken);
        crossRealmRefresh.Session.Should().BeNull();

        var crossRealmStepUp = await sessions.StepUpAsync(
            new SessionStepUpRequest
            {
                SessionId = tenantIssued.Session.SessionId,
                Realm = "admin",
                Proofs =
                [
                    new AuthenticationMethodProof
                    {
                        Method = AuthenticationMethodNames.Totp,
                        AssuranceLevel = AssuranceLevel.Aal1,
                        ProvedAt = host.TimeProvider.GetUtcNow(),
                        Category = AuthenticationFactorCategory.Possession,
                    },
                ],
            },
            AbortToken
        );
        crossRealmStepUp.Should().BeNull();

        var crossRealmScope = await sessions.UpdateScopeAsync(
            new SessionScopeUpdateRequest
            {
                SessionId = tenantIssued.Session.SessionId,
                Realm = "admin",
                UpdateTenantId = true,
                TenantId = "t2",
            },
            AbortToken
        );
        crossRealmScope.Should().BeNull();

        // Session remained untouched at gen 1 and still refreshes cleanly in its originating realm.
        var sameRealmRefresh = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = tenantIssued.RefreshToken, Realm = null },
            AbortToken
        );
        sameRealmRefresh.Succeeded.Should().BeTrue();
        sameRealmRefresh.Session!.Generation.Should().Be(2);

        // Admin-realm session cannot refresh into the default realm either.
        var adminIssued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("admin-user", null, host.TimeProvider.GetUtcNow()),
                Realm = "admin",
            },
            AbortToken
        );
        adminIssued.Session.Realm.Should().Be("admin");
        (
            await sessions.RefreshAsync(
                new SessionRefreshRequest { RefreshToken = adminIssued.RefreshToken, Realm = null },
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(SessionRefreshFailureReason.InvalidToken);

        // 2. Atomic replay marker acquisition under 20 concurrent identical submissions -> strictly 1 winner.
        var markerId = Guid.NewGuid();
        var concurrentAcquires = await Task.WhenAll(
            Enumerable
                .Range(0, 20)
                .Select(_ =>
                    challengeStore.TryAcquireReplayMarkerAsync(
                        markerId,
                        ChallengePurpose.TotpReplay,
                        "digest-atomic-race",
                        "user-race",
                        TimeSpan.FromSeconds(60),
                        AbortToken
                    )
                )
        );
        concurrentAcquires.Count(static ok => ok).Should().Be(1);
        concurrentAcquires.Count(static ok => !ok).Should().Be(19);

        // Once the window expires on the store clock, the same marker can be re-acquired.
        await host.AdvanceAsync(TimeSpan.FromSeconds(65), AbortToken);
        (
            await challengeStore.TryAcquireReplayMarkerAsync(
                markerId,
                ChallengePurpose.TotpReplay,
                "digest-atomic-race",
                "user-race",
                TimeSpan.FromSeconds(60),
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        // 3. AbsoluteExpiresAtCap clamps directly on the store clock and rejects past caps.
        var pastCap = () =>
            sessions.IssueAsync(
                new SessionIssueRequest
                {
                    Subject = _MakeSubject("cap-past", "t1", host.TimeProvider.GetUtcNow()),
                    CustomAbsoluteExpiresAt = host.TimeProvider.GetUtcNow().AddMinutes(-1),
                },
                AbortToken
            );
        await pastCap.Should().ThrowAsync<ArgumentOutOfRangeException>();

        var futureCap = tenantIssued.Session.CreatedAt.AddMinutes(30);

        var capped = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("cap-user", "t1", host.TimeProvider.GetUtcNow()),
                CustomAbsoluteExpiresAt = futureCap,
            },
            AbortToken
        );
        capped.Session.AbsoluteExpiresAt.Should().BeOnOrBefore(futureCap);
        capped.Session.IdleExpiresAt.Should().BeOnOrBefore(capped.Session.AbsoluteExpiresAt);
    }

    private sealed class ToggleRefreshValidator : ISessionRefreshValidator
    {
        public SessionRefreshValidationResult NextResult { get; set; } = SessionRefreshValidationResult.Allow();

        public Task<SessionRefreshValidationResult> ValidateAsync(
            SessionRefreshValidationContext context,
            CancellationToken cancellationToken
        ) => Task.FromResult(NextResult);
    }

    private sealed class RecordingLifecycleHook : ISessionLifecycleHook
    {
        public List<Guid> IssuedIds { get; } = [];
        public List<Guid> RotatedIds { get; } = [];
        public List<Guid> ReuseDetectedIds { get; } = [];
        public List<Guid> RevokedIds { get; } = [];
        public List<(Guid SessionId, SessionRevocationReason Reason, string? Detail)> RevokedEvents { get; } = [];

        public Task OnIssuedAsync(SessionRecord session, CancellationToken cancellationToken)
        {
            IssuedIds.Add(session.SessionId);
            return Task.CompletedTask;
        }

        public Task OnRotatedAsync(SessionRecord session, bool reusedWithinGrace, CancellationToken cancellationToken)
        {
            RotatedIds.Add(session.SessionId);
            return Task.CompletedTask;
        }

        public Task OnReuseDetectedAsync(SessionRecord session, CancellationToken cancellationToken)
        {
            ReuseDetectedIds.Add(session.SessionId);
            return Task.CompletedTask;
        }

        public Task OnRevokedAsync(
            Guid sessionId,
            SessionRevocationReason reason,
            string? detail,
            CancellationToken cancellationToken
        )
        {
            RevokedIds.Add(sessionId);
            RevokedEvents.Add((sessionId, reason, detail));
            return Task.CompletedTask;
        }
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

    [Fact]
    public async Task should_enroll_confirm_verify_and_enforce_monotonic_totp_steps_and_concurrency()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();
        var totpStore = scope.ServiceProvider.GetRequiredService<ITotpStore>();
        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
        var encryptor = scope.ServiceProvider.GetRequiredService<IFieldEncryptor>();

        var session1 = Guid.NewGuid();
        var session2 = Guid.NewGuid();
        var subjectId = "totp-user-1";

        // 1. Initial status is unenrolled.
        var initialStatus = await totpService.GetStatusAsync(subjectId, AbortToken);
        initialStatus.IsEnrolled.Should().BeFalse();
        initialStatus.HasPendingSetup.Should().BeFalse();
        initialStatus.RemainingRecoveryCodes.Should().Be(0);

        // 2. Begin setup from session1 -> repeated call from session1 resumes same key.
        var setup1 = await totpService.BeginSetupAsync(
            new TotpSetupRequest
            {
                SubjectId = subjectId,
                AccountLabel = "alice@example.com",
                TenantId = "tenant-a",
                SessionId = session1,
            },
            AbortToken
        );
        setup1.ReusedPendingSetup.Should().BeFalse();
        setup1.ProvisioningUri.Should().StartWith("otpauth://totp/ConformanceAuth:alice%40example.com?secret=");

        var resumed = await totpService.BeginSetupAsync(
            new TotpSetupRequest
            {
                SubjectId = subjectId,
                AccountLabel = "alice@example.com",
                TenantId = "tenant-a",
                SessionId = session1,
            },
            AbortToken
        );
        resumed.ReusedPendingSetup.Should().BeTrue();
        resumed.SharedKey.Should().Be(setup1.SharedKey);

        // 3. Another session gets a fresh key so it cannot inspect session1's pending key.
        var rotated = await totpService.BeginSetupAsync(
            new TotpSetupRequest
            {
                SubjectId = subjectId,
                AccountLabel = "alice@example.com",
                TenantId = "tenant-a",
                SessionId = session2,
            },
            AbortToken
        );
        rotated.ReusedPendingSetup.Should().BeFalse();
        rotated.SharedKey.Should().NotBe(setup1.SharedKey);

        // 4. Stored secret is encrypted (never plaintext) and authenticated-bound to subjectId.
        var storedRow = await totpStore.GetAsync(subjectId, AbortToken);
        storedRow.Should().NotBeNull();
        System.Text.Encoding.UTF8.GetString(storedRow!.EncryptedSecret.Span).Should().NotContain(rotated.SharedKey);
        var wrongSubjectAct = async () =>
            await encryptor.DecryptStringAsync(
                EncryptedValue.FromBytes(storedRow.EncryptedSecret.Span),
                new FieldContext(TotpOptions.DefaultEncryptionPurpose)
                {
                    Scope = FieldContext.HostScope,
                    Binding = System.Text.Encoding.UTF8.GetBytes("other-subject"),
                },
                AbortToken
            );
        await wrongSubjectAct.Should().ThrowAsync<FieldDecryptionException>();

        // 5. Deterministic wrong code fails confirmation; valid code confirms and returns 10 unique recovery codes.
        var confirmCode = TotpAlgorithm.ComputeCode(rotated.SharedKey, host.TimeProvider.GetUtcNow());
        var wrongCode = _MakeDifferentSixDigitCode(confirmCode, rotated.SharedKey, host.TimeProvider.GetUtcNow());
        var badConfirm = await totpService.ConfirmSetupAsync(subjectId, wrongCode, AbortToken);
        badConfirm.Succeeded.Should().BeFalse();
        badConfirm.FailureReason.Should().Be(TotpConfirmFailureReason.InvalidCode);

        var confirmed = await totpService.ConfirmSetupAsync(subjectId, confirmCode, AbortToken);
        confirmed.Succeeded.Should().BeTrue();
        confirmed.ConfirmedAt.Should().NotBeNull();
        confirmed.RecoveryCodes.Should().HaveCount(10);
        confirmed.RecoveryCodes.Distinct(StringComparer.Ordinal).Should().HaveCount(10);

        // 6. Calling BeginSetupAsync on an already-confirmed authenticator is refused.
        var reEnroll = async () =>
            await totpService.BeginSetupAsync(
                new TotpSetupRequest { SubjectId = subjectId, AccountLabel = "alice@example.com" },
                AbortToken
            );
        await reEnroll.Should().ThrowAsync<InvalidOperationException>();

        // 7. Replaying the confirmation code immediately fails with ReplayDetected.
        var replayConfirm = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = subjectId, Code = confirmCode },
            new CredentialVerificationContext(),
            AbortToken
        );
        replayConfirm.Succeeded.Should().BeFalse();
        replayConfirm.FailureReason.Should().Be(CredentialVerificationFailureReason.ReplayDetected);

        // 8. Advance 2 steps (+60s): current step passes, then previous step (-30s inside drift window!) is refused
        //    because monotonic LastUsedStep blocks older steps too (RFC 6238 §5.2).
        await host.AdvanceAsync(TimeSpan.FromSeconds(60), AbortToken);
        var now = host.TimeProvider.GetUtcNow();
        var currentCode = TotpAlgorithm.ComputeCode(rotated.SharedKey, now);
        var previousDriftCode = TotpAlgorithm.ComputeCode(rotated.SharedKey, now - TimeSpan.FromSeconds(30));

        var ok = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = subjectId, Code = currentCode },
            new CredentialVerificationContext(),
            AbortToken
        );
        ok.Succeeded.Should().BeTrue();
        ok.Subject!.SubjectId.Should().Be(subjectId);
        ok.Subject.TenantId.Should().Be("tenant-a");
        ok.Subject.AssuranceLevel.Should().Be(AssuranceLevel.Aal1);
        ok.Subject.Proofs.Should().ContainSingle(p => p.Method == AuthenticationMethodNames.Totp);

        var olderStep = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = subjectId, Code = previousDriftCode },
            new CredentialVerificationContext(),
            AbortToken
        );
        olderStep.Succeeded.Should().BeFalse();
        olderStep.FailureReason.Should().Be(CredentialVerificationFailureReason.ReplayDetected);

        // 9. Concurrent verifications of the same next-step code: exactly one wins, all others get ReplayDetected.
        await host.AdvanceAsync(TimeSpan.FromSeconds(30), AbortToken);
        var raceCode = TotpAlgorithm.ComputeCode(rotated.SharedKey, host.TimeProvider.GetUtcNow());
        var raceResults = await Task.WhenAll(
            Enumerable
                .Range(0, 12)
                .Select(async _ =>
                {
                    await using var s = host.Services.CreateAsyncScope();
                    var v = s.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
                    return await v.VerifyAsync(
                        new TotpCredential { SubjectId = subjectId, Code = raceCode },
                        new CredentialVerificationContext(),
                        AbortToken
                    );
                })
        );
        raceResults.Count(static r => r.Succeeded).Should().Be(1);
        raceResults
            .Where(static r => !r.Succeeded)
            .Should()
            .AllSatisfy(r => r.FailureReason.Should().Be(CredentialVerificationFailureReason.ReplayDetected));
    }

    [Fact]
    public async Task should_expire_pending_totp_setup_on_store_clock()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();

        var subjectId = "totp-expire-user";
        var setup = await totpService.BeginSetupAsync(
            new TotpSetupRequest { SubjectId = subjectId, AccountLabel = "bob@example.com" },
            AbortToken
        );

        await host.AdvanceAsync(TimeSpan.FromMinutes(16), AbortToken);

        var status = await totpService.GetStatusAsync(subjectId, AbortToken);
        status.IsEnrolled.Should().BeFalse();
        status.HasPendingSetup.Should().BeFalse();

        var validCode = TotpAlgorithm.ComputeCode(setup.SharedKey, host.TimeProvider.GetUtcNow());
        var confirm = await totpService.ConfirmSetupAsync(subjectId, validCode, AbortToken);
        confirm.Succeeded.Should().BeFalse();
        confirm.FailureReason.Should().Be(TotpConfirmFailureReason.SetupExpired);
    }

    [Fact]
    public async Task should_consume_recovery_codes_atomically_regenerate_and_cascade_on_disable()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();
        var recoveryVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<RecoveryCodeCredential>>();

        var subjectId = "totp-recovery-user";
        var setup = await totpService.BeginSetupAsync(
            new TotpSetupRequest
            {
                SubjectId = subjectId,
                AccountLabel = "carol@example.com",
                TenantId = "tenant-r",
            },
            AbortToken
        );
        var confirmCode = TotpAlgorithm.ComputeCode(setup.SharedKey, host.TimeProvider.GetUtcNow());
        var confirmed = await totpService.ConfirmSetupAsync(subjectId, confirmCode, AbortToken);
        confirmed.Succeeded.Should().BeTrue();
        var firstCode = confirmed.RecoveryCodes[0];
        var secondCode = confirmed.RecoveryCodes[1];

        // 1. Case-, whitespace-, and hyphen-insensitive recovery code succeeds once and decrements count.
        var formatted = " " + firstCode.Replace('-', ' ').ToLowerInvariant() + " ";
        var used = await recoveryVerifier.VerifyAsync(
            new RecoveryCodeCredential { SubjectId = subjectId, Code = formatted },
            new CredentialVerificationContext(),
            AbortToken
        );
        used.Succeeded.Should().BeTrue();
        used.Subject!.TenantId.Should().Be("tenant-r");
        used.Subject.Proofs.Should().ContainSingle(p => p.Method == AuthenticationMethodNames.RecoveryCode);
        (await totpService.GetStatusAsync(subjectId, AbortToken)).RemainingRecoveryCodes.Should().Be(9);

        // 2. Replaying the consumed recovery code fails.
        var replay = await recoveryVerifier.VerifyAsync(
            new RecoveryCodeCredential { SubjectId = subjectId, Code = firstCode },
            new CredentialVerificationContext(),
            AbortToken
        );
        replay.Succeeded.Should().BeFalse();
        replay.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);

        // 3. Concurrent consumption of the same recovery code: exactly one wins.
        var race = await Task.WhenAll(
            Enumerable
                .Range(0, 12)
                .Select(async _ =>
                {
                    await using var s = host.Services.CreateAsyncScope();
                    var v = s.ServiceProvider.GetRequiredService<ICredentialVerifier<RecoveryCodeCredential>>();
                    return await v.VerifyAsync(
                        new RecoveryCodeCredential { SubjectId = subjectId, Code = secondCode },
                        new CredentialVerificationContext(),
                        AbortToken
                    );
                })
        );
        race.Count(static r => r.Succeeded).Should().Be(1);
        (await totpService.GetStatusAsync(subjectId, AbortToken)).RemainingRecoveryCodes.Should().Be(8);

        // 4. Regenerating recovery codes replaces all remaining old codes.
        var oldUnused = confirmed.RecoveryCodes[2];
        var regenerated = await totpService.RegenerateRecoveryCodesAsync(subjectId, AbortToken);
        regenerated.Should().NotBeNull();
        regenerated!.Should().HaveCount(10);
        (await totpService.GetStatusAsync(subjectId, AbortToken)).RemainingRecoveryCodes.Should().Be(10);

        var oldCheck = await recoveryVerifier.VerifyAsync(
            new RecoveryCodeCredential { SubjectId = subjectId, Code = oldUnused },
            new CredentialVerificationContext(),
            AbortToken
        );
        oldCheck.Succeeded.Should().BeFalse();

        // 5. Disabling removes authenticator and cascades recovery code deletion.
        (await totpService.DisableAsync(subjectId, AbortToken)).Should().BeTrue();
        var afterDisable = await totpService.GetStatusAsync(subjectId, AbortToken);
        afterDisable.IsEnrolled.Should().BeFalse();
        afterDisable.RemainingRecoveryCodes.Should().Be(0);

        var newCodeAfterDisable = await recoveryVerifier.VerifyAsync(
            new RecoveryCodeCredential { SubjectId = subjectId, Code = regenerated[0] },
            new CredentialVerificationContext(),
            AbortToken
        );
        newCodeAfterDisable.Succeeded.Should().BeFalse();

        // 6. Regenerating recovery codes without an enrolled authenticator returns null cleanly (no open-reader error).
        (await totpService.RegenerateRecoveryCodesAsync(subjectId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_handle_concurrent_totp_begin_confirm_enrollment_fencing_and_disable_without_races()
    {
        await using var host = await CreateHostAsync();
        var subjectId = "totp-race-user";
        var sessionId = Guid.NewGuid();

        // 1. Concurrent first BeginSetupAsync calls from the same session all observe the exact same winning secret.
        var concurrentSetups = await Task.WhenAll(
            Enumerable
                .Range(0, 8)
                .Select(async _ =>
                {
                    await using var s = host.Services.CreateAsyncScope();
                    var svc = s.ServiceProvider.GetRequiredService<ITotpService>();
                    return await svc.BeginSetupAsync(
                        new TotpSetupRequest
                        {
                            SubjectId = subjectId,
                            AccountLabel = "race@example.com",
                            SessionId = sessionId,
                        },
                        AbortToken
                    );
                })
        );
        concurrentSetups.Select(static r => r.SharedKey).Distinct(StringComparer.Ordinal).Should().ContainSingle();

        // 2. Replacing the pending setup from another session bumps EnrollmentId so confirming the old enrollment fails.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<ITotpService>();
            var store = scope.ServiceProvider.GetRequiredService<ITotpStore>();

            var firstRecord = await store.GetAsync(subjectId, AbortToken);
            firstRecord.Should().NotBeNull();
            var oldEnrollmentId = firstRecord!.EnrollmentId;

            var replaced = await svc.BeginSetupAsync(
                new TotpSetupRequest
                {
                    SubjectId = subjectId,
                    AccountLabel = "race@example.com",
                    SessionId = Guid.NewGuid(),
                },
                AbortToken
            );
            var secondRecord = await store.GetAsync(subjectId, AbortToken);
            secondRecord!.EnrollmentId.Should().NotBe(oldEnrollmentId);

            // Regenerate while still pending returns null cleanly.
            (await svc.RegenerateRecoveryCodesAsync(subjectId, AbortToken)).Should().BeNull();

            // Stale EnrollmentId cannot confirm the replaced secret.
            var staleConfirm = await store.TryConfirmAsync(
                subjectId,
                oldEnrollmentId,
                matchedStep: TotpAlgorithm.GetTimeStep(host.TimeProvider.GetUtcNow()),
                recoveryCodeHashes: [TotpAlgorithm.HashRecoveryCode(subjectId, "ABCD-EFGH-JKLM-NPQR")],
                setupLifetime: TimeSpan.FromMinutes(15),
                AbortToken
            );
            staleConfirm.Should().BeNull();

            // 3. Concurrent ConfirmSetupAsync calls on the active pending setup: strictly 1 wins, rest get AlreadyConfirmed.
            var validCode = TotpAlgorithm.ComputeCode(replaced.SharedKey, host.TimeProvider.GetUtcNow());
            var confirmRace = await Task.WhenAll(
                Enumerable
                    .Range(0, 8)
                    .Select(async _ =>
                    {
                        await using var s = host.Services.CreateAsyncScope();
                        var cSvc = s.ServiceProvider.GetRequiredService<ITotpService>();
                        return await cSvc.ConfirmSetupAsync(subjectId, validCode, AbortToken);
                    })
            );
            confirmRace.Count(static r => r.Succeeded).Should().Be(1);
            confirmRace
                .Where(static r => !r.Succeeded)
                .Should()
                .AllSatisfy(r => r.FailureReason.Should().Be(TotpConfirmFailureReason.AlreadyConfirmed));

            // 4. Stale EnrollmentId cannot advance step on a re-enrolled authenticator.
            var confirmedRecord = await store.GetAsync(subjectId, AbortToken);
            var confirmedEnrollmentId = confirmedRecord!.EnrollmentId;
            (await svc.DisableAsync(subjectId, AbortToken)).Should().BeTrue();

            var reEnrolled = await svc.BeginSetupAsync(
                new TotpSetupRequest { SubjectId = subjectId, AccountLabel = "race@example.com" },
                AbortToken
            );
            var reCode = TotpAlgorithm.ComputeCode(reEnrolled.SharedKey, host.TimeProvider.GetUtcNow());
            (await svc.ConfirmSetupAsync(subjectId, reCode, AbortToken)).Succeeded.Should().BeTrue();

            var staleAdvance = await store.TryAdvanceStepAsync(
                subjectId,
                confirmedEnrollmentId,
                TotpAlgorithm.GetTimeStep(host.TimeProvider.GetUtcNow()) + 10,
                AbortToken
            );
            staleAdvance.Should().BeFalse();

            // 5. Concurrent RegenerateRecoveryCodesAsync + DisableAsync complete cleanly without deadlocks.
            var disableTask = Task.Run(
                async () =>
                {
                    await using var s = host.Services.CreateAsyncScope();
                    return await s
                        .ServiceProvider.GetRequiredService<ITotpService>()
                        .DisableAsync(subjectId, AbortToken);
                },
                AbortToken
            );
            var regenTask = Task.Run(
                async () =>
                {
                    await using var s = host.Services.CreateAsyncScope();
                    return await s
                        .ServiceProvider.GetRequiredService<ITotpService>()
                        .RegenerateRecoveryCodesAsync(subjectId, AbortToken);
                },
                AbortToken
            );
            await Task.WhenAll(disableTask, regenTask);
            (await disableTask).Should().BeTrue();
        }
    }

    [Fact]
    public async Task should_reject_invalid_or_sub_microsecond_durations_before_writing_sessions_impersonations_or_replay_markers()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();
        var challengeStore = scope.ServiceProvider.GetRequiredService<IChallengeStore>();

        TimeSpan[] invalidPositiveDurations = [TimeSpan.Zero, TimeSpan.FromSeconds(-1), TimeSpan.FromTicks(1)];

        // 1. Session IssueAsync refuses zero, negative, and sub-microsecond custom idle/absolute lifetimes before writing.
        foreach (var bad in invalidPositiveDurations)
        {
            var badIdle = () =>
                sessions.IssueAsync(
                    new SessionIssueRequest
                    {
                        Subject = _MakeSubject("bad-issue-subject", "t1", host.TimeProvider.GetUtcNow()),
                        CustomIdleLifetime = bad,
                    },
                    AbortToken
                );
            await badIdle.Should().ThrowAsync<ArgumentOutOfRangeException>();

            var badAbsolute = () =>
                sessions.IssueAsync(
                    new SessionIssueRequest
                    {
                        Subject = _MakeSubject("bad-issue-subject", "t1", host.TimeProvider.GetUtcNow()),
                        CustomAbsoluteLifetime = bad,
                    },
                    AbortToken
                );
            await badAbsolute.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }

        (await sessions.ListActiveForSubjectAsync("bad-issue-subject", "t1", cancellationToken: AbortToken))
            .Should()
            .BeEmpty();

        // 2. Session RefreshAsync refuses invalid CustomIdleLifetime and out-of-range CustomGraceWindow without rotating or revoking.
        var issued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("refresh-guard-subject", "t1", host.TimeProvider.GetUtcNow()),
            },
            AbortToken
        );

        foreach (var badIdle in invalidPositiveDurations)
        {
            var act = () =>
                sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = issued.RefreshToken, CustomIdleLifetime = badIdle },
                    AbortToken
                );
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }

        TimeSpan[] invalidGraceWindows =
        [
            TimeSpan.FromTicks(-1),
            TimeSpan.FromSeconds(-1),
            TimeSpan.FromTicks(1),
            TimeSpan.FromMinutes(5) + TimeSpan.FromTicks(1),
            TimeSpan.MaxValue,
        ];

        foreach (var badGrace in invalidGraceWindows)
        {
            var act = () =>
                sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = issued.RefreshToken, CustomGraceWindow = badGrace },
                    AbortToken
                );
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }

        var unchanged = await sessions.GetAsync(issued.Session.SessionId, AbortToken);
        unchanged.Should().NotBeNull();
        unchanged!.Generation.Should().Be(1);
        unchanged.IsRevoked.Should().BeFalse();

        // A valid refresh with the original token still succeeds after all refused attempts.
        var validRefresh = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken, CustomGraceWindow = TimeSpan.Zero },
            AbortToken
        );
        validRefresh.Succeeded.Should().BeTrue();
        validRefresh.Session!.Generation.Should().Be(2);

        // 3. Impersonation StartAsync refuses zero, negative, and sub-microsecond Duration before creating any session.
        foreach (var badDuration in invalidPositiveDurations)
        {
            var act = () =>
                impersonation.StartAsync(
                    new ImpersonationStartRequest
                    {
                        ImpersonatorSessionId = validRefresh.Session.SessionId,
                        TargetSubject = _MakeSubject("imp-target-guard", "t1", host.TimeProvider.GetUtcNow()),
                        Reason = "Support",
                        Duration = badDuration,
                    },
                    AbortToken
                );
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }

        (await sessions.ListActiveForSubjectAsync("imp-target-guard", "t1", cancellationToken: AbortToken))
            .Should()
            .BeEmpty();

        // 4. Replay marker acquisition refuses zero, negative, and sub-microsecond windows before storing any marker.
        var markerId = Guid.NewGuid();

        foreach (var badWindow in invalidPositiveDurations)
        {
            var act = () =>
                challengeStore.TryAcquireReplayMarkerAsync(
                    markerId,
                    ChallengePurpose.TotpReplay,
                    "replay-guard-digest",
                    "replay-guard-user",
                    badWindow,
                    AbortToken
                );
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }

        // Because the invalid attempts wrote nothing, a valid acquisition for the same markerId succeeds.
        (
            await challengeStore.TryAcquireReplayMarkerAsync(
                markerId,
                ChallengePurpose.TotpReplay,
                "replay-guard-digest",
                "replay-guard-user",
                TimeSpan.FromSeconds(30),
                AbortToken
            )
        )
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_reject_non_positive_batch_size_in_store_purge_without_deleting_expired_rows()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var challenges = scope.ServiceProvider.GetRequiredService<IChallengeService>();
        var sessionStore = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var challengeStore = scope.ServiceProvider.GetRequiredService<IChallengeStore>();

        var issuedSession = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("purge-guard-user", "t1", host.TimeProvider.GetUtcNow()) },
            AbortToken
        );
        (await sessions.RevokeAsync(issuedSession.Session.SessionId, cancellationToken: AbortToken)).Should().BeTrue();

        var issuedChallenge = await challenges.IssueAsync(
            new ChallengeIssueRequest { Purpose = ChallengePurpose.SignInOtp, Target = "purge-guard@example.test" },
            AbortToken
        );
        (
            await challenges.RevokeByTargetAsync(
                ChallengePurpose.SignInOtp,
                "purge-guard@example.test",
                cancellationToken: AbortToken
            )
        )
            .Should()
            .Be(1);

        await host.AdvanceAsync(TimeSpan.FromMinutes(1), AbortToken);

        int[] badBatchSizes = [0, -1];

        foreach (var badBatchSize in badBatchSizes)
        {
            var purgeSessions = () => sessionStore.PurgeExpiredAsync(TimeSpan.Zero, badBatchSize, AbortToken);
            await purgeSessions.Should().ThrowAsync<ArgumentOutOfRangeException>();

            var purgeChallenges = () => challengeStore.PurgeExpiredAsync(TimeSpan.Zero, badBatchSize, AbortToken);
            await purgeChallenges.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }

        // Neither expired/revoked row was deleted by the refused purge calls.
        (await sessionStore.GetAsync(issuedSession.Session.SessionId, AbortToken)).Should().NotBeNull();
        (await challengeStore.GetAsync(issuedChallenge.ChallengeId, AbortToken)).Should().NotBeNull();

        (await sessionStore.PurgeExpiredAsync(TimeSpan.Zero, batchSize: 10, AbortToken))
            .Should()
            .BeGreaterThanOrEqualTo(1);
        (await challengeStore.PurgeExpiredAsync(TimeSpan.Zero, batchSize: 10, AbortToken))
            .Should()
            .BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task should_not_revoke_regular_session_or_accept_invalid_actor_in_impersonation_stop()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();

        var now = host.TimeProvider.GetUtcNow();
        var admin = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("stop-admin", "t1", now) },
            AbortToken
        );
        var imp = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = admin.Session.SessionId,
                    TargetSubject = _MakeSubject("stop-target", "t1", now),
                    Reason = "Support",
                },
                AbortToken
            )
        ).Session!;

        // Calling StopAsync without an actor id on a regular session must return false and leave it active.
        (await impersonation.StopAsync(admin.Session.SessionId, impersonatorSubjectId: null, AbortToken))
            .Should()
            .BeFalse();
        (await sessions.IsActiveAsync(admin.Session.SessionId, AbortToken)).Should().BeTrue();

        // Whitespace or non-portable impersonatorSubjectId must throw ArgumentException instead of bypassing ownership.
        string[] invalidActors = [" ", "stop-admin ", "stop\0admin"];

        foreach (var badActor in invalidActors)
        {
            var act = () => impersonation.StopAsync(imp.Session.SessionId, badActor, AbortToken);
            await act.Should().ThrowAsync<ArgumentException>();
        }

        (await sessions.IsActiveAsync(imp.Session.SessionId, AbortToken)).Should().BeTrue();

        // Calling StopAsync with null actor id on an actual impersonation session ends only the impersonation session.
        (await impersonation.StopAsync(imp.Session.SessionId, impersonatorSubjectId: null, AbortToken))
            .Should()
            .BeTrue();
        (await sessions.IsActiveAsync(imp.Session.SessionId, AbortToken)).Should().BeFalse();
        (await sessions.IsActiveAsync(admin.Session.SessionId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_cap_impersonation_absolute_expiry_to_parent_session_absolute_expiry()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();

        var now = host.TimeProvider.GetUtcNow();
        var admin = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("capped-admin", "t1", now),
                CustomIdleLifetime = TimeSpan.FromMinutes(2),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(2),
            },
            AbortToken
        );

        var started = await impersonation.StartAsync(
            new ImpersonationStartRequest
            {
                ImpersonatorSessionId = admin.Session.SessionId,
                TargetSubject = _MakeSubject("capped-target", "t1", now),
                Reason = "Support",
                Duration = TimeSpan.FromHours(1),
            },
            AbortToken
        );

        started.Succeeded.Should().BeTrue();
        started.Session!.Session.AbsoluteExpiresAt.Should().BeOnOrBefore(admin.Session.AbsoluteExpiresAt);
        started.Session.Session.IdleExpiresAt.Should().BeOnOrBefore(admin.Session.AbsoluteExpiresAt);
        started.Session.AccessToken.ExpiresAt.Should().BeOnOrBefore(admin.Session.AbsoluteExpiresAt);
    }

    [Fact]
    public async Task should_reject_non_portable_target_subject_fields_in_impersonation_start()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();

        var now = host.TimeProvider.GetUtcNow();
        var admin = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("portable-admin", "t1", now) },
            AbortToken
        );

        var baseTarget = _MakeSubject("target-1", "t1", now);
        VerifiedSubject[] badSubjects =
        [
            baseTarget with
            {
                TenantId = " t1 ",
            },
            baseTarget with
            {
                TenantId = "t\01",
            },
            baseTarget with
            {
                TenantId = new string('t', SessionFieldLimits.TenantIdMaxLength + 1),
            },
            baseTarget with
            {
                AccountId = " acct-1",
            },
            baseTarget with
            {
                AccountId = "acct\01",
            },
            baseTarget with
            {
                AccountId = new string('a', SessionFieldLimits.AccountIdMaxLength + 1),
            },
            baseTarget with
            {
                AccountType = "member ",
            },
            baseTarget with
            {
                AccountType = "mem\0ber",
            },
            baseTarget with
            {
                AccountType = new string('m', SessionFieldLimits.AccountTypeMaxLength + 1),
            },
        ];

        foreach (var badSubject in badSubjects)
        {
            var act = () =>
                impersonation.StartAsync(
                    new ImpersonationStartRequest
                    {
                        ImpersonatorSessionId = admin.Session.SessionId,
                        TargetSubject = badSubject,
                        Reason = "Support",
                    },
                    AbortToken
                );
            await act.Should().ThrowAsync<ArgumentException>();
        }

        // Invalid TargetRealm must also throw before store lookup even for an unknown parent session id.
        var badRealmAct = () =>
            impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = Guid.NewGuid(),
                    TargetSubject = _MakeSubject("target-1", "t1", now),
                    Reason = "Support",
                    TargetRealm = " admin ",
                },
                AbortToken
            );
        await badRealmAct.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_isolate_throwing_session_lifecycle_hooks_and_return_committed_results()
    {
        var log = new HookLog();
        await using var host = await CreateHostAsync(
            configureSessions: s => s.GraceWindow = TimeSpan.FromSeconds(10),
            configureExtra: auth =>
            {
                auth.AddLifecycleHook<ThrowingLifecycleHook>();
                auth.AddLifecycleHook<LoggingLifecycleHook>();
            },
            configureServices: services => services.AddSingleton(log)
        );
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var issued = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("hook-isolate-1", "t1", host.TimeProvider.GetUtcNow()) },
            AbortToken
        );
        issued.RefreshToken.Should().NotBeNullOrEmpty();
        log.Entries.Should().Equal($"issued {issued.Session.SessionId}");
        log.Entries.Clear();

        var rotated = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        rotated.Succeeded.Should().BeTrue();
        rotated.RefreshToken.Should().NotBeNullOrEmpty();
        rotated.Session!.Generation.Should().Be(2);
        log.Entries.Should().Equal($"rotated {issued.Session.SessionId}");
        log.Entries.Clear();

        await host.AdvanceAsync(TimeSpan.FromMinutes(1), AbortToken);
        var reused = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        reused.Succeeded.Should().BeFalse();
        reused.FailureReason.Should().Be(SessionRefreshFailureReason.TokenReuseDetected);
        log.Entries.Should().Equal($"reuse {issued.Session.SessionId}");
        log.Entries.Clear();

        var second = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("hook-isolate-2", "t1", host.TimeProvider.GetUtcNow()) },
            AbortToken
        );
        log.Entries.Clear();

        (await sessions.RevokeAsync(second.Session.SessionId, cancellationToken: AbortToken)).Should().BeTrue();
        log.Entries.Should().Equal($"revoked {second.Session.SessionId}");
    }

    [Fact]
    public async Task should_migrate_refreshed_sessions_to_active_key_id_during_pepper_rotation()
    {
        const string rotatedPepper = "session-rotated-pepper-at-least-32-chars-long-002";
        var monitor = new MutableSessionOptionsMonitor(
            new SessionOptions
            {
                ActiveKeyId = "v1",
                Pepper = _ActiveSessionPepper,
                GraceWindow = TimeSpan.FromSeconds(30),
                GracePolicy = SessionGracePolicy.Reissue,
            }
        );

        await using var host = await CreateHostAsync(configureServices: services =>
            services.Replace(ServiceDescriptor.Singleton<IOptionsMonitor<SessionOptions>>(monitor))
        );
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var store = scope.ServiceProvider.GetRequiredService<ISessionStore>();

        var issued = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("pepper-rotate", "t1", host.TimeProvider.GetUtcNow()) },
            AbortToken
        );
        issued.RefreshToken.Should().Contain(".v1.");

        // Rotate pepper to v2 while keeping v1 readable in PreviousPeppers.
        monitor.Set(
            new SessionOptions
            {
                ActiveKeyId = "v2",
                Pepper = rotatedPepper,
                PreviousPeppers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["v1"] = _ActiveSessionPepper,
                },
                GraceWindow = TimeSpan.FromSeconds(30),
                GracePolicy = SessionGracePolicy.Reissue,
            }
        );

        var rot2 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        rot2.Succeeded.Should().BeTrue();
        rot2.RefreshToken.Should().Contain(".v2.");
        (await store.GetAsync(issued.Session.SessionId, AbortToken))!.KeyId.Should().Be("v2");

        // Grace-window reissue of gen-1 returns the gen-2 token signed under v2.
        var graceReissue = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        graceReissue.Succeeded.Should().BeTrue();
        graceReissue.ReusedWithinGrace.Should().BeTrue();
        graceReissue.RefreshToken.Should().Be(rot2.RefreshToken);

        // Retire v1 completely: the migrated v2 token must continue refreshing cleanly.
        monitor.Set(
            new SessionOptions
            {
                ActiveKeyId = "v2",
                Pepper = rotatedPepper,
                GraceWindow = TimeSpan.FromSeconds(30),
                GracePolicy = SessionGracePolicy.Reissue,
            }
        );

        var rot3 = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = rot2.RefreshToken! },
            AbortToken
        );
        rot3.Succeeded.Should().BeTrue();
        rot3.Session!.Generation.Should().Be(3);
        rot3.RefreshToken.Should().Contain(".v2.");
    }

    [Fact]
    public async Task should_validate_refresh_realm_before_store_lookup_on_invalid_token()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        string[] badRealms = [" admin ", "ad\0min", new string('r', SessionFieldLimits.RealmMaxLength + 1)];

        foreach (var badRealm in badRealms)
        {
            var act = () =>
                sessions.RefreshAsync(
                    new SessionRefreshRequest { RefreshToken = "not-a-valid-token", Realm = badRealm },
                    AbortToken
                );
            await act.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Fact]
    public async Task should_return_revoked_session_snapshot_on_reuse_and_parent_inactive_in_rotate()
    {
        SessionRecord? hookSession = null;
        await using var host = await CreateHostAsync(
            configureSessions: s => s.GraceWindow = TimeSpan.FromSeconds(10),
            configureExtra: auth => auth.AddLifecycleHook<CaptureReuseSessionHook>(),
            configureServices: services =>
                services.AddSingleton(new Action<SessionRecord>(session => hookSession = session))
        );
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();

        var now = host.TimeProvider.GetUtcNow();
        var issued = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = _MakeSubject("reuse-snap-user", "t1", now) },
            AbortToken
        );
        (await sessions.RefreshAsync(new SessionRefreshRequest { RefreshToken = issued.RefreshToken }, AbortToken))
            .Succeeded.Should()
            .BeTrue();

        await host.AdvanceAsync(TimeSpan.FromMinutes(1), AbortToken);

        var reused = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        reused.Succeeded.Should().BeFalse();
        reused.FailureReason.Should().Be(SessionRefreshFailureReason.TokenReuseDetected);
        reused.Session.Should().NotBeNull();
        reused.Session!.IsRevoked.Should().BeTrue();
        reused.Session.RevokedAt.Should().NotBeNull();
        reused.Session.RevocationReason.Should().Be(SessionRevocationReason.TokenReuse);
        hookSession.Should().NotBeNull();
        hookSession!.IsRevoked.Should().BeTrue();
        hookSession.RevokedAt.Should().NotBeNull();
        hookSession.RevocationReason.Should().Be(SessionRevocationReason.TokenReuse);

        // ParentSessionInactive must also return the revoked impersonation snapshot.
        var admin = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("parent-snap-admin", "t1", host.TimeProvider.GetUtcNow()),
                CustomIdleLifetime = TimeSpan.FromMinutes(1),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(10),
            },
            AbortToken
        );
        var imp = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = admin.Session.SessionId,
                    TargetSubject = _MakeSubject("parent-snap-target", "t1", host.TimeProvider.GetUtcNow()),
                    Reason = "Support",
                    Duration = TimeSpan.FromMinutes(10),
                    AllowRefresh = true,
                },
                AbortToken
            )
        ).Session!;

        await host.AdvanceAsync(TimeSpan.FromMinutes(2), AbortToken);

        var inactive = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = imp.RefreshToken },
            AbortToken
        );
        inactive.Succeeded.Should().BeFalse();
        inactive.FailureReason.Should().Be(SessionRefreshFailureReason.ParentSessionInactive);
        inactive.Session.Should().NotBeNull();
        inactive.Session!.IsRevoked.Should().BeTrue();
        inactive.Session.RevokedAt.Should().NotBeNull();
        inactive.Session.RevocationReason.Should().Be(SessionRevocationReason.ParentSessionRevoked);
    }

    [Fact]
    public async Task should_refuse_scope_and_factor_mutations_on_impersonation_after_ancestor_expires()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();

        var now = host.TimeProvider.GetUtcNow();
        var admin = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("mut-admin", "t1", now),
                CustomIdleLifetime = TimeSpan.FromMinutes(1),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(10),
            },
            AbortToken
        );
        var imp = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = admin.Session.SessionId,
                    TargetSubject = _MakeSubject("mut-target", "t1", now),
                    Reason = "Support",
                    Duration = TimeSpan.FromMinutes(10),
                },
                AbortToken
            )
        ).Session!;

        // Admin idle-expires at +2m while the impersonation row itself is still within its own 10m window.
        await host.AdvanceAsync(TimeSpan.FromMinutes(2), AbortToken);
        (await sessions.IsActiveAsync(imp.Session.SessionId, AbortToken)).Should().BeFalse();

        var totpProof = new AuthenticationMethodProof
        {
            Method = AuthenticationMethodNames.Totp,
            AssuranceLevel = AssuranceLevel.Aal2,
            ProvedAt = host.TimeProvider.GetUtcNow(),
        };

        (
            await sessions.UpdateScopeAsync(
                new SessionScopeUpdateRequest
                {
                    SessionId = imp.Session.SessionId,
                    UpdateTenantId = true,
                    TenantId = "t2",
                },
                AbortToken
            )
        )
            .Should()
            .BeNull();

        (
            await sessions.StepUpAsync(
                new SessionStepUpRequest { SessionId = imp.Session.SessionId, Proofs = [totpProof] },
                AbortToken
            )
        )
            .Should()
            .BeNull();

        (await sessions.ReplaceFactorProofsAsync(imp.Session.SessionId, [totpProof], AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_exclude_impersonation_sessions_with_expired_ancestors_from_active_listings()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();

        var now = host.TimeProvider.GetUtcNow();
        var admin = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("list-admin", "t1", now),
                CustomIdleLifetime = TimeSpan.FromMinutes(1),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(10),
            },
            AbortToken
        );
        var imp = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = admin.Session.SessionId,
                    TargetSubject = _MakeSubject("list-target", "t1", now),
                    Reason = "Support",
                    Duration = TimeSpan.FromMinutes(10),
                },
                AbortToken
            )
        ).Session!;

        (await sessions.ListActiveForSubjectAsync("list-target", "t1", cancellationToken: AbortToken))
            .Should()
            .ContainSingle(x => x.SessionId == imp.Session.SessionId);

        // Expire the admin via idle timeout without revoking it.
        await host.AdvanceAsync(TimeSpan.FromMinutes(2), AbortToken);

        (await sessions.ListActiveForSubjectAsync("list-target", "t1", cancellationToken: AbortToken))
            .Should()
            .BeEmpty();

        var activePage = await sessions.ListForSubjectAsync(
            new SessionListQuery
            {
                SubjectId = "list-target",
                TenantId = "t1",
                IncludeEnded = false,
            },
            AbortToken
        );
        activePage.TotalCount.Should().Be(0);
        activePage.Items.Should().BeEmpty();

        var allPage = await sessions.ListForSubjectAsync(
            new SessionListQuery
            {
                SubjectId = "list-target",
                TenantId = "t1",
                IncludeEnded = true,
            },
            AbortToken
        );
        allPage.TotalCount.Should().Be(1);
        allPage.Items.Should().ContainSingle(x => x.SessionId == imp.Session.SessionId);
    }

    [Fact]
    public async Task should_cascade_revocation_to_descendants_when_rotate_detects_parent_inactive()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();

        var now = host.TimeProvider.GetUtcNow();
        var admin = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = _MakeSubject("cascade-admin", "t1", now),
                CustomIdleLifetime = TimeSpan.FromMinutes(1),
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(10),
            },
            AbortToken
        );
        var hop1 = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = admin.Session.SessionId,
                    TargetSubject = _MakeSubject("cascade-hop1", "t1", now),
                    Reason = "Hop 1",
                    Duration = TimeSpan.FromMinutes(10),
                    AllowRefresh = true,
                },
                AbortToken
            )
        ).Session!;
        var hop2 = (
            await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = hop1.Session.SessionId,
                    TargetSubject = _MakeSubject("cascade-hop2", "t1", now),
                    Reason = "Hop 2",
                    Duration = TimeSpan.FromMinutes(10),
                    AllowRefresh = true,
                },
                AbortToken
            )
        ).Session!;

        await host.AdvanceAsync(TimeSpan.FromMinutes(2), AbortToken);

        var refreshed = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = hop1.RefreshToken },
            AbortToken
        );
        refreshed.Succeeded.Should().BeFalse();
        refreshed.FailureReason.Should().Be(SessionRefreshFailureReason.ParentSessionInactive);

        var hop1Row = await sessions.GetAsync(hop1.Session.SessionId, AbortToken);
        var hop2Row = await sessions.GetAsync(hop2.Session.SessionId, AbortToken);
        hop1Row!.RevocationReason.Should().Be(SessionRevocationReason.ParentSessionRevoked);
        hop2Row!.IsRevoked.Should().BeTrue();
        hop2Row.RevocationReason.Should().Be(SessionRevocationReason.ParentSessionRevoked);
    }

    [Fact]
    public async Task should_not_reuse_pending_totp_setup_when_tenant_changes_for_same_session()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var totp = scope.ServiceProvider.GetRequiredService<ITotpService>();
        var totpStore = scope.ServiceProvider.GetRequiredService<ITotpStore>();

        const string subjectId = "totp-tenant-switch";
        var sessionId = Guid.NewGuid();

        var first = await totp.BeginSetupAsync(
            new TotpSetupRequest
            {
                SubjectId = subjectId,
                AccountLabel = "user@example.com",
                TenantId = "tenant-a",
                SessionId = sessionId,
            },
            AbortToken
        );
        var second = await totp.BeginSetupAsync(
            new TotpSetupRequest
            {
                SubjectId = subjectId,
                AccountLabel = "user@example.com",
                TenantId = "tenant-b",
                SessionId = sessionId,
            },
            AbortToken
        );

        second.ReusedPendingSetup.Should().BeFalse();
        second.SharedKey.Should().NotBe(first.SharedKey);
        (await totpStore.GetAsync(subjectId, AbortToken))!.TenantId.Should().Be("tenant-b");
    }

    [Fact]
    public async Task should_report_expired_before_max_attempts_exceeded_in_challenge_verify()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();

        var issued = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.SignInOtp,
                Target = "precedence@example.test",
                MaxAttempts = 1,
                TimeToLive = TimeSpan.FromMinutes(1),
            },
            AbortToken
        );

        var wrongCode = string.Equals(issued.Secret, "000000", StringComparison.Ordinal) ? "111111" : "000000";
        var first = await challenges.VerifyAsync(
            new ChallengeVerifyRequest
            {
                ChallengeId = issued.ChallengeId,
                Purpose = ChallengePurpose.SignInOtp,
                Secret = wrongCode,
            },
            AbortToken
        );
        first.FailureReason.Should().Be(ChallengeVerifyFailureReason.InvalidSecret);

        await host.AdvanceAsync(TimeSpan.FromMinutes(2), AbortToken);

        var verifyRequest = new ChallengeVerifyRequest
        {
            ChallengeId = issued.ChallengeId,
            Purpose = ChallengePurpose.SignInOtp,
            Secret = issued.Secret,
        };
        (await challenges.PeekAsync(verifyRequest, AbortToken))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.Expired);
        (await challenges.VerifyAsync(verifyRequest, AbortToken))
            .FailureReason.Should()
            .Be(ChallengeVerifyFailureReason.Expired);
    }

    [Fact]
    public async Task should_leave_at_most_one_active_challenge_under_concurrent_issue_with_invalidation()
    {
        await using var host = await CreateHostAsync();
        var challenges = host.Services.GetRequiredService<IChallengeService>();
        var store = host.Services.GetRequiredService<IChallengeStore>();

        var issued = await Task.WhenAll(
            Enumerable
                .Range(0, 8)
                .Select(_ =>
                    challenges.IssueAsync(
                        new ChallengeIssueRequest
                        {
                            Purpose = ChallengePurpose.SignInOtp,
                            Target = "concurrent-target@example.test",
                            TenantId = "t1",
                            InvalidateExistingForTarget = true,
                        },
                        AbortToken
                    )
                )
        );

        var records = await Task.WhenAll(issued.Select(x => store.GetAsync(x.ChallengeId, AbortToken)));
        records.Count(static r => r is { RevokedAt: null }).Should().Be(1);
    }

    [Fact]
    public async Task should_reject_cross_tenant_totp_and_recovery_code_verification_without_mutating_state()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var totp = scope.ServiceProvider.GetRequiredService<ITotpService>();
        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
        var recoveryVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<RecoveryCodeCredential>>();

        const string subjectId = "totp-tenant-guard";
        var setup = await totp.BeginSetupAsync(
            new TotpSetupRequest
            {
                SubjectId = subjectId,
                AccountLabel = "guard@example.com",
                TenantId = "tenant-a",
            },
            AbortToken
        );
        var confirmCode = TotpAlgorithm.ComputeCode(setup.SharedKey, host.TimeProvider.GetUtcNow());
        var confirmed = await totp.ConfirmSetupAsync(subjectId, confirmCode, AbortToken);
        confirmed.Succeeded.Should().BeTrue();

        await host.AdvanceAsync(TimeSpan.FromMinutes(1), AbortToken);
        var currentCode = TotpAlgorithm.ComputeCode(setup.SharedKey, host.TimeProvider.GetUtcNow());

        // Cross-tenant TOTP check must fail and leave LastUsedStep untouched for tenant-a.
        var wrongTenantTotp = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = subjectId, Code = currentCode },
            new CredentialVerificationContext { TenantId = "tenant-b" },
            AbortToken
        );
        wrongTenantTotp.Succeeded.Should().BeFalse();
        wrongTenantTotp.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);

        var rightTenantTotp = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = subjectId, Code = currentCode },
            new CredentialVerificationContext { TenantId = "tenant-a" },
            AbortToken
        );
        rightTenantTotp.Succeeded.Should().BeTrue();
        rightTenantTotp.Subject!.TenantId.Should().Be("tenant-a");

        // Cross-tenant recovery code check must fail without consuming tenant-a's recovery code.
        var recoveryCode = confirmed.RecoveryCodes[0];
        var wrongTenantRecovery = await recoveryVerifier.VerifyAsync(
            new RecoveryCodeCredential { SubjectId = subjectId, Code = recoveryCode },
            new CredentialVerificationContext { TenantId = "tenant-b" },
            AbortToken
        );
        wrongTenantRecovery.Succeeded.Should().BeFalse();
        wrongTenantRecovery.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);

        var rightTenantRecovery = await recoveryVerifier.VerifyAsync(
            new RecoveryCodeCredential { SubjectId = subjectId, Code = recoveryCode },
            new CredentialVerificationContext { TenantId = "tenant-a" },
            AbortToken
        );
        rightTenantRecovery.Succeeded.Should().BeTrue();
        rightTenantRecovery.Subject!.TenantId.Should().Be("tenant-a");

        // Pre-tenant verification (TenantId = null) remains allowed and returns the authenticator's tenant.
        var preTenantRecovery = await recoveryVerifier.VerifyAsync(
            new RecoveryCodeCredential { SubjectId = subjectId, Code = confirmed.RecoveryCodes[1] },
            new CredentialVerificationContext { TenantId = null },
            AbortToken
        );
        preTenantRecovery.Succeeded.Should().BeTrue();
        preTenantRecovery.Subject!.TenantId.Should().Be("tenant-a");
    }

    [Fact]
    public async Task should_reject_non_portable_subject_id_in_totp_and_recovery_verifiers()
    {
        await using var host = await CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
        var recoveryVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<RecoveryCodeCredential>>();

        string[] nonPortableIds = ["user\01", "user\uD8001"];

        foreach (var badId in nonPortableIds)
        {
            var totpResult = await totpVerifier.VerifyAsync(
                new TotpCredential { SubjectId = badId, Code = "123456" },
                new CredentialVerificationContext(),
                AbortToken
            );
            totpResult.Succeeded.Should().BeFalse();
            totpResult.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);

            var recoveryResult = await recoveryVerifier.VerifyAsync(
                new RecoveryCodeCredential { SubjectId = badId, Code = "AAAA-BBBB-CCCC-DDDD" },
                new CredentialVerificationContext(),
                AbortToken
            );
            recoveryResult.Succeeded.Should().BeFalse();
            recoveryResult.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);
        }
    }

    private sealed class CaptureReuseSessionHook(Action<SessionRecord> onReuse) : ISessionLifecycleHook
    {
        public Task OnReuseDetectedAsync(SessionRecord session, CancellationToken cancellationToken)
        {
            onReuse(session);
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingLifecycleHook : ISessionLifecycleHook
    {
        public Task OnIssuedAsync(SessionRecord session, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Issue hook boom");

        public Task OnRotatedAsync(
            SessionRecord session,
            bool reusedWithinGrace,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("Rotate hook boom");

        public Task OnReuseDetectedAsync(SessionRecord session, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Reuse hook boom");

        public Task OnRevokedAsync(
            Guid sessionId,
            SessionRevocationReason reason,
            string? detail,
            CancellationToken cancellationToken
        ) => throw new OperationCanceledException("Revoke hook cancelled");
    }

    private sealed class MutableSessionOptionsMonitor(SessionOptions current) : IOptionsMonitor<SessionOptions>
    {
        public SessionOptions CurrentValue { get; private set; } = current;

        public SessionOptions Get(string? name) => CurrentValue;

        public void Set(SessionOptions next) => CurrentValue = next;

        public IDisposable? OnChange(Action<SessionOptions, string?> listener) => null;
    }

    private static string _MakeDifferentSixDigitCode(string validCode, string sharedKey, DateTimeOffset now)
    {
        HashSet<string> accepted =
        [
            validCode,
            TotpAlgorithm.ComputeCode(sharedKey, now - TimeSpan.FromSeconds(30)),
            TotpAlgorithm.ComputeCode(sharedKey, now + TimeSpan.FromSeconds(30)),
        ];

        for (var i = 0; i < 10; i++)
        {
            var candidate = i.ToString(CultureInfo.InvariantCulture) + validCode[1..];

            if (!accepted.Contains(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Could not synthesize an invalid TOTP code.");
    }

    protected sealed class TestHostScope(
        ServiceProvider services,
        TFixture fixture,
        string challengesTable,
        string sessionsTable,
        string authenticatorsTable,
        string recoveryCodesTable,
        FakeTimeProvider timeProvider
    ) : IAsyncDisposable
    {
        public ServiceProvider Services { get; } = services;
        public FakeTimeProvider TimeProvider { get; } = timeProvider;
        public string ChallengesTable { get; } = challengesTable;
        public string SessionsTable { get; } = sessionsTable;

        public Task AdvanceAsync(TimeSpan by, CancellationToken cancellationToken) =>
            fixture.AdvanceStoreClockAsync(
                by,
                ChallengesTable,
                SessionsTable,
                authenticatorsTable,
                recoveryCodesTable,
                TimeProvider,
                cancellationToken
            );

        public ValueTask DisposeAsync() => Services.DisposeAsync();
    }
}
