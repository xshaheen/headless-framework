// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Headless.Authentication;
using Headless.Security;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
        var jwks = await jwksProvider.GetJwksAsync(cancellationToken: AbortToken);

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
            var hop = await impersonation.StartAsync(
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
            hop.Succeeded.Should().BeTrue();
            current = hop.Session!;
        }

        // Depth 8 succeeded and emitted a nested RFC 8693 act claim in the JWT.
        current.Session.Impersonation!.ActorChain.Depth.Should().Be(SessionFieldLimits.MaxActorChainDepth);
        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(current.AccessToken.Token);
        var actJson = jwt.GetClaim(JwtClaimTypes.Actor).Value;
        using var doc = JsonDocument.Parse(actJson);
        doc.RootElement.GetProperty("sub").GetString().Should().Be("actor-7");

        // Hop 9 must return typed MaxDepthExceeded failure without throwing.
        var hop9 = await impersonation.StartAsync(
            new ImpersonationStartRequest
            {
                ImpersonatorSessionId = current.Session.SessionId,
                TargetSubject = new VerifiedSubject { SubjectId = "actor-9", Proofs = [] },
                Reason = "Too deep",
            },
            AbortToken
        );
        hop9.Succeeded.Should().BeFalse();
        hop9.FailureReason.Should().Be(ImpersonationStartFailureReason.MaxActorChainDepthExceeded);
    }

    [Fact]
    public async Task should_support_multiple_isolated_jwt_realms_account_id_claim_auto_mfa_amr_and_nbf_toggle()
    {
        using var tenantRsa = RSA.Create(2048);
        using var adminRsa = RSA.Create(2048);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s => s.Pepper = "multi-realm-session-pepper-at-least-32-chars-001");
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://tenant.example.test";
                j.Audiences = ["tenant-api"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(15);
                j.AddRsaPemKey("tenant-k1", tenantRsa.ExportPkcs8PrivateKeyPem(), "RS256", isActive: true);
            });
            auth.AddJwtRealm("admin", j =>
            {
                j.Issuer = "https://admin.example.test";
                j.Audiences = ["admin-api"];
                j.AccessTokenLifetime = TimeSpan.FromMinutes(10);
                j.AccountTypeAccessTokenLifetimes["superadmin"] = TimeSpan.FromMinutes(5);
                j.EmitNotBefore = false;
                j.AddRsaPemKey("admin-k1", adminRsa.ExportPkcs8PrivateKeyPem(), "RS256", isActive: true);
            });
        });

        await using var sp = services.BuildServiceProvider();
        var jwksProvider = sp.GetRequiredService<IJwksProvider>();
        (await jwksProvider.GetJwksAsync(realm: null, AbortToken))
            .Keys.Should()
            .ContainSingle(k => k.KeyId == "tenant-k1");
        (await jwksProvider.GetJwksAsync(realm: "admin", AbortToken))
            .Keys.Should()
            .ContainSingle(k => k.KeyId == "admin-k1");

        await using var scope = sp.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();

        var adminIssued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Realm = "admin",
                Subject = new VerifiedSubject
                {
                    SubjectId = "admin-42",
                    AccountId = "acc-admin-42",
                    AccountType = "superadmin",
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

        // Per-account-type access token lifetime (5m) and admin realm key/issuer applied.
        adminIssued.AccessToken.KeyId.Should().Be("admin-k1");
        adminIssued.AccessToken.ExpiresAt.Should().Be(clock.GetUtcNow().AddMinutes(5));

        var adminJwt = new JsonWebTokenHandler().ReadJsonWebToken(adminIssued.AccessToken.Token);
        adminJwt.Typ.Should().Be(JwtTokenOptions.DefaultTokenType);
        adminJwt.Issuer.Should().Be("https://admin.example.test");
        adminJwt.GetClaim(UserClaimTypes.AccountId).Value.Should().Be("acc-admin-42");
        adminJwt.TryGetClaim(UserClaimTypes.SecurityStamp, out _).Should().BeFalse();
        adminJwt
            .Claims.Where(static c =>
                string.Equals(c.Type, JwtClaimTypes.AuthenticationMethod, StringComparison.Ordinal)
            )
            .Select(static c => c.Value)
            .Should()
            .Contain(AuthenticationMethodNames.MultiFactor);
        adminJwt.TryGetClaim(JwtClaimTypes.NotBefore, out _).Should().BeFalse();

        // Cross-realm impersonation: admin session impersonates a tenant user in the default realm!
        var imp = await impersonation.StartAsync(
            new ImpersonationStartRequest
            {
                ImpersonatorSessionId = adminIssued.Session.SessionId,
                TargetSubject = new VerifiedSubject
                {
                    SubjectId = "tenant-user-7",
                    TenantId = "acme",
                    Proofs = [],
                },
                Reason = "Cross-realm support",
                TargetRealm = null,
            },
            AbortToken
        );
        imp.Succeeded.Should().BeTrue();
        imp.Session!.AccessToken.KeyId.Should().Be("tenant-k1");
        var impJwt = new JsonWebTokenHandler().ReadJsonWebToken(imp.Session.AccessToken.Token);
        impJwt.Issuer.Should().Be("https://tenant.example.test");
    }

    [Fact]
    public async Task should_refuse_token_for_expired_session_omit_security_stamp_and_validate_key_algorithms()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessAuthentication(auth =>
        {
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.example.test";
                j.Audiences = ["api"];
                j.AddSymmetricKey("k1", "symmetric-signing-key-at-least-32-characters-long-003");
            });
        });

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var issuer = scope.ServiceProvider.GetRequiredService<IAccessTokenIssuer>();

        // SecurityStamp on VerifiedSubject must NEVER be emitted in the readable JWT payload.
        var active = await issuer.IssueAsync(
            new AccessTokenIssueRequest
            {
                Session = new SessionRecord
                {
                    SessionId = Guid.NewGuid(),
                    SubjectId = "u1",
                    LifetimeClass = SessionLifetimeClass.Standard,
                    Generation = 1,
                    CreatedAt = clock.GetUtcNow(),
                    IdleExpiresAt = clock.GetUtcNow().AddHours(1),
                    AbsoluteExpiresAt = clock.GetUtcNow().AddHours(2),
                    FactorProofs = [],
                },
                Subject = new VerifiedSubject
                {
                    SubjectId = "u1",
                    SecurityStamp = "secret-identity-security-stamp-never-emit",
                    Proofs = [],
                },
            },
            AbortToken
        );
        var parsed = new JsonWebTokenHandler().ReadJsonWebToken(active.Token);
        parsed.TryGetClaim(UserClaimTypes.SecurityStamp, out _).Should().BeFalse();
        parsed.Typ.Should().Be("at+jwt");

        // Expired session MUST throw rather than extending exp by 1s.
        var expiredCall = () =>
            issuer.IssueAsync(
                new AccessTokenIssueRequest
                {
                    Session = new SessionRecord
                    {
                        SessionId = Guid.NewGuid(),
                        SubjectId = "u1",
                        LifetimeClass = SessionLifetimeClass.Standard,
                        Generation = 1,
                        CreatedAt = clock.GetUtcNow().AddHours(-2),
                        IdleExpiresAt = clock.GetUtcNow().AddHours(-1),
                        AbsoluteExpiresAt = clock.GetUtcNow().AddSeconds(-1),
                        FactorProofs = [],
                    },
                },
                AbortToken
            );
        await expiredCall.Should().ThrowAsync<InvalidOperationException>();

        // Store clock offset allows issuing when TimeProvider leads raw store AbsoluteExpiresAt, clamps to remaining
        // store lifetime, honors caller edits via `with { AbsoluteExpiresAt = ... }`, and refuses expired sessions.
        var leadingNow = clock.GetUtcNow();
        var leadingSession = new SessionRecord
        {
            SessionId = Guid.NewGuid(),
            SubjectId = "u1",
            LifetimeClass = SessionLifetimeClass.Standard,
            Generation = 1,
            CreatedAt = leadingNow.AddDays(-3),
            IdleExpiresAt = leadingNow.AddDays(-2),
            AbsoluteExpiresAt = leadingNow.AddDays(-3).AddMinutes(5),
            StoreClockOffset = TimeSpan.FromDays(3),
            FactorProofs = [],
        };
        var alignedActive = await issuer.IssueAsync(
            new AccessTokenIssueRequest { Session = leadingSession },
            AbortToken
        );
        alignedActive.IssuedAt.Should().Be(leadingNow);
        alignedActive.ExpiresAt.Should().Be(leadingNow.AddMinutes(5));

        var shortenedCall = () =>
            issuer.IssueAsync(
                new AccessTokenIssueRequest
                {
                    Session = leadingSession with { AbsoluteExpiresAt = leadingSession.CreatedAt.AddSeconds(-1) },
                },
                AbortToken
            );
        await shortenedCall.Should().ThrowAsync<InvalidOperationException>();

        var alignedExpiredCall = () =>
            issuer.IssueAsync(
                new AccessTokenIssueRequest
                {
                    Session = new SessionRecord
                    {
                        SessionId = Guid.NewGuid(),
                        SubjectId = "u1",
                        LifetimeClass = SessionLifetimeClass.Standard,
                        Generation = 1,
                        CreatedAt = leadingNow.AddDays(5),
                        IdleExpiresAt = leadingNow.AddDays(6),
                        AbsoluteExpiresAt = leadingNow.AddDays(6),
                        StoreClockOffset = TimeSpan.FromDays(-6) - TimeSpan.FromSeconds(1),
                        FactorProofs = [],
                    },
                },
                AbortToken
            );
        await alignedExpiredCall.Should().ThrowAsync<InvalidOperationException>();

        // Validator rejects incompatible algorithm/key kind, short HS512 key, and mismatched EC curve.
        var validator = new JwtTokenOptionsValidator();

        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var badCurve = new JwtTokenOptions { Issuer = "https://auth.test", Audiences = ["api"] }.AddECDsaPemKey(
            "ec1",
            p256.ExportPkcs8PrivateKeyPem(),
            algorithm: "ES512"
        );
        validator.Validate(badCurve).IsValid.Should().BeFalse();

        var shortHs512 = new JwtTokenOptions { Issuer = "https://auth.test", Audiences = ["api"] }.AddSymmetricKey(
            "s1",
            "only-32-bytes-long-not-64-bytes!",
            algorithm: "HS512"
        );
        validator.Validate(shortHs512).IsValid.Should().BeFalse();

        var wrongKindAlg = new JwtTokenOptions { Issuer = "https://auth.test", Audiences = ["api"] }.AddSymmetricKey(
            "s2",
            new string('a', 64),
            algorithm: "RS256"
        );
        validator.Validate(wrongKindAlg).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task should_reject_public_only_active_asymmetric_keys_and_allow_public_only_inactive_verification_keys()
    {
        using var rsa = RSA.Create(2048);
        var rsaPrivatePem = rsa.ExportPkcs8PrivateKeyPem();
        var rsaPublicPem = rsa.ExportSubjectPublicKeyInfoPem();

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ecPublicPem = ecdsa.ExportSubjectPublicKeyInfoPem();

        // Active RSA public-only PEM must fail options validation and name the key id without leaking key material.
        var rsaServices = new ServiceCollection();
        rsaServices.AddLogging();
        rsaServices.AddHeadlessAuthentication(auth =>
        {
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.example.test";
                j.Audiences = ["api"];
                j.AddRsaPemKey("rsa-pub-active", rsaPublicPem, "RS256", isActive: true);
            });
        });

        await using (var rsaSp = rsaServices.BuildServiceProvider())
        {
            var act = () => rsaSp.GetRequiredService<IOptions<JwtTokenOptions>>().Value;
            var ex = act.Should().Throw<OptionsValidationException>().Which;
            ex.Message.Should().Contain("rsa-pub-active");
            ex.Message.Should().NotContain("BEGIN PUBLIC KEY");
            ex.Message.Should().NotContain(rsaPublicPem);
        }

        // Active ECDSA public-only PEM must also fail options validation and name the key id without leaking key material.
        var ecServices = new ServiceCollection();
        ecServices.AddLogging();
        ecServices.AddHeadlessAuthentication(auth =>
        {
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.example.test";
                j.Audiences = ["api"];
                j.AddECDsaPemKey("ec-pub-active", ecPublicPem, "ES256", isActive: true);
            });
        });

        await using (var ecSp = ecServices.BuildServiceProvider())
        {
            var act = () => ecSp.GetRequiredService<IOptions<JwtTokenOptions>>().Value;
            var ex = act.Should().Throw<OptionsValidationException>().Which;
            ex.Message.Should().Contain("ec-pub-active");
            ex.Message.Should().NotContain("BEGIN PUBLIC KEY");
            ex.Message.Should().NotContain(ecPublicPem);
        }

        // Inactive public-only RSA and ECDSA keys remain valid for verification alongside an active private key.
        var verifyOnlyServices = new ServiceCollection();
        verifyOnlyServices.AddLogging();
        verifyOnlyServices.AddHeadlessAuthentication(auth =>
        {
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.example.test";
                j.Audiences = ["api"];
                j.AddRsaPemKey("rsa-priv-active", rsaPrivatePem, "RS256", isActive: true);
                j.AddRsaPemKey("rsa-pub-verify", rsaPublicPem, "PS256", isActive: false);
                j.AddECDsaPemKey("ec-pub-verify", ecPublicPem, "ES256", isActive: false);
            });
        });

        await using var verifySp = verifyOnlyServices.BuildServiceProvider();
        var options = verifySp.GetRequiredService<IOptions<JwtTokenOptions>>().Value;
        options.SigningKeys.Should().HaveCount(3);

        var jwks = await verifySp.GetRequiredService<IJwksProvider>().GetJwksAsync(cancellationToken: AbortToken);
        jwks.Keys.Should().HaveCount(3);
    }

    [Fact]
    public async Task should_report_validation_failures_instead_of_throwing_on_null_option_collections_or_entries()
    {
        static async Task AssertJwtValidationFailsAsync(Action<JwtTokenOptions> mutate)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHeadlessAuthentication(auth =>
            {
                auth.AddJwtTokens(j =>
                {
                    j.Issuer = "https://auth.example.test";
                    j.Audiences = ["api"];
                    j.AddSymmetricKey("k1", "symmetric-signing-key-at-least-32-characters-long-001");
                    mutate(j);
                });
            });

            await using var sp = services.BuildServiceProvider();
            var act = () => sp.GetRequiredService<IOptions<JwtTokenOptions>>().Value;
            act.Should().Throw<OptionsValidationException>();
        }

        static async Task AssertSessionValidationFailsAsync(Action<SessionOptions> mutate)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHeadlessAuthentication(auth =>
            {
                auth.UseInMemory();
                auth.AddSessions(s =>
                {
                    s.Pepper = "session-pepper-at-least-32-characters-long-001";
                    mutate(s);
                });
            });

            await using var sp = services.BuildServiceProvider();
            var act = () => sp.GetRequiredService<IOptions<SessionOptions>>().Value;
            act.Should().Throw<OptionsValidationException>();
        }

        static async Task AssertChallengeValidationFailsAsync(Action<ChallengeOptions> mutate)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHeadlessAuthentication(auth =>
            {
                auth.UseInMemory();
                auth.AddChallenges(c =>
                {
                    c.Pepper = "challenge-pepper-at-least-32-characters-long-001";
                    mutate(c);
                });
            });

            await using var sp = services.BuildServiceProvider();
            var act = () => sp.GetRequiredService<IOptions<ChallengeOptions>>().Value;
            act.Should().Throw<OptionsValidationException>();
        }

        await AssertJwtValidationFailsAsync(static j => j.Audiences = null!);
        await AssertJwtValidationFailsAsync(static j => j.SigningKeys = null!);
        await AssertJwtValidationFailsAsync(static j => j.SigningKeys = [null!]);
        await AssertJwtValidationFailsAsync(static j => j.AccountTypeAccessTokenLifetimes = null!);

        await AssertSessionValidationFailsAsync(static s => s.AccountTypeLifetimes = null!);
        await AssertSessionValidationFailsAsync(static s => s.AccountTypeLifetimes["admin"] = null!);
        await AssertSessionValidationFailsAsync(static s =>
            s.AccountTypeLifetimes["admin"] = new Dictionary<SessionLifetimeClass, SessionLifetimePolicy>
            {
                [SessionLifetimeClass.Standard] = null!,
            }
        );
        await AssertSessionValidationFailsAsync(static s => s.PreviousPeppers = null!);

        await AssertChallengeValidationFailsAsync(static c => c.PreviousPeppers = null!);
    }

    [Fact]
    public async Task should_reject_non_portable_active_key_id_and_previous_pepper_keys_in_session_and_challenge_options()
    {
        const string validPepper = "valid-pepper-at-least-32-characters-long-0001";
        const string previousPepper = "previous-pepper-at-least-32-characters-long-2";

        // Build the unpaired surrogate at runtime: [InlineData] metadata UTF-8 encodes it into U+FFFD.
        string[] invalidKeyIds = [" v1", "v1 ", "v1\0", "v1" + '\uD800'];

        static async Task assertSessionFailsAsync(Action<SessionOptions> mutate)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHeadlessAuthentication(auth =>
            {
                auth.UseInMemory();
                auth.AddSessions(s =>
                {
                    s.Pepper = validPepper;
                    mutate(s);
                });
            });

            await using var sp = services.BuildServiceProvider();
            var act = () => sp.GetRequiredService<IOptions<SessionOptions>>().Value;
            act.Should().Throw<OptionsValidationException>();
        }

        static async Task assertChallengeFailsAsync(Action<ChallengeOptions> mutate)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHeadlessAuthentication(auth =>
            {
                auth.UseInMemory();
                auth.AddChallenges(c =>
                {
                    c.Pepper = validPepper;
                    mutate(c);
                });
            });

            await using var sp = services.BuildServiceProvider();
            var act = () => sp.GetRequiredService<IOptions<ChallengeOptions>>().Value;
            act.Should().Throw<OptionsValidationException>();
        }

        foreach (var invalidKeyId in invalidKeyIds)
        {
            await assertSessionFailsAsync(s => s.ActiveKeyId = invalidKeyId);
            await assertSessionFailsAsync(s => s.PreviousPeppers[invalidKeyId] = previousPepper);
            await assertChallengeFailsAsync(c => c.ActiveKeyId = invalidKeyId);
            await assertChallengeFailsAsync(c => c.PreviousPeppers[invalidKeyId] = previousPepper);
        }

        // Valid portable key IDs continue to pass.
        var validServices = new ServiceCollection();
        validServices.AddLogging();
        validServices.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s =>
            {
                s.ActiveKeyId = "v2";
                s.Pepper = validPepper;
                s.PreviousPeppers["v1"] = previousPepper;
            });
            auth.AddChallenges(c =>
            {
                c.ActiveKeyId = "v2";
                c.Pepper = validPepper;
                c.PreviousPeppers["v1"] = previousPepper;
            });
        });

        await using var validProvider = validServices.BuildServiceProvider();
        validProvider.GetRequiredService<IOptions<SessionOptions>>().Value.ActiveKeyId.Should().Be("v2");
        validProvider.GetRequiredService<IOptions<ChallengeOptions>>().Value.ActiveKeyId.Should().Be("v2");
    }

    [Fact]
    public async Task should_clamp_max_value_access_token_lifetime_without_overflow_and_reject_non_positive_before_store_write()
    {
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
                j.Audiences = ["api"];
                j.AddSymmetricKey("k1", "symmetric-signing-key-at-least-32-characters-long-001");
            });
        });

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var impersonation = scope.ServiceProvider.GetRequiredService<IImpersonationManager>();
        var issuer = scope.ServiceProvider.GetRequiredService<IAccessTokenIssuer>();

        var subject = new VerifiedSubject
        {
            SubjectId = "overflow-user",
            Proofs =
            [
                new AuthenticationMethodProof
                {
                    Method = AuthenticationMethodNames.Password,
                    AssuranceLevel = AssuranceLevel.Aal1,
                    ProvedAt = clock.GetUtcNow(),
                },
            ],
        };

        var issued = await sessions.IssueAsync(
            new SessionIssueRequest { Subject = subject, AccessTokenLifetime = TimeSpan.MaxValue },
            AbortToken
        );
        issued.AccessToken.ExpiresAt.Should().Be(issued.Session.AbsoluteExpiresAt);

        var directMax = await issuer.IssueAsync(
            new AccessTokenIssueRequest { Session = issued.Session, AccessTokenLifetime = TimeSpan.MaxValue },
            AbortToken
        );
        directMax.ExpiresAt.Should().Be(issued.Session.AbsoluteExpiresAt);

        // Non-positive AccessTokenLifetime must throw before committing any session creation, rotation, or mutation.
        var badIssue = () =>
            sessions.IssueAsync(
                new SessionIssueRequest
                {
                    Subject = subject with { SubjectId = "bad-issue" },
                    AccessTokenLifetime = TimeSpan.Zero,
                },
                AbortToken
            );
        await badIssue.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await sessions.ListActiveForSubjectAsync("bad-issue", cancellationToken: AbortToken)).Should().BeEmpty();

        var badRefresh = () =>
            sessions.RefreshAsync(
                new SessionRefreshRequest { RefreshToken = issued.RefreshToken, AccessTokenLifetime = TimeSpan.Zero },
                AbortToken
            );
        await badRefresh.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await sessions.GetAsync(issued.Session.SessionId, AbortToken))!.Generation.Should().Be(1);

        var badStepUp = () =>
            sessions.StepUpAsync(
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
                    AccessTokenLifetime = TimeSpan.FromSeconds(-1),
                },
                AbortToken
            );
        await badStepUp.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await sessions.GetAsync(issued.Session.SessionId, AbortToken))!
            .FactorProofs.Should()
            .NotContain(p => p.Method == AuthenticationMethodNames.Totp);

        var badScope = () =>
            sessions.UpdateScopeAsync(
                new SessionScopeUpdateRequest
                {
                    SessionId = issued.Session.SessionId,
                    UpdateTenantId = true,
                    TenantId = "t-bad",
                    AccessTokenLifetime = TimeSpan.Zero,
                },
                AbortToken
            );
        await badScope.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await sessions.GetAsync(issued.Session.SessionId, AbortToken))!.TenantId.Should().BeNull();

        var badImp = () =>
            impersonation.StartAsync(
                new ImpersonationStartRequest
                {
                    ImpersonatorSessionId = issued.Session.SessionId,
                    TargetSubject = subject with { SubjectId = "bad-imp-target" },
                    Reason = "Support",
                    AccessTokenLifetime = TimeSpan.Zero,
                },
                AbortToken
            );
        await badImp.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await sessions.ListActiveForSubjectAsync("bad-imp-target", cancellationToken: AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public void should_not_cache_stale_signing_key_set_when_options_reload_races_with_get_realm()
    {
        var v1 = new JwtTokenOptions { Issuer = "https://auth.example.test", Audiences = ["api"] };
        v1.AddSymmetricKey("k1", "symmetric-signing-key-v1-at-least-32-bytes-long-001");

        var v2 = new JwtTokenOptions { Issuer = "https://auth.example.test", Audiences = ["api"] };
        v2.AddSymmetricKey("k2", "symmetric-signing-key-v2-at-least-32-bytes-long-002");

        var monitor = new RacingJwtOptionsMonitor(v1, v2);
        using var registry = new JwtSigningKeyRegistry(monitor);

        // First GetRealm triggers OnChange(v2) right after monitor.Get returns v1; the stale v1 must not be cached.
        var first = registry.GetRealm(null);
        var second = registry.GetRealm(null);

        first.KeySet.ActiveKeyId.Should().Be("k2");
        second.KeySet.ActiveKeyId.Should().Be("k2");
        second.Options.SigningKeys.Should().ContainSingle(k => k.KeyId == "k2");
    }

    private sealed class RacingJwtOptionsMonitor(JwtTokenOptions initial, JwtTokenOptions rotated)
        : IOptionsMonitor<JwtTokenOptions>
    {
        private readonly List<Action<JwtTokenOptions, string?>> _listeners = [];
        private int _getCalls;

        public JwtTokenOptions CurrentValue { get; private set; } = initial;

        public JwtTokenOptions Get(string? name)
        {
            var snapshot = CurrentValue;

            if (Interlocked.Increment(ref _getCalls) == 1)
            {
                CurrentValue = rotated;

                foreach (var listener in _listeners.ToArray())
                {
                    listener(rotated, name);
                }
            }

            return snapshot;
        }

        public IDisposable OnChange(Action<JwtTokenOptions, string?> listener)
        {
            _listeners.Add(listener);
            return new Subscription(() => _listeners.Remove(listener));
        }

        private sealed class Subscription(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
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
