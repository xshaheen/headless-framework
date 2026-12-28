// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless;
using Headless.Caching;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Seeders;

public sealed class GrantPermissionsSeedHelperTests : TestBase
{
    private const string _Role = PermissionGrantProviderNames.Role;
    private const string _OrdersView = "Orders.View";
    private const string _OrdersEdit = "Orders.Edit";
    private const string _UserOnly = "Profile.Private";

    private readonly FakeTimeProvider _timeProvider = new();
    private readonly InMemoryCache _rootCache;
    private readonly CurrentTenant _currentTenant = new(AsyncLocalCurrentTenantAccessor.Instance);
    private readonly ScopedCache<PermissionGrantCacheItem> _cache;
    private readonly InMemoryGrantRepository _repository;
    private readonly IPermissionDefinitionManager _definitions = Substitute.For<IPermissionDefinitionManager>();
    private readonly PermissionGrantStore _store;
    private readonly ServiceProvider _services;
    private readonly IGrantPermissionsSeedHelper _sut;

    public GrantPermissionsSeedHelperTests()
    {
        _rootCache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        _cache = new ScopedCache<PermissionGrantCacheItem>(
            _rootCache,
            new PermissionGrantCacheScope(_currentTenant).Get
        );
        _repository = new InMemoryGrantRepository(_currentTenant);

        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());

        _definitions
            .GetPermissionsAsync(Arg.Any<CancellationToken>())
            .Returns([
                _CreatePermission(_OrdersView),
                _CreatePermission(_OrdersEdit, _Role),
                _CreatePermission(_UserOnly, PermissionGrantProviderNames.User),
            ]);

        _store = new PermissionGrantStore(
            _definitions,
            _repository,
            guidGenerator,
            _cache,
            _currentTenant,
            Options.Create(new PermissionManagementOptions()),
            NullLogger<PermissionGrantStore>.Instance
        );

