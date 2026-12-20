// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Headless.Api;
using Headless.Authentication;
using Headless.Security;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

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

        // 1. Public JWKS endpoint returns RSA public key anonymously.
        var jwksResp = await client.GetAsync("/.well-known/jwks.json", AbortToken);
        jwksResp.StatusCode.Should().Be(HttpStatusCode.OK);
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
            steppedUp!.AccessToken.Token
        );
        (await client.GetAsync("/mvc/stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/minimal/stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 5. Advance 6 minutes (> 300s MaxAge): step-up gate refuses with 403 on BOTH MVC and Minimal API.
        clock.Advance(TimeSpan.FromMinutes(6));
        (await client.GetAsync("/mvc/stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("/minimal/stepup", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 6. Start impersonation: act-bearing token works, and stopping it immediately returns 401!
        var imp = await impersonation.StartAsync(
            new ImpersonationStartRequest
            {
                ImpersonatorSessionId = userSession.Session.SessionId,
                TargetSubject = new VerifiedSubject { SubjectId = "customer-7", Proofs = [] },
                Reason = "Investigate order",
            },
            AbortToken
        );

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", imp.AccessToken.Token);
        var impResp = await client.GetAsync("/mvc/standard", AbortToken);
        impResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var impBody = await impResp.Content.ReadAsStringAsync(AbortToken);
        impBody.Should().Contain("admin-1");

        await impersonation.StopAsync(imp.Session.SessionId, AbortToken);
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

        await sessions.RevokeAsync(normal.Session.SessionId, SessionRevocationReason.UserSignOut, AbortToken);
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

        await sessions.RevokeAsync(issued.Session.SessionId, SessionRevocationReason.UserSignOut, AbortToken);
        (await client.GetAsync("/mvc/standard", AbortToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static async Task<WebApplication> _BuildAppAsync(
        string rsaPem,
        FakeTimeProvider clock,
        bool validateAllSessionLiveness
    )
    {
        var builder = WebApplication.CreateBuilder();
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

        builder.Services.AddAuthentication(AuthenticationConstants.Schemas.Bearer).AddHeadlessJwtBearer();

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

        await app.StartAsync();
        return app;
    }
}
