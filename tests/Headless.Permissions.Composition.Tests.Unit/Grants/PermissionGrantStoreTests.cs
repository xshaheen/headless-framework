// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Caching;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests.Grants;

public sealed class PermissionGrantStoreTests : TestBase
{
    private const string _ProviderName = "Role";
    private const string _ProviderKey = "admin";
    private static readonly string[] _Empty = [];

    private readonly IPermissionDefinitionManager _definitionManager;
    private readonly IPermissionGrantRepository _repository;
    private readonly IGuidGenerator _guidGenerator;
    private readonly ICache<PermissionGrantCacheItem> _cache;
    private readonly ICurrentTenant _currentTenant;
    private readonly PermissionGrantStore _sut;

    // The rows the repository holds, by name. Writes land here, and a read by name returns them, so a write's read-back
    // after its commit sees what it stored; a test that configures the read itself overrides this.
    private readonly Dictionary<string, PermissionGrantRecord> _rows = [with(StringComparer.Ordinal)];

    public PermissionGrantStoreTests()
    {
        _definitionManager = Substitute.For<IPermissionDefinitionManager>();
        _repository = Substitute.For<IPermissionGrantRepository>();
        _guidGenerator = Substitute.For<IGuidGenerator>();
        _cache = Substitute.For<ICache<PermissionGrantCacheItem>>();
        _currentTenant = Substitute.For<ICurrentTenant>();
        var logger = Substitute.For<ILogger<PermissionGrantStore>>();

        _repository
            .WhenForAnyArgs(x => x.InsertAsync(default!, AbortToken))
            .Do(call => _rows[call.Arg<PermissionGrantRecord>().Name] = call.Arg<PermissionGrantRecord>());
        _repository
            .WhenForAnyArgs(x => x.InsertManyAsync(default!, AbortToken))
            .Do(call =>
            {
                foreach (var record in call.Arg<IEnumerable<PermissionGrantRecord>>())
                {
                    _rows[record.Name] = record;
                }
            });
        _repository
            .WhenForAnyArgs(x => x.DeleteAsync(default!, AbortToken))
            .Do(call => _rows.Remove(call.Arg<PermissionGrantRecord>().Name));
        _repository
            .WhenForAnyArgs(x => x.DeleteManyAsync(default!, AbortToken))
            .Do(call =>
            {
                foreach (var record in call.Arg<IReadOnlyCollection<PermissionGrantRecord>>())
                {
                    _rows.Remove(record.Name);
                }
            });
        _repository
            .WhenForAnyArgs(x => x.SaveAsync(default!, default!, AbortToken))
            .Do(call =>
            {
                // Deletes first, then inserts, as the real repositories commit them in one transaction.
                foreach (var record in call.ArgAt<IReadOnlyCollection<PermissionGrantRecord>>(1))
                {
                    _rows.Remove(record.Name);
                }

                foreach (var record in call.ArgAt<IReadOnlyCollection<PermissionGrantRecord>>(0))
                {
                    _rows[record.Name] = record;
                }
            });
        _repository
            .GetListAsync(_Empty, string.Empty, string.Empty, AbortToken)
            .ReturnsForAnyArgs(call =>
                [.. _rows.Values.Where(x => call.ArgAt<IReadOnlyCollection<string>>(0).Contains(x.Name))]
            );

        // A write brings each entry to the stored status by inserting into an empty cache.
        _cache
            .GetAllAsync(default!, AbortToken)
            .ReturnsForAnyArgs(static _ =>
                ValueTask.FromResult<IDictionary<string, CacheValue<PermissionGrantCacheItem>>>(
                    new Dictionary<string, CacheValue<PermissionGrantCacheItem>>(StringComparer.Ordinal)
                )
            );
        _cache
            .TryInsertAllAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(call =>
                ValueTask.FromResult(call.ArgAt<IDictionary<string, PermissionGrantCacheItem>>(0).Count)
            );

        _sut = new PermissionGrantStore(
            _definitionManager,
            _repository,
            _guidGenerator,
            _cache,
            _currentTenant,
            Options.Create(new PermissionManagementOptions()),
            logger
        );
    }

    #region SetVersionedAsync

    [Fact]
    public async Task should_plan_no_data_writes_for_an_unchanged_versioned_group()
    {
        _currentTenant.Id.Returns((string?)null);
        var stored = _Record("Users.Create", isGranted: true);
        _repository
            .GetListAsync(Arg.Any<IReadOnlyCollection<string>>(), _ProviderName, _ProviderKey, AbortToken)
            .Returns([stored]);
        var version = PermissionGrantVersion.Compute(
            _ProviderName,
            _ProviderKey,
            tenantId: null,
            ["Users.Create"],
            [stored]
        );
        _repository
            .SaveIfVersionAsync(
                Arg.Any<IReadOnlyCollection<string>>(),
                _ProviderName,
                _ProviderKey,
                version,
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(static rows => rows.Count == 0),
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(static rows => rows.Count == 0),
                AbortToken
            )
            .Returns(version);

        var result = await _sut.SetVersionedAsync(
            new Dictionary<string, bool?>(StringComparer.Ordinal) { ["Users.Create"] = true },
            _ProviderName,
            _ProviderKey,
            version,
            AbortToken
        );

        result.Should().Be(version);
        await _repository
            .Received(1)
            .SaveIfVersionAsync(
                Arg.Any<IReadOnlyCollection<string>>(),
                _ProviderName,
                _ProviderKey,
                version,
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(static rows => rows.Count == 0),
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(static rows => rows.Count == 0),
                AbortToken
            );
    }

