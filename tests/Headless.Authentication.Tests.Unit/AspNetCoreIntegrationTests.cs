// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Headless.Api;
using Headless.Authentication;
using Headless.Authentication.AspNetCore;
using Headless.Security;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Tests;

[ApiController]
[Route("mvc")]
public sealed class StepUpTestController : ControllerBase
{
    [HttpGet("standard")]
    [Authorize]
    public IActionResult Standard() =>
        Ok(new { impersonating = User.IsImpersonating(), actor = User.GetActorClaim()?.SubjectId });

    [HttpGet("stepup")]
    [RequiresStepUp(
        MinimumAssurance = AssuranceLevel.Aal2,
        MaxAgeSeconds = 300,
        RequiredMethods = [AuthenticationMethodNames.Totp]
    )]
    public IActionResult StepUp() => Ok(new { ok = true });

    [HttpGet("no-impersonation")]
    [DisallowImpersonation]
    public IActionResult NoImpersonation() => Ok(new { ok = true });
}

public sealed class AspNetCoreIntegrationTests : TestBase
{
    [Fact]
    public async Task should_enforce_step_up_on_both_mvc_and_minimal_api_and_check_impersonation_liveness_automatically()
    {
        using var rsa = RSA.Create(2048);
        var rsaPem = rsa.ExportPkcs8PrivateKeyPem();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        await using var app = await _BuildAppAsync(rsaPem, clock, validateAllSessionLiveness: false);
        using var client = app.GetTestClient();

        // 1. Public JWKS endpoint returns RSA public key anonymously with RFC 7517 application/jwk-set+json.
        var jwksResp = await client.GetAsync("/.well-known/jwks.json", AbortToken);
        jwksResp.StatusCode.Should().Be(HttpStatusCode.OK);
        jwksResp.Content.Headers.ContentType!.MediaType.Should().Be("application/jwk-set+json");
        var jwksBody = await jwksResp.Content.ReadAsStringAsync(AbortToken);
        using (var doc = JsonDocument.Parse(jwksBody))
        {
            doc.RootElement.GetProperty("keys").GetArrayLength().Should().Be(1);
            doc.RootElement.GetProperty("keys")[0].GetProperty("kid").GetString().Should().Be("rsa-1");
        }

        // 2. Anonymous requests to MVC and Minimal API step-up endpoints return 401.
        (await client.GetAsync("/mvc/stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/minimal/stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 3. Issue AAL1 session -> standard works, step-up returns 403 on BOTH MVC and Minimal API.
        await using var scope = app.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();

        var userSession = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "admin-1",
                    Roles = ["admin"],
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

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            userSession.AccessToken.Token
        );

        (await client.GetAsync("/mvc/standard", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/mvc/stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("/minimal/stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 4. Perform TOTP step-up -> BOTH MVC and Minimal API step-up endpoints now return 200.
        var steppedUp = await sessions.StepUpAsync(
            new SessionStepUpRequest
            {
                SessionId = userSession.Session.SessionId,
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

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            steppedUp!.AccessToken!.Token
        );
        (await client.GetAsync("/mvc/stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/minimal/stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 5. Advance 6 minutes (> 300s MaxAge): step-up gate refuses with 403 on BOTH MVC and Minimal API.
        clock.Advance(TimeSpan.FromMinutes(6));
        (await client.GetAsync("/mvc/stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("/minimal/stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 6. Start impersonation: act-bearing token works on standard, blocked on [DisallowImpersonation], and stopping it immediately returns 401!
        var impStart = await impersonation.StartAsync(
            new ImpersonationStartRequest
            {
                ImpersonatorSessionId = userSession.Session.SessionId,
                TargetSubject = new VerifiedSubject { SubjectId = "customer-7", Proofs = [] },
                Reason = "Investigate order",
            },
            AbortToken
        );
        impStart.Succeeded.Should().BeTrue();
        var imp = impStart.Session!;

        // Normal user can reach [DisallowImpersonation] on both MVC and Minimal API.
        (await client.GetAsync("/mvc/no-impersonation", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/minimal/no-impersonation", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Impersonating caller is forbidden on both MVC and Minimal API.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", imp.AccessToken.Token);
        (await client.GetAsync("/mvc/no-impersonation", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("/minimal/no-impersonation", AbortToken))
            .StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);

        var impResp = await client.GetAsync("/mvc/standard", AbortToken);
        impResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var impBody = await impResp.Content.ReadAsStringAsync(AbortToken);
        impBody.Should().Contain("admin-1");

        await impersonation.StopAsync(imp.Session.SessionId, cancellationToken: AbortToken);
        (await client.GetAsync("/mvc/standard", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 7. Default stateless posture for normal tokens: revoking a normal session still validates JWT until expiry!
        var normal = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "normal-user",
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

        await sessions.RevokeAsync(
            normal.Session.SessionId,
            SessionRevocationReason.UserSignOut,
            cancellationToken: AbortToken
        );
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", normal.AccessToken.Token);
        (await client.GetAsync("/mvc/standard", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_reject_revoked_normal_tokens_when_opt_in_session_liveness_is_enabled()
    {
        using var rsa = RSA.Create(2048);
        var rsaPem = rsa.ExportPkcs8PrivateKeyPem();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        await using var app = await _BuildAppAsync(rsaPem, clock, validateAllSessionLiveness: true);
        using var client = app.GetTestClient();

        await using var scope = app.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var issued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "strict-user",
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

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issued.AccessToken.Token);
        (await client.GetAsync("/mvc/standard", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);

        await sessions.RevokeAsync(
            issued.Session.SessionId,
            SessionRevocationReason.UserSignOut,
            cancellationToken: AbortToken
        );
        (await client.GetAsync("/mvc/standard", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task should_reject_exp_less_jwt_fail_closed_on_missing_auth_time_emit_token_expired_header_and_isolate_realms()
    {
        using var tenantRsa = RSA.Create(2048);
        using var adminRsa = RSA.Create(2048);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddAuthorization();
        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s => s.Pepper = "aspnetcore-multi-realm-pepper-at-least-32-chars-001");
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://tenant.aspnetcore.test";
                j.Audiences = ["tenant-api"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(10);
                j.AddRsaPemKey("tenant-k1", tenantRsa.ExportPkcs8PrivateKeyPem(), "RS256", isActive: true);
            });
            auth.AddJwtRealm("admin", j =>
            {
                j.Issuer = "https://admin.aspnetcore.test";
                j.Audiences = ["admin-api"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(10);
                j.AddRsaPemKey("admin-k1", adminRsa.ExportPkcs8PrivateKeyPem(), "RS256", isActive: true);
            });
            auth.AddAspNetCore(a =>
            {
                a.WriteTokenExpiredHeader = true;
                a.StepUpValidationMode = StepUpValidationMode.StatelessClaimsOnly;
            });
        });

        builder
            .Services.AddAuthentication(AuthenticationConstants.Schemes.Bearer)
            .AddHeadlessJwtBearer(AuthenticationConstants.Schemes.Bearer)
            .AddHeadlessJwtBearer("AdminBearer", realm: "admin");

        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHeadlessJwks("/.well-known/jwks.json");
        app.MapHeadlessJwks("/admin/.well-known/jwks.json", realm: "admin");
        app.MapGet("/tenant-only", () => Results.Ok())
            .RequireAuthorization(p =>
                p.AddAuthenticationSchemes(AuthenticationConstants.Schemes.Bearer).RequireAuthenticatedUser()
            );
        app.MapGet("/admin-only", () => Results.Ok())
            .RequireAuthorization(p => p.AddAuthenticationSchemes("AdminBearer").RequireAuthenticatedUser());
        app.MapGet("/stateless-maxage", () => Results.Ok())
            .RequireStepUp(
                AssuranceLevel.Aal2,
                maxAge: TimeSpan.FromMinutes(5),
                requiredMethods: [AuthenticationMethodNames.Totp]
            );
        await app.StartAsync(AbortToken);

        using var client = app.GetTestClient();

        // 1. Regression: exp-less JWT signed with the real key MUST be rejected with 401!
        var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
        var tenantKey = new RsaSecurityKey(tenantRsa) { KeyId = "tenant-k1" };
        var expLessJwt = handler.CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = "https://tenant.aspnetcore.test",
                Audience = "tenant-api",
                TokenType = JwtTokenOptions.DefaultTokenType,
                Subject = new ClaimsIdentity([new Claim(JwtClaimTypes.Subject, "no-exp-user")]),
                SigningCredentials = new SigningCredentials(tenantKey, SecurityAlgorithms.RsaSha256),
            }
        );

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", expLessJwt);
        (await client.GetAsync("/tenant-only", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 1b. Regression: wrong typ ("JWT" instead of "at+jwt") MUST be rejected with 401 (cross-JWT confusion defense)!
        var wrongTypJwt = handler.CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = "https://tenant.aspnetcore.test",
                Audience = "tenant-api",
                TokenType = "JWT",
                Expires = clock.GetUtcNow().AddMinutes(10).UtcDateTime,
                Subject = new ClaimsIdentity([new Claim(JwtClaimTypes.Subject, "wrong-typ-user")]),
                SigningCredentials = new SigningCredentials(tenantKey, SecurityAlgorithms.RsaSha256),
            }
        );
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", wrongTypJwt);
        (await client.GetAsync("/tenant-only", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 2. Regression: JWT with acr=aal2 & amr=totp but NO auth_time MUST fail closed on MaxAge (403)!
        var noAuthTimeJwt = handler.CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = "https://tenant.aspnetcore.test",
                Audience = "tenant-api",
                TokenType = JwtTokenOptions.DefaultTokenType,
                Expires = clock.GetUtcNow().AddMinutes(10).UtcDateTime,
                Subject = new ClaimsIdentity([
                    new Claim(JwtClaimTypes.Subject, "no-authtime-user"),
                    new Claim(JwtClaimTypes.AuthenticationContextClassReference, "aal2"),
                    new Claim(JwtClaimTypes.AuthenticationMethod, AuthenticationMethodNames.Totp),
                ]),
                SigningCredentials = new SigningCredentials(tenantKey, SecurityAlgorithms.RsaSha256),
            }
        );

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", noAuthTimeJwt);
        (await client.GetAsync("/stateless-maxage", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 2b. Regression: stateless multi-factor JWT with BOTH pwd and totp + recent auth_time MUST fail closed on
        // factor-specific MaxAge because scalar auth_time cannot prove which factor was proved recently!
        var multiMethodStatelessJwt = handler.CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = "https://tenant.aspnetcore.test",
                Audience = "tenant-api",
                TokenType = JwtTokenOptions.DefaultTokenType,
                Expires = clock.GetUtcNow().AddMinutes(10).UtcDateTime,
                Claims = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    [JwtClaimTypes.Subject] = "multi-method-user",
                    [JwtClaimTypes.AuthenticationContextClassReference] = "aal2",
                    [JwtClaimTypes.AuthenticationMethod] = new[]
                    {
                        AuthenticationMethodNames.Password,
                        AuthenticationMethodNames.Totp,
                        AuthenticationMethodNames.MultiFactor,
                    },
                    [JwtClaimTypes.AuthenticationTime] = clock.GetUtcNow().ToUnixTimeSeconds(),
                },
                SigningCredentials = new SigningCredentials(tenantKey, SecurityAlgorithms.RsaSha256),
            }
        );
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", multiMethodStatelessJwt);
        (await client.GetAsync("/stateless-maxage", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 2c. Regression: future auth_time MUST fail closed on MaxAge (403)!
        var futureAuthTimeJwt = handler.CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = "https://tenant.aspnetcore.test",
                Audience = "tenant-api",
                TokenType = JwtTokenOptions.DefaultTokenType,
                Expires = clock.GetUtcNow().AddMinutes(10).UtcDateTime,
                Claims = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    [JwtClaimTypes.Subject] = "future-user",
                    [JwtClaimTypes.AuthenticationContextClassReference] = "aal2",
                    [JwtClaimTypes.AuthenticationMethod] = new[] { AuthenticationMethodNames.Totp },
                    [JwtClaimTypes.AuthenticationTime] = clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds(),
                },
                SigningCredentials = new SigningCredentials(tenantKey, SecurityAlgorithms.RsaSha256),
            }
        );
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", futureAuthTimeJwt);
        (await client.GetAsync("/stateless-maxage", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 3. Multi-realm isolation + separate JWKS routes.
        var adminJwks = await (
            await client.GetAsync("/admin/.well-known/jwks.json", AbortToken)
        ).Content.ReadAsStringAsync(AbortToken);
        adminJwks.Should().Contain("admin-k1");
        adminJwks.Should().NotContain("tenant-k1");

        await using var scope = app.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var adminIssued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Realm = "admin",
                Subject = new VerifiedSubject
                {
                    SubjectId = "admin-1",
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

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            adminIssued.AccessToken.Token
        );
        (await client.GetAsync("/admin-only", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/tenant-only", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 4. Expired token returns 401 + Token-Expired: true header when WriteTokenExpiredHeader is enabled.
        clock.Advance(TimeSpan.FromMinutes(15));
        var expiredResp = await client.GetAsync("/admin-only", AbortToken);
        expiredResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        expiredResp.Headers.TryGetValues("Token-Expired", out var values).Should().BeTrue();
        values.Should().Contain("true");
    }

    [Fact]
    public async Task should_work_as_oidc_resource_server_without_jwt_issuance_and_reject_events_type_and_mismatched_sid_subject()
    {
        using var externalRsa = RSA.Create(2048);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var externalKey = new RsaSecurityKey(externalRsa) { KeyId = "ext-1" };

        // 1. OIDC resource server: AddAspNetCore() WITHOUT AddJwtTokens() + ordinary AddJwtBearer() works cleanly!
        var rsBuilder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        rsBuilder.WebHost.UseTestServer();
        rsBuilder.Services.AddSingleton<TimeProvider>(clock);
        rsBuilder.Services.AddAuthorization();
        rsBuilder.Services.AddHeadlessAuthentication(auth => auth.AddAspNetCore());
        rsBuilder
            .Services.AddAuthentication(AuthenticationConstants.Schemes.Bearer)
            .AddJwtBearer(o =>
            {
                o.MapInboundClaims = false;
                o.TimeProvider = clock;
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = "https://idp.external.test",
                    ValidAudience = "orders-api",
                    IssuerSigningKey = externalKey,
                    LifetimeValidator = (_, exp, _, _) => exp.HasValue && exp.Value > clock.GetUtcNow().UtcDateTime,
                };
            });

        await using (var rsApp = rsBuilder.Build())
        {
            rsApp.UseRouting();
            rsApp.UseAuthentication();
            rsApp.UseAuthorization();
            rsApp.MapGet("/rs-no-imp", () => Results.Ok()).RequireNonImpersonatedSession();
            await rsApp.StartAsync(AbortToken);

            var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
            var okToken = handler.CreateToken(
                new SecurityTokenDescriptor
                {
                    Issuer = "https://idp.external.test",
                    Audience = "orders-api",
                    Expires = clock.GetUtcNow().AddMinutes(10).UtcDateTime,
                    Subject = new ClaimsIdentity([new Claim(JwtClaimTypes.Subject, "ext-user")]),
                    SigningCredentials = new SigningCredentials(externalKey, SecurityAlgorithms.RsaSha256),
                }
            );

            using var rsClient = rsApp.GetTestClient();
            rsClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", okToken);
            (await rsClient.GetAsync("/rs-no-imp", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 2. AddHeadlessJwtBearer fails fast if caller sets EventsType (which would bypass Headless liveness events).
        var badBuilder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        badBuilder.WebHost.UseTestServer();
        badBuilder.Services.AddSingleton<TimeProvider>(clock);
        badBuilder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://bad.test";
                j.Audiences = ["api"];
                j.AddSymmetricKey("k1", "bad-events-type-secret-at-least-32-characters-long");
            });
            auth.AddAspNetCore();
        });
        badBuilder
            .Services.AddAuthentication(AuthenticationConstants.Schemes.Bearer)
            .AddHeadlessJwtBearer(configureOptions: o =>
                o.EventsType = typeof(Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents)
            );

        await using var badApp = badBuilder.Build();
        var getOptions = () =>
            badApp
                .Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>>()
                .Get(AuthenticationConstants.Schemes.Bearer);
        getOptions.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task should_support_hot_signing_key_rotation_without_restart_and_reject_mismatched_sid_subject()
    {
        using var rsa1 = RSA.Create(2048);
        using var rsa2 = RSA.Create(2048);
        var pem1 = rsa1.ExportPkcs8PrivateKeyPem();
        var pem2 = rsa2.ExportPkcs8PrivateKeyPem();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        var configData = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Jwt:Issuer"] = "https://rotate.test",
            ["Jwt:Audiences:0"] = "rotate-api",
            ["Jwt:SigningKeys:0:KeyId"] = "k1",
            ["Jwt:SigningKeys:0:Algorithm"] = "RS256",
            ["Jwt:SigningKeys:0:Kind"] = nameof(JwtSigningKeyKind.RsaPem),
            ["Jwt:SigningKeys:0:Key"] = pem1,
            ["Jwt:SigningKeys:0:IsActive"] = "true",
        };
        var reloadSource = new ReloadableMemoryConfigSource(configData);

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Configuration.Sources.Add(reloadSource);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddAuthorization();
        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s => s.Pepper = "hot-rotate-session-pepper-at-least-32-chars-001");
            auth.AddJwtTokens(builder.Configuration.GetSection("Jwt"));
            auth.AddAspNetCore();
        });
        builder.Services.AddAuthentication(AuthenticationConstants.Schemes.Bearer).AddHeadlessJwtBearer();

        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/ping", () => Results.Ok()).RequireAuthorization();
        app.MapGet("/stepup-sid", () => Results.Ok())
            .RequireStepUp(AssuranceLevel.Aal2, requiredMethods: [AuthenticationMethodNames.Totp]);
        await app.StartAsync(AbortToken);

        using var client = app.GetTestClient();
        await using var scope = app.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var issuedK1 = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "alice",
                    Proofs =
                    [
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Password,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = clock.GetUtcNow(),
                            Category = AuthenticationFactorCategory.Knowledge,
                        },
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Totp,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = clock.GetUtcNow(),
                            Category = AuthenticationFactorCategory.Possession,
                        },
                    ],
                },
            },
            AbortToken
        );
        issuedK1.AccessToken.KeyId.Should().Be("k1");

        // Hot-rotate signing keys: keep k1 for verification, activate k2 for signing.
        reloadSource.Update(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Jwt:Issuer"] = "https://rotate.test",
                ["Jwt:Audiences:0"] = "rotate-api",
                ["Jwt:SigningKeys:0:KeyId"] = "k1",
                ["Jwt:SigningKeys:0:Algorithm"] = "RS256",
                ["Jwt:SigningKeys:0:Kind"] = nameof(JwtSigningKeyKind.RsaPem),
                ["Jwt:SigningKeys:0:Key"] = pem1,
                ["Jwt:SigningKeys:0:IsActive"] = "false",
                ["Jwt:SigningKeys:1:KeyId"] = "k2",
                ["Jwt:SigningKeys:1:Algorithm"] = "RS256",
                ["Jwt:SigningKeys:1:Kind"] = nameof(JwtSigningKeyKind.RsaPem),
                ["Jwt:SigningKeys:1:Key"] = pem2,
                ["Jwt:SigningKeys:1:IsActive"] = "true",
            }
        );

        var issuedK2 = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "bob",
                    Proofs =
                    [
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Password,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = clock.GetUtcNow(),
                            Category = AuthenticationFactorCategory.Knowledge,
                        },
                    ],
                },
            },
            AbortToken
        );
        issuedK2.AccessToken.KeyId.Should().Be("k2");

        // Both the pre-rotation k1 token AND the newly signed k2 token validate without restart or ObjectDisposedException!
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            issuedK1.AccessToken.Token
        );
        (await client.GetAsync("/ping", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/stepup-sid", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            issuedK2.AccessToken.Token
        );
        (await client.GetAsync("/ping", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Forged/mismatched `sid` belonging to alice presented under sub=bob MUST be rejected (403)!
        var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
        var k2Key = new RsaSecurityKey(rsa2) { KeyId = "k2" };
        var mismatchedSidJwt = handler.CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = "https://rotate.test",
                Audience = "rotate-api",
                TokenType = JwtTokenOptions.DefaultTokenType,
                Expires = clock.GetUtcNow().AddMinutes(10).UtcDateTime,
                Subject = new ClaimsIdentity([
                    new Claim(JwtClaimTypes.Subject, "bob"),
                    new Claim(JwtClaimTypes.SessionId, issuedK1.Session.SessionId.ToString("D")),
                ]),
                SigningCredentials = new SigningCredentials(k2Key, SecurityAlgorithms.RsaSha256),
            }
        );
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", mismatchedSidJwt);
        (await client.GetAsync("/stepup-sid", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private sealed class ReloadableMemoryConfigSource(IDictionary<string, string?> initial)
        : Microsoft.Extensions.Configuration.IConfigurationSource
    {
        private readonly Provider _provider = new(initial);

        public Microsoft.Extensions.Configuration.IConfigurationProvider Build(
            Microsoft.Extensions.Configuration.IConfigurationBuilder builder
        ) => _provider;

        public void Update(IDictionary<string, string?> next) => _provider.Update(next);

        private sealed class Provider : Microsoft.Extensions.Configuration.ConfigurationProvider
        {
            public Provider(IDictionary<string, string?> initial) =>
                Data = new Dictionary<string, string?>(initial, StringComparer.OrdinalIgnoreCase);

            public void Update(IDictionary<string, string?> next)
            {
                Data = new Dictionary<string, string?>(next, StringComparer.OrdinalIgnoreCase);
                OnReload();
            }
        }
    }

    private static async Task<WebApplication> _BuildAppAsync(
        string rsaPem,
        FakeTimeProvider clock,
        bool validateAllSessionLiveness
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddControllers().AddApplicationPart(typeof(StepUpTestController).Assembly);
        builder.Services.AddAuthorization();
        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s => s.Pepper = "aspnetcore-session-pepper-at-least-32-chars-001");
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.aspnetcore.test";
                j.Audiences = ["aspnetcore-api"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(15);
                j.AddRsaPemKey("rsa-1", rsaPem, "RS256", isActive: true);
            });
            auth.AddAspNetCore(a =>
            {
                a.ValidateImpersonationLiveness = true;
                a.ValidateSessionLivenessOnAllRequests = validateAllSessionLiveness;
            });
        });

