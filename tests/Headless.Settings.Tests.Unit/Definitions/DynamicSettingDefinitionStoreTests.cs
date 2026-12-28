// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Settings;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tests.Fakes;

namespace Tests.Definitions;

public sealed class DynamicSettingDefinitionStoreTests : TestBase
{
    private readonly ISettingDefinitionRecordRepository _repository =
        Substitute.For<ISettingDefinitionRecordRepository>();

    private readonly IStaticSettingDefinitionStore _staticStore = Substitute.For<IStaticSettingDefinitionStore>();
    private readonly ISettingDefinitionSerializer _serializer = Substitute.For<ISettingDefinitionSerializer>();
    private readonly ICache _cache = Substitute.For<ICache>();
    private readonly IDistributedLock _distributedLockProvider = Substitute.For<IDistributedLock>();

    private readonly SettingManagementOptions _options = new()
    {
        IsDynamicSettingStoreEnabled = true,
        CrossApplicationsCommonLockExpiration = TimeSpan.FromSeconds(42),
        CrossApplicationsCommonLockAcquireTimeout = TimeSpan.FromSeconds(7),
    };

    [Fact]
    public async Task should_acquire_the_common_lock_with_the_configured_timings_when_saving_changed_definitions()
    {
        // given: no stored hash, so the save path goes on to take the cross-application lock
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>(null, false));
        _staticStore.GetAllAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer.Serialize(Arg.Any<IEnumerable<SettingDefinition>>()).Returns([]);
        _repository.GetListAsync(Arg.Any<CancellationToken>()).Returns([]);
        using var sut = _CreateStore();

        // when
        await sut.SaveAsync(AbortToken);

        // then
        await _distributedLockProvider
            .Received(1)
            .TryAcquireAsync(
                _options.CrossApplicationsCommonLockKey,
                Arg.Is<DistributedLockAcquireOptions?>(o =>
                    o != null
                    && o.TimeUntilExpires == _options.CrossApplicationsCommonLockExpiration
                    && o.AcquireTimeout == _options.CrossApplicationsCommonLockAcquireTimeout
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_refresh_a_peer_when_a_seed_retry_repairs_the_stamp_after_the_rows_committed()
    {
        const string name = "App.Theme";
        var clock = new FakeTimeProvider();
        var record = new SettingDefinitionRecord(
            Guid.NewGuid(),
            name,
            name,
            null,
            "dark",
            null,
            false,
            true,
            false,
            SettingScope.User
        );
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _staticStore.GetAllAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer.Serialize(Arg.Any<IEnumerable<SettingDefinition>>()).Returns([record]);
        _serializer.Deserialize(record).Returns(new SettingDefinition(name, defaultValue: "dark"));

        var committed = false;
        _repository.GetListAsync(Arg.Any<CancellationToken>()).Returns(_ => committed ? [record] : []);
        _repository
            .When(x =>
                x.SaveAsync(
                    Arg.Any<List<SettingDefinitionRecord>>(),
                    Arg.Any<List<SettingDefinitionRecord>>(),
                    Arg.Any<List<SettingDefinitionRecord>>(),
                    Arg.Any<CancellationToken>()
                )
            )
            .Do(_ => committed = true);

        var stamp = "old-stamp";
        _cache
            .GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>(null, false));
        _cache
            .GetAsync<string>(_options.CommonSettingsUpdatedStampCacheKey, Arg.Any<CancellationToken>())
            .Returns(_ => new CacheValue<string>(stamp, true));
        var fail = true;
        _cache
            .UpsertAsync(
                _options.CommonSettingsUpdatedStampCacheKey,
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                AbortToken
            )
            .Returns(call =>
            {
                if (fail)
                {
                    fail = false;
                    throw new IOException("stamp write interrupted");
                }

                stamp = call.ArgAt<string>(1);
                return true;
            });

        using var seed = _CreateStore();
        using var peer = _CreateStore(clock);
        (await peer.GetOrDefaultAsync(name, AbortToken)).Should().BeNull();

        Func<Task> save = () => seed.SaveAsync(AbortToken);
        await save.Should().ThrowExactlyAsync<IOException>();
        await seed.SaveAsync(AbortToken);
        clock.Advance(_options.DynamicDefinitionsMemoryCacheExpiration + TimeSpan.FromTicks(1));

        var refreshed = await peer.GetOrDefaultAsync(name, AbortToken);
        (refreshed?.DefaultValue).Should().Be("dark");
    }

    [Fact]
    public async Task should_not_delete_a_declared_setting_even_when_listed_in_deleted_settings()
    {
        // given
        var providers = new SettingManagementProvidersOptions();
        providers.DeletedSettings.Add("App.Theme");

        var stored = new SettingDefinitionRecord(
            Guid.NewGuid(),
            "App.Theme",
            "App.Theme",
            null,
            "dark",
            null,
            false,
            true,
            false,
            SettingScope.User
        );
        var declared = new SettingDefinitionRecord(
            Guid.NewGuid(),
            "App.Theme",
            "App.Theme",
            null,
            "dark",
            null,
            false,
            true,
            false,
            SettingScope.User
        );

        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>(null, false));
        _staticStore.GetAllAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer.Serialize(Arg.Any<IEnumerable<SettingDefinition>>()).Returns([declared]);
        _repository.GetListAsync(Arg.Any<CancellationToken>()).Returns([stored]);

        using var sut = _CreateStore(providers: providers);

        // when
        await sut.SaveAsync(AbortToken);

        // then
        await _repository.DidNotReceiveWithAnyArgs().SaveAsync(default!, default!, default!, AbortToken);
    }

