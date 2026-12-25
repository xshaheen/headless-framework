// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.TestSetup;

namespace Tests;

public sealed class SettingsEntityStartupValidatorTests(SettingsTestFixture fixture) : SettingsTestBase(fixture)
{
    [Fact]
    public Task should_fail_startup_when_shared_dbcontext_does_not_include_settings_entities()
    {
        return _AssertStartupFailsAsync<MissingSettingsEntityDbContext>(nameof(SettingValueRecord));
    }

    [Fact]
    public Task should_fail_startup_when_shared_dbcontext_does_not_include_the_scope_entity()
    {
        return _AssertStartupFailsAsync<MissingScopeEntityDbContext>(nameof(SettingValueScope));
    }

    private async Task _AssertStartupFailsAsync<TContext>(string missingEntity)
        where TContext : DbContext
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        // AddHeadlessSettings auto-registers the management core, which requires TimeProvider (its
        // initialization hosted service) — register it so startup reaches the entity startup validator
        // rather than throwing a missing-dependency error first.
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddDbContextFactory<TContext>(options => options.UseNpgsql(Fixture.SqlConnectionString));
        // The value store caches every read, and the host refuses to start without a registered cache.
        builder.Services.AddHeadlessCaching(setup =>
            setup.UseRedis(options => options.ConnectionMultiplexer = Fixture.Multiplexer)
        );
        builder.Services.AddHeadlessSettings(setup => setup.UseEntityFramework<TContext>());
        using var host = builder.Build();

        // when
        var action = async () => await host.StartAsync(AbortToken);

        // then
        await action
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{missingEntity}*modelBuilder.ConfigureHeadlessSettings*");
    }

    private sealed class MissingSettingsEntityDbContext(DbContextOptions<MissingSettingsEntityDbContext> options)
        : DbContext(options);

    private sealed class MissingScopeEntityDbContext(DbContextOptions<MissingScopeEntityDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessSettings(this);
            modelBuilder.Ignore<SettingValueScope>();
        }
    }
}
