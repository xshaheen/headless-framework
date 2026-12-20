// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Headless.Authentication;
using Headless.Security;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Tests;

public sealed class JwtAndJwksTests : TestBase
{
    [Fact]
    public async Task should_sign_with_rsa_and_ecdsa_export_only_public_asymmetric_keys_in_jwks_and_block_claim_spoofing()
    {
        using var rsa = RSA.Create(2048);
        var rsaPem = rsa.ExportPkcs8PrivateKeyPem();

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ecPem = ecdsa.ExportPkcs8PrivateKeyPem();

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s => s.Pepper = "session-pepper-at-least-32-characters-long-001");
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.example.test";
                j.Audiences = ["api-a", "api-b"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(15);
                j.AddRsaPemKey("rsa-active", rsaPem, "RS256", isActive: true);
                j.AddECDsaPemKey("ec-prev", ecPem, "ES256", isActive: false);
                j.AddSymmetricKey(
                    "sym-legacy",
                    "symmetric-secret-at-least-32-characters-long-001",
                    "HS256",
                    isActive: false
                );
            });
            auth.AddClaimsEnricher<SpoofingTestClaimsEnricher>();
        });

        await using var sp = services.BuildServiceProvider();
        var jwksProvider = sp.GetRequiredService<IJwksProvider>();
        var jwks = await jwksProvider.GetJwksAsync(AbortToken);

        // Symmetric keys must NEVER appear in JWKS; only public RSA and EC keys are exported.
        jwks.Keys.Should().HaveCount(2);
        jwks.Keys.Should()
            .Contain(k => k.KeyId == "rsa-active" && k.KeyType == "RSA" && k.Modulus != null && k.Exponent != null);
        jwks.Keys.Should()
            .Contain(k =>
                k.KeyId == "ec-prev" && k.KeyType == "EC" && k.Curve == "P-256" && k.X != null && k.Y != null
            );
        jwks.Keys.Should().NotContain(k => k.KeyId == "sym-legacy");

        await using var scope = sp.CreateAsyncScope();
        var sessionManager = scope.ServiceProvider.GetRequiredService<ISessionManager>();

        var issued = await sessionManager.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "user-real",
                    TenantId = "tenant-real",
                    AccountType = "member",
                    Roles = ["editor"],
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
                CustomAbsoluteLifetime = TimeSpan.FromMinutes(5), // shorter than 15m JWT lifetime -> JWT must clamp!
            },
            AbortToken
        );

        issued.AccessToken.KeyId.Should().Be("rsa-active");
        issued.AccessToken.ExpiresAt.Should().Be(clock.GetUtcNow().AddMinutes(5));

        var handler = new JsonWebTokenHandler();
        var jwt = handler.ReadJsonWebToken(issued.AccessToken.Token);

        // Verify signature against the exported public RSA key.
        var publicKey = new RsaSecurityKey(rsa.ExportParameters(includePrivateParameters: false))
        {
            KeyId = "rsa-active",
        };
        var validation = await handler.ValidateTokenAsync(
            issued.AccessToken.Token,
            new TokenValidationParameters
            {
                ValidIssuer = "https://auth.example.test",
                ValidAudiences = ["api-a", "api-b"],
                IssuerSigningKey = publicKey,
                LifetimeValidator = (_, expires, _, _) =>
                    expires.HasValue && expires.Value > clock.GetUtcNow().UtcDateTime,
            }
        );
        validation.IsValid.Should().BeTrue();

        // Enricher's custom claim is included, while its spoofed sub/sid/act/acr are rejected.
        jwt.GetClaim("custom_org").Value.Should().Be("acme");
        jwt.Subject.Should().Be("user-real");
        jwt.GetClaim(JwtClaimTypes.SessionId).Value.Should().Be(issued.Session.SessionId.ToString("D"));
        jwt.GetClaim(JwtClaimTypes.AuthenticationContextClassReference).Value.Should().Be("aal1");
        jwt.TryGetClaim(JwtClaimTypes.Actor, out _).Should().BeFalse();
    }

    [Fact]
    public async Task should_emit_nested_rfc8693_act_claim_and_enforce_depth_cap_of_8()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s => s.Pepper = "session-pepper-at-least-32-characters-long-002");
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.example.test";
                j.Audiences = ["api"];
                j.AddSymmetricKey("k1", "symmetric-signing-key-at-least-32-characters-long-002");
            });
        });

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var sessionManager = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();

        var root = await sessionManager.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "actor-0",
                    TenantId = "t0",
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

        var current = root;
        for (var i = 1; i <= SessionFieldLimits.MaxActorChainDepth; i++)
        {
            current = await impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = current.Session.SessionId,
                    TargetSubject = new VerifiedSubject
                    {
                        SubjectId = $"actor-{i}",
                        TenantId = "t0",
                        Proofs = [],
                    },
                    Reason = $"Delegation hop {i}",
                },
                AbortToken
            );
        }

        // Depth 8 succeeded and emitted a nested RFC 8693 act claim in the JWT.
        current.Session.Impersonation!.ActorChain.Depth.Should().Be(SessionFieldLimits.MaxActorChainDepth);
        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(current.AccessToken.Token);
        var actJson = jwt.GetClaim(JwtClaimTypes.Actor).Value;
        using var doc = JsonDocument.Parse(actJson);
        doc.RootElement.GetProperty("sub").GetString().Should().Be("actor-7");

        // Hop 9 must be rejected.
        var hop9 = () =>
            impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = current.Session.SessionId,
                    TargetSubject = new VerifiedSubject { SubjectId = "actor-9", Proofs = [] },
                    Reason = "Too deep",
                },
                AbortToken
            );
        await hop9.Should().ThrowAsync<InvalidOperationException>();
    }

    private sealed class SpoofingTestClaimsEnricher : IClaimsEnricher
    {
        public Task EnrichAsync(
            ClaimsEnrichmentContext context,
            IList<Claim> claims,
            CancellationToken cancellationToken
        )
        {
            claims.Add(new Claim("custom_org", "acme"));
            claims.Add(new Claim(JwtClaimTypes.Subject, "spoofed-subject"));
            claims.Add(new Claim(JwtClaimTypes.SessionId, Guid.NewGuid().ToString("D")));
            claims.Add(new Claim(JwtClaimTypes.AuthenticationContextClassReference, "aal3"));
            claims.Add(new Claim(JwtClaimTypes.Actor, """{"sub":"spoofed-admin"}"""));
            return Task.CompletedTask;
        }
    }
}
