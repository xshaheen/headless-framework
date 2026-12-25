// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.TestSetup;

namespace Tests;

public sealed class PermissionsEntityStartupValidatorTests(PermissionsTestFixture fixture)
    : PermissionsTestBase(fixture)
{
    [Fact]
    public Task should_fail_startup_when_shared_dbcontext_does_not_include_permissions_entities()
    {
        return _AssertStartupFailsAsync<MissingPermissionsEntityDbContext>(nameof(PermissionGrantRecord));
    }

    [Fact]
    public Task should_fail_startup_when_shared_dbcontext_does_not_include_the_scope_entity()
    {
        return _AssertStartupFailsAsync<MissingScopeEntityDbContext>(nameof(PermissionGrantScope));
    }

    private async Task _AssertStartupFailsAsync<TContext>(string missingEntity)
        where TContext : DbContext
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        // AddHeadlessPermissions auto-registers the management core, whose initialization hosted
        // service requires TimeProvider — register it so startup reaches the entity startup validator
        // rather than failing to activate the hosted service first.
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddDbContextFactory<TContext>(options => options.UseNpgsql(Fixture.SqlConnectionString));
        builder.Services.AddHeadlessPermissions(setup => setup.UseEntityFramework<TContext>());
        using var host = builder.Build();

        // when
        var action = async () => await host.StartAsync(AbortToken);

        // then
        await action
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{missingEntity}*modelBuilder.ConfigureHeadlessPermissions*");
    }

    private sealed class MissingPermissionsEntityDbContext(DbContextOptions<MissingPermissionsEntityDbContext> options)
        : DbContext(options);

    private sealed class MissingScopeEntityDbContext(DbContextOptions<MissingScopeEntityDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessPermissions(this);
            modelBuilder.Ignore<PermissionGrantScope>();
        }
    }
}
