// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Messaging;
using Headless.Permissions;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Definitions;

public sealed class DynamicPermissionDefinitionStoreTests : TestBase
{
    private readonly IPermissionDefinitionRecordRepository _repository;
    private readonly IStaticPermissionDefinitionStore _staticStore;
    private readonly IPermissionDefinitionSerializer _serializer;
    private readonly ICache _cache;
    private readonly IDistributedLock _distributedLockProvider;
    private readonly IBus _bus;
    private readonly PermissionManagementOptions _options;
    private readonly FakeTimeProvider _timeProvider;
    private readonly DynamicPermissionDefinitionStore _sut;
    private readonly DynamicPermissionDefinitionStore _sutWithoutBus;

    public DynamicPermissionDefinitionStoreTests()
    {
        _repository = Substitute.For<IPermissionDefinitionRecordRepository>();
        _staticStore = Substitute.For<IStaticPermissionDefinitionStore>();
        _serializer = Substitute.For<IPermissionDefinitionSerializer>();
        _cache = Substitute.For<ICache>();
        _distributedLockProvider = Substitute.For<IDistributedLock>();
        _bus = Substitute.For<IBus>();
        var guidGenerator = Substitute.For<IGuidGenerator>();
        var application = Substitute.For<IHostIdentityAccessor>();
        _options = new PermissionManagementOptions { IsDynamicPermissionStoreEnabled = true };
        var providersOptions = new PermissionManagementProvidersOptions();
        _timeProvider = new FakeTimeProvider();

        application.ApplicationName.Returns("TestApp");
        guidGenerator.Create().Returns(_ => Guid.NewGuid());

        var optionsAccessor = Substitute.For<IOptions<PermissionManagementOptions>>();
        optionsAccessor.Value.Returns(_options);

        var providersAccessor = Substitute.For<IOptions<PermissionManagementProvidersOptions>>();
        providersAccessor.Value.Returns(providersOptions);

        _sut = new DynamicPermissionDefinitionStore(
            _repository,
            _staticStore,
            _serializer,
            _cache,
            _distributedLockProvider,
            guidGenerator,
            application,
            optionsAccessor,
            providersAccessor,
            _timeProvider,
            _bus
        );

        // A host that does not use messaging: the store resolves without a bus.
        _sutWithoutBus = new DynamicPermissionDefinitionStore(
            _repository,
            _staticStore,
            _serializer,
            _cache,
            _distributedLockProvider,
            guidGenerator,
            application,
            optionsAccessor,
            providersAccessor,
            _timeProvider
        );
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _sut.Dispose();
        return base.DisposeAsyncCore();
    }

    #region GetOrDefaultAsync