        var services = new ServiceCollection();
        services.AddSingleton(_definitions);
        services.AddSingleton<IPermissionGrantRepository>(_repository);
        services.AddSingleton<IPermissionGrantStore>(_store);
        services.AddSingleton(guidGenerator);
        services.AddSingleton<ICurrentTenant>(_currentTenant);
        services.AddTransient<IGrantPermissionsSeedHelper, GrantPermissionsSeedHelper>();
        _services = services.BuildServiceProvider();
        _sut = _services.GetRequiredService<IGrantPermissionsSeedHelper>();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _services.DisposeAsync();
        _rootCache.Dispose();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_seed_ambient_tenant_when_tenant_id_is_null()
    {
        // when
        using (_currentTenant.Change("tenant-a"))
        {
            await _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, AbortToken);

            // then — the ambient tenant's role receives every role-eligible permission
            (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
                .Should()
                .Be(PermissionGrantStatus.Granted);
            (await _store.IsGrantedAsync(_OrdersEdit, _Role, "admin", AbortToken))
                .Should()
                .Be(PermissionGrantStatus.Granted);
        }

        // and the host role receives none
        (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await _store.IsGrantedAsync(_OrdersEdit, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
    }

    [Fact]
    public async Task should_seed_explicit_tenant_and_restore_ambient_tenant()
    {
        // when
        using (_currentTenant.Change("tenant-a"))
        {
            await _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: "tenant-b", AbortToken);

            // then — ambient tenant is restored and remains unseeded
            _currentTenant.Id.Should().Be("tenant-a");
            (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
                .Should()
                .Be(PermissionGrantStatus.Undefined);
        }

        // and only the explicit tenant received the grants
        using (_currentTenant.Change("tenant-b"))
        {
            (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
                .Should()
                .Be(PermissionGrantStatus.Granted);
            (await _store.IsGrantedAsync(_OrdersEdit, _Role, "admin", AbortToken))
                .Should()
                .Be(PermissionGrantStatus.Granted);
        }

        (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
    }

    [Fact]
    public async Task should_seed_host_role_outside_any_tenant()
    {
        // when
        await _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, AbortToken);

        // then
        (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await _store.IsGrantedAsync(_OrdersEdit, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        _repository.Rows.Should().OnlyContain(x => x.TenantId == null);
    }

    [Fact]
    public async Task should_update_cached_undefined_status_when_role_was_checked_before_seeding()
    {
        // given — checking first caches "undefined" for every defined permission
        (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);

        // when
        await _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, AbortToken);

        // then — subsequent check observes the seeded grants instead of the stale cache entry
        (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await _store.IsGrantedAsync(_OrdersEdit, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
    }

    [Fact]
    public async Task should_preserve_stored_denial_and_write_no_rows_on_second_run()
    {
        // given — an explicit denial already stored for Orders.Edit
        await _store.RevokeAsync(_OrdersEdit, _Role, "admin", AbortToken);
        var writesAfterRevoke = _repository.WriteRowCount;

        // when — first seed adds only the missing permission
        await _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, AbortToken);
        var writesAfterFirstSeed = _repository.WriteRowCount;

        // and second seed runs with every record already stored
        await _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, AbortToken);

        // then
        writesAfterFirstSeed.Should().Be(writesAfterRevoke + 1);
        _repository.WriteRowCount.Should().Be(writesAfterFirstSeed);
        (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await _store.IsGrantedAsync(_OrdersEdit, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Prohibited);
    }

    [Fact]
    public async Task should_repair_stale_cached_status_on_second_run_when_every_row_already_exists()
    {
        // given — rows already exist in storage while the cache holds a stale undefined entry
        await _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, AbortToken);
        var cacheKey = PermissionGrantCacheItem.CalculateCacheKey(_OrdersView, _Role, "admin");
        await _cache.UpsertAsync(
            cacheKey,
            new PermissionGrantCacheItem(isGranted: null),
            TimeSpan.FromHours(1),
            AbortToken
        );
        (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        var writesBeforeRepair = _repository.WriteRowCount;

        // when
        await _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, AbortToken);

        // then — no rows are rewritten and the stale cache entry is repaired
        _repository.WriteRowCount.Should().Be(writesBeforeRepair);
        (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
    }

    [Fact]
    public async Task should_skip_permissions_disallowing_role_provider_and_do_nothing_when_no_definitions_exist()
    {
        // when — default definitions include one User-only permission
        await _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, AbortToken);

        // then — the User-only permission is never granted
        _repository.Rows.Select(x => x.Name).Should().BeEquivalentTo(_OrdersView, _OrdersEdit);
        (await _store.IsGrantedAsync(_UserOnly, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);

        // given — no role-eligible definitions at all
        _definitions.GetPermissionsAsync(Arg.Any<CancellationToken>()).Returns([]);
        var readsBefore = _repository.ReadCount;
        var writesBefore = _repository.WriteRowCount;

        // when
        await _sut.GrantAllPermissionsToRoleAsync("other", tenantId: null, AbortToken);

        // then — nothing in the repository or store is called
        _repository.ReadCount.Should().Be(readsBefore);
        _repository.WriteRowCount.Should().Be(writesBefore);
    }

    [Fact]
    public async Task should_succeed_for_both_concurrent_seed_runs_that_read_before_either_saves()
    {
        // given — a barrier that holds the first two repository reads until both runs have read
        var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;

        _repository.OnReadAsync = async () =>
        {
            var count = Interlocked.Increment(ref arrived);

            if (count == 2)
            {
                bothRead.TrySetResult();
            }

            if (count <= 2)
            {
                await bothRead.Task.WaitAsync(AbortToken);
            }
        };

        // when — two hosts seed the same role concurrently
        var first = _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, AbortToken).AsTask();
        var second = _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, AbortToken).AsTask();
        await Task.WhenAll(first, second);

        // then — both succeed with exactly one record per role-eligible permission
        _repository.Rows.Select(x => x.Name).Should().BeEquivalentTo(_OrdersView, _OrdersEdit);
        _repository.Rows.Should().OnlyContain(x => x.IsGranted);
        (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await _store.IsGrantedAsync(_OrdersEdit, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
    }

    [Fact]
    public async Task should_propagate_concurrency_exception_after_exhausting_retry_attempts()
    {
        // given — every versioned save loses a race
        _repository.ForceConcurrencyFailure = true;

        // when
        var act = () => _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, AbortToken).AsTask();

        // then
        await act.Should().ThrowExactlyAsync<DBConcurrencyException>();
        _repository.SaveIfVersionAttempts.Should().Be(3);
    }

    [Fact]
    public async Task should_retry_and_preserve_concurrent_denial_saved_between_read_and_save()
    {
        // given — another writer stores an explicit denial between the helper's read and its versioned save
        var deniedInserted = 0;

        _repository.OnSaveIfVersion = () =>
        {
            if (Interlocked.Exchange(ref deniedInserted, 1) == 0)
            {
                _repository.AddRow(
                    new PermissionGrantRecord(
                        Guid.NewGuid(),
                        _OrdersEdit,
                        _Role,
                        "admin",
                        isGranted: false,
                        tenantId: null
                    )
                );
            }
        };

        // when
        await _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, AbortToken);

        // then — the helper retried, preserved the concurrent denial, and granted every other permission
        _repository.SaveIfVersionAttempts.Should().Be(2);
        _repository.Rows.Should().HaveCount(2);
        _repository
            .Rows.Single(x => string.Equals(x.Name, _OrdersEdit, StringComparison.Ordinal))
            .IsGranted.Should()
            .BeFalse();
        _repository
            .Rows.Single(x => string.Equals(x.Name, _OrdersView, StringComparison.Ordinal))
            .IsGranted.Should()
            .BeTrue();
        (await _store.IsGrantedAsync(_OrdersEdit, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Prohibited);
        (await _store.IsGrantedAsync(_OrdersView, _Role, "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
    }

    [Fact]
    public async Task should_restore_ambient_tenant_when_repository_throws_during_explicit_tenant_seed()
    {
        // given
        _repository.OnReadAsync = () => throw new InvalidOperationException("Storage failed.");

        using (_currentTenant.Change("tenant-a"))
        {
            // when
            var act = () => _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: "tenant-b", AbortToken).AsTask();

            // then
            await act.Should().ThrowExactlyAsync<InvalidOperationException>();
            _currentTenant.Id.Should().Be("tenant-a");
        }
    }

    [Fact]
    public async Task should_not_retry_concurrency_exception_when_cancellation_token_is_cancelled()
    {
        // given — the caller's token is cancelled while the first save fails with a concurrency conflict
        using var cts = new CancellationTokenSource();

        _repository.OnSaveIfVersion = () =>
        {
            cts.Cancel();
            throw new DBConcurrencyException("Simulated concurrent writer.");
        };

        // when
        var act = () => _sut.GrantAllPermissionsToRoleAsync("admin", tenantId: null, cts.Token).AsTask();

        // then — no second attempt is made once cancellation is requested
        await act.Should().ThrowExactlyAsync<DBConcurrencyException>();
        _repository.SaveIfVersionAttempts.Should().Be(1);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task should_refuse_blank_tenant_id_without_calling_repository_or_cache(string tenantId)
    {
        // when
        var act = () => _sut.GrantAllPermissionsToRoleAsync("admin", tenantId, AbortToken).AsTask();

        // then
        await act.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName(nameof(tenantId));
        _repository.ReadCount.Should().Be(0);
        _repository.WriteRowCount.Should().Be(0);
        (await _rootCache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);
        await _definitions.DidNotReceiveWithAnyArgs().GetPermissionsAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    public async Task should_refuse_blank_role_name_even_when_no_permissions_are_defined(
        string roleName,
        bool hasDefinitions
    )
    {
        // given
        if (!hasDefinitions)
        {
            _definitions.GetPermissionsAsync(Arg.Any<CancellationToken>()).Returns([]);
        }

        // when
        var act = () => _sut.GrantAllPermissionsToRoleAsync(roleName, tenantId: null, AbortToken).AsTask();

        // then
        await act.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName(nameof(roleName));
        _repository.ReadCount.Should().Be(0);
        _repository.WriteRowCount.Should().Be(0);
        (await _rootCache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);
        await _definitions.DidNotReceiveWithAnyArgs().GetPermissionsAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_refuse_null_role_name_even_when_no_permissions_are_defined(bool hasDefinitions)
    {
        // given
        if (!hasDefinitions)
        {
            _definitions.GetPermissionsAsync(Arg.Any<CancellationToken>()).Returns([]);
        }

        // when
        var act = () => _sut.GrantAllPermissionsToRoleAsync(null!, tenantId: null, AbortToken).AsTask();

        // then
        await act.Should().ThrowExactlyAsync<ArgumentNullException>().WithParameterName("roleName");
        _repository.ReadCount.Should().Be(0);
        _repository.WriteRowCount.Should().Be(0);
        (await _rootCache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);
        await _definitions.DidNotReceiveWithAnyArgs().GetPermissionsAsync(CancellationToken.None);
    }

    private static PermissionDefinition _CreatePermission(string name, params string[] providers)
    {
        var group = new PermissionGroupDefinition("Orders", "Orders");
        var permission = group.AddChild(Permission.FromRuntimeName(name), name);

        foreach (var provider in providers)
        {
            permission.Providers.Add(provider);
        }

        return permission;
    }

    private sealed class InMemoryGrantRepository(ICurrentTenant currentTenant) : IPermissionGrantRepository
    {
        private readonly Lock _gate = new();
        private readonly List<PermissionGrantRecord> _rows = [];

        public IReadOnlyList<PermissionGrantRecord> Rows
        {
            get
            {
                lock (_gate)
                {
                    return [.. _rows];
                }
            }
        }

        public int ReadCount { get; private set; }

        public int WriteRowCount { get; private set; }

        public int SaveIfVersionAttempts { get; private set; }

        public bool ForceConcurrencyFailure { get; set; }

        public Func<Task>? OnReadAsync { get; set; }

        public Action? OnSaveIfVersion { get; set; }

        public void AddRow(PermissionGrantRecord record)
        {
            lock (_gate)
            {
                _EnsureUnique(record);
                _rows.Add(record);
                WriteRowCount++;
            }
        }

        public Task<PermissionGrantRecord?> FindAsync(
            string name,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        )
        {
            lock (_gate)
            {
                ReadCount++;
                var tenantId = currentTenant.Id;

                return Task.FromResult(
                    _rows.Find(x =>
                        string.Equals(x.TenantId, tenantId, StringComparison.Ordinal)
                        && string.Equals(x.Name, name, StringComparison.Ordinal)
                        && string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && string.Equals(x.ProviderKey, providerKey, StringComparison.Ordinal)
                    )
                );
            }
        }

        public Task<List<PermissionGrantRecord>> GetListAsync(
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        )
        {
            lock (_gate)
            {
                ReadCount++;
                var tenantId = currentTenant.Id;

                return Task.FromResult(
                    _rows
                        .Where(x =>
                            string.Equals(x.TenantId, tenantId, StringComparison.Ordinal)
                            && string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                            && string.Equals(x.ProviderKey, providerKey, StringComparison.Ordinal)
                        )
                        .ToList()
                );
            }
        }

        public async Task<List<PermissionGrantRecord>> GetListAsync(
            IReadOnlyCollection<string> names,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        )
        {
            List<PermissionGrantRecord> result;

            lock (_gate)
            {
                ReadCount++;
                var tenantId = currentTenant.Id;
                var nameSet = names.ToHashSet(StringComparer.Ordinal);
                result =
                [
                    .. _rows.Where(x =>
                        string.Equals(x.TenantId, tenantId, StringComparison.Ordinal)
                        && string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && string.Equals(x.ProviderKey, providerKey, StringComparison.Ordinal)
                        && nameSet.Contains(x.Name)
                    ),
                ];
            }

            if (OnReadAsync is { } hook)
            {
                await hook().ConfigureAwait(false);
            }

            return result;
        }

        public Task<List<PermissionGrantRecord>> GetListAsync(
            IReadOnlyCollection<string> names,
            string providerName,
            IReadOnlyCollection<string> providerKeys,
            CancellationToken cancellationToken = default
        )
        {
            lock (_gate)
            {
                ReadCount++;
                var tenantId = currentTenant.Id;
                var nameSet = names.ToHashSet(StringComparer.Ordinal);
                var keySet = providerKeys.ToHashSet(StringComparer.Ordinal);

                return Task.FromResult(
                    _rows
                        .Where(x =>
                            string.Equals(x.TenantId, tenantId, StringComparison.Ordinal)
                            && string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                            && keySet.Contains(x.ProviderKey)
                            && nameSet.Contains(x.Name)
                        )
                        .ToList()
                );
            }
        }

        public Task InsertAsync(PermissionGrantRecord permissionGrant, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _EnsureUnique(permissionGrant);
                _rows.Add(permissionGrant);
                WriteRowCount++;
            }

            return Task.CompletedTask;
        }

        public Task InsertManyAsync(
            IEnumerable<PermissionGrantRecord> permissionGrants,
            CancellationToken cancellationToken = default
        )
        {
            lock (_gate)
            {
                var batch = permissionGrants.ToList();

                foreach (var record in batch)
                {
                    _EnsureUnique(record);
                }

                _rows.AddRange(batch);
                WriteRowCount += batch.Count;
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync(PermissionGrantRecord permissionGrant, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_rows.RemoveAll(x => x.Id == permissionGrant.Id) > 0)
                {
                    WriteRowCount++;
                }
            }

            return Task.CompletedTask;
        }

        public Task DeleteManyAsync(
            IReadOnlyCollection<PermissionGrantRecord> permissionGrants,
            CancellationToken cancellationToken = default
        )
        {
            lock (_gate)
            {
                var ids = permissionGrants.Select(x => x.Id).ToHashSet();
                WriteRowCount += _rows.RemoveAll(x => ids.Contains(x.Id));
            }

            return Task.CompletedTask;
        }

        public Task SaveAsync(
            IReadOnlyCollection<PermissionGrantRecord> inserted,
            IReadOnlyCollection<PermissionGrantRecord> deleted,
            CancellationToken cancellationToken = default
        )
        {
            lock (_gate)
            {
                var deleteIds = deleted.Select(x => x.Id).ToHashSet();
                WriteRowCount += _rows.RemoveAll(x => deleteIds.Contains(x.Id));

                foreach (var record in inserted)
                {
                    _EnsureUnique(record);
                    _rows.Add(record);
                }

                WriteRowCount += inserted.Count;
            }

            return Task.CompletedTask;
        }

        public Task<string> SaveIfVersionAsync(
            IReadOnlyCollection<string> names,
            string providerName,
            string providerKey,
            string expectedVersion,
            IReadOnlyCollection<PermissionGrantRecord> inserted,
            IReadOnlyCollection<PermissionGrantRecord> deleted,
            CancellationToken cancellationToken = default
        )
        {
            Action? saveHook;

            lock (_gate)
            {
                SaveIfVersionAttempts++;
                saveHook = OnSaveIfVersion;
            }

            saveHook?.Invoke();

            lock (_gate)
            {
                if (ForceConcurrencyFailure)
                {
                    throw new DBConcurrencyException("Simulated concurrent writer.");
                }

                var tenantId = currentTenant.Id;
                var nameSet = names.ToHashSet(StringComparer.Ordinal);
                var current = _rows
                    .Where(x =>
                        string.Equals(x.TenantId, tenantId, StringComparison.Ordinal)
                        && string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && string.Equals(x.ProviderKey, providerKey, StringComparison.Ordinal)
                        && nameSet.Contains(x.Name)
                    )
                    .ToList();

                var actualVersion = PermissionGrantVersion.Compute(providerName, providerKey, tenantId, names, current);

                if (!string.Equals(actualVersion, expectedVersion, StringComparison.Ordinal))
                {
                    throw new DBConcurrencyException("The permission grants changed after the version was read.");
                }

                if (deleted.Count > 0)
                {
                    var deleteIds = deleted.Select(x => x.Id).ToHashSet();
                    WriteRowCount += _rows.RemoveAll(x => deleteIds.Contains(x.Id));
                }

                if (inserted.Count > 0)
                {
                    foreach (var record in inserted)
                    {
                        _EnsureUnique(record);
                        _rows.Add(record);
                    }

                    WriteRowCount += inserted.Count;
                }

                var updated = _rows
                    .Where(x =>
                        string.Equals(x.TenantId, tenantId, StringComparison.Ordinal)
                        && string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && string.Equals(x.ProviderKey, providerKey, StringComparison.Ordinal)
                        && nameSet.Contains(x.Name)
                    )
                    .ToList();

                return Task.FromResult(
                    PermissionGrantVersion.Compute(providerName, providerKey, tenantId, names, updated)
                );
            }
        }

        public Task<string> SaveIfVersionEnlistedAsync(
            Headless.UnitOfWork.IUnitOfWork unitOfWork,
            IReadOnlyCollection<string> names,
            string providerName,
            string providerKey,
            string expectedVersion,
            IReadOnlyCollection<PermissionGrantRecord> inserted,
            IReadOnlyCollection<PermissionGrantRecord> deleted,
            CancellationToken cancellationToken
        )
        {
            throw new NotSupportedException();
        }

        private void _EnsureUnique(PermissionGrantRecord record)
        {
            var exists = _rows.Exists(x =>
                string.Equals(x.TenantId, record.TenantId, StringComparison.Ordinal)
                && string.Equals(x.Name, record.Name, StringComparison.Ordinal)
                && string.Equals(x.ProviderName, record.ProviderName, StringComparison.Ordinal)
                && string.Equals(x.ProviderKey, record.ProviderKey, StringComparison.Ordinal)
            );

            if (exists)
            {
                throw new InvalidOperationException($"Duplicate grant for ({record.TenantId}, {record.Name}).");
            }
        }
    }
}
