// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Authentication.Identity;
using Headless.Encryption;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class IdentityVerifiersTests : TestBase
{
    private sealed class TestIdentityUser : IdentityUser<Guid>;

    private sealed class SecondIdentityUser : IdentityUser<Guid>;

    private sealed class TestIdentityRole : IdentityRole<Guid>;

    private sealed class TestIdentityDbContext(DbContextOptions<TestIdentityDbContext> options)
        : IdentityDbContext<TestIdentityUser, TestIdentityRole, Guid>(options);

    // Separate DbContext type so EF Core's static model cache never shares a SchemaVersion < 3 model with passkey tests.
    private sealed class TestPasskeyIdentityDbContext(DbContextOptions<TestPasskeyIdentityDbContext> options)
        : IdentityDbContext<TestIdentityUser, TestIdentityRole, Guid>(options);

    private sealed class LongNumericTokenProvider : IUserTwoFactorTokenProvider<TestIdentityUser>
    {
        public Task<bool> CanGenerateTwoFactorTokenAsync(
            UserManager<TestIdentityUser> manager,
            TestIdentityUser user
        ) => Task.FromResult(true);

        public Task<string> GenerateAsync(
            string purpose,
            UserManager<TestIdentityUser> manager,
            TestIdentityUser user
        ) => Task.FromResult("123456789012");

        public Task<bool> ValidateAsync(
            string purpose,
            string token,
            UserManager<TestIdentityUser> manager,
            TestIdentityUser user
        ) =>
            Task.FromResult(
                long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var code)
                    && code == 123_456_789_012L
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
            .AddTokenProvider<AuthenticatorTokenProvider<TestIdentityUser>>(TokenOptions.DefaultAuthenticatorProvider);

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

        var totpCode = await _ComputeCurrentIdentityTotpCodeAsync(userManager, user);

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
            .AddTokenProvider<AuthenticatorTokenProvider<TestIdentityUser>>(TokenOptions.DefaultAuthenticatorProvider);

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
        await userManager.ResetAuthenticatorKeyAsync(adminUser);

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

        var totpCode = await _ComputeCurrentIdentityTotpCodeAsync(userManager, adminUser);

        // First TOTP succeeds, second within 60s fails via ChallengeStoreTotpReplayGuard, after 61s succeeds again!
        (
            await keyedTotp.VerifyAsync(
                new TotpCredential { SubjectId = adminUser.Id.ToString(), Code = totpCode },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();

        var replayed = await keyedTotp.VerifyAsync(
            new TotpCredential { SubjectId = adminUser.Id.ToString(), Code = totpCode },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        replayed.FailureReason.Should().Be(CredentialVerificationFailureReason.ReplayDetected);

        clock.Advance(TimeSpan.FromSeconds(61));
        (
            await keyedTotp.VerifyAsync(
                new TotpCredential { SubjectId = adminUser.Id.ToString(), Code = totpCode },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_keep_access_failed_count_on_password_success_when_two_factor_is_enabled_and_reach_lockout()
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
                o.Lockout.MaxFailedAccessAttempts = 3;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
                o.Password.RequireNonAlphanumeric = false;
                o.Password.RequireUppercase = false;
            })
            .AddRoles<TestIdentityRole>()
            .AddEntityFrameworkStores<TestIdentityDbContext>()
            .AddTokenProvider<AuthenticatorTokenProvider<TestIdentityUser>>(TokenOptions.DefaultAuthenticatorProvider);

        services.AddHeadlessAuthentication(auth => auth.AddIdentityVerifiers<TestIdentityUser>());

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestIdentityDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<TestIdentityUser>>();
        var user = new TestIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = "mfa-flag-user",
            LockoutEnabled = true,
        };
        (await userManager.CreateAsync(user, "Password123")).Succeeded.Should().BeTrue();
        (await userManager.SetTwoFactorEnabledAsync(user, true)).Succeeded.Should().BeTrue();

        var pwdVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<PasswordCredential>>();
        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();

        // Alternating valid password and wrong second-factor codes must accumulate failures and reach lockout.
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var pwd = await pwdVerifier.VerifyAsync(
                new PasswordCredential { Identifier = "mfa-flag-user", Password = "Password123" },
                CredentialVerificationContext.Empty,
                AbortToken
            );
            pwd.Succeeded.Should().BeTrue();

            var badTotp = await totpVerifier.VerifyAsync(
                new TotpCredential { SubjectId = user.Id.ToString(), Code = "000000" },
                CredentialVerificationContext.Empty,
                AbortToken
            );
            badTotp.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);
            (await userManager.GetAccessFailedCountAsync(user)).Should().Be(attempt);
        }

        // Valid password must not clear the two prior failed attempts.
        (
            await pwdVerifier.VerifyAsync(
                new PasswordCredential { Identifier = "mfa-flag-user", Password = "Password123" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(2);

        // Third wrong second-factor code locks out the account.
        var locked = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = "000000" },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        locked.FailureReason.Should().Be(CredentialVerificationFailureReason.LockedOut);
        locked.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task should_keep_access_failed_count_on_password_success_when_encrypted_totp_is_confirmed()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IFieldEncryptor, TestFieldEncryptor>();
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
            .AddEntityFrameworkStores<TestIdentityDbContext>();

        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddTotp();
            auth.AddIdentityVerifiers<TestIdentityUser>();
            auth.AddIdentityVerifiers<TestIdentityUser>("admin");
        });

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestIdentityDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<TestIdentityUser>>();
        var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();

        var user = new TestIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = "encrypted-totp-user",
            LockoutEnabled = true,
        };
        (await userManager.CreateAsync(user, "Password123")).Succeeded.Should().BeTrue();

        // Pending (unconfirmed) encrypted TOTP setup does not count as an enrolled second factor.
        var setup = await totpService.BeginSetupAsync(
            new TotpSetupRequest { SubjectId = user.Id.ToString(), AccountLabel = "encrypted@example.com" },
            AbortToken
        );

        var pwdVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<PasswordCredential>>();
        var keyedPwdVerifier = scope.ServiceProvider.GetRequiredKeyedService<ICredentialVerifier<PasswordCredential>>(
            "admin"
        );
        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();

        await userManager.AccessFailedAsync(user);
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(1);
        (
            await pwdVerifier.VerifyAsync(
                new PasswordCredential { Identifier = "encrypted-totp-user", Password = "Password123" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(0);

        // Confirm encrypted TOTP without setting Identity's TwoFactorEnabled flag.
        var confirmCode = TotpAlgorithm.ComputeCode(setup.SharedKey, clock.GetUtcNow());
        (await totpService.ConfirmSetupAsync(user.Id.ToString(), confirmCode, AbortToken)).Succeeded.Should().BeTrue();

        var wrongCode = string.Equals(confirmCode, "000001", StringComparison.Ordinal) ? "000002" : "000001";
        var bad1 = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = wrongCode },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        bad1.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(1);

        // Neither the default nor the keyed realm password verifier clears the failure counter.
        (
            await pwdVerifier.VerifyAsync(
                new PasswordCredential { Identifier = "encrypted-totp-user", Password = "Password123" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(1);

        (
            await keyedPwdVerifier.VerifyAsync(
                new PasswordCredential { Identifier = "encrypted-totp-user", Password = "Password123" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(1);

        // Next wrong encrypted TOTP locks out the account.
        var bad2 = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = wrongCode },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        bad2.FailureReason.Should().Be(CredentialVerificationFailureReason.LockedOut);
        bad2.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task should_keep_access_failed_count_when_authenticator_key_exists_without_encrypted_totp_and_reset_without_second_factor()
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
            .AddTokenProvider<AuthenticatorTokenProvider<TestIdentityUser>>(TokenOptions.DefaultAuthenticatorProvider);

        // Even with UseInMemory() registered for sessions/challenges, AddTotp() is not enabled so the plain Identity
        // TOTP verifier is active and accepts codes for every user with an authenticator key.
        services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddIdentityVerifiers<TestIdentityUser>();
        });

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestIdentityDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<TestIdentityUser>>();
        var pwdVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<PasswordCredential>>();
        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();

        // Account with an authenticator key (and TwoFactorEnabled == false) must keep its failures across password login.
        var keyUser = new TestIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = "key-only-user",
            LockoutEnabled = true,
        };
        (await userManager.CreateAsync(keyUser, "Password123")).Succeeded.Should().BeTrue();
        await userManager.ResetAuthenticatorKeyAsync(keyUser);

        var validCode = await _ComputeCurrentIdentityTotpCodeAsync(userManager, keyUser);
        var wrongCode = string.Equals(validCode, "000001", StringComparison.Ordinal) ? "000002" : "000001";

        (
            await totpVerifier.VerifyAsync(
                new TotpCredential { SubjectId = keyUser.Id.ToString(), Code = wrongCode },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.InvalidCredentials);
        (await userManager.GetAccessFailedCountAsync(keyUser)).Should().Be(1);

        (
            await pwdVerifier.VerifyAsync(
                new PasswordCredential { Identifier = "key-only-user", Password = "Password123" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();
        (await userManager.GetAccessFailedCountAsync(keyUser)).Should().Be(1);

        (
            await totpVerifier.VerifyAsync(
                new TotpCredential { SubjectId = keyUser.Id.ToString(), Code = wrongCode },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.LockedOut);

        // Account with no second factor still clears its failure counter on a correct password.
        var singleFactorUser = new TestIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = "single-factor-user",
            LockoutEnabled = true,
        };
        (await userManager.CreateAsync(singleFactorUser, "Password123")).Succeeded.Should().BeTrue();

        (
            await pwdVerifier.VerifyAsync(
                new PasswordCredential { Identifier = "single-factor-user", Password = "wrong" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.InvalidCredentials);
        (await userManager.GetAccessFailedCountAsync(singleFactorUser)).Should().Be(1);

        (
            await pwdVerifier.VerifyAsync(
                new PasswordCredential { Identifier = "single-factor-user", Password = "Password123" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();
        (await userManager.GetAccessFailedCountAsync(singleFactorUser)).Should().Be(0);
    }

    [Fact]
    public async Task should_reject_non_digit_totp_variants_and_block_whitespace_replay_with_real_authenticator_provider()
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
                o.Lockout.MaxFailedAccessAttempts = 5;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
            })
            .AddRoles<TestIdentityRole>()
            .AddEntityFrameworkStores<TestIdentityDbContext>()
            .AddTokenProvider<AuthenticatorTokenProvider<TestIdentityUser>>(TokenOptions.DefaultAuthenticatorProvider);

        services.AddHeadlessAuthentication(auth => auth.AddIdentityVerifiers<TestIdentityUser>());

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestIdentityDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<TestIdentityUser>>();
        var user = new TestIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = "totp-replay-user",
            LockoutEnabled = true,
        };
        (await userManager.CreateAsync(user)).Succeeded.Should().BeTrue();
        await userManager.ResetAuthenticatorKeyAsync(user);

        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
        var code = await _ComputeCurrentIdentityTotpCodeAsync(userManager, user);

        // First use succeeds.
        (
            await totpVerifier.VerifyAsync(
                new TotpCredential { SubjectId = user.Id.ToString(), Code = code },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();

        // A leading '+' is accepted by Identity's AuthenticatorTokenProvider (NumberStyles.Integer) and must be
        // refused before Identity sees it, counting as a wrong code.
        var plusVariant = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = "+" + code },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        plusVariant.Succeeded.Should().BeFalse();
        plusVariant.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(1);

        // Tabs, newlines, and hyphens normalize to the same digits and hit ReplayDetected without incrementing failures.
        foreach (var variant in new[] { "\t" + code, code + "\n", code[..3] + "-" + code[3..] })
        {
            var replayed = await totpVerifier.VerifyAsync(
                new TotpCredential { SubjectId = user.Id.ToString(), Code = variant },
                CredentialVerificationContext.Empty,
                AbortToken
            );
            replayed.Succeeded.Should().BeFalse();
            replayed.FailureReason.Should().Be(CredentialVerificationFailureReason.ReplayDetected);
        }

        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(1);

        // Default TotpReplayWindow is 150s; replay is still blocked at 100s and expires after 151s.
        sp.GetRequiredService<IOptions<IdentityVerifierOptions>>()
            .Value.TotpReplayWindow.Should()
            .Be(TimeSpan.FromSeconds(150));

        clock.Advance(TimeSpan.FromSeconds(100));
        (
            await totpVerifier.VerifyAsync(
                new TotpCredential { SubjectId = user.Id.ToString(), Code = code },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.ReplayDetected);

        clock.Advance(TimeSpan.FromSeconds(51));
        (
            await totpVerifier.VerifyAsync(
                new TotpCredential { SubjectId = user.Id.ToString(), Code = code },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_canonicalize_long_numeric_totp_codes_for_replay_protection()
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
            .AddIdentityCore<TestIdentityUser>()
            .AddRoles<TestIdentityRole>()
            .AddEntityFrameworkStores<TestIdentityDbContext>()
            .AddTokenProvider<LongNumericTokenProvider>(TokenOptions.DefaultAuthenticatorProvider);

        services.AddHeadlessAuthentication(auth => auth.AddIdentityVerifiers<TestIdentityUser>());

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestIdentityDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<TestIdentityUser>>();
        var user = new TestIdentityUser { Id = Guid.NewGuid(), UserName = "long-code-user" };
        (await userManager.CreateAsync(user)).Succeeded.Should().BeTrue();

        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
        (
            await totpVerifier.VerifyAsync(
                new TotpCredential { SubjectId = user.Id.ToString(), Code = "123456789012" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();

        var replayed = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = "00123456789012" },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        replayed.Succeeded.Should().BeFalse();
        replayed.FailureReason.Should().Be(CredentialVerificationFailureReason.ReplayDetected);
    }

    [Fact]
    public async Task should_enforce_sign_in_eligibility_trim_subject_id_reset_failures_and_return_retry_after_on_identity_totp_verifier()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddHttpContextAccessor();
        services.AddAuthentication();
        services.AddSingleton<TimeProvider>(clock);
        services.AddDbContext<TestIdentityDbContext>(o => o.UseSqlite(connection));
        services
            .AddIdentityCore<TestIdentityUser>(o =>
            {
                o.SignIn.RequireConfirmedEmail = true;
                o.Lockout.MaxFailedAccessAttempts = 2;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
            })
            .AddRoles<TestIdentityRole>()
            .AddSignInManager()
            .AddEntityFrameworkStores<TestIdentityDbContext>()
            .AddTokenProvider<AuthenticatorTokenProvider<TestIdentityUser>>(TokenOptions.DefaultAuthenticatorProvider);

        services.AddHeadlessAuthentication(auth =>
        {
            auth.AddIdentityVerifiers<TestIdentityUser>();
            auth.AddIdentityVerifiers<TestIdentityUser>("admin");
        });

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestIdentityDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<TestIdentityUser>>();
        var user = new TestIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = "totp-eligibility-user",
            Email = "totp-eligibility@example.com",
            EmailConfirmed = false,
            LockoutEnabled = true,
        };
        (await userManager.CreateAsync(user)).Succeeded.Should().BeTrue();
        await userManager.ResetAuthenticatorKeyAsync(user);

        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
        var keyedTotpVerifier = scope.ServiceProvider.GetRequiredKeyedService<ICredentialVerifier<TotpCredential>>(
            "admin"
        );
        var code = await _ComputeCurrentIdentityTotpCodeAsync(userManager, user);

        // Unconfirmed email fails CanSignInAsync with NotAllowed on both default and keyed realm verifiers.
        var unconfirmed = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = code },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        unconfirmed.FailureReason.Should().Be(CredentialVerificationFailureReason.NotAllowed);

        var keyedUnconfirmed = await keyedTotpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = code },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        keyedUnconfirmed.FailureReason.Should().Be(CredentialVerificationFailureReason.NotAllowed);

        // Confirm email; one wrong code increments AccessFailedCount, then a valid code with padded SubjectId succeeds
        // and resets AccessFailedCount to 0.
        user.EmailConfirmed = true;
        (await userManager.UpdateAsync(user)).Succeeded.Should().BeTrue();

        var wrongCode = string.Equals(code, "000001", StringComparison.Ordinal) ? "000002" : "000001";
        var bad1 = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = $"  {user.Id}  ", Code = wrongCode },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        bad1.FailureReason.Should().Be(CredentialVerificationFailureReason.InvalidCredentials);
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(1);

        var ok = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = $"  {user.Id}  ", Code = code },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        ok.Succeeded.Should().BeTrue();
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(0);

        // Two wrong codes trigger lockout and populate RetryAfter both on transition and on subsequent attempts.
        (
            await totpVerifier.VerifyAsync(
                new TotpCredential { SubjectId = user.Id.ToString(), Code = wrongCode },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .FailureReason.Should()
            .Be(CredentialVerificationFailureReason.InvalidCredentials);

        var lockedOnFailure = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = wrongCode },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        lockedOnFailure.FailureReason.Should().Be(CredentialVerificationFailureReason.LockedOut);
        lockedOnFailure.RetryAfter.Should().NotBeNull();

        var lockedWhileActive = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = code },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        lockedWhileActive.FailureReason.Should().Be(CredentialVerificationFailureReason.LockedOut);
        lockedWhileActive.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task should_return_retry_after_on_locked_out_passkey_and_preserve_access_failed_count_on_success()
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
        targetUser = new TestIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = "passkey-lockout-user",
            LockoutEnabled = true,
        };
        (await userManager.CreateAsync(targetUser)).Succeeded.Should().BeTrue();

        var credId = new byte[] { 10, 20, 30, 40, 50, 60, 70, 80 };
        verifiedPasskey = new UserPasskeyInfo(
            credId,
            [9, 10, 11, 12],
            clock.GetUtcNow(),
            signCount: 1,
            transports: ["internal"],
            isUserVerified: false,
            isBackupEligible: false,
            isBackedUp: false,
            attestationObject: [1],
            clientDataJson: [2]
        );
        (await userManager.AddOrUpdatePasskeyAsync(targetUser, verifiedPasskey)).Succeeded.Should().BeTrue();

        var verifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<PasskeyCredential>>();

        // Passkey success does not clear prior AccessFailedCount.
        await userManager.AccessFailedAsync(targetUser);
        (await userManager.GetAccessFailedCountAsync(targetUser)).Should().Be(1);

        var ok = await verifier.VerifyAsync(
            new PasskeyCredential { CredentialJson = """{"id":"ChQeKDI8RlA"}""", AssertionState = "state" },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        ok.Succeeded.Should().BeTrue();
        (await userManager.GetAccessFailedCountAsync(targetUser)).Should().Be(1);

        // Locked-out user returns LockedOut with RetryAfter populated.
        await userManager.SetLockoutEndDateAsync(targetUser, clock.GetUtcNow().AddMinutes(5));
        var locked = await verifier.VerifyAsync(
            new PasskeyCredential { CredentialJson = """{"id":"ChQeKDI8RlA"}""", AssertionState = "state" },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        locked.FailureReason.Should().Be(CredentialVerificationFailureReason.LockedOut);
        locked.RetryAfter.Should().Be(TimeSpan.FromMinutes(5));
    }

    private sealed class CustomTotpVerifier : ICredentialVerifier<TotpCredential>
    {
        public Task<CredentialVerificationResult> VerifyAsync(
            TotpCredential credential,
            CredentialVerificationContext context,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials)
            );
    }

    private sealed class CustomRecoveryCodeVerifier : ICredentialVerifier<RecoveryCodeCredential>
    {
        public Task<CredentialVerificationResult> VerifyAsync(
            RecoveryCodeCredential credential,
            CredentialVerificationContext context,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                CredentialVerificationResult.Failure(CredentialVerificationFailureReason.InvalidCredentials)
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_wrap_encrypted_totp_and_recovery_verifiers_and_keep_password_failure_count_regardless_of_registration_order(
        bool identityFirst
    )
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IFieldEncryptor, TestFieldEncryptor>();
        services.AddDbContext<TestIdentityDbContext>(o => o.UseSqlite(connection));
        services
            .AddIdentityCore<TestIdentityUser>(o =>
            {
                o.Lockout.MaxFailedAccessAttempts = 3;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
                o.Password.RequireNonAlphanumeric = false;
                o.Password.RequireUppercase = false;
            })
            .AddRoles<TestIdentityRole>()
            .AddEntityFrameworkStores<TestIdentityDbContext>()
            .AddTokenProvider<AuthenticatorTokenProvider<TestIdentityUser>>(TokenOptions.DefaultAuthenticatorProvider);

        if (identityFirst)
        {
            services.AddHeadlessAuthentication(auth =>
            {
                auth.AddIdentityVerifiers<TestIdentityUser>();
                auth.AddIdentityVerifiers<TestIdentityUser>("admin");
            });
            services.AddHeadlessAuthentication(auth =>
            {
                auth.UseInMemory();
                auth.AddTotp();
            });
        }
        else
        {
            services.AddHeadlessAuthentication(auth =>
            {
                auth.UseInMemory();
                auth.AddTotp();
            });
            services.AddHeadlessAuthentication(auth =>
            {
                auth.AddIdentityVerifiers<TestIdentityUser>();
                auth.AddIdentityVerifiers<TestIdentityUser>("admin");
            });
        }

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestIdentityDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<TestIdentityUser>>();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<TestIdentityRole>>();
        (await roleManager.CreateAsync(new TestIdentityRole { Name = "operator" })).Succeeded.Should().BeTrue();

        var user = new TestIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = "split-reg-user",
            LockoutEnabled = true,
        };
        (await userManager.CreateAsync(user, "Password123")).Succeeded.Should().BeTrue();
        (await userManager.AddToRoleAsync(user, "operator")).Succeeded.Should().BeTrue();

        var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();
        var totpVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
        var recoveryVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<RecoveryCodeCredential>>();
        var keyedTotpVerifier = scope.ServiceProvider.GetRequiredKeyedService<ICredentialVerifier<TotpCredential>>(
            "admin"
        );
        var keyedRecoveryVerifier = scope.ServiceProvider.GetRequiredKeyedService<
            ICredentialVerifier<RecoveryCodeCredential>
        >("admin");
        var pwdVerifier = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<PasswordCredential>>();
        var keyedPwdVerifier = scope.ServiceProvider.GetRequiredKeyedService<ICredentialVerifier<PasswordCredential>>(
            "admin"
        );

        totpVerifier.GetType().Name.Should().StartWith("IdentityEncryptedTotpCredentialVerifier");
        keyedTotpVerifier.GetType().Name.Should().StartWith("IdentityEncryptedTotpCredentialVerifier");
        recoveryVerifier.GetType().Name.Should().StartWith("IdentityRecoveryCodeCredentialVerifier");
        keyedRecoveryVerifier.GetType().Name.Should().StartWith("IdentityRecoveryCodeCredentialVerifier");

        // Enroll and confirm encrypted TOTP (no ASP.NET Identity authenticator key is set on the user).
        var setup = await totpService.BeginSetupAsync(
            new TotpSetupRequest { SubjectId = user.Id.ToString(), AccountLabel = "split@example.com" },
            AbortToken
        );
        var confirmCode = TotpAlgorithm.ComputeCode(setup.SharedKey, clock.GetUtcNow());
        var confirmed = await totpService.ConfirmSetupAsync(user.Id.ToString(), confirmCode, AbortToken);
        confirmed.Succeeded.Should().BeTrue();

        // Advance one step and verify encrypted TOTP through both default and keyed verifiers.
        clock.Advance(TimeSpan.FromSeconds(30));
        var step1Code = TotpAlgorithm.ComputeCode(setup.SharedKey, clock.GetUtcNow());
        var totpOk = await totpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = step1Code },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        totpOk.Succeeded.Should().BeTrue();
        totpOk.Subject!.Roles.Should().Contain("operator");

        clock.Advance(TimeSpan.FromSeconds(30));
        var step2Code = TotpAlgorithm.ComputeCode(setup.SharedKey, clock.GetUtcNow());
        var keyedTotpOk = await keyedTotpVerifier.VerifyAsync(
            new TotpCredential { SubjectId = user.Id.ToString(), Code = step2Code },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        keyedTotpOk.Succeeded.Should().BeTrue();
        keyedTotpOk.Subject!.Roles.Should().Contain("operator");

        // Recovery codes through both default and keyed verifiers map Identity roles.
        var recoveryOk = await recoveryVerifier.VerifyAsync(
            new RecoveryCodeCredential { SubjectId = user.Id.ToString(), Code = confirmed.RecoveryCodes[0] },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        recoveryOk.Succeeded.Should().BeTrue();
        recoveryOk.Subject!.Roles.Should().Contain("operator");

        var keyedRecoveryOk = await keyedRecoveryVerifier.VerifyAsync(
            new RecoveryCodeCredential { SubjectId = user.Id.ToString(), Code = confirmed.RecoveryCodes[1] },
            CredentialVerificationContext.Empty,
            AbortToken
        );
        keyedRecoveryOk.Succeeded.Should().BeTrue();
        keyedRecoveryOk.Subject!.Roles.Should().Contain("operator");

        // A valid password preserves AccessFailedCount when encrypted TOTP is confirmed, for both default and keyed realms.
        await userManager.AccessFailedAsync(user);
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(1);

        (
            await pwdVerifier.VerifyAsync(
                new PasswordCredential { Identifier = "split-reg-user", Password = "Password123" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(1);

        (
            await keyedPwdVerifier.VerifyAsync(
                new PasswordCredential { Identifier = "split-reg-user", Password = "Password123" },
                CredentialVerificationContext.Empty,
                AbortToken
            )
        )
            .Succeeded.Should()
            .BeTrue();
        (await userManager.GetAccessFailedCountAsync(user)).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_preserve_custom_verifiers_regardless_of_identity_and_totp_registration_order(
        bool identityFirst
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton<IFieldEncryptor, TestFieldEncryptor>();
        services.AddHeadlessAuthentication(auth =>
        {
            auth.AddVerifier<TotpCredential, CustomTotpVerifier>();
            auth.AddVerifier<RecoveryCodeCredential, CustomRecoveryCodeVerifier>();
        });

        if (identityFirst)
        {
            services.AddHeadlessAuthentication(auth => auth.AddIdentityVerifiers<TestIdentityUser>());
            services.AddHeadlessAuthentication(auth =>
            {
                auth.UseInMemory();
                auth.AddTotp();
            });
        }
        else
        {
            services.AddHeadlessAuthentication(auth =>
            {
                auth.UseInMemory();
                auth.AddTotp();
            });
            services.AddHeadlessAuthentication(auth => auth.AddIdentityVerifiers<TestIdentityUser>());
        }

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();

        scope
            .ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>()
            .Should()
            .BeOfType<CustomTotpVerifier>();
        scope
            .ServiceProvider.GetRequiredService<ICredentialVerifier<RecoveryCodeCredential>>()
            .Should()
            .BeOfType<CustomRecoveryCodeVerifier>();
    }

    [Fact]
    public async Task should_throw_clear_error_naming_add_totp_when_resolving_recovery_code_verifier_without_add_totp()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddDbContext<TestIdentityDbContext>(o => o.UseSqlite(connection));
        services.AddIdentityCore<TestIdentityUser>().AddEntityFrameworkStores<TestIdentityDbContext>();

        services.AddHeadlessAuthentication(auth =>
        {
            auth.AddIdentityVerifiers<TestIdentityUser>();
            auth.AddIdentityVerifiers<TestIdentityUser>("admin");
        });

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();

        var unkeyedAct = () => scope.ServiceProvider.GetRequiredService<ICredentialVerifier<RecoveryCodeCredential>>();
        unkeyedAct.Should().Throw<InvalidOperationException>().WithMessage("*AddTotp*");

        var keyedAct = () =>
            scope.ServiceProvider.GetRequiredKeyedService<ICredentialVerifier<RecoveryCodeCredential>>("admin");
        keyedAct.Should().Throw<InvalidOperationException>().WithMessage("*AddTotp*");
    }

    [Theory]
    [InlineData("none")]
    [InlineData("identity-first")]
    [InlineData("totp-first")]
    public async Task should_preserve_factory_registered_custom_verifiers_with_or_without_add_totp(string mode)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton<IFieldEncryptor, TestFieldEncryptor>();
        services.AddScoped<ICredentialVerifier<TotpCredential>>(static _ => new CustomTotpVerifier());
        services.AddScoped<ICredentialVerifier<RecoveryCodeCredential>>(static _ => new CustomRecoveryCodeVerifier());

        if (string.Equals(mode, "none", StringComparison.Ordinal))
        {
            services.AddHeadlessAuthentication(auth => auth.AddIdentityVerifiers<TestIdentityUser>());
        }
        else if (string.Equals(mode, "identity-first", StringComparison.Ordinal))
        {
            services.AddHeadlessAuthentication(auth => auth.AddIdentityVerifiers<TestIdentityUser>());
            services.AddHeadlessAuthentication(auth =>
            {
                auth.UseInMemory();
                auth.AddTotp();
            });
        }
        else
        {
            services.AddHeadlessAuthentication(auth =>
            {
                auth.UseInMemory();
                auth.AddTotp();
            });
            services.AddHeadlessAuthentication(auth => auth.AddIdentityVerifiers<TestIdentityUser>());
        }

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();

        scope
            .ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>()
            .Should()
            .BeOfType<CustomTotpVerifier>();
        scope
            .ServiceProvider.GetRequiredService<ICredentialVerifier<RecoveryCodeCredential>>()
            .Should()
            .BeOfType<CustomRecoveryCodeVerifier>();
    }

    [Fact]
    public async Task should_keep_first_user_type_for_all_unkeyed_verifiers_when_two_user_types_are_registered()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddDbContext<TestIdentityDbContext>(o => o.UseSqlite(connection));
        services
            .AddIdentityCore<TestIdentityUser>()
            .AddRoles<TestIdentityRole>()
            .AddEntityFrameworkStores<TestIdentityDbContext>();

        services.AddHeadlessAuthentication(auth =>
        {
            auth.AddIdentityVerifiers<TestIdentityUser>();
            auth.AddIdentityVerifiers<SecondIdentityUser>();
        });

        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();

        var pwd = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<PasswordCredential>>();
        var totp = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<TotpCredential>>();
        var passkey = scope.ServiceProvider.GetRequiredService<ICredentialVerifier<PasskeyCredential>>();

        pwd.GetType().GenericTypeArguments.Should().ContainSingle().Which.Should().Be<TestIdentityUser>();
        totp.GetType().GenericTypeArguments.Should().ContainSingle().Which.Should().Be<TestIdentityUser>();
        passkey.GetType().GenericTypeArguments.Should().ContainSingle().Which.Should().Be<TestIdentityUser>();
    }

    private static async Task<string> _ComputeCurrentIdentityTotpCodeAsync(
        UserManager<TestIdentityUser> userManager,
        TestIdentityUser user
    )
    {
        var key = await userManager.GetAuthenticatorKeyAsync(user);
        key.Should().NotBeNullOrWhiteSpace();
        // wall-clock: ASP.NET Core Identity's AuthenticatorTokenProvider validates TOTP codes against the system clock.
        return TotpAlgorithm.ComputeCode(key!, DateTimeOffset.UtcNow);
    }
}
