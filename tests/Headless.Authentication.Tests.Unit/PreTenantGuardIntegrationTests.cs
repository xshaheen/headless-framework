// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.EntityFramework;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class PreTenantGuardIntegrationTests : TestBase
{
    private sealed class TenantAppUser : IdentityUser<Guid>;

    private sealed class TenantAppRole : IdentityRole<Guid>;

    private sealed class TenantAppDbContext(DbContextOptions<TenantAppDbContext> options)
        : HeadlessIdentityDbContext<
            TenantAppUser,
            TenantAppRole,
            Guid,
            IdentityUserClaim<Guid>,
            IdentityUserRole<Guid>,
            IdentityUserLogin<Guid>,
            IdentityRoleClaim<Guid>,
            IdentityUserToken<Guid>
        >(options)
    {
        public override string? DefaultSchema => null;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            ConfigureTenantOwnedIdentity(modelBuilder);
        }
    }

    [Fact]
    public async Task should_lookup_challenge_and_session_before_tenant_is_ambient_and_pass_ef_tenant_write_guard()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton<ICurrentTenantAccessor>(AsyncLocalCurrentTenantAccessor.Instance);
        builder.Services.AddSingleton<ICurrentTenant, CurrentTenant>();
        builder.AddHeadlessTenancy(tenancy => tenancy.EntityFramework(ef => ef.GuardTenantWrites()));

        builder.Services.AddHeadlessDbContext<
            TenantAppDbContext,
            TenantAppUser,
            TenantAppRole,
            Guid,
            IdentityUserClaim<Guid>,
            IdentityUserRole<Guid>,
            IdentityUserLogin<Guid>,
            IdentityRoleClaim<Guid>,
            IdentityUserToken<Guid>
        >(o => o.UseSqlite(connection));

        builder
            .Services.AddIdentityCore<TenantAppUser>()
            .AddRoles<TenantAppRole>()
            .AddEntityFrameworkStores<TenantAppDbContext>();

        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddChallenges(c => c.Pepper = "pre-tenant-challenge-pepper-at-least-32-chars-001");
            auth.AddSessions(s => s.Pepper = "pre-tenant-session-pepper-at-least-32-chars-001");
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.pretenant.test";
                j.Audiences = ["api"];
                j.AddSymmetricKey("k1", "pre-tenant-jwt-key-at-least-32-characters-long-001");
            });
        });

        using var host = builder.Build();
        var sp = host.Services;
        await using (var initScope = sp.CreateAsyncScope())
        {
            var db = initScope.ServiceProvider.GetRequiredService<TenantAppDbContext>();
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        var currentTenant = sp.GetRequiredService<ICurrentTenant>();
        var challenges = sp.GetRequiredService<IChallengeService>();

        // 1. No ambient tenant is set.
        currentTenant.Id.Should().BeNull();

        // 2. Issue an invitation/sign-in challenge targeting tenant "acme" while no tenant is ambient.
        var issued = await challenges.IssueAsync(
            new ChallengeIssueRequest
            {
                Purpose = ChallengePurpose.Invitation,
                Target = "newuser@acme.test",
                TenantId = "acme",
                SecretKind = ChallengeSecretKind.OpaqueToken,
            },
            AbortToken
        );

        // 3. Verify the challenge BEFORE any tenant is ambient; it discovers TenantId = "acme".
        var verified = await challenges.VerifyOpaqueTokenAsync(
            ChallengePurpose.Invitation,
            issued.Secret,
            tenantId: null,
            cancellationToken: AbortToken
        );
        verified.Succeeded.Should().BeTrue();
        verified.Challenge!.TenantId.Should().Be("acme");

        // 4. Enter the discovered tenant scope, create a tenant-owned Identity user (passing GuardTenantWrites!),
        //    and mint a session bound to that tenant.
        Guid sessionId;
        string refreshToken;
        using (currentTenant.Change(verified.Challenge.TenantId))
        {
            await using var tenantScope = sp.CreateAsyncScope();
            var userManager = tenantScope.ServiceProvider.GetRequiredService<UserManager<TenantAppUser>>();
            var user = new TenantAppUser
            {
                Id = Guid.NewGuid(),
                UserName = "newuser@acme.test",
                Email = "newuser@acme.test",
            };

            var createResult = await userManager.CreateAsync(user);
            createResult.Succeeded.Should().BeTrue();

            var sessions = tenantScope.ServiceProvider.GetRequiredService<ISessionManager>();
            var sessionIssued = await sessions.IssueAsync(
                new SessionIssueRequest
                {
                    Subject = new VerifiedSubject
                    {
                        SubjectId = user.Id.ToString(),
                        TenantId = verified.Challenge.TenantId,
                        Proofs =
                        [
                            new AuthenticationMethodProof
                            {
                                Method = AuthenticationMethodNames.MagicLink,
                                AssuranceLevel = AssuranceLevel.Aal1,
                                ProvedAt = clock.GetUtcNow(),
                            },
                        ],
                    },
                },
                AbortToken
            );

            sessionId = sessionIssued.Session.SessionId;
            refreshToken = sessionIssued.RefreshToken;
        }

        // 5. Outside any tenant scope, session lookup and refresh STILL work and return TenantId = "acme".
        currentTenant.Id.Should().BeNull();
        await using (var refreshScope = sp.CreateAsyncScope())
        {
            var sessions = refreshScope.ServiceProvider.GetRequiredService<ISessionManager>();
            var refreshed = await sessions.RefreshAsync(
                new SessionRefreshRequest { RefreshToken = refreshToken },
                AbortToken
            );
            refreshed.Succeeded.Should().BeTrue();
            refreshed.Session!.SessionId.Should().Be(sessionId);
            refreshed.Session.TenantId.Should().Be("acme");
        }
    }
}
