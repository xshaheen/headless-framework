// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Encryption;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class TotpAndRecoveryCodeUnitTests : TestBase
{
    [Fact]
    public void should_compute_and_verify_rfc6238_totp_codes_with_drift_and_normalization()
    {
        // RFC 6238 Appendix B SHA-1 test vector ("12345678901234567890" encoded in RFC 4648 Base32).
        var rfcVector = string.Concat("GEZDGNBV", "GY3TQOJQ", "GEZDGNBV", "GY3TQOJQ");
        var t59 = DateTimeOffset.FromUnixTimeSeconds(59);

        // RFC 6238 8-digit vector at T=59 is 94287082 -> 6-digit code is 287082.
        TotpAlgorithm.ComputeCode(rfcVector, t59).Should().Be("287082");

        // Exact step, -1 step, +1 step accepted with drift=1; +2 step rejected.
        var formatted = "287 082";
        TotpAlgorithm.Verify(rfcVector, formatted, t59, allowedDriftSteps: 1).Should().Be(1);
        TotpAlgorithm.Verify(rfcVector, "287-082", t59 + TimeSpan.FromSeconds(30), allowedDriftSteps: 1).Should().Be(1);
        TotpAlgorithm.Verify(rfcVector, "287082", t59 - TimeSpan.FromSeconds(30), allowedDriftSteps: 1).Should().Be(1);
        TotpAlgorithm
            .Verify(rfcVector, "287082", t59 + TimeSpan.FromSeconds(60), allowedDriftSteps: 1)
            .Should()
            .BeNull();
        TotpAlgorithm.Verify(rfcVector, "abc123", t59, allowedDriftSteps: 1).Should().BeNull();
        TotpAlgorithm.Verify(rfcVector, "12345", t59, allowedDriftSteps: 1).Should().BeNull();
    }

    [Fact]
    public void should_elevate_password_plus_recovery_code_to_aal2_and_keep_single_recovery_code_at_aal1()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

        var recoveryOnly = new AuthenticationMethodProof
        {
            Method = AuthenticationMethodNames.RecoveryCode,
            AssuranceLevel = AssuranceLevel.Aal1,
            ProvedAt = now,
        };
        VerifiedSubject.ResolveFactorCategory(recoveryOnly).Should().Be(AuthenticationFactorCategory.Possession);
        VerifiedSubject.ComputeAssuranceLevel([recoveryOnly]).Should().Be(AssuranceLevel.Aal1);

        var password = new AuthenticationMethodProof
        {
            Method = AuthenticationMethodNames.Password,
            AssuranceLevel = AssuranceLevel.Aal1,
            ProvedAt = now,
        };
        VerifiedSubject.ComputeAssuranceLevel([password, recoveryOnly]).Should().Be(AssuranceLevel.Aal2);
    }

    [Fact]
    public void should_validate_totp_options_bounds()
    {
        var validator = new TotpOptionsValidator();
        validator.Validate(new TotpOptions()).IsValid.Should().BeTrue();
        validator.Validate(new TotpOptions { Issuer = "Bad:Issuer" }).IsValid.Should().BeFalse();
        validator.Validate(new TotpOptions { AllowedDriftSteps = 4 }).IsValid.Should().BeFalse();
        validator.Validate(new TotpOptions { RecoveryCodeCount = 0 }).IsValid.Should().BeFalse();
        validator.Validate(new TotpOptions { RecoveryCodeLength = 8 }).IsValid.Should().BeFalse();
        validator.Validate(new TotpOptions { SetupLifetime = TimeSpan.Zero }).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task should_prefer_encrypted_totp_verifier_over_identity_verifier_when_both_are_registered()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IFieldEncryptor, TestFieldEncryptor>();
        services.AddDbContext<TotpPrecedenceDbContext>(o => o.UseSqlite("DataSource=:memory:"));
        services
            .AddIdentityCore<IdentityUser>()
            .AddEntityFrameworkStores<TotpPrecedenceDbContext>()
            .AddDefaultTokenProviders();
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddTotp();
            auth.AddIdentityVerifiers<IdentityUser>();
        });

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();
        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
        totpVerifier.GetType().Name.Should().Be("TotpCredentialVerifier");

        // Verify full enrollment -> confirmation -> verification works without touching AspNetUserTokens.
        var setup = await totpService.BeginSetupAsync(
            new TotpSetupRequest { SubjectId = "user-precedence", AccountLabel = "user@example.com" },
            AbortToken
        );
        var confirmCode = TotpAlgorithm.ComputeCode(setup.SharedKey, clock.GetUtcNow());
        (await totpService.ConfirmSetupAsync("user-precedence", confirmCode, AbortToken)).Succeeded.Should().BeTrue();

        clock.Advance(TimeSpan.FromSeconds(30));
        var nextCode = TotpAlgorithm.ComputeCode(setup.SharedKey, clock.GetUtcNow());
        var verified = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = "user-precedence", Code = nextCode },
            new CredentialVerificationContext(),
            AbortToken
        );
        verified.Succeeded.Should().BeTrue();
    }

    private sealed class TotpPrecedenceDbContext(DbContextOptions<TotpPrecedenceDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<IdentityUser>();
        }
    }
}
