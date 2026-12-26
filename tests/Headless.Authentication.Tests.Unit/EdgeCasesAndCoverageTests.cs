// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using Headless.Authentication;
using Headless.Authentication.Identity;
using Headless.Security;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class EdgeCasesAndCoverageTests : TestBase
{
    private sealed class DenyCustomFlowPolicy : ISignInFlowPolicy
    {
        public Task<FlowEvaluationResult> EvaluateAsync(
            FlowEvaluationContext context,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                string.Equals(context.TenantId, "blocked-tenant", StringComparison.Ordinal)
                    ? FlowEvaluationResult.Deny("Tenant sign-in suspended.")
                    : FlowEvaluationResult.Allow()
            );
    }

    private sealed class EdgeUser : IdentityUser<Guid>;

    private sealed class EdgeRole : IdentityRole<Guid>;

    private sealed class EdgeDbContext(DbContextOptions<EdgeDbContext> options)
        : IdentityDbContext<EdgeUser, EdgeRole, Guid>(options);

    private sealed class FailingPasskeyHandler : IPasskeyHandler<EdgeUser>
    {
        public Task<PasskeyCreationOptionsResult> MakeCreationOptionsAsync(
            PasskeyUserEntity userEntity,
            HttpContext httpContext
        ) => throw new NotSupportedException();

        public Task<PasskeyRequestOptionsResult> MakeRequestOptionsAsync(EdgeUser? user, HttpContext httpContext) =>
            throw new NotSupportedException();

        public Task<PasskeyAttestationResult> PerformAttestationAsync(PasskeyAttestationContext context) =>
            throw new NotSupportedException();

        public Task<PasskeyAssertionResult<EdgeUser>> PerformAssertionAsync(PasskeyAssertionContext context) =>
            Task.FromResult(PasskeyAssertionResult.Fail<EdgeUser>(new PasskeyException("Assertion rejected")));
    }

    [Fact]
    public async Task should_apply_per_account_type_lifetimes_custom_flow_policy_and_verifier_edge_cases()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory(o =>
            {
                o.MaxChallenges = 100;
                o.MaxSessions = 100;
            });
            auth.AddChallenges(c => c.Pepper = "edge-challenge-pepper-at-least-32-characters-001");
            auth.AddSessions(s =>
            {
                s.Pepper = "edge-session-pepper-at-least-32-characters-001";
                s.AccountTypeLifetimes["service"] = new Dictionary<SessionLifetimeClass, SessionLifetimePolicy>
                {
                    [SessionLifetimeClass.Standard] = new()
                    {
                        IdleLifetime = TimeSpan.FromMinutes(20),
                        AbsoluteLifetime = TimeSpan.FromMinutes(40),
                    },
                };
            });
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://edge.test";
                j.Audiences = ["edge-api"];
                j.AddSymmetricKey("k1", "edge-jwt-signing-secret-at-least-32-characters-001");
            });
            auth.AddFlowPolicy<DenyCustomFlowPolicy>();
        });

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var challenges = scope.ServiceProvider.GetRequiredService<IChallengeService>();
        var otpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<OtpCredential>>();
        var linkVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<MagicLinkCredential>>();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var evaluator = scope.ServiceProvider.GetRequiredService<IAuthenticationFlowEvaluator>();

        // 1. Account-type lifetime override applies on issue and persists across refresh.
        var issued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "svc-1",
                    AccountType = "service",
                    AccountId = "acc-1",
                    UserName = "svc",
                    Email = "svc@example.test",
                    SecurityStamp = "stamp-1",
                    Proofs =
                    [
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Password,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = clock.GetUtcNow(),
                        },
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Sms,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = clock.GetUtcNow(),
                        },
                    ],
                },
            },
            AbortToken
        );

        // Two distinct AAL1 factors automatically elevate AssuranceLevel to AAL2!
        issued.Session.AssuranceLevel.Should().Be(AssuranceLevel.Aal2);
        (issued.Session.IdleExpiresAt - issued.Session.CreatedAt).Should().Be(TimeSpan.FromMinutes(20));
        (issued.Session.AbsoluteExpiresAt - issued.Session.CreatedAt).Should().Be(TimeSpan.FromMinutes(40));

        var fetched = await sessions.GetAsync(issued.Session.SessionId, AbortToken);
        fetched.Should().NotBeNull();
        fetched!.AccountType.Should().Be("service");

        // 2. Malformed refresh tokens rejected cleanly without throwing.
        foreach (
            var bad in new[]
            {
                "",
                "bad",
                "rt2.a.1.v1.abc",
                "rt1.notguid.1.v1.abc",
                "rt1.00000000000000000000000000000000.1.v1.abc",
                $"rt1.{Guid.NewGuid():N}.0.v1.abc",
                $"rt1.{Guid.NewGuid():N}.1.v1.!!!",
            }
        )
        {
            var res = await sessions.RefreshAsync(new SessionRefreshRequest { RefreshToken = bad }, AbortToken);
            res.Succeeded.Should().BeFalse();
            res.FailureReason.Should().Be(SessionRefreshFailureReason.InvalidToken);
        }

        // 3. OTP verifier by target + invalid cases + revoke by target.
        var otp = await challenges.IssueAsync(
            new ChallengeIssueRequest { Purpose = ChallengePurpose.SignInOtp, Target = "bob@example.test" },
            AbortToken
        );
        var missingBoth = await otpVerifier.VerifyAsync(
            new OtpCredential { Code = otp.Secret },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        missingBoth.Succeeded.Should().BeFalse();

        var verifiedByTarget = await otpVerifier.VerifyAsync(
            new OtpCredential { Target = "bob@example.test", Code = otp.Secret },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        verifiedByTarget.Succeeded.Should().BeTrue();

        // Replay of consumed OTP maps to ReplayDetected.
        var replayedOtp = await otpVerifier.VerifyAsync(
            new OtpCredential { ChallengeId = otp.ChallengeId, Code = otp.Secret },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        replayedOtp.FailureReason.Should().Be(CredentialVerificationFailureReason.ReplayDetected);

        // Invalid magic link maps to InvalidCredentials.
        var badLink = await linkVerifier.VerifyAsync(
            new MagicLinkCredential { Token = "not-a-valid-token" },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        badLink.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);

        // RevokeByTarget revokes active challenges.
        await challenges.IssueAsync(
            new ChallengeIssueRequest { Purpose = ChallengePurpose.EmailVerification, Target = "revoke@example.test" },
            AbortToken
        );
        (
            await challenges.RevokeByTargetAsync(
                ChallengePurpose.EmailVerification,
                "revoke@example.test",
                cancellationToken: AbortToken
            )
        )
            .Should()
            .Be(1);

        // 4. Custom ISignInFlowPolicy denies blocked tenant and allows normal tenant.
        var denied = await evaluator.EvaluateAsync(
            new FlowEvaluationContext { Session = issued.Session, TenantId = "blocked-tenant" },
            AbortToken
        );
        denied.Decision.Should().Be(FlowDecision.Denied);

        var allowed = await evaluator.EvaluateAsync(
            new FlowEvaluationContext { Session = issued.Session, TenantId = "good-tenant" },
            AbortToken
        );
        allowed.IsAllowed.Should().BeTrue();
    }

    [Fact]
    public async Task should_handle_identity_verifier_failure_branches_and_stateless_aspnetcore_step_up_claims_fallback()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddDbContext<EdgeDbContext>(o => o.UseSqlite(connection));
        services.AddIdentityCore<EdgeUser>().AddRoles<EdgeRole>().AddEntityFrameworkStores<EdgeDbContext>();
        services.AddScoped<IPasskeyHandler<EdgeUser>, FailingPasskeyHandler>();
        services.AddHeadlessAuthentication(auth => auth.AddIdentityVerifiers<EdgeUser>());

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EdgeDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);

        var pwd = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<PasswordCredential>>();
        var totp = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
        var passkey = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<PasskeyCredential>>();

        (
            await pwd.VerifyAsync(
                new PasswordCredential { Identifier = "", Password = "" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.InvalidCredentials);
        (
            await pwd.VerifyAsync(
                new PasswordCredential { Identifier = "missing", Password = "x" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.InvalidCredentials);
        (
            await totp.VerifyAsync(
                new TotpCredential { SubjectId = "", Code = "" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.InvalidCredentials);
        (
            await totp.VerifyAsync(
                new TotpCredential { SubjectId = Guid.NewGuid().ToString(), Code = "123456" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.InvalidCredentials);
        (
            await passkey.VerifyAsync(
                new PasskeyCredential { CredentialJson = "" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.InvalidCredentials);
        (
            await passkey.VerifyAsync(
                new PasskeyCredential { CredentialJson = "{}", AssertionState = "s" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.InvalidCredentials);

        // Principal helper handles malformed act claim gracefully.
        var badActPrincipal = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(JwtClaimTypes.Actor, "not-json")], "test")
        );
        badActPrincipal.IsImpersonating().Should().BeTrue();
        badActPrincipal.GetActorClaim().Should().BeNull();

        // Stateless ASP.NET Core host (JWT tokens only, no ISessionStore registered) evaluates step-up from JWT claims!
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddAuthorization();
        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://stateless.test";
                j.Audiences = ["stateless-api"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(10);
                j.AddRsaPemKey("rsa-s", pem, "RS256", isActive: true);
            });
            auth.AddAspNetCore();
        });
        builder.Services.AddAuthentication(AuthenticationConstants.Schemes.Bearer).AddHeadlessJwtBearer();

        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/stateless-stepup", () => Results.Ok())
            .RequireStepUp(
                AssuranceLevel.Aal2,
                maxAge: TimeSpan.FromMinutes(5),
                requireAllMethods: true,
                requiredMethods: [AuthenticationMethodNames.Totp]
            );
        await app.StartAsync(AbortToken);

        await using var issuerScope = app.Services.CreateAsyncScope();
        var issuer = issuerScope.ServiceProvider.GetRequiredService<IAccessTokenIssuer>();
        var token = await issuer.IssueAsync(
            new AccessTokenIssueRequest
            {
                Session = new SessionRecord
                {
                    SessionId = Guid.NewGuid(),
                    SubjectId = "stateless-user",
                    LifetimeClass = SessionLifetimeClass.Standard,
                    Generation = 1,
                    CreatedAt = clock.GetUtcNow(),
                    IdleExpiresAt = clock.GetUtcNow().AddHours(1),
                    AbsoluteExpiresAt = clock.GetUtcNow().AddHours(4),
                    FactorProofs =
                    [
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Totp,
                            AssuranceLevel = AssuranceLevel.Aal2,
                            ProvedAt = clock.GetUtcNow(),
                        },
                    ],
                },
            },
            AbortToken
        );

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        (await client.GetAsync("/stateless-stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Advance past JWT expiry (10m + 1m clock skew) -> 401!
        clock.Advance(TimeSpan.FromMinutes(12));
        (await client.GetAsync("/stateless-stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