        builder.Services.AddAuthentication(AuthenticationConstants.Schemes.Bearer).AddHeadlessJwtBearer();

        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapHeadlessJwks();
        app.MapGet("/minimal/stepup", () => Results.Ok(new { ok = true }))
            .RequireStepUp(
                AssuranceLevel.Aal2,
                maxAge: TimeSpan.FromMinutes(5),
                requiredMethods: [AuthenticationMethodNames.Totp]
            );
        app.MapGet("/minimal/no-impersonation", () => Results.Ok(new { ok = true })).RequireNonImpersonatedSession();

        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task should_reject_undefined_step_up_validation_mode_on_options_validation()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessAuthentication(auth =>
            auth.AddAspNetCore(options => options.StepUpValidationMode = (StepUpValidationMode)99)
        );
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<HeadlessAuthenticationAspNetCoreOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public async Task should_fail_closed_in_stateless_step_up_when_max_age_comes_from_default_step_up_max_age()
    {
        using var rsa = RSA.Create(2048);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        StepUpAuthorizationFailureReason? capturedReason = null;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler>(
            new CapturingAuthorizationResultHandler(reason => capturedReason = reason)
        );
        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://default-maxage.test";
                j.Audiences = ["api"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(10);
                j.AddRsaPemKey("k1", rsa.ExportPkcs8PrivateKeyPem(), "RS256", isActive: true);
            });
            auth.AddFlowPolicy(f => f.DefaultStepUpMaxAge = TimeSpan.FromMinutes(5));
            auth.AddAspNetCore(a => a.StepUpValidationMode = StepUpValidationMode.StatelessClaimsOnly);
        });
        builder.Services.AddAuthentication(AuthenticationConstants.Schemes.Bearer).AddHeadlessJwtBearer();

        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/stepup-default-maxage", () => Results.Ok())
            .RequireStepUp(AssuranceLevel.Aal2, requiredMethods: [AuthenticationMethodNames.Totp]);
        await app.StartAsync(AbortToken);

        var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
        var key = new RsaSecurityKey(rsa) { KeyId = "k1" };
        var multiMethodJwt = handler.CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = "https://default-maxage.test",
                Audience = "api",
                TokenType = JwtTokenOptions.DefaultTokenType,
                Expires = clock.GetUtcNow().AddMinutes(10).UtcDateTime,
                Claims = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    [JwtClaimTypes.Subject] = "user-1",
                    [JwtClaimTypes.AuthenticationContextClassReference] = "aal2",
                    [JwtClaimTypes.AuthenticationMethod] = new[]
                    {
                        AuthenticationMethodNames.Password,
                        AuthenticationMethodNames.Totp,
                        AuthenticationMethodNames.MultiFactor,
                    },
                    [JwtClaimTypes.AuthenticationTime] = clock.GetUtcNow().ToUnixTimeSeconds(),
                },
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            }
        );

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", multiMethodJwt);

        var response = await client.GetAsync("/stepup-default-maxage", AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        capturedReason.Should().NotBeNull();
        capturedReason!.ErrorCode.Should().Be(AuthenticationErrors.Codes.StepUpRequired);
        capturedReason.EvaluationResult.Should().NotBeNull();
        capturedReason.EvaluationResult!.MaxAge.Should().Be(TimeSpan.FromMinutes(5));

        // Inline evaluation (without IAuthenticationFlowEvaluator) also enforces DefaultStepUpMaxAge.
        StepUpAuthorizationFailureReason? inlineReason = null;
        var inlineBuilder = WebApplication.CreateBuilder();
        inlineBuilder.WebHost.UseTestServer();
        inlineBuilder.Services.AddSingleton<TimeProvider>(clock);
        inlineBuilder.Services.AddAuthorization();
        inlineBuilder.Services.Configure<SignInFlowPolicyOptions>(o => o.DefaultStepUpMaxAge = TimeSpan.FromMinutes(5));
        inlineBuilder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler>(
            new CapturingAuthorizationResultHandler(reason => inlineReason = reason)
        );
        inlineBuilder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://default-maxage.test";
                j.Audiences = ["api"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(15);
                j.AddRsaPemKey("k1", rsa.ExportPkcs8PrivateKeyPem(), "RS256", isActive: true);
            });
            auth.AddAspNetCore(a => a.StepUpValidationMode = StepUpValidationMode.StatelessClaimsOnly);
        });
        inlineBuilder.Services.AddAuthentication(AuthenticationConstants.Schemes.Bearer).AddHeadlessJwtBearer();

        await using var inlineApp = inlineBuilder.Build();
        inlineApp.UseRouting();
        inlineApp.UseAuthentication();
        inlineApp.UseAuthorization();
        inlineApp.MapGet("/inline-stepup", () => Results.Ok()).RequireStepUp(AssuranceLevel.Aal1);
        await inlineApp.StartAsync(AbortToken);

        var staleSingleFactorJwt = handler.CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = "https://default-maxage.test",
                Audience = "api",
                TokenType = JwtTokenOptions.DefaultTokenType,
                Expires = clock.GetUtcNow().AddMinutes(10).UtcDateTime,
                Claims = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    [JwtClaimTypes.Subject] = "user-1",
                    [JwtClaimTypes.AuthenticationContextClassReference] = "aal1",
                    [JwtClaimTypes.AuthenticationMethod] = new[] { AuthenticationMethodNames.Password },
                    [JwtClaimTypes.AuthenticationTime] = clock.GetUtcNow().AddMinutes(-6).ToUnixTimeSeconds(),
                },
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            }
        );

        using var inlineClient = inlineApp.GetTestClient();
        inlineClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            staleSingleFactorJwt
        );
        var inlineResponse = await inlineClient.GetAsync("/inline-stepup", AbortToken);
        inlineResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        inlineReason.Should().NotBeNull();
        inlineReason!.EvaluationResult!.MaxAge.Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task should_handle_large_step_up_max_age_without_overflow_in_inline_step_up_handler()
    {
        using var rsa = RSA.Create(2048);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddAuthorization();
        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://inline-maxage.test";
                j.Audiences = ["api"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(10);
                j.AddRsaPemKey("k1", rsa.ExportPkcs8PrivateKeyPem(), "RS256", isActive: true);
            });
            auth.AddAspNetCore(a => a.StepUpValidationMode = StepUpValidationMode.StatelessClaimsOnly);
        });
        builder.Services.AddAuthentication(AuthenticationConstants.Schemes.Bearer).AddHeadlessJwtBearer();

        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/inline-maxvalue", () => Results.Ok())
            .RequireStepUp(AssuranceLevel.Aal1, maxAge: TimeSpan.MaxValue);
        await app.StartAsync(AbortToken);

        var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
        var key = new RsaSecurityKey(rsa) { KeyId = "k1" };

        var validJwt = handler.CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = "https://inline-maxage.test",
                Audience = "api",
                TokenType = JwtTokenOptions.DefaultTokenType,
                Expires = clock.GetUtcNow().AddMinutes(10).UtcDateTime,
                Claims = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    [JwtClaimTypes.Subject] = "user-1",
                    [JwtClaimTypes.AuthenticationContextClassReference] = "aal1",
                    [JwtClaimTypes.AuthenticationMethod] = new[] { AuthenticationMethodNames.Password },
                    [JwtClaimTypes.AuthenticationTime] = clock.GetUtcNow().AddMinutes(-1).ToUnixTimeSeconds(),
                },
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            }
        );

        var missingAuthTimeJwt = handler.CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = "https://inline-maxage.test",
                Audience = "api",
                TokenType = JwtTokenOptions.DefaultTokenType,
                Expires = clock.GetUtcNow().AddMinutes(10).UtcDateTime,
                Claims = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    [JwtClaimTypes.Subject] = "user-1",
                    [JwtClaimTypes.AuthenticationContextClassReference] = "aal1",
                    [JwtClaimTypes.AuthenticationMethod] = new[] { AuthenticationMethodNames.Password },
                },
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            }
        );

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", validJwt);
        (await client.GetAsync("/inline-maxvalue", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", missingAuthTimeJwt);
        (await client.GetAsync("/inline-maxvalue", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var badZero = () => new AuthorizationPolicyBuilder().RequireStepUp(AssuranceLevel.Aal1, maxAge: TimeSpan.Zero);
        badZero.Should().Throw<ArgumentOutOfRangeException>();

        var badMinValue = () =>
            new AuthorizationPolicyBuilder().RequireStepUp(AssuranceLevel.Aal1, maxAge: TimeSpan.MinValue);
        badMinValue.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_return_403_session_inactive_instead_of_500_when_step_up_session_realm_is_not_configured()
    {
        using var adminRsa = RSA.Create(2048);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        StepUpAuthorizationFailureReason? capturedReason = null;

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler>(
            new CapturingAuthorizationResultHandler(reason => capturedReason = reason)
        );
        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s => s.Pepper = "named-realm-only-session-pepper-at-least-32-chars-001");
            auth.AddJwtRealm("admin", j =>
            {
                j.Issuer = "https://admin-only.test";
                j.Audiences = ["admin-api"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(10);
                j.AddRsaPemKey("admin-k1", adminRsa.ExportPkcs8PrivateKeyPem(), "RS256", isActive: true);
            });
            auth.AddAspNetCore();
        });
        builder.Services.AddAuthentication("AdminBearer").AddHeadlessJwtBearer("AdminBearer", realm: "admin");

        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/admin/stepup", () => Results.Ok())
            .RequireAuthorization(p => p.AddAuthenticationSchemes("AdminBearer").RequireAuthenticatedUser())
            .RequireStepUp(AssuranceLevel.Aal2);
        await app.StartAsync(AbortToken);

        var store = app.Services.GetRequiredService<ISessionStore>();
        var now = clock.GetUtcNow();

        // Store two active sessions from realms not configured on this host: default (null) and retired ("retired").
        var defaultRealmSession = new SessionStoreCreateRequest
        {
            SessionId = Guid.NewGuid(),
            SubjectId = "admin-1",
            Realm = null,
            SessionSalt = new byte[32],
            KeyId = "v1",
            IdleLifetime = TimeSpan.FromHours(1),
            AbsoluteLifetime = TimeSpan.FromHours(8),
            LifetimeClass = SessionLifetimeClass.Standard,
            AllowRefresh = true,
            FactorProofs =
            [
                new AuthenticationMethodProof
                {
                    Method = AuthenticationMethodNames.Password,
                    AssuranceLevel = AssuranceLevel.Aal1,
                    ProvedAt = now,
                    Category = AuthenticationFactorCategory.Knowledge,
                },
                new AuthenticationMethodProof
                {
                    Method = AuthenticationMethodNames.Totp,
                    AssuranceLevel = AssuranceLevel.Aal1,
                    ProvedAt = now,
                    Category = AuthenticationFactorCategory.Possession,
                },
            ],
        };
        var retiredRealmSession = defaultRealmSession with { SessionId = Guid.NewGuid(), Realm = "retired" };
        await store.CreateAsync(defaultRealmSession, AbortToken);
        await store.CreateAsync(retiredRealmSession, AbortToken);

        var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
        var adminKey = new RsaSecurityKey(adminRsa) { KeyId = "admin-k1" };

        using var client = app.GetTestClient();

        foreach (var session in new[] { defaultRealmSession, retiredRealmSession })
        {
            capturedReason = null;
            var token = handler.CreateToken(
                new SecurityTokenDescriptor
                {
                    Issuer = "https://admin-only.test",
                    Audience = "admin-api",
                    TokenType = JwtTokenOptions.DefaultTokenType,
                    Expires = now.AddMinutes(10).UtcDateTime,
                    Subject = new ClaimsIdentity([
                        new Claim(JwtClaimTypes.Subject, "admin-1"),
                        new Claim(JwtClaimTypes.SessionId, session.SessionId.ToString("D")),
                    ]),
                    SigningCredentials = new SigningCredentials(adminKey, SecurityAlgorithms.RsaSha256),
                }
            );

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await client.GetAsync("/admin/stepup", AbortToken);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            capturedReason.Should().NotBeNull();
            capturedReason!.ErrorCode.Should().Be(AuthenticationErrors.Codes.SessionInactive);
        }
    }

    [Fact]
    public async Task should_fail_closed_with_403_instead_of_500_when_stateless_auth_time_exceeds_datetimeoffset_range()
    {
        using var rsa = RSA.Create(2048);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddAuthorization();
        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://authtime-range.test";
                j.Audiences = ["api"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(10);
                j.AddRsaPemKey("k1", rsa.ExportPkcs8PrivateKeyPem(), "RS256", isActive: true);
            });
            auth.AddAspNetCore(a => a.StepUpValidationMode = StepUpValidationMode.StatelessClaimsOnly);
        });
        builder.Services.AddAuthentication(AuthenticationConstants.Schemes.Bearer).AddHeadlessJwtBearer();

        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/stateless-maxage", () => Results.Ok())
            .RequireStepUp(
                AssuranceLevel.Aal2,
                maxAge: TimeSpan.FromMinutes(5),
                requiredMethods: [AuthenticationMethodNames.Totp]
            );
        await app.StartAsync(AbortToken);

        var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
        var key = new RsaSecurityKey(rsa) { KeyId = "k1" };
        using var client = app.GetTestClient();

        foreach (var outOfRangeEpoch in new[] { 1_766_690_000_000L, long.MaxValue })
        {
            var token = handler.CreateToken(
                new SecurityTokenDescriptor
                {
                    Issuer = "https://authtime-range.test",
                    Audience = "api",
                    TokenType = JwtTokenOptions.DefaultTokenType,
                    Expires = clock.GetUtcNow().AddMinutes(10).UtcDateTime,
                    Claims = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        [JwtClaimTypes.Subject] = "user-1",
                        [JwtClaimTypes.AuthenticationContextClassReference] = "aal2",
                        [JwtClaimTypes.AuthenticationMethod] = new[] { AuthenticationMethodNames.Totp },
                        [JwtClaimTypes.AuthenticationTime] = outOfRangeEpoch,
                    },
                    SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
                }
            );

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await client.GetAsync("/stateless-maxage", AbortToken);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task should_filter_principal_claims_to_authenticated_identities_and_handle_secondary_authenticated_identities()
    {
        var unauthSessionId = Guid.NewGuid();
        var primarySessionId = Guid.NewGuid();
        var secondarySessionId = Guid.NewGuid();
        var unauthActorJson = $$"""{"sub":"spoof-admin","sid":"{{unauthSessionId:D}}"}""";
        var primaryActorJson = $$"""{"sub":"primary-admin","sid":"{{primarySessionId:D}}"}""";
        var secondaryActorJson = $$"""{"sub":"secondary-admin","sid":"{{secondarySessionId:D}}"}""";

        // 1. Unauthenticated identity only: TryGetSessionId, IsImpersonating, GetActorClaim ignore unauthenticated claims.
        var unauthOnly = new ClaimsPrincipal(
            new ClaimsIdentity([
                new Claim(JwtClaimTypes.SessionId, unauthSessionId.ToString("D")),
                new Claim(JwtClaimTypes.Actor, unauthActorJson),
            ])
        );
        unauthOnly.TryGetSessionId(out _).Should().BeFalse();
        unauthOnly.IsImpersonating().Should().BeFalse();
        unauthOnly.GetActorClaim().Should().BeNull();

        // 2. Unauthenticated primary + authenticated secondary: reads from authenticated secondary, ignoring unauthenticated primary.
        var unauthPrimaryAuthSecondary = new ClaimsPrincipal([
            new ClaimsIdentity([
                new Claim(JwtClaimTypes.SessionId, unauthSessionId.ToString("D")),
                new Claim(JwtClaimTypes.Actor, unauthActorJson),
            ]),
            new ClaimsIdentity(
                [
                    new Claim(JwtClaimTypes.SessionId, secondarySessionId.ToString("D")),
                    new Claim(JwtClaimTypes.Actor, secondaryActorJson),
                ],
                authenticationType: "Bearer"
            ),
        ]);
        unauthPrimaryAuthSecondary.TryGetSessionId(out var extractedSecondary).Should().BeTrue();
        extractedSecondary.Should().Be(secondarySessionId);
        unauthPrimaryAuthSecondary.IsImpersonating().Should().BeTrue();
        unauthPrimaryAuthSecondary.GetActorClaim()!.SubjectId.Should().Be("secondary-admin");

        // 3. Two authenticated identities: prefers primary authenticated identity.
        var dualAuth = new ClaimsPrincipal([
            new ClaimsIdentity(
                [
                    new Claim(JwtClaimTypes.SessionId, primarySessionId.ToString("D")),
                    new Claim(JwtClaimTypes.Actor, primaryActorJson),
                ],
                authenticationType: "Primary"
            ),
            new ClaimsIdentity(
                [
                    new Claim(JwtClaimTypes.SessionId, secondarySessionId.ToString("D")),
                    new Claim(JwtClaimTypes.Actor, secondaryActorJson),
                ],
                authenticationType: "Secondary"
            ),
        ]);
        dualAuth.TryGetSessionId(out var extractedPrimary).Should().BeTrue();
        extractedPrimary.Should().Be(primarySessionId);
        dualAuth.GetActorClaim()!.SubjectId.Should().Be("primary-admin");

        // 4. DisallowImpersonationAuthorizationHandler with unauthenticated primary + authenticated secondary.
        var disallowHandler = new DisallowImpersonationAuthorizationHandler();
        var disallowReq = new DisallowImpersonationRequirement();

        var unauthSpoofedActWithCleanSecondary = new ClaimsPrincipal([
            new ClaimsIdentity([new Claim(JwtClaimTypes.Actor, unauthActorJson)]),
            new ClaimsIdentity([new Claim(JwtClaimTypes.Subject, "u1")], authenticationType: "Bearer"),
        ]);
        var ctxAllowed = new AuthorizationHandlerContext(
            [disallowReq],
            unauthSpoofedActWithCleanSecondary,
            resource: null
        );
        await disallowHandler.HandleAsync(ctxAllowed);
        ctxAllowed.HasSucceeded.Should().BeTrue();

        var ctxBlocked = new AuthorizationHandlerContext([disallowReq], unauthPrimaryAuthSecondary, resource: null);
        await disallowHandler.HandleAsync(ctxBlocked);
        ctxBlocked.HasFailed.Should().BeTrue();
        ctxBlocked
            .FailureReasons.OfType<StepUpAuthorizationFailureReason>()
            .Should()
            .ContainSingle(r => r.ErrorCode == AuthenticationErrors.Codes.ImpersonationNotAllowed);

        // 5. StepUpAuthorizationHandler ignores unauthenticated primary claims and evaluates authenticated secondary identity.
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessAuthentication(auth =>
            auth.AddAspNetCore(o => o.StepUpValidationMode = StepUpValidationMode.StatelessClaimsOnly)
        );
        await using var sp = services.BuildServiceProvider();
        var stepUpHandler = new StepUpAuthorizationHandler(
            sp,
            clock,
            sp.GetRequiredService<IOptionsMonitor<HeadlessAuthenticationAspNetCoreOptions>>()
        );
        var stepUpReq = new StepUpAuthorizationRequirement(
            new StepUpRequirement
            {
                MinimumAssurance = AssuranceLevel.Aal2,
                RequiredMethods = [AuthenticationMethodNames.Totp],
                MaxAge = TimeSpan.FromMinutes(5),
            }
        );

        // Unauthenticated primary spoofing aal2+totp + authenticated secondary with only aal1+pwd must FAIL.
        var spoofedStepUpPrincipal = new ClaimsPrincipal([
            new ClaimsIdentity([
                new Claim(JwtClaimTypes.Subject, "u1"),
                new Claim(JwtClaimTypes.AuthenticationContextClassReference, "aal2"),
                new Claim(JwtClaimTypes.AuthenticationMethod, AuthenticationMethodNames.Totp),
                new Claim(
                    JwtClaimTypes.AuthenticationTime,
                    now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
                ),
            ]),
            new ClaimsIdentity(
                [
                    new Claim(JwtClaimTypes.Subject, "u1"),
                    new Claim(JwtClaimTypes.AuthenticationContextClassReference, "aal1"),
                    new Claim(JwtClaimTypes.AuthenticationMethod, AuthenticationMethodNames.Password),
                    new Claim(
                        JwtClaimTypes.AuthenticationTime,
                        now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
                    ),
                ],
                authenticationType: "Bearer"
            ),
        ]);
        var spoofCtx = new AuthorizationHandlerContext([stepUpReq], spoofedStepUpPrincipal, resource: null);
        await stepUpHandler.HandleAsync(spoofCtx);
        spoofCtx.HasFailed.Should().BeTrue();
        spoofCtx.HasSucceeded.Should().BeFalse();

        // Unauthenticated primary + authenticated secondary carrying valid aal2+totp must SUCCEED.
        var validSecondaryStepUp = new ClaimsPrincipal([
            new ClaimsIdentity(),
            new ClaimsIdentity(
                [
                    new Claim(JwtClaimTypes.Subject, "u1"),
                    new Claim(JwtClaimTypes.AuthenticationContextClassReference, "aal2"),
                    new Claim(JwtClaimTypes.AuthenticationMethod, AuthenticationMethodNames.Totp),
                    new Claim(
                        JwtClaimTypes.AuthenticationTime,
                        now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
                    ),
                ],
                authenticationType: "Bearer"
            ),
        ]);
        var validCtx = new AuthorizationHandlerContext([stepUpReq], validSecondaryStepUp, resource: null);
        await stepUpHandler.HandleAsync(validCtx);
        validCtx.HasSucceeded.Should().BeTrue();

        // 6. Store-backed StepUpValidationMode.StoreWhenAvailable with unauthenticated primary + authenticated secondary.
        var storeServices = new ServiceCollection();
        storeServices.AddLogging();
        storeServices.AddSingleton<TimeProvider>(clock);
        storeServices.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s => s.Pepper = "session-pepper-at-least-32-characters-long-001");
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://store-stepup.test";
                j.Audiences = ["api"];
                j.AddSymmetricKey("k1", "symmetric-signing-key-at-least-32-characters-long-001");
            });
            auth.AddAspNetCore(o => o.StepUpValidationMode = StepUpValidationMode.StoreWhenAvailable);
        });
        await using var storeSp = storeServices.BuildServiceProvider();
        var sessionStore = storeSp.GetRequiredService<ISessionStore>();
        var activeSessionId = Guid.NewGuid();
        await sessionStore.CreateAsync(
            new SessionStoreCreateRequest
            {
                SessionId = activeSessionId,
                SubjectId = "u1",
                Realm = null,
                LifetimeClass = SessionLifetimeClass.Standard,
                AllowRefresh = true,
                SessionSalt = new byte[32],
                KeyId = "v1",
                IdleLifetime = TimeSpan.FromHours(1),
                AbsoluteLifetime = TimeSpan.FromHours(4),
                FactorProofs =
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
                        AssuranceLevel = AssuranceLevel.Aal1,
                        ProvedAt = now,
                    },
                ],
            },
            AbortToken
        );

        var storeStepUpHandler = new StepUpAuthorizationHandler(
            storeSp,
            clock,
            storeSp.GetRequiredService<IOptionsMonitor<HeadlessAuthenticationAspNetCoreOptions>>()
        );

        // Unauthenticated primary carrying a bogus sub/sid/iss + authenticated secondary carrying the valid session must succeed.
        var storeMultiIdentity = new ClaimsPrincipal([
            new ClaimsIdentity([
                new Claim(JwtClaimTypes.Subject, "spoof-user"),
                new Claim(JwtClaimTypes.SessionId, Guid.NewGuid().ToString("D")),
                new Claim(JwtClaimTypes.Issuer, "https://wrong-issuer.test"),
            ]),
            new ClaimsIdentity(
                [
                    new Claim(JwtClaimTypes.Subject, "u1"),
                    new Claim(JwtClaimTypes.SessionId, activeSessionId.ToString("D")),
                    new Claim(JwtClaimTypes.Issuer, "https://store-stepup.test"),
                ],
                authenticationType: "Bearer"
            ),
        ]);
        var storeValidCtx = new AuthorizationHandlerContext([stepUpReq], storeMultiIdentity, resource: null);
        await storeStepUpHandler.HandleAsync(storeValidCtx);
        storeValidCtx.HasSucceeded.Should().BeTrue();
    }

    private sealed class CapturingAuthorizationResultHandler(Action<StepUpAuthorizationFailureReason?> onFailure)
        : IAuthorizationMiddlewareResultHandler
    {
        private readonly Microsoft.AspNetCore.Authorization.Policy.AuthorizationMiddlewareResultHandler _fallback =
            new();

        public Task HandleAsync(
            RequestDelegate next,
            HttpContext context,
            AuthorizationPolicy policy,
            Microsoft.AspNetCore.Authorization.Policy.PolicyAuthorizationResult authorizeResult
        )
        {
            var reason = authorizeResult
                .AuthorizationFailure?.FailureReasons.OfType<StepUpAuthorizationFailureReason>()
                .FirstOrDefault();
            onFailure(reason);
            return _fallback.HandleAsync(next, context, policy, authorizeResult);
        }
    }
}
