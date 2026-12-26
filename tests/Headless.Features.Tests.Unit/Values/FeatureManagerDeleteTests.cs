// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Features;
using Headless.Messaging;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute.ExceptionExtensions;

namespace Tests.Values;

/// <summary>Deletes through the manager <c>AddHeadlessFeatures</c> registers, with its collaborators replaced.</summary>
public sealed class FeatureManagerDeleteTests : TestBase
{
    private readonly IFeatureValueStore _store = Substitute.For<IFeatureValueStore>();
    private readonly IFeatureValueProviderManager _providers = Substitute.For<IFeatureValueProviderManager>();
    private readonly IUnitOfWork _unit = Substitute.For<IUnitOfWork>();
    private readonly IBus _bus = Substitute.For<IBus>();
    private readonly ServiceProvider _services;

    public FeatureManagerDeleteTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IFeatureDefinitionManager>());
        services.AddSingleton(Substitute.For<ICache>());
        services.AddSingleton(_store);
        services.AddSingleton(_providers);
        services.AddSingleton(_bus);
        services.AddHeadlessFeatures(setup => setup.UseEntityFramework<FeaturesDbContext>());
        _services = services.BuildServiceProvider();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _services.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tenant-1 ")]
    public async Task should_refuse_an_invalid_delete_key_before_it_reaches_a_provider(string? providerKey)
    {
        // given the Tenant provider, which reads a null key as the ambient tenant
        _providers.ValueProviders.Returns([
            new TenantFeatureValueProvider(_store, new TestCurrentTenant { Id = "ambient" }),
        ]);

        // when
        var autonomous = () =>
            _Manager.DeleteAndCommitAsync(FeatureValueProviderNames.Tenant, providerKey!, AbortToken);
        var enlisted = () => _Enlisted.DeleteAsync(_unit, FeatureValueProviderNames.Tenant, providerKey!, AbortToken);

        // then
        await autonomous.Should().ThrowAsync<ArgumentException>();
        await enlisted.Should().ThrowAsync<ArgumentException>();
        _store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_and_announce_what_an_unregistered_provider_left_in_the_store()
    {
        // given
        _providers.ValueProviders.Returns([]);
        _store.DeleteAsync("Retired", "tenant-1", AbortToken).Returns(["Reports"]);
        _store.DeleteEnlistedAsync(_unit, "Retired", "tenant-1", AbortToken).Returns(["Reports"]);

        // when
        await _Manager.DeleteAndCommitAsync("Retired", "tenant-1", AbortToken);
        await _Enlisted.DeleteAsync(_unit, "Retired", "tenant-1", AbortToken);

        // then the autonomous delete is announced now, and the enlisted one waits for its unit to commit
        await _AssertPublishedAsync("Reports");
        _unit.ReceivedWithAnyArgs(1).OnCompleted(default!);
    }

    [Fact]
    public async Task should_delete_nothing_for_a_read_only_provider()
    {
        // given
        _providers.ValueProviders.Returns([new DefaultValueFeatureValueProvider()]);

        // when
        await _Manager.DeleteAndCommitAsync(FeatureValueProviderNames.DefaultValue, "key", AbortToken);

        // then
        _store.ReceivedCalls().Should().BeEmpty();
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_announce_every_committed_delete_when_the_cache_fault_is_thrown()
    {
        // given two providers under one name: the first deletes, and the store behind the second deletes its row but
        // cannot reach the cache afterwards
        var custom = Substitute.For<IFeatureValueProvider>();
        custom.Name.Returns(FeatureValueProviderNames.Tenant);
        custom.DeleteAllAsync("tenant-1", AbortToken).Returns(["Feature1"]);
        var repository = Substitute.For<IFeatureValueRecordRepository>();
        repository
            .GetListAsync(FeatureValueProviderNames.Tenant, "tenant-1", AbortToken)
            .Returns([
                new FeatureValueRecord(
                    Guid.NewGuid(),
                    "Feature2",
                    "true",
                    FeatureValueProviderNames.Tenant,
                    "tenant-1"
                ),
            ]);
        var cache = Substitute.For<ICache>();
        cache
            .GetAllAsync<FeatureValueCacheItem>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("cache down"));
        var store = new FeatureValueStore(
            Substitute.For<IFeatureDefinitionManager>(),
            repository,
            Substitute.For<IGuidGenerator>(),
            cache,
            NullLogger<FeatureValueStore>.Instance
        );
        _providers.ValueProviders.Returns([custom, new TenantFeatureValueProvider(store, new TestCurrentTenant())]);

        // when
        var act = () => _Manager.DeleteAndCommitAsync(FeatureValueProviderNames.Tenant, "tenant-1", AbortToken);

        // then the caller sees the fault, and peers still learn that both values are gone
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("cache down");
        await _AssertPublishedAsync("Feature1", "Feature2");
    }

    private IFeatureManager _Manager => _services.GetRequiredService<IFeatureManager>();

    private IUnitOfWorkFeatures _Enlisted => _services.GetRequiredService<IUnitOfWorkFeatures>();

    private Task _AssertPublishedAsync(params string[] names)
    {
        return _bus.Received(1)
            .PublishAsync(
                FeatureTopics.Changed,
                Arg.Is<FeatureChangedMessage>(m => m.FeatureNames.Order(StringComparer.Ordinal).SequenceEqual(names)),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                Arg.Any<CancellationToken>()
            );
    }

    private sealed class FeaturesDbContext(DbContextOptions<FeaturesDbContext> options) : DbContext(options);
}
