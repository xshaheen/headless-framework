// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Authentication.Identity;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class IdentityVerifiersTests : TestBase
{
    private sealed class TestIdentityUser : IdentityUser<Guid>;

    private sealed class TestIdentityRole : IdentityRole<Guid>;

    private sealed class TestIdentityDbContext(DbContextOptions<TestIdentityDbContext> options)
        : IdentityDbContext<TestIdentityUser, TestIdentityRole, Guid>(options);

    // Separate DbContext type so EF Core's static model cache never shares a SchemaVersion < 3 model with passkey tests.
    private sealed class TestPasskeyIdentityDbContext(DbContextOptions<TestPasskeyIdentityDbContext> options)
        : IdentityDbContext<TestIdentityUser, TestIdentityRole, Guid>(options);

    private sealed class TestAuthenticatorTokenProvider : IUserTwoFactorTokenProvider<TestIdentityUser>
    {
        public Task<bool> CanGenerateTwoFactorTokenAsync(
            UserManager<TestIdentityUser> manager,
            TestIdentityUser user
        ) => Task.FromResult(true);

        public Task<string> GenerateAsync(
            string purpose,
            UserManager<TestIdentityUser> manager,
            TestIdentityUser user
        ) => Task.FromResult("654321");

        public Task<bool> ValidateAsync(
            string purpose,
            string token,
            UserManager<TestIdentityUser> manager,
            TestIdentityUser user
        ) =>
            Task.FromResult(
                int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code == 654321
            );
    }

    private sealed class StubPasskeyHandler(
        Func<PasskeyAssertionContext, PasskeyAssertionResult<TestIdentityUser>> handle
    ) : IPasskeyHandler<TestIdentityUser>
    {
        public Task<PasskeyCreationOptionsResult> MakeCreationOptionsAsync(
            PasskeyUserEntity userEntity,
            HttpContext httpContext
        ) => throw new NotSupportedException();

        public Task<PasskeyRequestOptionsResult> MakeRequestOptionsAsync(
            TestIdentityUser? user,
            HttpContext httpContext
        ) => throw new NotSupportedException();

        public Task<PasskeyAttestationResult> PerformAttestationAsync(PasskeyAttestationContext context) =>
            throw new NotSupportedException();

        public Task<PasskeyAssertionResult<TestIdentityUser>> PerformAssertionAsync(PasskeyAssertionContext context) =>
            Task.FromResult(handle(context));
    }

    [Fact]
    public async Task should_verify_password_with_lockout_and_guard_totp_against_replay_in_window()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddDbContext<TestIdentityDbContext>(o => o.UseSqlite(connection));
        services
            .AddIdentityCore<TestIdentityUser>(o =>
            {
                o.Lockout.MaxFailedAccessAttempts = 2;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
                o.Password.RequireNonAlphanumeric = false;
                o.Password.RequireUppercase = false;
            })
            .AddRoles<TestIdentityRole>()
            .AddEntityFrameworkStores<TestIdentityDbContext>()
            .AddTokenProvider<TestAuthenticatorTokenProvider>(TokenOptions.DefaultAuthenticatorProvider);

        services.AddHeadlessAuthentication(auth =>
        {
            auth.AddIdentityVerifiers<TestIdentityUser>(o =>
            {
                o.TotpReplayWindow = TimeSpan.FromSeconds(90);
            });
        });

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestIdentityDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<TestIdentityUser>>();
        var user = new TestIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = "alice",
            Email = "alice@example.com",
            LockoutEnabled = true,
        };
        (await userManager.CreateAsync(user, "Password123")).Succeeded.Should().BeTrue();
        await userManager.ResetAuthenticatorKeyAsync(user);

        var pwdVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<PasswordCredential>>();
        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();

        // Valid login via email lookup works and emits pwd / AAL1.
        var ok = await pwdVerifier.VerifyAsync(
            new PasswordCredential { Identifier = "alice@example.com", Password = "Password123" },
            new CredentialVerificationContext { TenantId = "tenant-1" },
            AbortToken
        );
        ok.Succeeded.Should().BeTrue();
        ok.Subject!.SubjectId.Should().Be(user.Id.ToString());
        ok.Subject.TenantId.Should().Be("tenant-1");
        ok.Subject.AssuranceLevel.Should().Be(AssuranceLevel.Aal1);

        // Valid login via direct SubjectId lookup (step-up re-auth) works too.
        var byId = await pwdVerifier.VerifyAsync(
            new PasswordCredential { SubjectId = user.Id.ToString(), Password = "Password123" },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        byId.Succeeded.Should().BeTrue();

        // Two wrong passwords lock out the account internally, but ALWAYS return InvalidCredentials (no lockout oracle!).
        var bad1 = await pwdVerifier.VerifyAsync(
            new PasswordCredential { Identifier = "alice", Password = "wrong" },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        bad1.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);

        var bad2 = await pwdVerifier.VerifyAsync(
            new PasswordCredential { Identifier = "alice", Password = "wrong" },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        bad2.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);

        // Once locked out, presenting the CORRECT password reveals LockedOut with RetryAfter.
        var lockedWithCorrectPwd = await pwdVerifier.VerifyAsync(
            new PasswordCredential { Identifier = "alice", Password = "Password123" },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        lockedWithCorrectPwd.FailureReason.Should().Be(CredentialVerificationFailureReason.LockedOut);
        lockedWithCorrectPwd.RetryAfter.Should().NotBeNull();

        // Unlock and test TOTP + replay guard.
        await userManager.SetLockoutEndDateAsync(user, null);
        await userManager.ResetAccessFailedCountAsync(user);

        var totpCode = await userManager.GenerateTwoFactorTokenAsync(
            user,
            userManager.Options.Tokens.AuthenticatorTokenProvider
        );

        // Standalone TOTP proves one possession factor (AAL1), NOT MFA; combining it with password elevates to AAL2.
        var totpFirst = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = totpCode },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        totpFirst.Succeeded.Should().BeTrue();
        totpFirst.Subject!.AssuranceLevel.Should().Be(AssuranceLevel.Aal1);
        totpFirst
            .Subject.Proofs.Select(static p => p.Method)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(AuthenticationMethodNames.Totp);

        VerifiedSubject
            .ComputeAssuranceLevel([.. ok.Subject!.Proofs, .. totpFirst.Subject.Proofs])
            .Should()
            .Be(AssuranceLevel.Aal2);

        // Replaying the exact same TOTP code (or a leading-zero numeric variant) inside the 90s window MUST fail.
        var totpReplay = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = "00" + totpCode },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        totpReplay.Succeeded.Should().BeFalse();
        totpReplay.FailureReason.Should().Be(CredentialVerificationFailureReason.ReplayDetected);

        // Once the replay window elapses, the replay guard expires the entry.
        clock.Advance(TimeSpan.FromSeconds(91));
        var totpAfterWindow = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = totpCode },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        totpAfterWindow.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_verify_passkey_assertion_update_sign_count_and_map_assurance_level()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        TestIdentityUser? targetUser = null;
        UserPasskeyInfo? verifiedPasskey = null;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddDbContext<TestPasskeyIdentityDbContext>(o => o.UseSqlite(connection));
        services
            .AddIdentityCore<TestIdentityUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
            .AddEntityFrameworkStores<TestPasskeyIdentityDbContext>();

        services.AddScoped<IPasskeyHandler<TestIdentityUser>>(_ => new StubPasskeyHandler(_ =>
            PasskeyAssertionResult.Success(verifiedPasskey!, targetUser!)
        ));

        services.AddHeadlessAuthentication(auth => auth.AddIdentityVerifiers<TestIdentityUser>());

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestPasskeyIdentityDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<TestIdentityUser>>();
        targetUser = new TestIdentityUser { Id = Guid.NewGuid(), UserName = "passkey-user" };
        (await userManager.CreateAsync(targetUser)).Succeeded.Should().BeTrue();

        var credId = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var pubKey = new byte[] { 9, 10, 11, 12 };
        var initialPasskey = new UserPasskeyInfo(
            credId,
            pubKey,
            clock.GetUtcNow(),
            signCount: 1,
            transports: ["internal"],
            isUserVerified: true,
            isBackupEligible: false,
            isBackedUp: false,
            attestationObject: [1],
            clientDataJson: [2]
        );
        (await userManager.AddOrUpdatePasskeyAsync(targetUser, initialPasskey)).Succeeded.Should().BeTrue();

        // Simulate assertion returning incremented sign count 2 on a device-bound UV hardware authenticator -> AAL3.
        verifiedPasskey = new UserPasskeyInfo(
            credId,
            pubKey,
            clock.GetUtcNow(),
            signCount: 2,
            transports: ["internal"],
            isUserVerified: true,
            isBackupEligible: false,
            isBackedUp: false,
            attestationObject: [1],
            clientDataJson: [2]
        );

        var verifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<PasskeyCredential>>();
        var result = await verifier.VerifyAsync(
            new PasskeyCredential { CredentialJson = """{"id":"AQIDBAUGBwg"}""", AssertionState = "state" },
            CredentialVerificationContext.Empty,
            AbortToken
        );

        // User-verified passkey yields AAL2 (never unverified AAL3 from !IsBackupEligible alone), with hwk as Metadata.
        result.Succeeded.Should().BeTrue();
        result.Subject!.AssuranceLevel.Should().Be(AssuranceLevel.Aal2);
        result
            .Subject.Proofs.Select(static p => p.Method)
            .Should()
            .Contain([AuthenticationMethodNames.Fido, AuthenticationMethodNames.HardwareKey]);

        var persisted = await userManager.GetPasskeyAsync(targetUser, credId);
        persisted.Should().NotBeNull();
        persisted!.SignCount.Should().Be(2);

        // Non-UV passkey MUST remain AAL1 even though both `fido` and `hwk` are emitted.
        verifiedPasskey = new UserPasskeyInfo(
            credId,
            pubKey,
            clock.GetUtcNow(),
            signCount: 3,
            transports: ["internal"],
            isUserVerified: false,
            isBackupEligible: false,
            isBackedUp: false,
            attestationObject: [1],
            clientDataJson: [2]
        );
        var nonUvResult = await verifier.VerifyAsync(
            new PasskeyCredential { CredentialJson = """{"id":"AQIDBAUGBwg"}""", AssertionState = "state" },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        nonUvResult.Succeeded.Should().BeTrue();
        nonUvResult.Subject!.AssuranceLevel.Should().Be(AssuranceLevel.Aal1);
    }

    [Fact]
    public async Task should_auto_wire_durable_challenge_store_totp_replay_guard_and_keyed_realm_verifiers()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddDbContext<TestIdentityDbContext>(o => o.UseSqlite(connection));
        services
            .AddIdentityCore<TestIdentityUser>(o =>
            {
                o.Password.RequireNonAlphanumeric = false;
                o.Password.RequireUppercase = false;
            })
            .AddRoles<TestIdentityRole>()
            .AddEntityFrameworkStores<TestIdentityDbContext>()
            .AddTokenProvider<TestAuthenticatorTokenProvider>(TokenOptions.DefaultAuthenticatorProvider);

        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddIdentityVerifiers<TestIdentityUser>("admin", o => o.TotpReplayWindow = TimeSpan.FromSeconds(60));
        });

        await using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<ITotpReplayGuard>().GetType().Name.Should().Be("ChallengeStoreTotpReplayGuard");

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestIdentityDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<TestIdentityUser>>();
        var adminUser = new TestIdentityUser { Id = Guid.NewGuid(), UserName = "realm-admin" };
        (await userManager.CreateAsync(adminUser, "Password123")).Succeeded.Should().BeTrue();

        var keyedPwd = scope.ServiceProvider.GetRequiredKeyedService<ICredentialVerifier<PasswordCredential>>("admin");
        var keyedTotp = scope.ServiceProvider.GetRequiredKeyedService<ICredentialVerifier<TotpCredential>>("admin");

        (
            await keyedPwd.VerifyAsync(
                new PasswordCredential { Identifier = "  realm-admin  ", Password = "Password123" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();

        // First TOTP succeeds, second within 60s fails via ChallengeStoreTotpReplayGuard, after 61s succeeds again!
        (
            await keyedTotp.VerifyAsync(
                new TotpCredential { SubjectId = adminUser.Id.ToString(), Code = "654321" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();

        var replayed = await keyedTotp.VerifyAsync(
            new TotpCredential { SubjectId = adminUser.Id.ToString(), Code = "654321" },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        replayed.FailureReason.Should().Be(CredentialVerificationFailureReason.ReplayDetected);

        clock.Advance(TimeSpan.FromSeconds(61));
        (
            await keyedTotp.VerifyAsync(
                new TotpCredential { SubjectId = adminUser.Id.ToString(), Code = "654321" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();
    }
}