    [Fact]
    public async Task should_return_null_when_dynamic_store_disabled()
    {
        // given
        _options.IsDynamicPermissionStoreEnabled = false;

        // when
        var result = await _sut.GetOrDefaultAsync("SomePermission", AbortToken);

        // then
        result.Should().BeNull();
        await _repository.DidNotReceive().GetPermissionsListAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_load_permissions_from_database()
    {
        // given
        const string permissionName = "Dynamic.Permission";
        var groupRecord = _CreateGroupRecord("TestGroup");
        var permissionRecord = _CreatePermissionRecord(permissionName, "TestGroup");

        _SetupCacheForNewStamp();
        _repository.GetGroupsListAsync(AbortToken).Returns([groupRecord]);
        _repository.GetPermissionsListAsync(AbortToken).Returns([permissionRecord]);

        // when
        var result = await _sut.GetOrDefaultAsync(permissionName, AbortToken);

        // then
        result.Should().NotBeNull();
        result!.Name.Should().Be(permissionName);
    }

    [Fact]
    public async Task should_cache_dynamic_permissions_in_memory()
    {
        // given
        const string permissionName = "Dynamic.Permission";
        var groupRecord = _CreateGroupRecord("TestGroup");
        var permissionRecord = _CreatePermissionRecord(permissionName, "TestGroup");

        _SetupCacheForExistingStamp("existing-stamp");
        _repository.GetGroupsListAsync(AbortToken).Returns([groupRecord]);
        _repository.GetPermissionsListAsync(AbortToken).Returns([permissionRecord]);

        // first call to populate cache
        await _sut.GetOrDefaultAsync(permissionName, AbortToken);

        // when - second call should use memory cache
        var result = await _sut.GetOrDefaultAsync(permissionName, AbortToken);

        // then
        result.Should().NotBeNull();
        // Repository should only be called once during initial load
        await _repository.Received(1).GetPermissionsListAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_refresh_cache_after_expiration()
    {
        // given
        const string permissionName = "Dynamic.Permission";
        var groupRecord = _CreateGroupRecord("TestGroup");
        var permissionRecord = _CreatePermissionRecord(permissionName, "TestGroup");
        var stamp1 = Guid.NewGuid().ToString("N");
        var stamp2 = Guid.NewGuid().ToString("N");

        _cache
            .GetAsync<string>(_options.CommonPermissionsUpdatedStampCacheKey, Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>(stamp1, true), new CacheValue<string>(stamp2, true));

        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([groupRecord]);
        _repository.GetPermissionsListAsync(Arg.Any<CancellationToken>()).Returns([permissionRecord]);

        // First call
        await _sut.GetOrDefaultAsync(permissionName, AbortToken);

        // Advance time past cache expiration
        _timeProvider.Advance(_options.DynamicDefinitionsMemoryCacheExpiration + TimeSpan.FromSeconds(1));

        // when - second call after expiration
        await _sut.GetOrDefaultAsync(permissionName, AbortToken);

        // then - should check cache stamp again (but not necessarily reload from DB if stamp unchanged)
        await _cache
            .Received(2)
            .GetAsync<string>(_options.CommonPermissionsUpdatedStampCacheKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_refresh_cache_after_expiration_even_when_wall_clock_steps_backward()
    {
        // given
        const string permissionName = "Dynamic.Permission";
        var groupRecord = _CreateGroupRecord("TestGroup");
        var permissionRecord = _CreatePermissionRecord(permissionName, "TestGroup");
        var innerClock = new FakeTimeProvider();
        var shiftingClock = new WallClockShiftingTimeProvider(innerClock);

        _cache
            .GetAsync<string>(_options.CommonPermissionsUpdatedStampCacheKey, Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>("stamp-1", true), new CacheValue<string>("stamp-2", true));
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([groupRecord]);
        _repository.GetPermissionsListAsync(Arg.Any<CancellationToken>()).Returns([permissionRecord]);

        using var sut = _CreateStoreWithProviders(new PermissionManagementProvidersOptions(), clock: shiftingClock);

        await sut.GetOrDefaultAsync(permissionName, AbortToken);

        // Step wall clock back by an hour while monotonic time advances past the cache expiration.
        shiftingClock.ShiftWallClock(TimeSpan.FromHours(-1));
        innerClock.Advance(_options.DynamicDefinitionsMemoryCacheExpiration + TimeSpan.FromSeconds(1));

        // when
        await sut.GetOrDefaultAsync(permissionName, AbortToken);

        // then
        await _cache
            .Received(2)
            .GetAsync<string>(_options.CommonPermissionsUpdatedStampCacheKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_recheck_stamp_on_every_read_when_memory_cache_expiration_is_zero()
    {
        // given — zero expiration must re-check even when two reads observe the same clock reading
        const string permissionName = "Dynamic.Permission";
        _options.DynamicDefinitionsMemoryCacheExpiration = TimeSpan.Zero;
        _SetupCacheForExistingStamp("stamp-1");
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([_CreateGroupRecord("TestGroup")]);
        _repository
            .GetPermissionsListAsync(Arg.Any<CancellationToken>())
            .Returns([_CreatePermissionRecord(permissionName, "TestGroup")]);

        // when
        var first = await _sut.GetOrDefaultAsync(permissionName, AbortToken);
        var second = await _sut.GetOrDefaultAsync(permissionName, AbortToken);

        // then
        first.Should().NotBeNull();
        first!.Name.Should().Be(permissionName);
        second.Should().NotBeNull();
        second!.Name.Should().Be(permissionName);
        await _cache
            .Received(2)
            .GetAsync<string>(_options.CommonPermissionsUpdatedStampCacheKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_deserialize_permission_properties_correctly()
    {
        // given
        const string permissionName = "Dynamic.Permission";
        var groupRecord = _CreateGroupRecord("TestGroup");
        groupRecord.ExtraProperties["CustomKey"] = "CustomValue";
        var permissionRecord = _CreatePermissionRecord(permissionName, "TestGroup");
        permissionRecord.ExtraProperties["PermKey"] = "PermValue";

        _SetupCacheForNewStamp();
        _repository.GetGroupsListAsync(AbortToken).Returns([groupRecord]);
        _repository.GetPermissionsListAsync(AbortToken).Returns([permissionRecord]);

        // when
        var result = await _sut.GetOrDefaultAsync(permissionName, AbortToken);

        // then
        result.Should().NotBeNull();
        result!["PermKey"].Should().Be("PermValue");
    }

    [Fact]
    public async Task should_deserialize_depends_on_and_is_security_critical_for_root_and_child_permissions()
    {
        // given
        var groupRecord = _CreateGroupRecord("Orders");
        var parentRecord = new PermissionDefinitionRecord(
            Guid.NewGuid(),
            "Orders",
            "Orders.View",
            parentName: null,
            displayName: "View Orders",
            isEnabled: true
        );
        var childRecord = new PermissionDefinitionRecord(
            Guid.NewGuid(),
            "Orders",
            "Orders.Refund",
            parentName: "Orders.View",
            displayName: "Refund Orders",
            isEnabled: true,
            providers: null,
            isSecurityCritical: true,
            dependsOn: """["Orders.View","Payments.View"]"""
        );

        _SetupCacheForNewStamp();
        _repository.GetGroupsListAsync(AbortToken).Returns([groupRecord]);
        _repository.GetPermissionsListAsync(AbortToken).Returns([parentRecord, childRecord]);

        // when
        var parent = await _sut.GetOrDefaultAsync("Orders.View", AbortToken);
        var child = await _sut.GetOrDefaultAsync("Orders.Refund", AbortToken);

        // then
        parent.Should().NotBeNull();
        parent!.IsSecurityCritical.Should().BeFalse();
        parent.DependsOn.Should().BeEmpty();

        child.Should().NotBeNull();
        child!.Parent.Should().BeSameAs(parent);
        child.IsSecurityCritical.Should().BeTrue();
        child.DependsOn.Should().Equal("Orders.View", "Payments.View");
    }

    [Fact]
    public async Task should_handle_empty_database()
    {
        // given
        _SetupCacheForNewStamp();
        _repository.GetGroupsListAsync(AbortToken).Returns([]);
        _repository.GetPermissionsListAsync(AbortToken).Returns([]);

        // when
        var result = await _sut.GetOrDefaultAsync("NonExistent", AbortToken);

        // then
        result.Should().BeNull();
    }

    #endregion

    #region GetPermissionsAsync

    [Fact]
    public async Task should_return_empty_list_when_dynamic_store_disabled()
    {
        // given
        _options.IsDynamicPermissionStoreEnabled = false;

        // when
        var result = await _sut.GetPermissionsAsync(AbortToken);

        // then
        result.Should().BeEmpty();
    }

    #endregion

    #region SaveAsync

    [Fact]
    public async Task should_publish_one_definitions_changed_message_when_permissions_are_added()
    {
        // given — nothing is stored yet, so every serialized permission is new
        const string permissionName = "Dynamic.Added";
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>(null, false));
        _staticStore.GetGroupsAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer
            .Serialize(Arg.Any<IReadOnlyCollection<PermissionGroupDefinition>>())
            .Returns(
                (
                    [_CreateGroupRecord("TestGroup")],
                    (IReadOnlyCollection<PermissionDefinitionRecord>)
                        [_CreatePermissionRecord(permissionName, "TestGroup")]
                )
            );
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([]);
        _repository.GetPermissionsListAsync(Arg.Any<CancellationToken>()).Returns([]);

        // when
        await _sut.SaveAsync(AbortToken);

        // then
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.DefinitionsChanged,
                Arg.Is<DynamicPermissionDefinitionsChanged>(message =>
                    message.Permissions.Count == 1 && message.Permissions.Contains(permissionName)
                ),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_announce_the_saved_permissions_on_the_retry_when_the_first_announcement_fails(
        bool anotherInstanceStoredTheHash
    )
    {
        // given — the rows commit, then the broker refuses the announcement
        const string permissionName = "Dynamic.Added";
        var group = _CreateGroupRecord("TestGroup");
        var permission = _CreatePermissionRecord(permissionName, "TestGroup");
        string? storedHash = null;
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new CacheValue<string>(storedHash, storedHash is not null));
        _cache
            .UpsertAsync(
                "permissions:TestApp_hash",
                Arg.Do<string?>(hash => storedHash = hash),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        _staticStore.GetGroupsAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer
            .Serialize(Arg.Any<IReadOnlyCollection<PermissionGroupDefinition>>())
            .Returns(([group], (IReadOnlyCollection<PermissionDefinitionRecord>)[permission]));
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([], [group]);
        _repository.GetPermissionsListAsync(Arg.Any<CancellationToken>()).Returns([], [permission]);
        var announcements = new List<string[]>();
        _bus.PublishAsync(
                PermissionTopics.DefinitionsChanged,
                Arg.Any<DynamicPermissionDefinitionsChanged>(),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                announcements.Add([.. call.Arg<DynamicPermissionDefinitionsChanged>().Permissions]);

                return announcements.Count == 1
                    ? throw new IOException("broker unavailable")
                    : Task.FromResult(default(PublishReceipt));
            });
        var firstAttempt = () => _sut.SaveAsync(AbortToken);
        await firstAttempt.Should().ThrowAsync<IOException>();

        if (anotherInstanceStoredTheHash)
        {
            // It finds the rows this instance committed, so it has nothing to announce.
            await _sutWithoutBus.SaveAsync(AbortToken);
            storedHash.Should().NotBeNull();
        }

        // and another instance holds the lock on the next retry, which must not pass for a finished save
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns((IDistributedLease?)null, lease);
        var lockedOut = () => _sut.SaveAsync(AbortToken);
        await lockedOut.Should().ThrowAsync<InvalidOperationException>();

        // when — the retry, and a later save with nothing new
        await _sut.SaveAsync(AbortToken);
        await _sut.SaveAsync(AbortToken);

        // then
        announcements.Should().HaveCount(2);
        announcements[1].Should().Equal(permissionName);
    }

    [Fact]
    public async Task should_save_definitions_without_publishing_when_the_host_has_no_bus()
    {
        // given — nothing is stored yet, so the serialized permission is new
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>(null, false));
        _staticStore.GetGroupsAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer
            .Serialize(Arg.Any<IReadOnlyCollection<PermissionGroupDefinition>>())
            .Returns(
                (
                    [_CreateGroupRecord("TestGroup")],
                    (IReadOnlyCollection<PermissionDefinitionRecord>)
                        [_CreatePermissionRecord("Dynamic.NoBus", "TestGroup")]
                )
            );
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([]);
        _repository.GetPermissionsListAsync(Arg.Any<CancellationToken>()).Returns([]);

        // when
        await _sutWithoutBus.SaveAsync(AbortToken);

        // then — the definitions are stored, and nothing is announced
        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Any<List<PermissionGroupDefinitionRecord>>(),
                Arg.Any<List<PermissionGroupDefinitionRecord>>(),
                Arg.Any<List<PermissionGroupDefinitionRecord>>(),
                Arg.Any<List<PermissionDefinitionRecord>>(),
                Arg.Any<List<PermissionDefinitionRecord>>(),
                Arg.Any<List<PermissionDefinitionRecord>>(),
                Arg.Any<CancellationToken>()
            );
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_update_stored_record_when_only_advisory_metadata_changes()
    {
        // given — the DB holds the permission with default metadata; static code adds DependsOn and IsSecurityCritical
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>(null, false));
        _staticStore.GetGroupsAsync(Arg.Any<CancellationToken>()).Returns([]);

        var storedGroup = _CreateGroupRecord("Orders");
        var storedPermission = _CreatePermissionRecord("Orders.Refund", "Orders");
        var declaredGroup = _CreateGroupRecord("Orders");
        var declaredPermission = new PermissionDefinitionRecord(
            Guid.NewGuid(),
            "Orders",
            "Orders.Refund",
            parentName: null,
            displayName: "Orders.Refund",
            isEnabled: true,
            providers: null,
            isSecurityCritical: true,
            dependsOn: """["Orders.View"]"""
        );

        _serializer
            .Serialize(Arg.Any<IReadOnlyCollection<PermissionGroupDefinition>>())
            .Returns(([declaredGroup], (IReadOnlyCollection<PermissionDefinitionRecord>)[declaredPermission]));
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([storedGroup]);
        _repository.GetPermissionsListAsync(Arg.Any<CancellationToken>()).Returns([storedPermission]);

        // when
        await _sut.SaveAsync(AbortToken);

        // then — stored record is patched in place with the new advisory metadata and persisted as an update
        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Is<List<PermissionGroupDefinitionRecord>>(static l => l.Count == 0),
                Arg.Is<List<PermissionGroupDefinitionRecord>>(static l => l.Count == 0),
                Arg.Is<List<PermissionGroupDefinitionRecord>>(static l => l.Count == 0),
                Arg.Is<List<PermissionDefinitionRecord>>(static l => l.Count == 0),
                Arg.Is<List<PermissionDefinitionRecord>>(l =>
                    l.Count == 1
                    && l[0].Id == storedPermission.Id
                    && l[0].IsSecurityCritical
                    && l[0].DependsOn == """["Orders.View"]"""
                ),
                Arg.Is<List<PermissionDefinitionRecord>>(static l => l.Count == 0),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_not_delete_a_permission_moved_out_of_a_deleted_group()
    {
        // given — Orders.View moved from OldOrders to Orders while OldOrders is listed in DeletedPermissionGroups
        var providers = new PermissionManagementProvidersOptions();
        providers.DeletedPermissionGroups.Add("OldOrders");

        var storedOldGroup = _CreateGroupRecord("OldOrders");
        var storedMoved = _CreatePermissionRecord("Orders.View", "OldOrders");
        var storedRetired = _CreatePermissionRecord("OldOrders.Legacy", "OldOrders");

        var declaredGroup = _CreateGroupRecord("Orders");
        var declaredMoved = _CreatePermissionRecord("Orders.View", "Orders");

        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>(null, false));
        _staticStore.GetGroupsAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer
            .Serialize(Arg.Any<IReadOnlyCollection<PermissionGroupDefinition>>())
            .Returns(([declaredGroup], (IReadOnlyCollection<PermissionDefinitionRecord>)[declaredMoved]));
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([storedOldGroup]);
        _repository.GetPermissionsListAsync(Arg.Any<CancellationToken>()).Returns([storedMoved, storedRetired]);

        using var sut = _CreateStoreWithProviders(providers);

        // when
        await sut.SaveAsync(AbortToken);

        // then
        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Is<List<PermissionGroupDefinitionRecord>>(static l => l.Count == 1 && l[0].Name == "Orders"),
                Arg.Is<List<PermissionGroupDefinitionRecord>>(static l => l.Count == 0),
                Arg.Is<List<PermissionGroupDefinitionRecord>>(static l => l.Count == 1 && l[0].Name == "OldOrders"),
                Arg.Is<List<PermissionDefinitionRecord>>(static l => l.Count == 0),
                Arg.Is<List<PermissionDefinitionRecord>>(l =>
                    l.Count == 1 && l[0].Id == storedMoved.Id && l[0].GroupName == "Orders"
                ),
                Arg.Is<List<PermissionDefinitionRecord>>(l => l.Count == 1 && l[0].Id == storedRetired.Id),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_not_delete_a_declared_permission_or_group_even_when_listed_in_deleted_options()
    {
        // given
        var providers = new PermissionManagementProvidersOptions();
        providers.DeletedPermissionGroups.Add("Orders");
        providers.DeletedPermissions.Add("Orders.View");

        var storedGroup = _CreateGroupRecord("Orders");
        var storedPermission = _CreatePermissionRecord("Orders.View", "Orders");

        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>(null, false));
        _staticStore.GetGroupsAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer
            .Serialize(Arg.Any<IReadOnlyCollection<PermissionGroupDefinition>>())
            .Returns(
                (
                    [_CreateGroupRecord("Orders")],
                    (IReadOnlyCollection<PermissionDefinitionRecord>)[_CreatePermissionRecord("Orders.View", "Orders")]
                )
            );
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([storedGroup]);
        _repository.GetPermissionsListAsync(Arg.Any<CancellationToken>()).Returns([storedPermission]);

        using var sut = _CreateStoreWithProviders(providers);

        // when
        await sut.SaveAsync(AbortToken);

        // then
        await _repository
            .DidNotReceiveWithAnyArgs()
            .SaveAsync(default!, default!, default!, default!, default!, default!, AbortToken);
    }

    [Fact]
    public async Task should_compute_same_hash_regardless_of_deleted_tombstone_order()
    {
        // given
        string? savedHash = null;
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>("permissions:TestApp_hash", Arg.Any<CancellationToken>())
            .Returns(_ => new CacheValue<string>(savedHash, savedHash is not null));
        _cache
            .UpsertAsync(
                "permissions:TestApp_hash",
                Arg.Do<string?>(h => savedHash = h),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        _staticStore.GetGroupsAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer.Serialize(Arg.Any<IReadOnlyCollection<PermissionGroupDefinition>>()).Returns(([], []));
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([]);
        _repository.GetPermissionsListAsync(Arg.Any<CancellationToken>()).Returns([]);

        var providersA = new PermissionManagementProvidersOptions();
        providersA.DeletedPermissionGroups.Add("GroupB");
        providersA.DeletedPermissionGroups.Add("GroupA");
        providersA.DeletedPermissions.Add("PermB");
        providersA.DeletedPermissions.Add("PermA");

        var providersB = new PermissionManagementProvidersOptions();
        providersB.DeletedPermissionGroups.Add("GroupA");
        providersB.DeletedPermissionGroups.Add("GroupB");
        providersB.DeletedPermissions.Add("PermA");
        providersB.DeletedPermissions.Add("PermB");

        using var storeA = _CreateStoreWithProviders(providersA);
        using var storeB = _CreateStoreWithProviders(providersB);

        // when
        await storeA.SaveAsync(AbortToken);
        await storeB.SaveAsync(AbortToken);

        // then
        await _repository.Received(1).GetGroupsListAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_compute_different_hash_for_tombstone_sets_with_separator_collision()
    {
        // given
        string? savedHash = null;
        var lease = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        _cache
            .GetAsync<string>("permissions:TestApp_hash", Arg.Any<CancellationToken>())
            .Returns(_ => new CacheValue<string>(savedHash, savedHash is not null));
        _cache
            .UpsertAsync(
                "permissions:TestApp_hash",
                Arg.Do<string?>(h => savedHash = h),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        _staticStore.GetGroupsAsync(Arg.Any<CancellationToken>()).Returns([]);
        _serializer.Serialize(Arg.Any<IReadOnlyCollection<PermissionGroupDefinition>>()).Returns(([], []));
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([]);
        _repository.GetPermissionsListAsync(Arg.Any<CancellationToken>()).Returns([]);

        var providersSingle = new PermissionManagementProvidersOptions();
        providersSingle.DeletedPermissions.Add("a,b");

        var providersPair = new PermissionManagementProvidersOptions();
        providersPair.DeletedPermissions.Add("a");
        providersPair.DeletedPermissions.Add("b");

        using var storeSingle = _CreateStoreWithProviders(providersSingle);
        using var storePair = _CreateStoreWithProviders(providersPair);

        // when
        await storeSingle.SaveAsync(AbortToken);
        await storePair.SaveAsync(AbortToken);

        // then
        await _repository.Received(2).GetGroupsListAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_attach_orphaned_child_permission_at_top_of_its_group_when_parent_is_missing()
    {
        // given
        var groupRecord = _CreateGroupRecord("Orders");
        var orphanedChild = _CreatePermissionRecord("Orders.Child", "Orders", parentName: "Orders.DeletedParent");
        var grandchild = _CreatePermissionRecord("Orders.Grandchild", "Orders", parentName: "Orders.Child");

        _SetupCacheForExistingStamp("stamp-1");
        _repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([groupRecord]);
        _repository.GetPermissionsListAsync(Arg.Any<CancellationToken>()).Returns([orphanedChild, grandchild]);

        var logs = new RecordingLoggerProvider();
        using var loggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
            builder.AddProvider(logs)
        );
        using var sut = _CreateStoreWithProviders(
            new PermissionManagementProvidersOptions(),
            loggerFactory.CreateLogger<DynamicPermissionDefinitionStore>()
        );

        // when
        var loadedChild = await sut.GetOrDefaultAsync("Orders.Child", AbortToken);
        var loadedGrandchild = await sut.GetOrDefaultAsync("Orders.Grandchild", AbortToken);
        var groups = await sut.GetGroupsAsync(AbortToken);

        // then
        loadedChild.Should().NotBeNull();
        loadedChild!.Parent.Should().BeNull();
        loadedGrandchild.Should().NotBeNull();
        loadedGrandchild!.Parent.Should().BeSameAs(loadedChild);
        groups.Should().ContainSingle().Which.Permissions.Should().ContainSingle().Which.Should().BeSameAs(loadedChild);

        var warning = logs.Entries.Should().ContainSingle().Which;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.EventId.Name.Should().Be("OrphanedPermissionDefinition");
        warning.Message.Should().Contain("Orders.Child").And.Contain("Orders.DeletedParent");
    }

    private DynamicPermissionDefinitionStore _CreateStoreWithProviders(
        PermissionManagementProvidersOptions providersOptions,
        ILogger<DynamicPermissionDefinitionStore>? logger = null,
        TimeProvider? clock = null
    )
    {
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());
        var application = Substitute.For<IHostIdentityAccessor>();
        application.ApplicationName.Returns("TestApp");

        return new DynamicPermissionDefinitionStore(
            _repository,
            _staticStore,
            _serializer,
            _cache,
            _distributedLockProvider,
            guidGenerator,
            application,
            Options.Create(_options),
            Options.Create(providersOptions),
            clock ?? _timeProvider,
            logger: logger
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

    #endregion

    #region Helpers

    private void _SetupCacheForNewStamp()
    {
        var stamp = Guid.NewGuid().ToString("N");

        // Return null initially, then setup lock acquisition
        _cache
            .GetAsync<string>(_options.CommonPermissionsUpdatedStampCacheKey, Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>(null, false), new CacheValue<string>(stamp, true));

        var lockHandle = Substitute.For<IDistributedLease>();
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lockHandle);
    }

    private void _SetupCacheForExistingStamp(string stamp)
    {
        _cache
            .GetAsync<string>(_options.CommonPermissionsUpdatedStampCacheKey, Arg.Any<CancellationToken>())
            .Returns(new CacheValue<string>(stamp, true));
    }

    private static PermissionGroupDefinitionRecord _CreateGroupRecord(string name)
    {
        return new PermissionGroupDefinitionRecord(Guid.NewGuid(), name, name);
    }

    private static PermissionDefinitionRecord _CreatePermissionRecord(
        string name,
        string groupName,
        string? parentName = null
    )
    {
        return new PermissionDefinitionRecord(Guid.NewGuid(), groupName, name, parentName, name, isEnabled: true);
    }

    #endregion
}
