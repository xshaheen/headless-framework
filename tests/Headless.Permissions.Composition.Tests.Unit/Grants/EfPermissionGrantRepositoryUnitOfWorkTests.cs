// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless;
using Headless.Caching;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Grants;

/// <summary>
/// The EF grant repository's enlisted members on a real SQLite unit: they read the unit's own uncommitted rows, roll
/// back with it, and write the grant cache only after it commits.
/// </summary>
public sealed class EfPermissionGrantRepositoryUnitOfWorkTests
    : EntityFrameworkVersionedRepositoryConformanceTests<
        EfPermissionGrantRepositoryUnitOfWorkTests.GrantsDbContext,
        PermissionGrantRecord
    >
{
    private readonly ICache<PermissionGrantCacheItem> _cache = Substitute.For<ICache<PermissionGrantCacheItem>>();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

    private IPermissionGrantRepository Repository => Services.GetRequiredService<IPermissionGrantRepository>();

    protected override void ConfigureStorage(IServiceCollection services)
    {
        _cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, CacheValue<PermissionGrantCacheItem>>(StringComparer.Ordinal));
        _cache
            .TryInsertAllAsync(
                Arg.Any<IDictionary<string, PermissionGrantCacheItem>>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => call.ArgAt<IDictionary<string, PermissionGrantCacheItem>>(0).Count);

        services.AddSingleton<TimeProvider>(_clock);
        services.AddHeadlessPermissions(setup => setup.UseEntityFramework<GrantsDbContext>());
        services.AddSingleton(_cache);
    }

    protected override GrantsDbContext CreateContext(DbContextOptions<GrantsDbContext> options) => new(options);

    protected override PermissionGrantRecord CreateRecord(string name) => _Grant(name);

    protected override Task InsertEnlistedAsync(IUnitOfWork unit, IReadOnlyCollection<PermissionGrantRecord> records)
    {
        return Repository.InsertManyEnlistedAsync(unit, records, AbortToken);
    }

    protected override Task<List<PermissionGrantRecord>> GetListEnlistedAsync(
        IUnitOfWork unit,
        IReadOnlyCollection<string>? names
    )
    {
        return names is null
            ? Repository.GetListEnlistedAsync(unit, "Role", "admin", AbortToken)
            : Repository.GetListEnlistedAsync(unit, names, "Role", "admin", AbortToken);
    }

    protected override Task<List<PermissionGrantRecord>> GetListAsync(IReadOnlyCollection<string>? names = null)
    {
        return names is null
            ? Repository.GetListAsync("Role", "admin", AbortToken)
            : Repository.GetListAsync(names, "Role", "admin", AbortToken);
    }

    protected override string ComputeVersion(
        IReadOnlyCollection<string> names,
        IReadOnlyCollection<PermissionGrantRecord> records
    )
    {
        return PermissionGrantVersion.Compute("Role", "admin", tenantId: null, names, records);
    }

    protected override Task<string> SaveIfVersionAsync(
        IReadOnlyCollection<string> names,
        string expectedVersion,
        IReadOnlyCollection<PermissionGrantRecord> inserted,
        IReadOnlyCollection<PermissionGrantRecord> deleted
    )
    {
        return Repository.SaveIfVersionAsync(names, "Role", "admin", expectedVersion, inserted, deleted, AbortToken);
    }

    protected override void FailCacheWrites(Exception exception)
    {
        _cache
            .When(x =>
                x.TryInsertAllAsync(
                    Arg.Any<IDictionary<string, PermissionGrantCacheItem>>(),
                    Arg.Any<TimeSpan?>(),
                    Arg.Any<CancellationToken>()
                )
            )
            .Do(_ => throw exception);
    }

    protected override void AssertCacheUntouched() => _cache.ReceivedCalls().Should().BeEmpty();

    [Fact]
    public async Task should_commit_inserts_and_deletes_and_write_the_cache_after_each_commit()
    {
        // given
        await using var owner = await CreateOwnerAsync();
        var grant = _Grant("Users.Create");
        var key = PermissionGrantCacheItem.CalculateCacheKey("Users.Create", "Role", "admin");
        var written = _RecordCacheWrites(key);

        // when a unit inserts
        await Factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                await Repository.InsertManyEnlistedAsync(unit, [grant], AbortToken);
                _cache.ReceivedCalls().Should().BeEmpty();
            },
            AbortToken
        );

        var afterInsert = await Repository.GetListAsync("Role", "admin", AbortToken);

        // and a second unit deletes
        await Factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                await Repository.DeleteManyEnlistedAsync(unit, [grant], AbortToken);
            },
            AbortToken
        );

        // then each commit stores the committed status (undefined for the delete) instead of removing the entry
        afterInsert.Should().ContainSingle();
        (await Repository.GetListAsync("Role", "admin", AbortToken)).Should().BeEmpty();
        written.Should().Equal(true, null);
        await _cache.DidNotReceive().RemoveAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_refresh_the_replacement_grant_once_after_a_store_write_commits()
    {
        const string name = "Users.Create";
        const string provider = PermissionGrantProviderNames.Role;
        const string role = "admin";
        await using var owner = await CreateOwnerAsync();
        await Repository.InsertAsync(_Grant(name), AbortToken);
        _cache.ClearReceivedCalls();
        var written = _RecordCacheWrites(PermissionGrantCacheItem.CalculateCacheKey(name, provider, role));
        var store = _Store();
        await Factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                await store.RevokeEnlistedAsync(unit, [name], provider, role, AbortToken);
                written.Should().BeEmpty();
            },
            AbortToken
        );

        written.Should().Equal(false);
    }

    [Fact]
    public async Task should_keep_a_later_store_revoke_when_the_enlisted_repository_refreshes_after_it()
    {
        const string name = "Users.Create";
        const string provider = PermissionGrantProviderNames.Role;
        const string role = "admin";
        var key = PermissionGrantCacheItem.CalculateCacheKey(name, provider, role);
        var written = _RecordCacheWrites(key);
        // Record unconditional writes too, so an older grant would appear after the committed denial.
        _cache
            .When(cache =>
                cache.UpsertAllAsync(
                    Arg.Any<IDictionary<string, PermissionGrantCacheItem>>(),
                    Arg.Any<TimeSpan?>(),
                    Arg.Any<CancellationToken>()
                )
            )
            .Do(call => written.Add(call.Arg<IDictionary<string, PermissionGrantCacheItem>>()[key].IsGranted));
        var store = _Store();
        await using var owner = await CreateOwnerAsync();
        await Factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                // This callback runs after the insert committed and before the earlier write refreshes its cache.
                unit.OnCompleted(() => new ValueTask(store.RevokeAsync(name, provider, role, AbortToken)));
                await Repository.InsertManyEnlistedAsync(unit, [_Grant(name)], AbortToken);
            },
            AbortToken
        );

        var rows = await Repository.GetListAsync([name], provider, role, AbortToken);
        rows.Should().ContainSingle().Which.IsGranted.Should().BeFalse();
        written.Should().NotBeEmpty().And.OnlyContain(status => status == false);
    }

    [Fact]
    public async Task should_write_the_stored_status_to_the_cache_on_a_direct_write()
    {
        // given
        await using var owner = await CreateOwnerAsync();
        var grant = _Grant("Users.Create");
        var prohibited = new PermissionGrantRecord(Guid.NewGuid(), "Users.Delete", "Role", "admin", isGranted: false);
        var grantKey = PermissionGrantCacheItem.CalculateCacheKey("Users.Create", "Role", "admin");
        var prohibitedKey = PermissionGrantCacheItem.CalculateCacheKey("Users.Delete", "Role", "admin");
        var grantWrites = _RecordCacheWrites(grantKey);
        var prohibitedWrites = _RecordCacheWrites(prohibitedKey);

        // when the rows are inserted one by one and in a batch, then deleted, outside a unit
        await Repository.InsertAsync(grant, AbortToken);
        await Repository.InsertManyAsync([prohibited], AbortToken);
        await Repository.DeleteManyAsync([grant, prohibited], AbortToken);

        // then each write stores what it wrote (a delete stores an undefined status) instead of removing the entry
        grantWrites.Should().Equal(true, null);
        prohibitedWrites.Should().Equal(false, null);
        await _cache.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _cache.DidNotReceive().RemoveAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_write_the_replacement_status_to_the_cache_when_a_save_flips_a_grant()
    {
        // given
        await using var owner = await CreateOwnerAsync();
        var grant = _Grant("Users.Create");
        var denial = new PermissionGrantRecord(Guid.NewGuid(), "Users.Create", "Role", "admin", isGranted: false);
        var key = PermissionGrantCacheItem.CalculateCacheKey("Users.Create", "Role", "admin");
        await Repository.InsertAsync(grant, AbortToken);
        var written = _RecordCacheWrites(key);

        // when the grant is replaced by a denial in one save
        await Repository.SaveAsync([denial], [grant], AbortToken);

        // then the entry holds the denial; it is not removed, so a reader that loaded the grant cannot fill it back
        written.Should().Equal(false);
        await _cache.DidNotReceive().RemoveAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_save_a_versioned_group_only_while_it_keeps_its_version()
    {
        // given a stored grant and the version of its group
        await using var owner = await CreateOwnerAsync();
        var granted = _Grant("Users.Create");
        await Repository.InsertAsync(granted, AbortToken);
        string[] names = ["Users.Create", "Users.Delete"];
        var version = PermissionGrantVersion.Compute(
            "Role",
            "admin",
            tenantId: null,
            names,
            await Repository.GetListAsync(names, "Role", "admin", AbortToken)
        );
        var prohibited = new PermissionGrantRecord(Guid.NewGuid(), "Users.Create", "Role", "admin", isGranted: false);

        // when one save turns the grant into a prohibition, and a second presents the same, now stale, version
        await Repository.SaveIfVersionAsync(names, "Role", "admin", version, [prohibited], [granted], AbortToken);
        var replay = () =>
            Repository.SaveIfVersionAsync(names, "Role", "admin", version, [_Grant("Users.Delete")], [], AbortToken);

        // then the first commits, and the second fails and writes nothing
        await replay.Should().ThrowExactlyAsync<DBConcurrencyException>();
        var current = await Repository.GetListAsync(names, "Role", "admin", AbortToken);
        current.Should().ContainSingle().Which.IsGranted.Should().BeFalse();
    }

    [Fact]
    public async Task should_drop_the_entry_when_the_cache_refresh_after_a_direct_write_fails()
    {
        // given a cache that rejects every write
        await using var owner = await CreateOwnerAsync();
        var key = PermissionGrantCacheItem.CalculateCacheKey("Users.Create", "Role", "admin");
        FailCacheWrites(new InvalidOperationException("cache down"));

        // when
        var act = () => Repository.InsertAsync(_Grant("Users.Create"), AbortToken);

        // then the write succeeds and its stale entry goes, so the next check loads the stored row
        await act.Should().NotThrowAsync();
        await _cache
            .Received(1)
            .RemoveAllAsync(
                Arg.Is<IEnumerable<string>>(keys => keys.SequenceEqual(new[] { key })),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_drop_the_entry_when_the_cache_refresh_after_a_versioned_save_fails()
    {
        // given a cache that rejects every write
        await using var owner = await CreateOwnerAsync();
        string[] names = ["Users.Create"];
        var key = PermissionGrantCacheItem.CalculateCacheKey("Users.Create", "Role", "admin");
        FailCacheWrites(new InvalidOperationException("cache down"));

        // when
        await Repository.SaveIfVersionAsync(
            names,
            "Role",
            "admin",
            PermissionGrantVersion.Compute("Role", "admin", tenantId: null, names, []),
            [_Grant("Users.Create")],
            [],
            AbortToken
        );

        // then
        await _cache
            .Received(1)
            .RemoveAllAsync(
                Arg.Is<IEnumerable<string>>(keys => keys.SequenceEqual(new[] { key })),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_commit_an_enlisted_versioned_save_and_write_the_cache_only_after_commit()
    {
        // given one stored name and more absent ones than one insert statement holds
        await using var owner = await CreateOwnerAsync();
        await Repository.InsertAsync(_Grant("Users.Create"), AbortToken);
        _cache.ClearReceivedCalls();
        HashSet<string> names = ["Users.Create", .. Enumerable.Range(0, 150).Select(i => $"App.Absent{i}")];
        var version = await _VersionAsync(names);
        var values = names.ToDictionary(name => name, _ => (bool?)null, StringComparer.Ordinal);
        values["App.Absent0"] = true;
        string saved = default!;

        // when
        await Factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                saved = await _Store().SetVersionedEnlistedAsync(unit, values, "Role", "admin", version, AbortToken);
                _cache.ReceivedCalls().Should().BeEmpty();
            },
            AbortToken
        );

        // then only the requested change is stored, and the rows that held the absent names are gone
        (await Repository.GetListAsync("Role", "admin", AbortToken))
            .Select(x => (x.Name, x.IsGranted))
            .Should()
            .Equal(("App.Absent0", true));
        saved.Should().Be(await _VersionAsync(names)).And.NotBe(version);
        _cache.ReceivedCalls().Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_let_one_of_two_enlisted_saves_from_the_same_version_succeed(bool staleSnapshot)
    {
        // given two owners of one empty group, on two connections
        await using var owner = await CreateOwnerAsync();
        await owner.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL", AbortToken);
        HashSet<string> names = ["Users.Create", "Users.Delete"];
        var version = await _VersionAsync(names);
        // The driver retries a busy database until the command timeout, even when only a new snapshot could succeed.
        await using var otherConnection = new SqliteConnection(
            $"{owner.Database.GetConnectionString()};Default Timeout={(staleSnapshot ? 1 : 30)}"
        );
        await otherConnection.OpenAsync(AbortToken);
        await using var other = CreateContext(
            new DbContextOptionsBuilder<GrantsDbContext>().UseSqlite(otherConnection).Options
        );
        var first = await Factory.BeginAsync(owner, AbortToken);
        await using var firstLease = first;

        // when a deferred transaction read before the first commit, or an immediate one waits for it to begin
        if (staleSnapshot)
        {
            await using var deferred = otherConnection.BeginTransaction(deferred: true);
            await other.Database.UseTransactionAsync(deferred, AbortToken);
            await using var second = Factory.Enlist(other, other.Database.CurrentTransaction!);
            (await Repository.GetListEnlistedAsync(second, "Role", "admin", AbortToken)).Should().BeEmpty();
            await _SaveAsync(first, version, ("Users.Create", true), ("Users.Delete", null));
            await first.CompleteAsync(AbortToken);
            await _ShouldConflictAsync(_SaveAsync(second, version, ("Users.Create", null), ("Users.Delete", false)));
            await second.RollbackAsync();
        }
        else
        {
            await _SaveAsync(first, version, ("Users.Create", true), ("Users.Delete", null));
            var losing = Task.Run(
                async () =>
                {
                    await using var second = await Factory.BeginAsync(other, AbortToken);

                    return await _SaveAsync(second, version, ("Users.Create", null), ("Users.Delete", false));
                },
                AbortToken
            );
            await first.CompleteAsync(AbortToken);
            await _ShouldConflictAsync(losing);
        }

        // then
        (await Repository.GetListAsync("Role", "admin", AbortToken))
            .Should()
            .ContainSingle()
            .Which.IsGranted.Should()
            .BeTrue();

        static async Task _ShouldConflictAsync(Task<string> save)
        {
            var act = () => save;
            await act.Should().ThrowExactlyAsync<DBConcurrencyException>();
        }
    }

    [Fact]
    public async Task should_delete_idempotently_when_rows_are_already_gone_and_report_only_stored_deletes_to_interceptor()
    {
        // given three stored grants
        await using var owner = await CreateOwnerAsync();
        var first = _Grant("Users.Create");
        var second = _Grant("Users.Edit");
        var third = _Grant("Users.Delete");
        await Repository.InsertManyAsync([first, second, third], AbortToken);

        // when deleting the first row twice, then deleting a batch where the first is already gone
        ClearObservedDeletedEntities();
        await Repository.DeleteManyAsync([first], AbortToken);
        await Repository.DeleteManyAsync([first], AbortToken);
        await Repository.DeleteManyAsync([first, second], AbortToken);

        // and deleting a batch in an enlisted unit where one row is already gone and one remains
        await using (var unit = await Factory.BeginAsync(owner, AbortToken))
        {
            await Repository.DeleteManyEnlistedAsync(unit, [second, third], AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

        // then every row is gone and the SaveChangesInterceptor observed each real delete exactly once
        (await Repository.GetListAsync("Role", "admin", AbortToken)).Should().BeEmpty();
        ObservedDeletedEntities
            .OfType<PermissionGrantRecord>()
            .Select(static x => x.Id)
            .Should()
            .Equal(first.Id, second.Id, third.Id);
    }

    [Fact]
    public async Task should_delete_more_than_one_chunk_of_grants_when_some_rows_are_already_gone()
    {
        // given 600 grants (exceeds one 500-id delete chunk) with one already deleted
        await using var owner = await CreateOwnerAsync();
        var grants = Enumerable.Range(0, 600).Select(i => _Grant($"Perm.{i}")).ToList();
        await Repository.InsertManyAsync(grants, AbortToken);
        await Repository.DeleteManyAsync([grants[0]], AbortToken);
        ClearObservedDeletedEntities();

        // when deleting the full stale list
        await Repository.DeleteManyAsync(grants, AbortToken);

        // then all remaining 599 rows are removed and observed as Deleted
        (await Repository.GetListAsync("Role", "admin", AbortToken)).Should().BeEmpty();
        ObservedDeletedEntities.OfType<PermissionGrantRecord>().Should().HaveCount(599);
    }

    [Fact]
    public async Task should_refuse_non_portable_keys_and_tenant_id_before_running_sql()
    {
        // given
        await using var owner = await CreateOwnerAsync();
        var currentTenant = Services.GetRequiredService<ICurrentTenant>();
        var stored = _Grant("Users.Create");
        await Repository.InsertAsync(stored, AbortToken);

        await using var unit = await Factory.BeginAsync(owner, AbortToken);
        var validBatch = _Grant("Users.Delete");
        var paddedRecord = new PermissionGrantRecord(Guid.NewGuid(), "Users.Edit", "Role", "admin ", isGranted: true);

        // when / then: read members refuse padded keys with matching parameter names
        await FluentActions
            .Awaiting(() => Repository.FindAsync("Users.Create", "Role ", "admin", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerName");
        await FluentActions
            .Awaiting(() => Repository.FindAsync("Users.Create", "Role", "admin ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.GetListAsync("Role", "admin ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.GetListAsync(["Users.Create"], "Role", "admin ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.GetListAsync(["Users.Create"], "Role", ["admin "], AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKeys");
        await FluentActions
            .Awaiting(() =>
                Repository.GetListAsync(["Users.Create"], "Role", (IReadOnlyCollection<string>)null!, AbortToken)
            )
            .Should()
            .ThrowExactlyAsync<ArgumentNullException>()
            .WithParameterName("providerKeys");
        await FluentActions
            .Awaiting(() => Repository.GetListEnlistedAsync(unit, "Role", "admin ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.GetListEnlistedAsync(unit, ["Users.Create"], "Role", "admin ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.InsertManyEnlistedAsync(unit, [validBatch, paddedRecord], AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>();
        await FluentActions
            .Awaiting(() => Repository.SaveIfVersionAsync(["Users.Create"], "Role", "admin ", "v1", [], [], AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() =>
                Repository.SaveIfVersionEnlistedAsync(
                    unit,
                    ["Users.Create"],
                    "Role",
                    "admin ",
                    "v1",
                    [],
                    [],
                    AbortToken
                )
            )
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");

        using (currentTenant.Change("tenant-a "))
        {
            await FluentActions
                .Awaiting(() => Repository.FindAsync("Users.Create", "Role", "admin", AbortToken))
                .Should()
                .ThrowExactlyAsync<ArgumentException>()
                .WithParameterName("tenantId");
            await FluentActions
                .Awaiting(() => Repository.GetListAsync("Role", ["admin"], AbortToken))
                .Should()
                .ThrowExactlyAsync<ArgumentException>()
                .WithParameterName("tenantId");
            await FluentActions
                .Awaiting(() => Repository.GetListByProviderKeyPrefixAsync("Role", "adm", AbortToken))
                .Should()
                .ThrowExactlyAsync<ArgumentException>()
                .WithParameterName("tenantId");
            await FluentActions
                .Awaiting(() => Repository.DeleteManyEnlistedAsync(unit, [stored], AbortToken))
                .Should()
                .ThrowExactlyAsync<ArgumentException>()
                .WithParameterName("tenantId");
        }

        await unit.CompleteAsync(AbortToken);
        (await Repository.GetListAsync("Role", "admin", AbortToken))
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(stored.Id);
    }

    [Fact]
    public async Task should_validate_unit_and_keep_observed_unit_retryable_on_empty_enlisted_batches()
    {
        // given a completed unit and an observed unit
        await using var owner = await CreateOwnerAsync();
        var otherTenantRecord = new PermissionGrantRecord(
            Guid.NewGuid(),
            "Users.Create",
            "Role",
            "admin",
            isGranted: true,
            tenantId: "other-tenant"
        );

        await using var completedUnit = await Factory.BeginAsync(owner, AbortToken);
        await completedUnit.CompleteAsync(AbortToken);

        // when / then: completed unit is refused even on empty or non-owned batches
        await ((Func<Task>)(() => Repository.DeleteManyEnlistedAsync(completedUnit, [], AbortToken)))
            .Should()
            .ThrowAsync<InvalidOperationException>();
        await ((Func<Task>)(() => Repository.DeleteManyEnlistedAsync(completedUnit, [otherTenantRecord], AbortToken)))
            .Should()
            .ThrowAsync<InvalidOperationException>();
        await ((Func<Task>)(() => Repository.InsertManyEnlistedAsync(completedUnit, [], AbortToken)))
            .Should()
            .ThrowAsync<InvalidOperationException>();

        // and an observed unit stays retryable when empty batches write nothing
        await using var transaction = await owner.Database.BeginTransactionAsync(AbortToken);
        await using var observedUnit = Factory.Enlist(owner, transaction);

        await Repository.InsertManyEnlistedAsync(observedUnit, [], AbortToken);
        await Repository.DeleteManyEnlistedAsync(observedUnit, [], AbortToken);
        await Repository.DeleteManyEnlistedAsync(observedUnit, [otherTenantRecord], AbortToken);

        observedUnit.IsRetryPrevented.Should().BeFalse();

        // and RelationalPermissionGrantRepository keeps observed units retryable on empty batches too
        var dialect = Substitute.For<Headless.Sql.ISqlDialect>();
        dialect.ConnectionType.Returns(typeof(SqliteConnection));
        dialect.TransactionType.Returns(typeof(SqliteTransaction));
        dialect
            .CreateConnection(Arg.Any<string>())
            .Returns(_ => new SqliteConnection(owner.Database.GetConnectionString()));
        dialect.Quote(Arg.Any<string>()).Returns(call => call.Arg<string>());
        dialect.InList(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Headless.Sql.SqlColumnType>()).Returns("1 = 1");

        var storageOptions = new PermissionsStorageOptions();
        var relationalOptions = new TestRelationalPermissionsOptions
        {
            ConnectionString = owner.Database.GetConnectionString()!,
        };
        var tables = new RelationalPermissionsTables(dialect, storageOptions);
        var relational = new RelationalPermissionGrantRepository(
            tables,
            relationalOptions,
            Services,
            TimeProvider.System
        );

        await relational.InsertManyEnlistedAsync(observedUnit, [], AbortToken);
        await relational.DeleteManyEnlistedAsync(observedUnit, [], AbortToken);
        await relational.DeleteManyEnlistedAsync(observedUnit, [otherTenantRecord], AbortToken);

        observedUnit.IsRetryPrevented.Should().BeFalse();

        await transaction.CommitAsync(AbortToken);
        await observedUnit.CompleteAsync(AbortToken);
    }

    private Task<string> _SaveAsync(IUnitOfWork unit, string version, params (string Name, bool? Value)[] values)
    {
        return _Store()
            .SetVersionedEnlistedAsync(
                unit,
                values.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal),
                "Role",
                "admin",
                version,
                AbortToken
            );
    }

    private async Task<string> _VersionAsync(HashSet<string> names)
    {
        return PermissionGrantVersion.Compute(
            "Role",
            "admin",
            tenantId: null,
            names,
            await Repository.GetListAsync(names, "Role", "admin", AbortToken)
        );
    }

    [Fact]
    public async Task should_stamp_created_at_on_plain_db_context_inserts()
    {
        // given
        await using var _ = await CreateOwnerAsync();
        var t0 = _clock.GetUtcNow();
        var grant = new PermissionGrantRecord(Guid.NewGuid(), "Orders.Edit", "Role", "admin", isGranted: true);

        // when
        await Repository.InsertAsync(grant, AbortToken);
        var stored = await Repository.FindAsync("Orders.Edit", "Role", "admin", AbortToken);

        // then
        stored.Should().NotBeNull();
        stored!.CreatedAt.Should().Be(t0);
    }

    [Theory]
    [InlineData("Orders.Edit ")]
    [InlineData("Orders\0Edit")]
    public async Task should_reject_non_portable_permission_name_across_reads_and_writes(string invalidName)
    {
        // given
        var badGrant = new PermissionGrantRecord(Guid.NewGuid(), invalidName, "Role", "admin", isGranted: true);

        Func<Task>[] calls =
        [
            async () => _ = await Repository.FindAsync(invalidName, "Role", "admin", AbortToken),
            async () => _ = await Repository.GetListAsync([invalidName], "Role", "admin", AbortToken),
            async () => _ = await Repository.GetListAsync([invalidName], "Role", ["admin"], AbortToken),
            () => Repository.InsertAsync(badGrant, AbortToken),
            async () =>
                _ = await Repository.SaveIfVersionAsync([invalidName], "Role", "admin", "v1", [], [], AbortToken),
        ];

        // when / then
        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<ArgumentException>();
        }
    }

    private PermissionGrantStore _Store()
    {
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());

        return new PermissionGrantStore(
            Substitute.For<IPermissionDefinitionManager>(),
            Repository,
            guidGenerator,
            _cache,
            Services.GetRequiredService<ICurrentTenant>(),
            Options.Create(new PermissionManagementOptions()),
            NullLogger<PermissionGrantStore>.Instance
        );
    }

    private static PermissionGrantRecord _Grant(string name)
    {
        return new PermissionGrantRecord(Guid.NewGuid(), name, "Role", "admin", isGranted: true);
    }

    /// <summary>Collects the status each cache write stores under <paramref name="key"/>, in call order.</summary>
    private List<bool?> _RecordCacheWrites(string key)
    {
        var written = new List<bool?>();
        _cache
            .When(x =>
                x.TryInsertAllAsync(
                    Arg.Any<IDictionary<string, PermissionGrantCacheItem>>(),
                    Arg.Any<TimeSpan?>(),
                    Arg.Any<CancellationToken>()
                )
            )
            .Do(call =>
            {
                if (call.ArgAt<IDictionary<string, PermissionGrantCacheItem>>(0).TryGetValue(key, out var item))
                {
                    written.Add(item.IsGranted);
                }
            });

        return written;
    }

    private sealed class TestRelationalPermissionsOptions : RelationalPermissionsOptions;

    public sealed class GrantsDbContext(DbContextOptions<GrantsDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessPermissions(new PermissionsStorageOptions(), StorageNamingStyle.PascalCase);
        }
    }
}