    [Fact]
    public async Task should_compute_same_hash_regardless_of_deleted_setting_order()
    {
        // given
        string? savedHash = null;
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>("settings:TestApp_hash", Arg.Any<CancellationToken>())
            .Returns(_ => new CacheValue<string>(savedHash, savedHash is not null));
        _cache
            .UpsertAsync(
                "settings:TestApp_hash",
                Arg.Do<string?>(h => savedHash = h),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        _staticStore.GetAllAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer.Serialize(Arg.Any<IEnumerable<SettingDefinition>>()).Returns([]);
        _repository.GetListAsync(Arg.Any<CancellationToken>()).Returns([]);

        var providersA = new SettingManagementProvidersOptions();
        providersA.DeletedSettings.Add("SettingB");
        providersA.DeletedSettings.Add("SettingA");

        var providersB = new SettingManagementProvidersOptions();
        providersB.DeletedSettings.Add("SettingA");
        providersB.DeletedSettings.Add("SettingB");

        using var storeA = _CreateStore(providers: providersA);
        using var storeB = _CreateStore(providers: providersB);

        // when
        await storeA.SaveAsync(AbortToken);
        await storeB.SaveAsync(AbortToken);

        // then
        await _repository.Received(1).GetListAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_compute_different_hash_for_deleted_setting_sets_with_separator_collision()
    {
        // given
        string? savedHash = null;
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>("settings:TestApp_hash", Arg.Any<CancellationToken>())
            .Returns(_ => new CacheValue<string>(savedHash, savedHash is not null));
        _cache
            .UpsertAsync(
                "settings:TestApp_hash",
                Arg.Do<string?>(h => savedHash = h),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        _staticStore.GetAllAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer.Serialize(Arg.Any<IEnumerable<SettingDefinition>>()).Returns([]);
        _repository.GetListAsync(Arg.Any<CancellationToken>()).Returns([]);

        var providersSingle = new SettingManagementProvidersOptions();
        providersSingle.DeletedSettings.Add("a,b");

        var providersPair = new SettingManagementProvidersOptions();
        providersPair.DeletedSettings.Add("a");
        providersPair.DeletedSettings.Add("b");

        using var storeSingle = _CreateStore(providers: providersSingle);
        using var storePair = _CreateStore(providers: providersPair);

        // when
        await storeSingle.SaveAsync(AbortToken);
        await storePair.SaveAsync(AbortToken);

        // then
        await _repository.Received(2).GetListAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_refresh_cache_after_expiration_even_when_wall_clock_steps_backward()
    {
        // given
        const string settingName = "App.Theme";
        var record = new SettingDefinitionRecord(
            Guid.NewGuid(),
            settingName,
            settingName,
            null,
            "dark",
            null,
            false,
            true,
            false,
            SettingScope.User
        );
        var innerClock = new FakeTimeProvider();
        var shiftingClock = new WallClockShiftingTimeProvider(innerClock);

        _cache
            .GetAsync<string>(_options.CommonSettingsUpdatedStampCacheKey, Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>("stamp-1", true), new CacheValue<string>("stamp-2", true));
        _repository.GetListAsync(Arg.Any<CancellationToken>()).Returns([record]);
        _serializer.Deserialize(record).Returns(new SettingDefinition(settingName, defaultValue: "dark"));

        using var sut = _CreateStore(clock: shiftingClock);

        await sut.GetOrDefaultAsync(settingName, AbortToken);

        shiftingClock.ShiftWallClock(TimeSpan.FromHours(-1));
        innerClock.Advance(_options.DynamicDefinitionsMemoryCacheExpiration + TimeSpan.FromSeconds(1));

        // when
        await sut.GetOrDefaultAsync(settingName, AbortToken);

        // then
        await _cache
            .Received(2)
            .GetAsync<string>(_options.CommonSettingsUpdatedStampCacheKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_recheck_stamp_on_every_read_when_memory_cache_expiration_is_zero()
    {
        // given — zero expiration must re-check even when two reads observe the same clock reading
        const string settingName = "App.Theme";
        _options.DynamicDefinitionsMemoryCacheExpiration = TimeSpan.Zero;
        var record = new SettingDefinitionRecord(
            Guid.NewGuid(),
            settingName,
            settingName,
            null,
            "dark",
            null,
            false,
            true,
            false,
            SettingScope.User
        );
        _cache
            .GetAsync<string>(_options.CommonSettingsUpdatedStampCacheKey, Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>("stamp-1", true));
        _repository.GetListAsync(Arg.Any<CancellationToken>()).Returns([record]);
        _serializer.Deserialize(record).Returns(new SettingDefinition(settingName, defaultValue: "dark"));

        using var sut = _CreateStore();

        // when
        var first = await sut.GetOrDefaultAsync(settingName, AbortToken);
        var second = await sut.GetOrDefaultAsync(settingName, AbortToken);

        // then
        first.Should().NotBeNull();
        first!.Name.Should().Be(settingName);
        second.Should().NotBeNull();
        second!.Name.Should().Be(settingName);
        await _cache
            .Received(2)
            .GetAsync<string>(_options.CommonSettingsUpdatedStampCacheKey, Arg.Any<CancellationToken>());
    }

    private DynamicSettingDefinitionStore _CreateStore(
        TimeProvider? clock = null,
        SettingManagementProvidersOptions? providers = null
    )
    {
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());
        var application = Substitute.For<IHostIdentityAccessor>();
        application.ApplicationName.Returns("TestApp");

        return new DynamicSettingDefinitionStore(
            _repository,
            _staticStore,
            _serializer,
            _cache,
            _distributedLockProvider,
            guidGenerator,
            application,
            Options.Create(_options),
            Options.Create(providers ?? new SettingManagementProvidersOptions()),
            clock ?? new FakeTimeProvider()
        );
    }
}
