// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Authentication.InMemory;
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

    [Theory]
    [InlineData(4)]
    [InlineData(1_000)]
    public void should_throw_when_allowed_drift_steps_exceeds_maximum(int allowedDriftSteps)
    {
        var rfcVector = string.Concat("GEZDGNBV", "GY3TQOJQ", "GEZDGNBV", "GY3TQOJQ");
        var t59 = DateTimeOffset.FromUnixTimeSeconds(59);

        var act = () => TotpAlgorithm.Verify(rfcVector, "287082", t59, allowedDriftSteps);

        act.Should().ThrowExactly<ArgumentOutOfRangeException>();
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
        validator.Validate(new TotpOptions { EncryptionScope = string.Empty }).IsValid.Should().BeTrue();
        validator.Validate(new TotpOptions { EncryptionScope = "tenant-1" }).IsValid.Should().BeTrue();
        validator.Validate(new TotpOptions { EncryptionScope = " tenant-1 " }).IsValid.Should().BeFalse();
        validator.Validate(new TotpOptions { EncryptionScope = "bad\0scope" }).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task should_refuse_in_memory_enrollment_instead_of_evicting_confirmed_authenticators()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IFieldEncryptor, TestFieldEncryptor>();
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory(o => o.MaxAuthenticators = 1);
            auth.AddTotp();
        });

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();

        var setup = await totpService.BeginSetupAsync(
            new TotpSetupRequest { SubjectId = "confirmed-1", AccountLabel = "c1@example.com" },
            AbortToken
        );
        var code = TotpAlgorithm.ComputeCode(setup.SharedKey, clock.GetUtcNow());
        (await totpService.ConfirmSetupAsync("confirmed-1", code, AbortToken)).Succeeded.Should().BeTrue();

        var overflow = async () =>
            await totpService.BeginSetupAsync(
                new TotpSetupRequest { SubjectId = "confirmed-2", AccountLabel = "c2@example.com" },
                AbortToken
            );
        await overflow.Should().ThrowAsync<InvalidOperationException>();
        (await totpService.GetStatusAsync("confirmed-1", AbortToken)).IsEnrolled.Should().BeTrue();
    }

    [Fact]
    public async Task should_wrap_encrypted_totp_and_recovery_codes_with_identity_lockout_and_subject_mapping()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var dbName = $"totp-identity-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IFieldEncryptor, TestFieldEncryptor>();
        services.AddDbContext<TotpPrecedenceDbContext>(o =>
            o.UseSqlite($"DataSource={dbName};Mode=Memory;Cache=Shared")
        );
        services
            .AddIdentityCore<IdentityUser>(o =>
            {
                o.Lockout.MaxFailedAccessAttempts = 2;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
                o.Lockout.AllowedForNewUsers = true;
            })
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<TotpPrecedenceDbContext>();
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddTotp();
            auth.AddIdentityVerifiers<IdentityUser>();
            auth.AddIdentityVerifiers<IdentityUser>("admin");
        });

        await using var keepAlive = new Microsoft.Data.Sqlite.SqliteConnection(
            $"DataSource={dbName};Mode=Memory;Cache=Shared"
        );
        await keepAlive.OpenAsync(AbortToken);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TotpPrecedenceDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        (await roleManager.CreateAsync(new IdentityRole("admin"))).Succeeded.Should().BeTrue();

        var user = new IdentityUser
        {
            Id = "user-precedence",
            UserName = "alice",
            Email = "alice@example.com",
        };
        (await userManager.CreateAsync(user)).Succeeded.Should().BeTrue();
        (await userManager.AddToRoleAsync(user, "admin")).Succeeded.Should().BeTrue();

        var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();
        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
        var recoveryVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<RecoveryCodeCredential>>();
        var keyedTotpVerifier = scope.ServiceProvider.GetRequiredKeyedService<ICredentialVerifier<TotpCredential>>(
            "admin"
        );
        totpVerifier.GetType().Name.Should().StartWith("IdentityEncryptedTotpCredentialVerifier");
        keyedTotpVerifier.GetType().Name.Should().StartWith("IdentityEncryptedTotpCredentialVerifier");
        recoveryVerifier.GetType().Name.Should().StartWith("IdentityRecoveryCodeCredentialVerifier");

        // 1. Unknown user is rejected even if a stray TOTP row existed.
        var missingUser = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = "missing-user", Code = "123456" },
            new CredentialVerificationContext(),
            AbortToken
        );
        missingUser.Succeeded.Should().BeFalse();
        missingUser.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);

        // 2. Enroll and confirm encrypted TOTP for the real Identity user.
        var setup = await totpService.BeginSetupAsync(
            new TotpSetupRequest { SubjectId = user.Id, AccountLabel = "alice@example.com" },
            AbortToken
        );
        var confirmCode = TotpAlgorithm.ComputeCode(setup.SharedKey, clock.GetUtcNow());
        var confirmed = await totpService.ConfirmSetupAsync(user.Id, confirmCode, AbortToken);
        confirmed.Succeeded.Should().BeTrue();

        // 3. Valid next-step code succeeds and maps Identity roles, email, and username onto VerifiedSubject.
        clock.Advance(TimeSpan.FromSeconds(30));
        var nextCode = TotpAlgorithm.ComputeCode(setup.SharedKey, clock.GetUtcNow());
        var verified = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id, Code = nextCode },
            new CredentialVerificationContext(),
            AbortToken
        );
        verified.Succeeded.Should().BeTrue();
        verified.Subject!.Roles.Should().Contain("admin");
        verified.Subject.Email.Should().Be("alice@example.com");
        verified.Subject.UserName.Should().Be("alice");

        // 4. Recovery code succeeds and maps Identity roles too.
        var recoveryResult = await recoveryVerifier.VerifyAsync(
            new RecoveryCodeCredential { SubjectId = user.Id, Code = confirmed.RecoveryCodes[0] },
            new CredentialVerificationContext(),
            AbortToken
        );
        recoveryResult.Succeeded.Should().BeTrue();
        recoveryResult.Subject!.Roles.Should().Contain("admin");

        // 5. Repeated invalid TOTP codes increment Identity AccessFailedCount and trigger Lockout.
        var invalidCode = string.Equals("000001", nextCode, StringComparison.Ordinal) ? "000002" : "000001";
        var bad1 = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id, Code = invalidCode },
            new CredentialVerificationContext(),
            AbortToken
        );
        bad1.Succeeded.Should().BeFalse();
        bad1.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(1);

        var bad2 = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id, Code = invalidCode },
            new CredentialVerificationContext(),
            AbortToken
        );
        bad2.Succeeded.Should().BeFalse();
        bad2.FailureReason.Should().Be(CredentialVerificationFailureReason.LockedOut);

        // 6. Locked-out user is refused even with a valid recovery code.
        var lockedRecovery = await recoveryVerifier.VerifyAsync(
            new RecoveryCodeCredential { SubjectId = user.Id, Code = confirmed.RecoveryCodes[1] },
            new CredentialVerificationContext(),
            AbortToken
        );
        lockedRecovery.Succeeded.Should().BeFalse();
        lockedRecovery.FailureReason.Should().Be(CredentialVerificationFailureReason.LockedOut);
    }

    private sealed class TotpPrecedenceDbContext(DbContextOptions<TotpPrecedenceDbContext> options)
        : Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityDbContext<IdentityUser, IdentityRole, string>(
            options
        );
}
