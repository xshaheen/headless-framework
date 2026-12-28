// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.EntityFramework;
using Headless.Features;
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Tests.TestSetup;

namespace Tests;

/// <summary>
/// The EF features store over a <see cref="HeadlessDbContext"/>, registered pooled and per scope: the store's
/// singleton factory is the one each Headless registration provides, and writes run through the Headless save
/// pipeline of the context's own scope.
/// </summary>
public sealed class FeaturesHeadlessDbContextTests(FeaturesTestFixture fixture) : FeaturesTestBase(fixture)
{
    private bool _pooled;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_store_and_read_values_through_a_headless_db_context(bool pooled)
    {
        // given
        _pooled = pooled;
        await Fixture.ResetAsync();
        using var host = CreateHost();
        await using var scope = host.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IFeatureValueRecordRepository>();
        var kept = new FeatureValueRecord(Guid.NewGuid(), "Theme", "old", "Tenant", "t1");

        // when
        await repository.InsertAsync(kept, AbortToken);
        await repository.SaveAsync(
            [new FeatureValueRecord(Guid.NewGuid(), "Locale", "ar", "Tenant", "t1")],
            [new FeatureValueRecord(kept.Id, "Theme", "new", "Tenant", "t1")],
            [],
            AbortToken
        );

        // then
        var stored = await repository.GetListAsync(["Theme", "Locale"], "Tenant", "t1", AbortToken);
        stored.Select(x => (x.Name, x.Value)).Should().BeEquivalentTo([("Theme", "new"), ("Locale", "ar")]);
        host.Services.GetRequiredService<IDbContextFactory<HeadlessFeaturesDbContext>>()
            .Should()
            .Match(factory => (factory is PooledDbContextFactory<HeadlessFeaturesDbContext>) == pooled);
    }

    [Fact]
    public async Task should_refuse_to_start_when_no_dispatcher_can_take_the_events_of_a_save()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(builder =>
        {
            builder.Services.AddFeatureDefinitionProvider<OrderDefinitions>();
            builder.Services.RemoveAll<IDomainEventDispatcher>();
        });

        // when
        var start = async () => await host.StartAsync(AbortToken);

        // then
        (await start.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should()
            .StartWith(
                $"Headless.Features: the rows it saves raise domain events in `{typeof(HeadlessFeaturesDbContext).FullName}`, and no IDomainEventDispatcher is registered"
            )
            .And.Contain("`.AddDomainEvents()`")
            .And.Contain("`services.AddHeadlessDomainEventDispatcher()`");
    }

    [Theory]
    [InlineData("the host has a dispatcher")]
    [InlineData("the host saves no definitions, so it may only read")]
    [InlineData("the host defines nothing, so it may only read")]
    [InlineData("the application removed the processor that raises the events")]
    [InlineData("the application removed the processor that collects the events")]
    public async Task should_start_when_no_save_is_certain_to_throw(string because)
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(builder =>
        {
            if (because.StartsWith("the host has", StringComparison.Ordinal))
            {
                return;
            }

            builder.Services.RemoveAll<IDomainEventDispatcher>();

            if (because.StartsWith("the host defines", StringComparison.Ordinal))
            {
                return;
            }

            builder.Services.AddFeatureDefinitionProvider<OrderDefinitions>();

            if (because.StartsWith("the host saves", StringComparison.Ordinal))
            {
                builder.Services.Configure<FeatureManagementOptions>(options =>
                    options.SaveStaticFeaturesToDatabase = false
                );
            }
            else if (because.EndsWith("collects the events", StringComparison.Ordinal))
            {
                builder.Services.AddHeadlessDbContextServices(options =>
                    options.RemoveSaveEntryProcessor<HeadlessMessageCollectorSaveEntryProcessor>()
                );
            }
            else
            {
                builder.Services.AddHeadlessDbContextServices(options =>
                    options.RemoveSaveEntryProcessor<HeadlessLocalEventSaveEntryProcessor>()
                );
            }
        });

        // when
        var start = async () => await host.StartAsync(AbortToken);

        // then
        await start.Should().NotThrowAsync(because);
        await host.StopAsync(AbortToken);
    }

    private sealed class OrderDefinitions : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context)
        {
            context.AddGroup("Orders").AddChild(Feature.FromRuntimeName<string?>("Orders.Limit"), "10");
        }
    }

    protected override void AddFeaturesDbContextFactory(IServiceCollection services)
    {
        if (_pooled)
        {
            services.AddHeadlessDbContextPool<HeadlessFeaturesDbContext>(options =>
                options.UseNpgsql(Fixture.SqlConnectionString)
            );
        }
        else
        {
            services.AddHeadlessDbContext<HeadlessFeaturesDbContext>(options =>
                options.UseNpgsql(Fixture.SqlConnectionString)
            );
        }
    }

    protected override void UseFeaturesEntityFramework(HeadlessFeaturesSetupBuilder setup)
    {
        setup.UseEntityFramework<HeadlessFeaturesDbContext>();
    }

    private sealed class HeadlessFeaturesDbContext(
        DbContextOptions<HeadlessFeaturesDbContext> options,
        IOptions<FeaturesStorageOptions> storageOptions
    ) : HeadlessDbContext(options)
    {
        public override string? DefaultSchema => null;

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
