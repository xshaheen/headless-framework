// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.TestSetup;

namespace Tests;

public sealed class FeaturesEntityStartupValidatorTests(FeaturesTestFixture fixture) : FeaturesTestBase(fixture)
{
    [Fact]
    public Task should_fail_startup_when_shared_dbcontext_does_not_include_features_entities()
    {
        return _AssertStartupFailsAsync<MissingFeaturesEntityDbContext>(nameof(FeatureValueRecord));
    }

    [Fact]
    public Task should_fail_startup_when_shared_dbcontext_does_not_include_the_scope_entity()
    {
        return _AssertStartupFailsAsync<MissingScopeEntityDbContext>(nameof(FeatureValueScope));
    }

    private async Task _AssertStartupFailsAsync<TContext>(string missingEntity)
        where TContext : DbContext
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        // AddHeadlessFeatures auto-registers the management core, whose initialization hosted
        // service requires TimeProvider — register it so startup reaches the entity startup validator
        // rather than failing to activate the hosted service first.
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddDbContextFactory<TContext>(options => options.UseNpgsql(Fixture.SqlConnectionString));
        // The value store caches every read, and the host refuses to start without a registered cache.
        builder.Services.AddHeadlessCaching(setup =>
            setup.UseRedis(options => options.ConnectionMultiplexer = Fixture.Multiplexer)
        );
        builder.Services.AddHeadlessFeatures(setup => setup.UseEntityFramework<TContext>());
        using var host = builder.Build();

        // when
        var action = async () => await host.StartAsync(AbortToken);

        // then
        await action
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{missingEntity}*modelBuilder.ConfigureHeadlessFeatures*");
    }

    private sealed class MissingFeaturesEntityDbContext(DbContextOptions<MissingFeaturesEntityDbContext> options)
        : DbContext(options);

    private sealed class MissingScopeEntityDbContext(DbContextOptions<MissingScopeEntityDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessFeatures(this);
            modelBuilder.Ignore<FeatureValueScope>();
        }
    }
}
