// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Features;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Definitions;

public sealed class DynamicFeatureDefinitionStoreTests : TestBase
{
    private readonly IFeatureDefinitionRecordRepository _repository =
        Substitute.For<IFeatureDefinitionRecordRepository>();

    private readonly IStaticFeatureDefinitionStore _staticStore = Substitute.For<IStaticFeatureDefinitionStore>();
    private readonly IFeatureDefinitionSerializer _serializer = Substitute.For<IFeatureDefinitionSerializer>();
    private readonly ICache _cache = Substitute.For<ICache>();
    private readonly IDistributedLock _distributedLockProvider = Substitute.For<IDistributedLock>();
    private readonly FakeTimeProvider _timeProvider = new();

    private readonly FeatureManagementOptions _options = new() { IsDynamicFeatureStoreEnabled = true };

    [Fact]
    public async Task should_not_delete_a_feature_moved_out_of_a_deleted_group()
    {
        // given — Billing.Invoices moved from OldBilling to Billing while OldBilling is deleted
        var providers = new FeatureManagementProvidersOptions();
        providers.DeletedFeatureGroups.Add("OldBilling");

        var storedOldGroup = _Group("OldBilling");
        var storedMovedFeature = _Feature("OldBilling", "Billing.Invoices");
        var storedRetiredFeature = _Feature("OldBilling", "OldBilling.Legacy");

        var declaredGroup = _Group("Billing");
        var declaredFeature = _Feature("Billing", "Billing.Invoices");

        _SetupSave([declaredGroup], [declaredFeature], [storedOldGroup], [storedMovedFeature, storedRetiredFeature]);

        using var sut = _CreateStore(providers);

        // when
        await sut.SaveAsync(AbortToken);

        // then — moved feature is updated to Billing and NOT deleted; truly retired feature IS deleted
        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Is<List<FeatureGroupDefinitionRecord>>(static l => l.Count == 1 && l[0].Name == "Billing"),
                Arg.Is<List<FeatureGroupDefinitionRecord>>(static l => l.Count == 0),
                Arg.Is<List<FeatureGroupDefinitionRecord>>(static l => l.Count == 1 && l[0].Name == "OldBilling"),
                Arg.Is<List<FeatureDefinitionRecord>>(static l => l.Count == 0),
                Arg.Is<List<FeatureDefinitionRecord>>(l =>
                    l.Count == 1 && l[0].Id == storedMovedFeature.Id && l[0].GroupName == "Billing"
                ),
                Arg.Is<List<FeatureDefinitionRecord>>(l => l.Count == 1 && l[0].Id == storedRetiredFeature.Id),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_not_delete_a_declared_feature_or_group_even_when_listed_in_deleted_options()
    {
        // given — both ActiveGroup and Active.Feature are still declared while also listed as deleted
        var providers = new FeatureManagementProvidersOptions();
        providers.DeletedFeatureGroups.Add("ActiveGroup");
        providers.DeletedFeatures.Add("Active.Feature");

        var storedGroup = _Group("ActiveGroup");
        var storedFeature = _Feature("ActiveGroup", "Active.Feature");
        var declaredGroup = _Group("ActiveGroup");
        var declaredFeature = _Feature("ActiveGroup", "Active.Feature");

        _SetupSave([declaredGroup], [declaredFeature], [storedGroup], [storedFeature]);

        using var sut = _CreateStore(providers);

        // when
        await sut.SaveAsync(AbortToken);

        // then — nothing is written or deleted because declared definitions stay
        await _repository
            .DidNotReceiveWithAnyArgs()
            .SaveAsync(default!, default!, default!, default!, default!, default!, AbortToken);
    }

    [Fact]
    public async Task should_compute_same_hash_regardless_of_deleted_tombstone_order()
    {
        // given — two instances with the exact same tombstone sets inserted in opposite order
        string? savedHash = null;
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>("features:TestApp_hash", Arg.Any<CancellationToken>())
            .Returns(_ => new CacheValue<string>(savedHash, savedHash is not null));
        _cache
            .UpsertAsync(
                "features:TestApp_hash",
                Arg.Do<string?>(h => savedHash = h),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        _staticStore.GetGroupsAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer
            .Serialize(Arg.Any<IEnumerable<FeatureGroupDefinition>>())
            .Returns((new List<FeatureGroupDefinitionRecord>(), new List<FeatureDefinitionRecord>()));
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([]);
        _repository.GetFeaturesListAsync(Arg.Any<CancellationToken>()).Returns([]);

        var providersA = new FeatureManagementProvidersOptions();
        providersA.DeletedFeatureGroups.Add("GroupB");
        providersA.DeletedFeatureGroups.Add("GroupA");
        providersA.DeletedFeatures.Add("FeatB");
        providersA.DeletedFeatures.Add("FeatA");

        var providersB = new FeatureManagementProvidersOptions();
        providersB.DeletedFeatureGroups.Add("GroupA");
        providersB.DeletedFeatureGroups.Add("GroupB");
        providersB.DeletedFeatures.Add("FeatA");
        providersB.DeletedFeatures.Add("FeatB");

        using var storeA = _CreateStore(providersA);
        using var storeB = _CreateStore(providersB);

        // when
        await storeA.SaveAsync(AbortToken);
        await storeB.SaveAsync(AbortToken);

        // then — storeB hits the cached hash and does not re-acquire the common lock or query storage
        await _repository.Received(1).GetGroupsListAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_compute_different_hash_for_tombstone_sets_with_separator_collision()
    {
        // given — {"a,b"} vs {"a", "b"} would produce identical comma-joined text
        string? savedHash = null;
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>("features:TestApp_hash", Arg.Any<CancellationToken>())
            .Returns(_ => new CacheValue<string>(savedHash, savedHash is not null));
        _cache
            .UpsertAsync(
                "features:TestApp_hash",
                Arg.Do<string?>(h => savedHash = h),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        _staticStore.GetGroupsAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer
            .Serialize(Arg.Any<IEnumerable<FeatureGroupDefinition>>())
            .Returns((new List<FeatureGroupDefinitionRecord>(), new List<FeatureDefinitionRecord>()));
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([]);
        _repository.GetFeaturesListAsync(Arg.Any<CancellationToken>()).Returns([]);

        var providersSingle = new FeatureManagementProvidersOptions();
        providersSingle.DeletedFeatures.Add("a,b");

        var providersPair = new FeatureManagementProvidersOptions();
        providersPair.DeletedFeatures.Add("a");
        providersPair.DeletedFeatures.Add("b");

        using var storeSingle = _CreateStore(providersSingle);
        using var storePair = _CreateStore(providersPair);

        // when
        await storeSingle.SaveAsync(AbortToken);
        await storePair.SaveAsync(AbortToken);

        // then — distinct sets produce distinct hashes, so storePair runs its diff
        await _repository.Received(2).GetGroupsListAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_attach_orphaned_child_feature_at_top_of_its_group_when_parent_is_missing()
    {
        // given — child's parent was removed from storage, and child itself has a grandchild
        var group = _Group("Billing");
        var orphanedChild = _Feature("Billing", "Billing.Child", parentName: "Billing.DeletedParent");
        var grandchild = _Feature("Billing", "Billing.Grandchild", parentName: "Billing.Child");

        _cache
            .GetAsync<string>(_options.CommonFeaturesUpdatedStampCacheKey, Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>("stamp-1", true));
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([group]);
        _repository.GetFeaturesListAsync(Arg.Any<CancellationToken>()).Returns([orphanedChild, grandchild]);

        var logs = new RecordingLoggerProvider();
        using var loggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
            builder.AddProvider(logs)
        );
        using var sut = _CreateStore(logger: loggerFactory.CreateLogger<DynamicFeatureDefinitionStore>());

        // when
        var loadedChild = await sut.GetOrDefaultAsync("Billing.Child", AbortToken);
        var loadedGrandchild = await sut.GetOrDefaultAsync("Billing.Grandchild", AbortToken);
        var groups = await sut.GetGroupsAsync(AbortToken);

        // then — orphaned child shows up at the top of Billing, with its grandchild attached under it, and one warning
        loadedChild.Should().NotBeNull();
        loadedChild!.Parent.Should().BeNull();
        loadedGrandchild.Should().NotBeNull();
        loadedGrandchild!.Parent.Should().BeSameAs(loadedChild);
        groups.Should().ContainSingle().Which.Features.Should().ContainSingle().Which.Should().BeSameAs(loadedChild);

        var warning = logs.Entries.Should().ContainSingle().Which;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.EventId.Name.Should().Be("OrphanedFeatureDefinition");
        warning.Message.Should().Contain("Billing.Child").And.Contain("Billing.DeletedParent");
    }

    [Fact]
    public async Task should_refresh_cache_after_expiration_even_when_wall_clock_steps_backward()
    {
        // given
        const string featureName = "Billing.Export";
        var group = _Group("Billing");
        var feature = _Feature("Billing", featureName);
        var innerClock = new FakeTimeProvider();
        var shiftingClock = new WallClockShiftingTimeProvider(innerClock);

        _cache
            .GetAsync<string>(_options.CommonFeaturesUpdatedStampCacheKey, Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>("stamp-1", true), new CacheValue<string>("stamp-2", true));
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([group]);
        _repository.GetFeaturesListAsync(Arg.Any<CancellationToken>()).Returns([feature]);

        using var sut = _CreateStore(clock: shiftingClock);

        await sut.GetOrDefaultAsync(featureName, AbortToken);

        shiftingClock.ShiftWallClock(TimeSpan.FromHours(-1));
        innerClock.Advance(_options.DynamicDefinitionsMemoryCacheExpiration + TimeSpan.FromSeconds(1));

        // when
        await sut.GetOrDefaultAsync(featureName, AbortToken);

        // then
        await _cache
            .Received(2)
            .GetAsync<string>(_options.CommonFeaturesUpdatedStampCacheKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_recheck_stamp_on_every_read_when_memory_cache_expiration_is_zero()
    {
        // given — zero expiration must re-check even when two reads observe the same clock reading
        const string featureName = "Billing.Export";
        _options.DynamicDefinitionsMemoryCacheExpiration = TimeSpan.Zero;
        _cache
            .GetAsync<string>(_options.CommonFeaturesUpdatedStampCacheKey, Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>("stamp-1", true));
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([_Group("Billing")]);
        _repository.GetFeaturesListAsync(Arg.Any<CancellationToken>()).Returns([_Feature("Billing", featureName)]);

        using var sut = _CreateStore();

        // when
        var first = await sut.GetOrDefaultAsync(featureName, AbortToken);
        var second = await sut.GetOrDefaultAsync(featureName, AbortToken);

        // then
        first.Should().NotBeNull();
        first!.Name.Should().Be(featureName);
        second.Should().NotBeNull();
        second!.Name.Should().Be(featureName);
        await _cache
            .Received(2)
            .GetAsync<string>(_options.CommonFeaturesUpdatedStampCacheKey, Arg.Any<CancellationToken>());
    }

    private void _SetupSave(
        List<FeatureGroupDefinitionRecord> declaredGroups,
        List<FeatureDefinitionRecord> declaredFeatures,
        List<FeatureGroupDefinitionRecord> storedGroups,
        List<FeatureDefinitionRecord> storedFeatures
    )
    {
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>(null, false));
        _staticStore.GetGroupsAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer
            .Serialize(Arg.Any<IEnumerable<FeatureGroupDefinition>>())
            .Returns((declaredGroups, declaredFeatures));
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns(storedGroups);
        _repository.GetFeaturesListAsync(Arg.Any<CancellationToken>()).Returns(storedFeatures);
    }

    private DynamicFeatureDefinitionStore _CreateStore(
        FeatureManagementProvidersOptions? providers = null,
        ILogger<DynamicFeatureDefinitionStore>? logger = null,
        TimeProvider? clock = null
    )
    {
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());
        var application = Substitute.For<IHostIdentityAccessor>();
        application.ApplicationName.Returns("TestApp");

        return new DynamicFeatureDefinitionStore(
            _repository,
            _staticStore,
            _serializer,
            _cache,
            _distributedLockProvider,
            guidGenerator,
            application,
            Options.Create(_options),
            Options.Create(providers ?? new FeatureManagementProvidersOptions()),
            clock ?? _timeProvider,
            logger
        );
    }

    private sealed class WallClockShiftingTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        private long _wallClockOffsetTicks;

        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() =>
            inner.GetUtcNow().AddTicks(Interlocked.Read(ref _wallClockOffsetTicks));

        public override long GetTimestamp() => inner.GetTimestamp();

        public void ShiftWallClock(TimeSpan shift) => Interlocked.Add(ref _wallClockOffsetTicks, shift.Ticks);
    }

    private static FeatureGroupDefinitionRecord _Group(string name) => new(Guid.NewGuid(), name, name);

    private static FeatureDefinitionRecord _Feature(string groupName, string name, string? parentName = null) =>
        new(Guid.NewGuid(), groupName, name, parentName, displayName: name);
}
