// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Domain;
using Headless.Features;
using Headless.Hosting;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Tests.TestSetup;

[Collection<FeaturesTestFixture>]
public abstract class FeaturesTestBase(FeaturesTestFixture fixture) : TestBase
{
    protected FeaturesTestFixture Fixture { get; } = fixture;

    protected IHost CreateHost(Action<IHostApplicationBuilder>? configure = null)
    {
        var builder = CreateHostBuilder();
        configure?.Invoke(builder);

        return builder.Build();
    }

    protected HostApplicationBuilder CreateHostBuilder()
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        ConfigureFeaturesServices(builder);
        return builder;
    }

    protected void ConfigureFeaturesServices(IHostApplicationBuilder builder)
    {
        var services = builder.Services;

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IGuidGenerator>(new SequentialGuidGenerator(SequentialGuidType.Version7));
        services.AddSingleton<ICancellationTokenProvider>(DefaultCancellationTokenProvider.Instance);
        services.AddSingleton(Substitute.For<ICurrentUser>());
        services.AddSingleton(Substitute.For<ICurrentTenant>());
        services.AddSingleton(Substitute.For<IHostIdentityAccessor>());
        services.AddSingleton(Substitute.For<ICurrentPrincipalAccessor>());
        services.AddHeadlessDomainEventDispatcher();

        // Cache
        services.AddHeadlessCaching(setup =>
            setup.UseRedis(options => options.ConnectionMultiplexer = Fixture.Multiplexer)
        );
        // Lock Storage
        services.AddSingleton<IConnectionMultiplexer>(Fixture.Multiplexer);
        // Resource Lock
        services.AddHeadlessDistributedLocks(setup => setup.UseRedis());
        // Messages
        services.AddHeadlessMessaging(setup =>
        {
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.UseInMemory();
            setup.UseInMemoryStorage();
        });

        AddFeaturesDbContextFactory(services);

        services.AddHeadlessFeatures(setup =>
        {
            setup.ConfigureStorage(ConfigureFeaturesStorage);
            UseFeaturesEntityFramework(setup);
        });
    }

    protected virtual void ConfigureFeaturesStorage(FeaturesStorageOptions options) { }

    protected virtual void AddFeaturesDbContextFactory(IServiceCollection services)
    {
        services.AddDbContextFactory<FeaturesTestDbContext>(options => options.UseNpgsql(Fixture.SqlConnectionString));
    }

    protected virtual void UseFeaturesEntityFramework(HeadlessFeaturesSetupBuilder setup)
    {
        setup.UseEntityFramework<FeaturesTestDbContext>();
    }

    protected sealed class FeaturesTestDbContext(
        DbContextOptions<FeaturesTestDbContext> options,
        IOptions<FeaturesStorageOptions> storageOptions
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ConfigureHeadlessFeatures(
                storageOptions.Value,
                HeadlessStorageNaming.ForProvider(Database.ProviderName)
            );
        }
    }
}
