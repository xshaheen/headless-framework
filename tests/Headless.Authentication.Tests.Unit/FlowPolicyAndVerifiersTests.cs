// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class FlowPolicyAndVerifiersTests : TestBase
{
    [Fact]
    public async Task should_support_openiddict_capability_subset_with_challenges_and_verifiers_without_sessions()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddChallenges(c => c.Pepper = "openiddict-challenge-pepper-at-least-32-chars-001");
        });

        await using var sp = services.BuildServiceProvider();

        // Session manager and JWT issuer are NOT registered in this opt-in OpenIddict posture.
        sp.GetService<ISessionManager>().Should().BeNull();
        sp.GetService<IAccessTokenIssuer>().Should().BeNull();

        var challenges = sp.GetRequiredService<IChallengeService>();
        var otpVerifier = sp.GetRequiredService<ICredentialVerifier<OtpCredential>>();
        var magicLinkVerifier = sp.GetRequiredService<ICredentialVerifier<MagicLinkCredential>>();

        var otpIssued = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.SignInOtp,
                Target = "+201001234567",
                SubjectId = "user-otp",
                TenantId = "tenant-x",
            },
            AbortToken
        );

        var otpResult = await otpVerifier.VerifyAsync(
            new OtpCredential
            {
                ChallengeId = otpIssued.ChallengeId,
                Code = otpIssued.Secret,
                ChannelMethod = AuthenticationMethodNames.Sms,
            },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        otpResult.Succeeded.Should().BeTrue();
        otpResult.Subject!.SubjectId.Should().Be("user-otp");
        otpResult.Subject.TenantId.Should().Be("tenant-x");
        // Single SMS OTP (otp + sms metadata) MUST remain AAL1 — never falsely elevated to AAL2/MFA!
        otpResult.Subject.AssuranceLevel.Should().Be(AssuranceLevel.Aal1);
        otpResult
            .Subject.Proofs.Select(static p => p.Method)
            .Should()
            .Contain([AuthenticationMethodNames.OneTimePasscode, AuthenticationMethodNames.Sms]);

        // Combining password (Knowledge) with SMS OTP (Possession + Metadata) elevates to AAL2.
        VerifiedSubject
            .ComputeAssuranceLevel([
                new AuthenticationMethodProof
                {
                    Method = AuthenticationMethodNames.Password,
                    AssuranceLevel = AssuranceLevel.Aal1,
                    ProvedAt = clock.GetUtcNow(),
                    Category = AuthenticationFactorCategory.Knowledge,
                },
                .. otpResult.Subject.Proofs,
            ])
            .Should()
            .Be(AssuranceLevel.Aal2);

        var linkIssued = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.SignInMagicLink,
                Target = "magic@example.com",
                SubjectId = "user-magic",
                SecretKind = ChallengeSecretKind.OpaqueToken,
            },
            AbortToken
        );

        var linkResult = await magicLinkVerifier.VerifyAsync(
            new MagicLinkCredential { Token = linkIssued.Secret },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        linkResult.Succeeded.Should().BeTrue();
        linkResult.Subject!.SubjectId.Should().Be("user-magic");
        linkResult.Subject.Proofs.Select(static p => p.Method).Should().Contain(AuthenticationMethodNames.MagicLink);
    }

    [Fact]
    public async Task should_enforce_role_mfa_and_measure_step_up_freshness_from_factor_proofs_not_session_creation()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s => s.Pepper = "session-flow-pepper-at-least-32-characters-long-001");
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.example.test";
                j.Audiences = ["api"];
                j.AddSymmetricKey("k1", "symmetric-flow-key-at-least-32-characters-long-001");
            });
            auth.AddFlowPolicy(f => f.RolesRequiringMfa = ["admin"]);
        });

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var evaluator = scope.ServiceProvider.GetRequiredService<IAuthenticationFlowEvaluator>();

        var pwdTime = clock.GetUtcNow();
        var issued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "admin-user",
                    Roles = ["admin"],
                    Proofs =
                    [
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Password,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = pwdTime,
                        },
                    ],
                },
            },
            AbortToken
        );

        // Admin role with AAL1 only -> RequiresMfa.
        var mfaDecision = await evaluator.EvaluateAsync(
            new FlowEvaluationContext { Session = issued.Session, Roles = ["admin"] },
            AbortToken
        );
        mfaDecision.Decision.Should().Be(FlowDecision.RequiresMfa);

        // Advance 20 minutes and perform TOTP step-up -> AAL2 proved at t+20m.
        clock.Advance(TimeSpan.FromMinutes(20));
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
                        ProvedAt = clock.GetUtcNow(),
                    },
                ],
            },
            AbortToken
        );

        // Session was created 20m ago, but TOTP was proved NOW -> 5m step-up MaxAge MUST pass!
        var freshDecision = await evaluator.EvaluateAsync(
            new FlowEvaluationContext
            {
                Session = steppedUp!.Session,
                Roles = ["admin"],
                Requirement = new StepUpRequirement
                {
                    MinimumAssurance = AssuranceLevel.Aal2,
                    RequiredMethods = [AuthenticationMethodNames.Totp],
                    MaxAge = TimeSpan.FromMinutes(5),
                },
            },
            AbortToken
        );
        freshDecision.IsAllowed.Should().BeTrue();

        // Advance 6 minutes and rotate the session: refresh does NOT refresh factor proof time -> step-up MUST fail!
        clock.Advance(TimeSpan.FromMinutes(6));
        var rotated = await sessions.RefreshAsync(
            new SessionRefreshRequest { RefreshToken = issued.RefreshToken },
            AbortToken
        );
        rotated.Succeeded.Should().BeTrue();

        var staleDecision = await evaluator.EvaluateAsync(
            new FlowEvaluationContext
            {
                Session = rotated.Session,
                Roles = ["admin"],
                Requirement = new StepUpRequirement
                {
                    MinimumAssurance = AssuranceLevel.Aal2,
                    RequiredMethods = [AuthenticationMethodNames.Totp],
                    MaxAge = TimeSpan.FromMinutes(5),
                },
            },
            AbortToken
        );
        staleDecision.Decision.Should().Be(FlowDecision.RequiresStepUp);
    }

    [Fact]
    public async Task should_enforce_mfa_for_configured_account_types()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessAuthentication(auth =>
        {
            auth.AddFlowPolicy(f => f.AccountTypesRequiringMfa = ["staff"]);
        });

        await using var sp = services.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<IAuthenticationFlowEvaluator>();

        var staffAal1 = await evaluator.EvaluateAsync(
            new FlowEvaluationContext
            {
                AccountType = "staff",
                Subject = new VerifiedSubject
                {
                    SubjectId = "staff-1",
                    AccountType = "staff",
                    Proofs =
                    [
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Password,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = clock.GetUtcNow(),
                        },
                    ],
                },
            },
            AbortToken
        );
        staffAal1.Decision.Should().Be(FlowDecision.RequiresMfa);

        var customerAal1 = await evaluator.EvaluateAsync(
            new FlowEvaluationContext
            {
                AccountType = "customer",
                Subject = new VerifiedSubject
                {
                    SubjectId = "cust-1",
                    AccountType = "customer",
                    Proofs =
                    [
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Password,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = clock.GetUtcNow(),
                        },
                    ],
                },
            },
            AbortToken
        );
        customerAal1.IsAllowed.Should().BeTrue();
    }

    [Fact]
    public async Task should_clamp_large_step_up_max_age_without_overflow_and_reject_non_positive_max_age()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessAuthentication(auth =>
        {
            auth.AddFlowPolicy(f => f.DefaultStepUpMaxAge = TimeSpan.MaxValue);
        });

        await using var sp = services.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<IAuthenticationFlowEvaluator>();

        var subject = new VerifiedSubject
        {
            SubjectId = "u1",
            Proofs =
            [
                new AuthenticationMethodProof
                {
                    Method = AuthenticationMethodNames.Password,
                    AssuranceLevel = AssuranceLevel.Aal1,
                    ProvedAt = clock.GetUtcNow().AddHours(-1),
                },
            ],
        };

        var fromExplicitMaxValue = await evaluator.EvaluateAsync(
            new FlowEvaluationContext
            {
                Subject = subject,
                Requirement = new StepUpRequirement
                {
                    MinimumAssurance = AssuranceLevel.Aal1,
                    MaxAge = TimeSpan.MaxValue,
                },
            },
            AbortToken
        );
        fromExplicitMaxValue.IsAllowed.Should().BeTrue();

        var fromDefaultMaxValue = await evaluator.EvaluateAsync(
            new FlowEvaluationContext
            {
                Subject = subject,
                Requirement = new StepUpRequirement { MinimumAssurance = AssuranceLevel.Aal1, MaxAge = null },
            },
            AbortToken
        );
        fromDefaultMaxValue.IsAllowed.Should().BeTrue();

        foreach (var badMaxAge in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1), TimeSpan.MinValue })
        {
            var act = () =>
                evaluator.EvaluateAsync(
                    new FlowEvaluationContext
                    {
                        Subject = subject,
                        Requirement = new StepUpRequirement
                        {
                            MinimumAssurance = AssuranceLevel.Aal1,
                            MaxAge = badMaxAge,
                        },
                    },
                    AbortToken
                );
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }
    }
}