    #endregion SetVersionedAsync

    #region IsGrantedAsync - Single

    [Theory]
    [InlineData("Users.Create", true, PermissionGrantStatus.Granted)]
    [InlineData("Users.Delete", false, PermissionGrantStatus.Prohibited)]
    [InlineData("Users.Create", null, PermissionGrantStatus.Undefined)]
    public async Task should_return_status_from_warm_cache(
        string permissionName,
        bool? cachedIsGranted,
        PermissionGrantStatus expected
    )
    {
        _cache.GetAsync(_CacheKey(permissionName), AbortToken).Returns(_Cached(cachedIsGranted));

        var result = await _sut.IsGrantedAsync(permissionName, _ProviderName, _ProviderKey, AbortToken);

        result.Should().Be(expected);
        await _repository.DidNotReceive().GetListAsync(_ProviderName, _ProviderKey, AbortToken);
    }

    [Fact]
    public async Task should_warm_cache_on_miss_and_return_status()
    {
        const string permissionName = "Users.Create";
        var cacheKey = _CacheKey(permissionName);
        _cache.GetAsync(cacheKey, AbortToken).Returns(CacheValue<PermissionGrantCacheItem>.NoValue);
        _definitionManager.GetPermissionsAsync(AbortToken).Returns([_CreatePermission(permissionName)]);
        _repository.GetListAsync(_ProviderName, _ProviderKey, AbortToken).Returns([_Record(permissionName, true)]);

        var result = await _sut.IsGrantedAsync(permissionName, _ProviderName, _ProviderKey, AbortToken);

        result.Should().Be(PermissionGrantStatus.Granted);
        await _cache
            .Received(1)
            .TryInsertAllAsync(
                Arg.Is<IDictionary<string, PermissionGrantCacheItem>>(items =>
                    items.ContainsKey(cacheKey) && items[cacheKey].IsGranted == true
                ),
                Arg.Any<TimeSpan>(),
                AbortToken
            );
        await _cache.DidNotReceiveWithAnyArgs().UpsertAllAsync(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_reload_every_grant_into_cache_on_refresh()
    {
        var granted = _CreatePermission("Users.Create");
        var revoked = _CreatePermission("Users.Delete");
        var undefined = _CreatePermission("Users.Read");
        _definitionManager.GetPermissionsAsync(AbortToken).Returns([granted, revoked, undefined]);
        _SeedRows(_Record(granted.Name, true), _Record(revoked.Name, false));

        await _sut.RefreshAsync(_ProviderName, _ProviderKey, AbortToken);

        await _cache.DidNotReceiveWithAnyArgs().GetAsync(default!, AbortToken);
        _AssertInsertedStatuses(
            (_CacheKey(granted.Name), true),
            (_CacheKey(revoked.Name), false),
            (_CacheKey(undefined.Name), null)
        );
    }

    [Fact]
    public async Task should_return_undefined_when_no_record_exists()
    {
        const string permissionName = "Users.Create";
        _cache.GetAsync(_CacheKey(permissionName), AbortToken).Returns(CacheValue<PermissionGrantCacheItem>.NoValue);
        _definitionManager.GetPermissionsAsync(AbortToken).Returns([_CreatePermission(permissionName)]);
        _repository.GetListAsync(_ProviderName, _ProviderKey, AbortToken).Returns([]);

        var result = await _sut.IsGrantedAsync(permissionName, _ProviderName, _ProviderKey, AbortToken);

        result.Should().Be(PermissionGrantStatus.Undefined);
    }

    #endregion IsGrantedAsync - Single

    #region IsGrantedAsync - Batch

    [Fact]
    public async Task should_optimize_single_item_batch()
    {
        const string permissionName = "Users.Create";
        var cacheKey = _CacheKey(permissionName);
        _cache.GetAsync(cacheKey, AbortToken).Returns(_Cached(true));

        var result = await _sut.IsGrantedAsync([permissionName], _ProviderName, _ProviderKey, AbortToken);

        result.Should().ContainSingle();
        result[permissionName].Should().Be(PermissionGrantStatus.Granted);
        await _cache.Received(1).GetAsync(cacheKey, AbortToken);
        await _cache.DidNotReceive().GetAllAsync(Arg.Any<IEnumerable<string>>(), AbortToken);
    }

    [Fact]
    public async Task should_batch_check_multiple_permissions()
    {
        string[] permissionNames = ["Users.Create", "Users.Update"];
        _SetupBatchCache((_CacheKey("Users.Create"), _Cached(true)), (_CacheKey("Users.Update"), _Cached(false)));

        var result = await _sut.IsGrantedAsync(permissionNames, _ProviderName, _ProviderKey, AbortToken);

        result.Should().HaveCount(2);
        result["Users.Create"].Should().Be(PermissionGrantStatus.Granted);
        result["Users.Update"].Should().Be(PermissionGrantStatus.Prohibited);
    }

    [Fact]
    public async Task should_warm_cache_for_missing_items_in_batch()
    {
        string[] permissionNames = ["Users.Create", "Users.Update"];
        var cacheKey1 = _CacheKey("Users.Create");
        var cacheKey2 = _CacheKey("Users.Update");
        _SetupBatchCache((cacheKey1, _Cached(true)), (cacheKey2, CacheValue<PermissionGrantCacheItem>.NoValue));
        _definitionManager.GetPermissionsAsync(AbortToken).Returns([_CreatePermission("Users.Update")]);
        _repository
            .GetListAsync(Arg.Any<IReadOnlyCollection<string>>(), _ProviderName, _ProviderKey, AbortToken)
            .Returns([_Record("Users.Update", true)]);

        var result = await _sut.IsGrantedAsync(permissionNames, _ProviderName, _ProviderKey, AbortToken);

        result.Should().HaveCount(2);
        await _cache
            .Received(1)
            .TryInsertAllAsync(
                Arg.Is<IDictionary<string, PermissionGrantCacheItem>>(items =>
                    items.ContainsKey(cacheKey2) && !items.ContainsKey(cacheKey1)
                ),
                Arg.Any<TimeSpan>(),
                AbortToken
            );
    }

    #endregion IsGrantedAsync - Batch

    #region IsGrantedAsync - Batch across provider keys

    [Fact]
    public async Task should_serve_a_warm_multi_key_read_from_one_cache_call()
    {
        string[] permissionNames = ["Users.Create", "Users.Update"];
        string[] roles = ["admin", "manager"];
        var entries = roles
            .SelectMany(role =>
                permissionNames.Select(name =>
                    (_CacheKey(name, role), _Cached(string.Equals(role, "admin", StringComparison.Ordinal)))
                )
            )
            .ToArray();
        _SetupBatchCache(entries);

        var result = await _sut.IsGrantedAsync(permissionNames, _ProviderName, roles, AbortToken);

        await _cache.Received(1).GetAllAsync(Arg.Any<IEnumerable<string>>(), AbortToken);
        await _repository.DidNotReceiveWithAnyArgs().GetListAsync(_Empty, string.Empty, _Empty, AbortToken);
        result.Keys.Should().BeEquivalentTo("admin", "manager");
        result["admin"]["Users.Create"].Should().Be(PermissionGrantStatus.Granted);
        result["admin"]["Users.Update"].Should().Be(PermissionGrantStatus.Granted);
        result["manager"]["Users.Create"].Should().Be(PermissionGrantStatus.Prohibited);
        result["manager"]["Users.Update"].Should().Be(PermissionGrantStatus.Prohibited);
    }

    [Fact]
    public async Task should_load_every_roles_misses_in_one_repository_call()
    {
        string[] permissionNames = ["Users.Create", "Users.Update"];
        string[] roles = ["admin", "manager"];
        _definitionManager
            .GetPermissionsAsync(AbortToken)
            .Returns([_CreatePermission("Users.Create"), _CreatePermission("Users.Update")]);
        _SetupBatchCache();
        _repository
            .GetListAsync(
                Arg.Any<IReadOnlyCollection<string>>(),
                _ProviderName,
                Arg.Any<IReadOnlyCollection<string>>(),
                AbortToken
            )
            .Returns([
                _Record("Users.Create", true, "admin"),
                _Record("Users.Update", false, "admin"),
                _Record("Users.Create", true, "manager"),
            ]);

        var result = await _sut.IsGrantedAsync(permissionNames, _ProviderName, roles, AbortToken);

        await _repository
            .Received(1)
            .GetListAsync(
                Arg.Is<IReadOnlyCollection<string>>(names => names.Order().SequenceEqual(permissionNames.Order())),
                _ProviderName,
                Arg.Is<IReadOnlyCollection<string>>(keys => keys.Order().SequenceEqual(roles.Order())),
                AbortToken
            );
        result["admin"]["Users.Create"].Should().Be(PermissionGrantStatus.Granted);
        result["admin"]["Users.Update"].Should().Be(PermissionGrantStatus.Prohibited);
        result["manager"]["Users.Create"].Should().Be(PermissionGrantStatus.Granted);
        result["manager"]["Users.Update"].Should().Be(PermissionGrantStatus.Undefined);
        _AssertInsertedStatuses(
            (_CacheKey("Users.Create", "admin"), true),
            (_CacheKey("Users.Update", "admin"), false),
            (_CacheKey("Users.Create", "manager"), true),
            (_CacheKey("Users.Update", "manager"), null)
        );
    }

    [Fact]
    public async Task should_agree_with_the_single_key_read_per_pair()
    {
        const string permissionName = "Users.Create";
        var cacheKey = _CacheKey(permissionName, "admin");
        _cache.GetAsync(cacheKey, AbortToken).Returns(_Cached(true));
        _SetupBatchCache((cacheKey, _Cached(true)));

        var single = await _sut.IsGrantedAsync(permissionName, _ProviderName, "admin", AbortToken);
        var batch = await _sut.IsGrantedAsync([permissionName], _ProviderName, ["admin"], AbortToken);

        single.Should().Be(PermissionGrantStatus.Granted);
        batch["admin"][permissionName].Should().Be(single);
    }

    #endregion IsGrantedAsync - Batch across provider keys

    #region GrantAsync & RevokeAsync - Single

    [Theory]
    [InlineData("Users.Create", true)]
    [InlineData("Users.Delete", false)]
    public async Task should_insert_record_stamped_with_current_tenant_when_none_exists(
        string permissionName,
        bool isGranted
    )
    {
        var newId = Guid.NewGuid();
        const string tenantId = "tenant-1";
        _currentTenant.Id.Returns(tenantId);
        _guidGenerator.Create().Returns(newId);

        await _WriteSingleAsync(isGranted, permissionName);

        await _repository
            .Received(1)
            .InsertManyAsync(
                Arg.Is<IEnumerable<PermissionGrantRecord>>(records =>
                    records.Single().Id == newId
                    && string.Equals(records.Single().Name, permissionName, StringComparison.Ordinal)
                    && string.Equals(records.Single().ProviderName, _ProviderName, StringComparison.Ordinal)
                    && string.Equals(records.Single().ProviderKey, _ProviderKey, StringComparison.Ordinal)
                    && records.Single().IsGranted == isGranted
                    && string.Equals(records.Single().TenantId, tenantId, StringComparison.Ordinal)
                ),
                AbortToken
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_replace_opposite_record_atomically(bool isGrant)
    {
        const string permissionName = "Users.Create";
        var newId = Guid.NewGuid();
        var existingRecord = _Record(permissionName, isGranted: !isGrant, tenantId: "tenant-1");
        _currentTenant.Id.Returns((string?)null);
        _SeedRows(existingRecord);
        _guidGenerator.Create().Returns(newId);

        await _WriteSingleAsync(isGrant, permissionName);

        var expectedTenantId = isGrant ? null : "tenant-1";

        // The existing record and its replacement commit together, never as two separate writes.
        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(r =>
                    r.Single().Id == newId
                    && r.Single().IsGranted == isGrant
                    && string.Equals(r.Single().TenantId, expectedTenantId, StringComparison.Ordinal)
                ),
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(r => r.Single() == existingRecord),
                AbortToken
            );
        await _repository.DidNotReceiveWithAnyArgs().DeleteManyAsync(default!, AbortToken);
        await _repository.DidNotReceiveWithAnyArgs().InsertManyAsync(default!, AbortToken);
    }

    [Theory]
    [InlineData("Users.Create", true)]
    [InlineData("Users.Delete", false)]
    public async Task should_skip_when_already_in_target_state(string permissionName, bool isGranted)
    {
        _SeedRows(_Record(permissionName, isGranted));

        await _WriteSingleAsync(isGranted, permissionName);

        await _repository.DidNotReceiveWithAnyArgs().InsertManyAsync(default!, AbortToken);
        await _repository.DidNotReceiveWithAnyArgs().SaveAsync(default!, default!, AbortToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_update_cache_on_single_write(bool isGrant)
    {
        const string permissionName = "Users.Create";

        if (!isGrant)
        {
            _SeedRows(_Record(permissionName, isGranted: true));
        }

        _guidGenerator.Create().Returns(Guid.NewGuid());

        await _WriteSingleAsync(isGrant, permissionName);

        _AssertInsertedStatuses((_CacheKey(permissionName), isGrant));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_refuse_a_padded_current_tenant_before_touching_storage(bool isGrant)
    {
        // SQL Server ignores trailing spaces, so a padded tenant id would share another tenant's rows.
        _currentTenant.Id.Returns("acme ");

        var single = () => _WriteSingleAsync(isGrant, "Users.Create");
        var batch = () => _WriteBatchAsync(isGrant, ["Users.Create", "Users.Delete"]);

        await single.Should().ThrowExactlyAsync<ArgumentException>();
        await batch.Should().ThrowExactlyAsync<ArgumentException>();
        _repository.ReceivedCalls().Should().BeEmpty();
        _cache.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_repair_the_cached_grant_when_a_committed_revoke_is_retried()
    {
        const string name = "Users.Delete";
        var key = _CacheKey(name);
        _SeedRows(_Record(name, true));
        var cached = new PermissionGrantCacheItem(isGranted: true);
        var fail = true;
        _cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), CancellationToken.None)
            .Returns(_ =>
            {
                if (fail)
                {
                    fail = false;
                    throw new IOException("cache unavailable after commit");
                }

                return ValueTask.FromResult<IDictionary<string, CacheValue<PermissionGrantCacheItem>>>(
                    new Dictionary<string, CacheValue<PermissionGrantCacheItem>>(StringComparer.Ordinal)
                    {
                        [key] = new(cached, hasValue: true),
                    }
                );
            });
        _cache
            .TryReplaceIfEqualAsync(
                key,
                Arg.Any<PermissionGrantCacheItem>(),
                Arg.Any<PermissionGrantCacheItem>(),
                Arg.Any<TimeSpan?>(),
                CancellationToken.None
            )
            .Returns(call =>
            {
                cached = call.ArgAt<PermissionGrantCacheItem>(2);
                return true;
            });
        _cache.GetAsync(key, AbortToken).Returns(_ => new CacheValue<PermissionGrantCacheItem>(cached, hasValue: true));

        await _sut.RevokeAsync(name, _ProviderName, _ProviderKey, AbortToken);
        _rows[name].IsGranted.Should().BeFalse();
        cached.IsGranted.Should().BeTrue();

        await _sut.RevokeAsync(name, _ProviderName, _ProviderKey, AbortToken);

        (await _sut.IsGrantedAsync(name, _ProviderName, _ProviderKey, AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Prohibited);
    }

    #endregion GrantAsync & RevokeAsync - Single

    #region GrantAsync & RevokeAsync - Concurrent writers

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_plan_again_and_replace_when_a_concurrent_writer_inserted_the_opposite_state(bool single)
    {
        // given — the first read finds nothing, and another writer's denial lands before this grant does
        const string name = "Users.Create";
        var concurrent = _Record(name, isGranted: false);
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        _repository
            .InsertManyAsync(Arg.Any<IEnumerable<PermissionGrantRecord>>(), AbortToken)
            .Returns(_ =>
            {
                _rows[name] = concurrent;

                return Task.FromException(new InvalidOperationException("duplicate key"));
            });

        // when
        await (single ? _WriteSingleAsync(isGrant: true, name) : _WriteBatchAsync(isGrant: true, [name]));

        // then — the retry replaces the other writer's row, and the last writer wins
        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(static r => r.Single().IsGranted),
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(r => r.Single() == concurrent),
                AbortToken
            );
        _AssertInsertedStatuses((_CacheKey(name), true));
    }

    [Fact]
    public async Task should_accept_a_concurrent_writer_that_stored_the_same_state()
    {
        // given
        const string name = "Users.Create";
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        _repository
            .InsertManyAsync(Arg.Any<IEnumerable<PermissionGrantRecord>>(), AbortToken)
            .Returns(_ =>
            {
                _rows[name] = _Record(name, isGranted: true);

                return Task.FromException(new InvalidOperationException("duplicate key"));
            });

        // when
        await _WriteSingleAsync(isGrant: true, name);

        // then — nothing is left to write
        await _repository.ReceivedWithAnyArgs(1).InsertManyAsync(default!, AbortToken);
        await _repository.DidNotReceiveWithAnyArgs().SaveAsync(default!, default!, AbortToken);
        _AssertInsertedStatuses((_CacheKey(name), true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("23505")]
    public async Task should_rethrow_a_write_failure_when_no_other_writer_changed_the_rows(string? sqlState)
    {
        // given a failure that names no competing writer, which a unique violation on another row does not either
        Exception failure = sqlState is null
            ? new InvalidOperationException("value too long")
            : new FakeDbException(sqlState);
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        _repository
            .InsertManyAsync(Arg.Any<IEnumerable<PermissionGrantRecord>>(), AbortToken)
            .Returns(_ =>
            {
                // The write rolls back, so the row it staged is not there on the next read.
                _rows.Clear();

                return Task.FromException(failure);
            });

        // when
        var act = () => _WriteSingleAsync(isGrant: true, "Users.Create");

        // then
        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
        await _repository.ReceivedWithAnyArgs(1).InsertManyAsync(default!, AbortToken);
        _cache.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_plan_again_after_a_deadlock_whose_winner_has_not_committed_yet()
    {
        // given — the first write is the deadlock victim, and the re-read still shows what it read before
        const string name = "Users.Create";
        var stored = _Record(name, isGranted: false);
        _SeedRows(stored);
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        _repository
            .SaveAsync(
                Arg.Any<IReadOnlyCollection<PermissionGrantRecord>>(),
                Arg.Any<IReadOnlyCollection<PermissionGrantRecord>>(),
                AbortToken
            )
            .Returns(
                _ =>
                {
                    // The victim rolls back, so its own write is not there on the next read.
                    _rows[name] = stored;

                    return Task.FromException(new FakeDbException("40P01"));
                },
                static _ => Task.CompletedTask
            );

        // when
        await _WriteSingleAsync(isGrant: true, name);

        // then
        await _repository.ReceivedWithAnyArgs(2).SaveAsync(default!, default!, AbortToken);
    }

    [Fact]
    public async Task should_surface_the_write_failure_when_the_check_for_another_writer_fails_too()
    {
        // given
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        _repository
            .InsertManyAsync(Arg.Any<IEnumerable<PermissionGrantRecord>>(), AbortToken)
            .Returns(_ =>
            {
                _repository
                    .GetListAsync(Arg.Any<IReadOnlyCollection<string>>(), _ProviderName, _ProviderKey, AbortToken)
                    .Returns(Task.FromException<List<PermissionGrantRecord>>(new TimeoutException("read failed")));

                return Task.FromException(new InvalidOperationException("value too long"));
            });

        // when
        var act = () => _WriteSingleAsync(isGrant: true, "Users.Create");

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("value too long");
    }

    [Fact]
    public async Task should_surface_the_cancellation_when_the_caller_cancels_the_check_for_another_writer()
    {
        // given
        const string name = "Users.Create";
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _repository
            .GetListAsync(Arg.Any<IReadOnlyCollection<string>>(), _ProviderName, _ProviderKey, cancellation.Token)
            .Returns(
                static _ => Task.FromResult(new List<PermissionGrantRecord>()),
                _ =>
                {
                    cancellation.Cancel();

                    return Task.FromCanceled<List<PermissionGrantRecord>>(cancellation.Token);
                }
            );
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        _repository
            .InsertManyAsync(Arg.Any<IEnumerable<PermissionGrantRecord>>(), cancellation.Token)
            .Returns(Task.FromException(new InvalidOperationException("duplicate key")));

        // when
        var act = () => _sut.GrantAsync(name, _ProviderName, _ProviderKey, cancellation.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_give_up_after_three_attempts_when_every_write_collides()
    {
        // given — another writer replaces the row before every attempt lands
        const string name = "Users.Create";
        _SeedRows(_Record(name, isGranted: false));
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        _repository
            .SaveAsync(
                Arg.Any<IReadOnlyCollection<PermissionGrantRecord>>(),
                Arg.Any<IReadOnlyCollection<PermissionGrantRecord>>(),
                AbortToken
            )
            .Returns(_ =>
            {
                _rows[name] = _Record(name, isGranted: false);

                return Task.FromException(new InvalidOperationException("duplicate key"));
            });

        // when
        var act = () => _WriteSingleAsync(isGrant: true, name);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();
        await _repository.ReceivedWithAnyArgs(3).SaveAsync(default!, default!, AbortToken);
    }

    #endregion GrantAsync & RevokeAsync - Concurrent writers

    #region GrantAsync & RevokeAsync - Batch

    [Fact]
    public async Task should_stamp_batch_grant_with_the_current_tenant()
    {
        string[] permissionNames = ["Users.Create", "Users.Update"];
        _currentTenant.Id.Returns("tenant-a");
        _repository
            .GetListAsync(Arg.Any<IReadOnlyCollection<string>>(), _ProviderName, _ProviderKey, AbortToken)
            .Returns([_Record("Users.Update", false)]);
        _guidGenerator.Create().Returns(Guid.NewGuid());

        await _sut.GrantAsync(permissionNames, _ProviderName, _ProviderKey, cancellationToken: AbortToken);

        // Both the replaced denial and the new record carry the current tenant.
        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(static records =>
                    records.Count == 2
                    && records.All(static r => string.Equals(r.TenantId, "tenant-a", StringComparison.Ordinal))
                ),
                Arg.Any<IReadOnlyCollection<PermissionGrantRecord>>(),
                AbortToken
            );
    }

    [Fact]
    public async Task should_batch_grant_multiple_permissions()
    {
        string[] permissionNames = ["Users.Create", "Users.Update"];
        _repository
            .GetListAsync(Arg.Any<IReadOnlyCollection<string>>(), _ProviderName, _ProviderKey, AbortToken)
            .Returns([]);
        _guidGenerator.Create().Returns(Guid.NewGuid());

        await _sut.GrantAsync(permissionNames, _ProviderName, _ProviderKey, AbortToken);

        await _repository
            .Received(1)
            .InsertManyAsync(
                Arg.Is<IEnumerable<PermissionGrantRecord>>(static records => records.Take(3).Count() == 2),
                AbortToken
            );
    }

    [Fact]
    public async Task should_skip_batch_when_all_already_granted()
    {
        string[] permissionNames = ["Users.Create", "Users.Update"];
        _repository
            .GetListAsync(Arg.Any<IReadOnlyCollection<string>>(), _ProviderName, _ProviderKey, AbortToken)
            .Returns([_Record("Users.Create", true), _Record("Users.Update", true)]);

        await _sut.GrantAsync(permissionNames, _ProviderName, _ProviderKey, cancellationToken: AbortToken);

        await _repository.DidNotReceiveWithAnyArgs().InsertManyAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_convert_denials_when_every_name_already_has_a_record()
    {
        string[] permissionNames = ["Users.Create", "Users.Update"];
        _SeedRows(_Record("Users.Create", true), _Record("Users.Update", false));
        _guidGenerator.Create().Returns(Guid.NewGuid());

        await _sut.GrantAsync(permissionNames, _ProviderName, _ProviderKey, cancellationToken: AbortToken);

        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(static records =>
                    records.Count == 1
                    && records.All(static r =>
                        string.Equals(r.Name, "Users.Update", StringComparison.Ordinal) && r.IsGranted
                    )
                ),
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(static r =>
                    r.Count == 1 && r.All(static x => string.Equals(x.Name, "Users.Update", StringComparison.Ordinal))
                ),
                AbortToken
            );
        _AssertInsertedStatuses((_CacheKey("Users.Create"), true), (_CacheKey("Users.Update"), true));
    }

    [Fact]
    public async Task should_grant_mixed_batch_of_absent_denied_and_granted_names()
    {
        string[] permissionNames = ["Users.Create", "Users.Update", "Users.Delete"];
        _SeedRows(_Record("Users.Update", false), _Record("Users.Delete", true));
        _guidGenerator.Create().Returns(Guid.NewGuid());

        await _sut.GrantAsync(permissionNames, _ProviderName, _ProviderKey, cancellationToken: AbortToken);

        // The denial is converted and the missing name is inserted in one write.
        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(static records =>
                    records.Count == 2
                    && records.All(static r => r.IsGranted)
                    && records
                        .Select(static r => r.Name)
                        .Order(StringComparer.Ordinal)
                        .SequenceEqual(new[] { "Users.Create", "Users.Update" })
                ),
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(static r =>
                    r.Count == 1 && r.All(static x => string.Equals(x.Name, "Users.Update", StringComparison.Ordinal))
                ),
                AbortToken
            );
        await _repository.DidNotReceiveWithAnyArgs().InsertManyAsync(default!, AbortToken);
        _AssertInsertedStatuses(
            (_CacheKey("Users.Create"), true),
            (_CacheKey("Users.Update"), true),
            (_CacheKey("Users.Delete"), true)
        );
    }

    [Fact]
    public async Task should_batch_revoke_multiple_permissions()
    {
        string[] permissionNames = ["Users.Create", "Users.Update"];
        _repository
            .GetListAsync(Arg.Any<IReadOnlyCollection<string>>(), _ProviderName, _ProviderKey, AbortToken)
            .Returns([_Record("Users.Create", true), _Record("Users.Update", true)]);
        _guidGenerator.Create().Returns(Guid.NewGuid());

        await _sut.RevokeAsync(permissionNames, _ProviderName, _ProviderKey, AbortToken);

        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(static records =>
                    records.Count == 2 && records.All(static r => !r.IsGranted)
                ),
                Arg.Is<IReadOnlyCollection<PermissionGrantRecord>>(static r =>
                    r.Count == 2 && r.All(static x => x.IsGranted)
                ),
                AbortToken
            );
        await _repository.DidNotReceiveWithAnyArgs().DeleteManyAsync(default!, AbortToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_update_cache_on_batch_write(bool isGrant)
    {
        string[] permissionNames = ["Users.Create", "Users.Update"];
        _guidGenerator.Create().Returns(Guid.NewGuid());
        _currentTenant.Id.Returns("tenant-1");

        await _WriteBatchAsync(isGrant, permissionNames);

        _AssertInsertedStatuses((_CacheKey("Users.Create"), isGrant), (_CacheKey("Users.Update"), isGrant));
    }

    #endregion GrantAsync & RevokeAsync - Batch

    #region GetAllGrantsAsync & Cache refresh resilience

    [Fact]
    public async Task should_return_all_grants_from_repository()
    {
        _repository
            .GetListAsync(_ProviderName, _ProviderKey, AbortToken)
            .Returns([_Record("Users.Create", true), _Record("Users.Delete", false)]);

        var result = await _sut.GetAllGrantsAsync(_ProviderName, _ProviderKey, AbortToken);

        result.Should().HaveCount(2);
        result
            .Should()
            .Contain(static g => string.Equals(g.Name, "Users.Create", StringComparison.Ordinal) && g.IsGranted);
        result
            .Should()
            .Contain(static g => string.Equals(g.Name, "Users.Delete", StringComparison.Ordinal) && !g.IsGranted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_return_success_when_cache_refresh_fails_after_a_batch_write(bool isGranted)
    {
        string[] names = ["Users.Create", "Users.Update"];
        _guidGenerator.Create().Returns(static _ => Guid.NewGuid());
        _FailCacheRefresh();

        await _WriteBatchAsync(isGranted, names);

        _rows.Keys.Should().BeEquivalentTo(names);
        _rows.Values.Should().OnlyContain(row => row.IsGranted == isGranted);
    }

    [Fact]
    public async Task should_return_deleted_names_when_cache_refresh_fails_after_the_delete()
    {
        const string name = "Users.Create";
        var grant = _Record(name, true);
        _SeedRows(grant);
        _repository.GetListAsync(_ProviderName, _ProviderKey, AbortToken).Returns([grant]);
        _FailCacheRefresh();

        var deleted = await _sut.DeleteAsync(_ProviderName, _ProviderKey, AbortToken);

        deleted.Should().Equal(name);
        _rows.Should().BeEmpty();
    }

    #endregion GetAllGrantsAsync & Cache refresh resilience

    #region Surrounding white space

    /// <summary>
    /// SQL Server ignores trailing spaces when comparing keys and PostgreSQL does not, so a padded key part would
    /// address another key's row on one provider only; the store must refuse it before any storage call.
    /// </summary>
    public static readonly TheoryData<string> PaddedKeyCalls =
    [
        "is-granted-name",
        "is-granted-provider-name",
        "is-granted-provider-key",
        "is-granted-leading-provider-key",
        "is-granted-many-names",
        "is-granted-many-provider-key",
        "is-granted-multi-key",
        "get-all-grants",
        "grant-provider-key",
        "grant-many-names",
        "revoke-provider-key",
        "revoke-many-provider-key",
        "refresh-provider-key",
    ];

    [Theory]
    [MemberData(nameof(PaddedKeyCalls))]
    public async Task should_refuse_key_with_surrounding_white_space_before_touching_storage(string call)
    {
        Func<Task> action = call switch
        {
            "is-granted-name" => async () =>
                _ = await _sut.IsGrantedAsync("Users.Create ", _ProviderName, _ProviderKey, AbortToken),
            "is-granted-provider-name" => async () =>
                _ = await _sut.IsGrantedAsync("Users.Create", "Role ", _ProviderKey, AbortToken),
            "is-granted-provider-key" => async () =>
                _ = await _sut.IsGrantedAsync("Users.Create", _ProviderName, "admin ", AbortToken),
            "is-granted-leading-provider-key" => async () =>
                _ = await _sut.IsGrantedAsync("Users.Create", _ProviderName, " admin", AbortToken),
            "is-granted-many-names" => async () =>
                _ = await _sut.IsGrantedAsync(
                    ["Users.Create", "Users.Delete "],
                    _ProviderName,
                    _ProviderKey,
                    AbortToken
                ),
            "is-granted-many-provider-key" => async () =>
                _ = await _sut.IsGrantedAsync(["Users.Create", "Users.Delete"], _ProviderName, "admin ", AbortToken),
            "is-granted-multi-key" => async () =>
                _ = await _sut.IsGrantedAsync(["Users.Create"], _ProviderName, ["admin "], AbortToken),
            "get-all-grants" => async () => _ = await _sut.GetAllGrantsAsync(_ProviderName, "admin ", AbortToken),
            "grant-provider-key" => () => _sut.GrantAsync("Users.Create", _ProviderName, "admin ", AbortToken),
            "grant-many-names" => () =>
                _sut.GrantAsync(["Users.Create", " Users.Delete"], _ProviderName, _ProviderKey, AbortToken),
            "revoke-provider-key" => () => _sut.RevokeAsync("Users.Create", _ProviderName, "admin ", AbortToken),
            "revoke-many-provider-key" => () =>
                _sut.RevokeAsync(["Users.Create", "Users.Delete"], _ProviderName, "admin ", AbortToken),
            "refresh-provider-key" => () => _sut.RefreshAsync(_ProviderName, "admin ", AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
        };

        await action.Should().ThrowExactlyAsync<ArgumentException>().WithMessage("*starts or ends with white space*");
        _repository.ReceivedCalls().Should().BeEmpty();
        _cache.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_key_with_a_nul_or_an_unpaired_surrogate_before_touching_storage()
    {
        // PostgreSQL fails the statement on NUL, and SqlClient sends an unpaired surrogate as U+FFFD, so SQL Server
        // would address one row for keys that differ only in which lone surrogate they carry.
        Func<Task>[] calls =
        [
            async () => _ = await _sut.IsGrantedAsync("Users.Create", _ProviderName, "ad\0min", AbortToken),
            async () =>
                _ = await _sut.IsGrantedAsync("Users.Create" + (char)0xD800, _ProviderName, _ProviderKey, AbortToken),
        ];

        foreach (var call in calls)
        {
            await call.Should()
                .ThrowExactlyAsync<ArgumentException>()
                .WithMessage("*storage providers would disagree*");
        }

        _repository.ReceivedCalls().Should().BeEmpty();
        _cache.ReceivedCalls().Should().BeEmpty();
    }

    #endregion Surrounding white space

    #region Helpers

    private Task _WriteSingleAsync(bool isGrant, string name)
    {
        return isGrant
            ? _sut.GrantAsync(name, _ProviderName, _ProviderKey, AbortToken)
            : _sut.RevokeAsync(name, _ProviderName, _ProviderKey, AbortToken);
    }

    private Task _WriteBatchAsync(bool isGrant, IReadOnlyCollection<string> names)
    {
        return isGrant
            ? _sut.GrantAsync(names, _ProviderName, _ProviderKey, AbortToken)
            : _sut.RevokeAsync(names, _ProviderName, _ProviderKey, AbortToken);
    }

    private void _SeedRows(params PermissionGrantRecord[] records)
    {
        foreach (var record in records)
        {
            _rows[record.Name] = record;
        }
    }

    private void _SetupBatchCache(params (string Key, CacheValue<PermissionGrantCacheItem> Value)[] entries)
    {
        var dict = new Dictionary<string, CacheValue<PermissionGrantCacheItem>>(StringComparer.Ordinal);

        foreach (var (key, value) in entries)
        {
            dict[key] = value;
        }

        _cache.GetAllAsync(Arg.Any<IEnumerable<string>>(), AbortToken).Returns(dict);
    }

    private void _FailCacheRefresh()
    {
        _cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), CancellationToken.None)
            .Returns(
                ValueTask.FromException<IDictionary<string, CacheValue<PermissionGrantCacheItem>>>(
                    new IOException("The committed grants could not be read from the cache.")
                )
            );
    }

    private void _AssertInsertedStatuses(params (string Key, bool? Status)[] expected)
    {
        var dict = new Dictionary<string, bool?>(StringComparer.Ordinal);

        foreach (var (key, status) in expected)
        {
            dict[key] = status;
        }

        _InsertedStatuses().Should().Equal(dict);
    }

    /// <summary>The status each cache key was inserted with, read from the calls the cache received.</summary>
    private Dictionary<string, bool?> _InsertedStatuses()
    {
        return _cache
            .ReceivedCalls()
            .Where(static call =>
                string.Equals(call.GetMethodInfo().Name, nameof(ICache<>.TryInsertAllAsync), StringComparison.Ordinal)
            )
            .SelectMany(static call => (IDictionary<string, PermissionGrantCacheItem>)call.GetArguments()[0]!)
            .ToDictionary(static pair => pair.Key, static pair => pair.Value.IsGranted, StringComparer.Ordinal);
    }

    private static PermissionGrantRecord _Record(
        string name,
        bool isGranted,
        string providerKey = _ProviderKey,
        string? tenantId = null
    )
    {
        return new PermissionGrantRecord(Guid.NewGuid(), name, _ProviderName, providerKey, isGranted, tenantId);
    }

    private static CacheValue<PermissionGrantCacheItem> _Cached(bool? isGranted)
    {
        return new CacheValue<PermissionGrantCacheItem>(new PermissionGrantCacheItem(isGranted), hasValue: true);
    }

    private static string _CacheKey(string name, string providerKey = _ProviderKey)
    {
        return PermissionGrantCacheItem.CalculateCacheKey(name, _ProviderName, providerKey);
    }

    private static PermissionDefinition _CreatePermission(string name, bool isEnabled = true)
    {
        var ctor = typeof(PermissionDefinition).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null,
            [typeof(string), typeof(string), typeof(bool)],
            null
        );

        return (PermissionDefinition)ctor!.Invoke([name, name, isEnabled]);
    }

    #endregion Helpers

    private sealed class FakeDbException(string sqlState) : DbException("write failed")
    {
        public override string SqlState => sqlState;
    }
}
