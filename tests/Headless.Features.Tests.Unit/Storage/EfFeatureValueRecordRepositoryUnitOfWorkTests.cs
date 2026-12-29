// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless;
using Headless.Caching;
using Headless.Features;
using Headless.Hosting;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Storage;

/// <summary>
/// The EF feature value repository's enlisted members on a real SQLite unit: they read the unit's own uncommitted rows, roll
/// back with it, and clear the value cache only after it commits.
/// </summary>
public sealed class EfFeatureValueRecordRepositoryUnitOfWorkTests
    : EntityFrameworkVersionedRepositoryConformanceTests<
        EfFeatureValueRecordRepositoryUnitOfWorkTests.FeaturesDbContext,
        FeatureValueRecord
    >
{
    private readonly ICache _cache = Substitute.For<ICache>();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

    private IFeatureValueRecordRepository Repository => Services.GetRequiredService<IFeatureValueRecordRepository>();

    protected override void ConfigureStorage(IServiceCollection services)
    {
        _cache
            .GetAllAsync<FeatureValueCacheItem>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, CacheValue<FeatureValueCacheItem>>(StringComparer.Ordinal));
        _cache
            .TryInsertAllAsync(
                Arg.Any<IDictionary<string, FeatureValueCacheItem>>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => call.ArgAt<IDictionary<string, FeatureValueCacheItem>>(0).Count);

        services.AddSingleton<TimeProvider>(_clock);
        services.AddHeadlessFeatures(setup => setup.UseEntityFramework<FeaturesDbContext>());
        services.AddSingleton(_cache);
    }

    protected override FeaturesDbContext CreateContext(DbContextOptions<FeaturesDbContext> options) => new(options);

    protected override FeatureValueRecord CreateRecord(string name) => _Value(name);

    protected override Task InsertEnlistedAsync(IUnitOfWork unit, IReadOnlyCollection<FeatureValueRecord> records)
    {
        return Repository.SaveEnlistedAsync(unit, records, [], [], AbortToken);
    }

    protected override Task<List<FeatureValueRecord>> GetListEnlistedAsync(
        IUnitOfWork unit,
        IReadOnlyCollection<string>? names
    )
    {
        return names is null
            ? Repository.GetListEnlistedAsync(unit, "Tenant", "t1", AbortToken)
            : Repository.GetListEnlistedAsync(unit, [.. names], "Tenant", "t1", AbortToken);
    }

    protected override Task<List<FeatureValueRecord>> GetListAsync(IReadOnlyCollection<string>? names = null)
    {
        return names is null
            ? Repository.GetListAsync("Tenant", "t1", AbortToken)
            : Repository.GetListAsync([.. names], "Tenant", "t1", AbortToken);
    }

    protected override string ComputeVersion(
        IReadOnlyCollection<string> names,
        IReadOnlyCollection<FeatureValueRecord> records
    )
    {
        return FeatureValueVersion.Compute("Tenant", "t1", names, records);
    }

    protected override Task<string> SaveIfVersionAsync(
        IReadOnlyCollection<string> names,
        string expectedVersion,
        IReadOnlyCollection<FeatureValueRecord> inserted,
        IReadOnlyCollection<FeatureValueRecord> deleted
    )
    {
        return Repository.SaveIfVersionAsync(
            [.. names],
            "Tenant",
            "t1",
            expectedVersion,
            inserted,
            [],
            deleted,
            AbortToken
        );
    }

    protected override void FailCacheWrites(Exception exception)
    {
        _cache
            .When(x =>
                x.TryInsertAllAsync(
                    Arg.Any<IDictionary<string, FeatureValueCacheItem>>(),
                    Arg.Any<TimeSpan?>(),
                    Arg.Any<CancellationToken>()
                )
            )
            .Do(_ => throw exception);
    }

    protected override void AssertCacheUntouched() => _cache.ReceivedCalls().Should().BeEmpty();

    [Fact]
    public async Task should_refresh_each_affected_provider_key_once_on_a_store_delete()
    {
        const string name = "Reports";
        await using var owner = await CreateOwnerAsync();
        await Repository.InsertAsync(_Value(name), AbortToken);
        await Repository.InsertAsync(new FeatureValueRecord(Guid.NewGuid(), name, "light", "Tenant", null), AbortToken);
        _cache.ClearReceivedCalls();
        var store = new FeatureValueStore(
            Substitute.For<IFeatureDefinitionManager>(),
            Repository,
            Substitute.For<IGuidGenerator>(),
            _cache,
            NullLogger<FeatureValueStore>.Instance
        );

        await store.DeleteAsync(name, "Tenant", providerKey: null, AbortToken);

        (await Repository.FindAllAsync(name, "Tenant", null, AbortToken)).Should().BeEmpty();
        var nullKey = FeatureValueCacheItem.CalculateCacheKey(name, "Tenant", null);
        var tenantKey = FeatureValueCacheItem.CalculateCacheKey(name, "Tenant", "t1");
        await _cache
            .Received(1)
            .TryInsertAllAsync(
                Arg.Is<IDictionary<string, FeatureValueCacheItem>>(items =>
                    items.ContainsKey(nullKey) && items[nullKey].Value == null
                ),
                Arg.Any<TimeSpan?>(),
                CancellationToken.None
            );
        await _cache
            .Received(1)
            .TryInsertAllAsync(
                Arg.Is<IDictionary<string, FeatureValueCacheItem>>(items =>
                    items.ContainsKey(tenantKey) && items[tenantKey].Value == null
                ),
                Arg.Any<TimeSpan?>(),
                CancellationToken.None
            );
    }

    [Fact]
    public async Task should_commit_inserts_updates_and_deletes_and_clear_the_cache_after_each_commit()
    {
        // given
        await using var owner = await CreateOwnerAsync();
        var value = _Value("Reports");

        // when a unit inserts
        await Factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                await Repository.SaveEnlistedAsync(unit, [value], [], [], AbortToken);
                _cache.ReceivedCalls().Should().BeEmpty();
            },
            AbortToken
        );

        // and a second unit updates it
        value.Value = "light";
        await Factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                await Repository.SaveEnlistedAsync(unit, [], [value], [], AbortToken);
            },
            AbortToken
        );

        var afterUpdate = await Repository.GetListAsync("Tenant", "t1", AbortToken);

        // and a third deletes it
        await Factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                await Repository.SaveEnlistedAsync(unit, [], [], [value], AbortToken);
            },
            AbortToken
        );

        // then
        afterUpdate.Should().ContainSingle().Which.Value.Should().Be("light");
        (await Repository.GetListAsync("Tenant", "t1", AbortToken)).Should().BeEmpty();
        var key = FeatureValueCacheItem.CalculateCacheKey("Reports", "Tenant", "t1");
        await _cache
            .Received(3)
            .TryInsertAllAsync(
                Arg.Is<IDictionary<string, FeatureValueCacheItem>>(items => items.ContainsKey(key)),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_keep_the_stored_value_as_the_original_value_of_every_update()
    {
        // given
        await using var owner = await CreateOwnerAsync();
        var value = _Value("Reports");
        await Repository.InsertAsync(value, AbortToken);
        HashSet<string> names = ["Reports"];

        // when each update path writes the record the caller already changed
        value.Value = "light";
        await Repository.UpdateAsync(value, AbortToken);

        await using (var unit = await Factory.BeginAsync(owner, AbortToken))
        {
            value.Value = "blue";
            await Repository.SaveEnlistedAsync(unit, [], [value], [], AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

        var version = ComputeVersion(names, await GetListAsync(names));
        value.Value = "red";
        version = await Repository.SaveIfVersionAsync(names, "Tenant", "t1", version, [], [value], [], AbortToken);

        await using (var unit = await Factory.BeginAsync(owner, AbortToken))
        {
            value.Value = "green";
            await Repository.SaveIfVersionEnlistedAsync(
                unit,
                names,
                "Tenant",
                "t1",
                version,
                [],
                [value],
                [],
                AbortToken
            );
            await unit.CompleteAsync(AbortToken);
        }

        // then
        SavedValueChanges.Should().Equal(("dark", "light"), ("light", "blue"), ("blue", "red"), ("red", "green"));

        // and an update of a row that is gone still fails
        await Repository.DeleteAsync([value], AbortToken);
        var update = () => Repository.UpdateAsync(value, AbortToken);
        await update.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    [Fact]
    public async Task should_save_a_versioned_group_only_while_it_keeps_its_version()
    {
        // given a stored value and the version of its group
        await using var owner = await CreateOwnerAsync();
        var stored = _Value("Reports");
        await Repository.InsertAsync(stored, AbortToken);
        HashSet<string> names = ["Reports", "Exports"];
        var version = FeatureValueVersion.Compute(
            "Tenant",
            "t1",
            names,
            await Repository.GetListAsync(names, "Tenant", "t1", AbortToken)
        );
        var added = _Value("Exports");
        stored.Value = "light";

        // when one save presents the version, and a second presents the same, now stale, one
        await Repository.SaveIfVersionAsync(names, "Tenant", "t1", version, [added], [stored], [], AbortToken);
        var replay = () => Repository.SaveIfVersionAsync(names, "Tenant", "t1", version, [], [], [added], AbortToken);

        // then the first commits, and the second fails and writes nothing
        await replay.Should().ThrowExactlyAsync<DBConcurrencyException>();
        var current = await Repository.GetListAsync(names, "Tenant", "t1", AbortToken);
        current.Select(x => (x.Name, x.Value)).Should().BeEquivalentTo([("Reports", "light"), ("Exports", "dark")]);
        FeatureValueVersion.Compute("Tenant", "t1", names, current).Should().NotBe(version);
    }

    [Fact]
    public async Task should_drop_the_entry_when_the_cache_refresh_after_a_direct_write_fails()
    {
        // given a cache that rejects every write
        await using var owner = await CreateOwnerAsync();
        var key = FeatureValueCacheItem.CalculateCacheKey("Reports", "Tenant", "t1");
        FailCacheWrites(new InvalidOperationException("cache down"));

        // when
        var act = () => Repository.InsertAsync(_Value("Reports"), AbortToken);

        // then the write succeeds and its stale entry goes, so the next read loads the stored row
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
        HashSet<string> names = ["Reports"];
        var key = FeatureValueCacheItem.CalculateCacheKey("Reports", "Tenant", "t1");
        FailCacheWrites(new InvalidOperationException("cache down"));

        // when
        await Repository.SaveIfVersionAsync(
            names,
            "Tenant",
            "t1",
            FeatureValueVersion.Compute("Tenant", "t1", names, []),
            [_Value("Reports")],
            [],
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
        await Repository.InsertAsync(_Value("Reports.Seats"), AbortToken);
        _cache.ClearReceivedCalls();
        HashSet<string> names = ["Reports.Seats", .. Enumerable.Range(0, 150).Select(i => $"App.Absent{i}")];
        var version = await _VersionAsync(names);
        var values = names.ToDictionary(name => name, _ => (string?)null, StringComparer.Ordinal);
        values["App.Absent0"] = "new";
        string saved = default!;

        // when
        await Factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                saved = await _Store().SetAllVersionedEnlistedAsync(unit, values, "Tenant", "t1", version, AbortToken);
                _cache.ReceivedCalls().Should().BeEmpty();
            },
            AbortToken
        );

        // then only the requested change is stored, and the rows that held the absent names are gone
        (await Repository.GetListAsync("Tenant", "t1", AbortToken))
            .Select(x => (x.Name, x.Value))
            .Should()
            .Equal(("App.Absent0", "new"));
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
        HashSet<string> names = ["Reports.Seats", "Reports.Exports"];
        var version = await _VersionAsync(names);
        // The driver retries a busy database until the command timeout, even when only a new snapshot could succeed.
        await using var otherConnection = new SqliteConnection(
            $"{owner.Database.GetConnectionString()};Default Timeout={(staleSnapshot ? 1 : 30)}"
        );
        await otherConnection.OpenAsync(AbortToken);
        await using var other = CreateContext(
            new DbContextOptionsBuilder<FeaturesDbContext>().UseSqlite(otherConnection).Options
        );
        var first = await Factory.BeginAsync(owner, AbortToken);
        await using var firstLease = first;

        // when a deferred transaction read before the first commit, or an immediate one waits for it to begin
        if (staleSnapshot)
        {
            await using var deferred = otherConnection.BeginTransaction(deferred: true);
            await other.Database.UseTransactionAsync(deferred, AbortToken);
            await using var second = Factory.Enlist(other, other.Database.CurrentTransaction!);
            (await Repository.GetListEnlistedAsync(second, "Tenant", "t1", AbortToken)).Should().BeEmpty();
            await _SaveAsync(first, version, ("Reports.Seats", "dark"), ("Reports.Exports", null));
            await first.CompleteAsync(AbortToken);
            await _ShouldConflictAsync(_SaveAsync(second, version, ("Reports.Seats", null), ("Reports.Exports", "ar")));
            await second.RollbackAsync();
        }
        else
        {
            await _SaveAsync(first, version, ("Reports.Seats", "dark"), ("Reports.Exports", null));
            var losing = Task.Run(
                async () =>
                {
                    await using var second = await Factory.BeginAsync(other, AbortToken);

                    return await _SaveAsync(second, version, ("Reports.Seats", null), ("Reports.Exports", "ar"));
                },
                AbortToken
            );
            await first.CompleteAsync(AbortToken);
            await _ShouldConflictAsync(losing);
        }

        // then
        (await Repository.GetListAsync("Tenant", "t1", AbortToken))
            .Should()
            .ContainSingle()
            .Which.Value.Should()
            .Be("dark");

        static async Task _ShouldConflictAsync(Task<string> save)
        {
            var act = () => save;
            await act.Should().ThrowExactlyAsync<DBConcurrencyException>();
        }
    }

    [Fact]
    public async Task should_require_non_nullable_provider_name_on_find_async()
    {
        // given
        var method = typeof(IFeatureValueRecordRepository).GetMethod(nameof(IFeatureValueRecordRepository.FindAsync))!;
        var providerNameParam = method
            .GetParameters()
            .Single(static p => string.Equals(p.Name, "providerName", StringComparison.Ordinal));
        var nullability = new System.Reflection.NullabilityInfoContext().Create(providerNameParam);

        // when
        var act = () => Repository.FindAsync("Reports", null!, "t1", AbortToken);

        // then
        nullability.ReadState.Should().Be(System.Reflection.NullabilityState.NotNull);
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("providerName");
    }

    [Fact]
    public async Task should_delete_idempotently_when_rows_are_already_gone_and_report_only_stored_deletes_to_interceptor()
    {
        // given three stored values
        await using var owner = await CreateOwnerAsync();
        var first = _Value("Reports.A");
        var second = _Value("Reports.B");
        var third = _Value("Reports.C");
        await Repository.SaveAsync([first, second, third], [], [], AbortToken);

        // when deleting the first row twice, then deleting a batch where the first is gone
        ClearObservedDeletedEntities();
        await Repository.DeleteAsync([first], AbortToken);
        await Repository.DeleteAsync([first], AbortToken);
        await Repository.DeleteAsync([first, second], AbortToken);

        // and deleting in an enlisted unit where one row is already gone and one remains
        await using (var unit = await Factory.BeginAsync(owner, AbortToken))
        {
            await Repository.SaveEnlistedAsync(unit, [], [], [second, third], AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

        // then all rows are gone and SaveChangesInterceptor observed each real delete once
        (await Repository.GetListAsync("Tenant", "t1", AbortToken)).Should().BeEmpty();
        ObservedDeletedEntities
            .OfType<FeatureValueRecord>()
            .Select(static x => x.Id)
            .Should()
            .Equal(first.Id, second.Id, third.Id);

        // and updating a row that is gone still throws DbUpdateConcurrencyException
        first.Value = "updated";
        var updateGone = () => Repository.SaveAsync([], [first], [], AbortToken);
        await updateGone.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    [Fact]
    public async Task should_not_lose_insert_or_update_when_save_also_deletes_same_id()
    {
        // given a stored feature value
        await using var owner = await CreateOwnerAsync();
        var stored = _Value("Reports.Overlap");
        await Repository.InsertAsync(stored, AbortToken);

        var reinserted = new FeatureValueRecord(
            stored.Id,
            stored.Name,
            "inserted",
            stored.ProviderName,
            stored.ProviderKey
        );
        var updated = new FeatureValueRecord(
            stored.Id,
            stored.Name,
            "updated",
            stored.ProviderName,
            stored.ProviderKey
        );

        // when SaveAsync receives the same id in deleted and inserted, then in deleted and updated
        await Repository.SaveAsync([reinserted], [], [stored], AbortToken);
        var afterInsert = await Repository.FindAsync(stored.Name, stored.ProviderName, stored.ProviderKey, AbortToken);

        await Repository.SaveAsync([], [updated], [stored], AbortToken);
        var afterUpdate = await Repository.FindAsync(stored.Name, stored.ProviderName, stored.ProviderKey, AbortToken);

        // then neither write is silently detached or turned into a delete
        afterInsert.Should().NotBeNull();
        afterInsert.Value.Should().Be("inserted");
        afterUpdate.Should().NotBeNull();
        afterUpdate.Value.Should().Be("updated");
    }

    [Fact]
    public async Task should_refuse_non_portable_scope_keys_before_running_sql()
    {
        // given
        await using var owner = await CreateOwnerAsync();
        await using var unit = await Factory.BeginAsync(owner, AbortToken);
        var valid = _Value("Reports.Valid");
        var padded = new FeatureValueRecord(Guid.NewGuid(), "Reports.Bad", "true", "Tenant", "t1 ");

        // when / then
        await FluentActions
            .Awaiting(() => Repository.FindAsync("Reports.Valid", "Tenant ", "t1", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerName");
        await FluentActions
            .Awaiting(() => Repository.FindAsync("Reports.Valid", "Tenant", "t1 ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.FindAllAsync("Reports.Valid", "Tenant", "t1 ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.GetListAsync(["Reports.Valid"], "Tenant", "t1 ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.GetListAsync("Tenant", "t1 ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.GetListEnlistedAsync(unit, ["Reports.Valid"], "Tenant", "t1 ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.GetListEnlistedAsync(unit, "Tenant", "t1 ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.SaveAsync([valid, padded], [], [], AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>();
        await FluentActions
            .Awaiting(() => Repository.SaveEnlistedAsync(unit, [valid, padded], [], [], AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>();
        await FluentActions
            .Awaiting(() =>
                Repository.SaveIfVersionAsync(["Reports.Valid"], "Tenant", "t1 ", "v1", [], [], [], AbortToken)
            )
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() =>
                Repository.SaveIfVersionEnlistedAsync(
                    unit,
                    ["Reports.Valid"],
                    "Tenant",
                    "t1 ",
                    "v1",
                    [],
                    [],
                    [],
                    AbortToken
                )
            )
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");

        await unit.CompleteAsync(AbortToken);
        (await Repository.GetListAsync("Tenant", "t1", AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_validate_unit_and_keep_observed_unit_retryable_on_empty_enlisted_save()
    {
        // given a completed unit and an observed unit
        await using var owner = await CreateOwnerAsync();
        await using var completedUnit = await Factory.BeginAsync(owner, AbortToken);
        await completedUnit.CompleteAsync(AbortToken);

        // when / then: completed unit is refused on an empty SaveEnlistedAsync
        await ((Func<Task>)(() => Repository.SaveEnlistedAsync(completedUnit, [], [], [], AbortToken)))
            .Should()
            .ThrowAsync<InvalidOperationException>();

        // and an observed unit stays retryable when SaveEnlistedAsync writes nothing
        await using var transaction = await owner.Database.BeginTransactionAsync(AbortToken);
        await using var observedUnit = Factory.Enlist(owner, transaction);

        await Repository.SaveEnlistedAsync(observedUnit, [], [], [], AbortToken);

        observedUnit.IsRetryPrevented.Should().BeFalse();
        await transaction.CommitAsync(AbortToken);
        await observedUnit.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_stamp_created_at_and_updated_at_on_plain_db_context_and_preserve_created_at_on_detached_update()
    {
        // given
        await using var _ = await CreateOwnerAsync();
        var t0 = _clock.GetUtcNow();
        var record = new FeatureValueRecord(Guid.NewGuid(), "Reports", "false", "Tenant", "t1");

        // when inserting on a plain DbContext
        await Repository.InsertAsync(record, AbortToken);
        var inserted = await Repository.FindAsync("Reports", "Tenant", "t1", AbortToken);

        // then CreatedAt is stamped and UpdatedAt is null
        inserted.Should().NotBeNull();
        inserted!.CreatedAt.Should().Be(t0);
        inserted.UpdatedAt.Should().BeNull();

        // when updating via a detached record whose CreatedAt is default
        _clock.Advance(TimeSpan.FromMinutes(10));
        var t1 = _clock.GetUtcNow();
        var detachedUpdate = new FeatureValueRecord(record.Id, "Reports", "true", "Tenant", "t1");
        await Repository.UpdateAsync(detachedUpdate, AbortToken);
        var updated = await Repository.FindAsync("Reports", "Tenant", "t1", AbortToken);

        // then CreatedAt is preserved and UpdatedAt is stamped from TimeProvider
        updated.Should().NotBeNull();
        updated!.Value.Should().Be("true");
        updated.CreatedAt.Should().Be(t0);
        updated.UpdatedAt.Should().Be(t1);

        // when updating through SaveIfVersionAsync with a detached record whose CreatedAt is default
        _clock.Advance(TimeSpan.FromMinutes(10));
        var t2 = _clock.GetUtcNow();
        var version = await _VersionAsync(["Reports"]);
        var versionedDetached = new FeatureValueRecord(record.Id, "Reports", "false", "Tenant", "t1");
        await Repository.SaveIfVersionAsync(
            ["Reports"],
            "Tenant",
            "t1",
            version,
            [],
            [versionedDetached],
            [],
            AbortToken
        );
        var versionedUpdated = await Repository.FindAsync("Reports", "Tenant", "t1", AbortToken);

        // then SaveIfVersionAsync also preserves CreatedAt and stamps UpdatedAt
        versionedUpdated.Should().NotBeNull();
        versionedUpdated!.Value.Should().Be("false");
        versionedUpdated.CreatedAt.Should().Be(t0);
        versionedUpdated.UpdatedAt.Should().Be(t2);
    }

    [Theory]
    [InlineData("Reports ")]
    [InlineData("Reports\0x")]
    public async Task should_reject_non_portable_feature_name_across_reads_and_writes(string invalidName)
    {
        // given
        var badRecord = new FeatureValueRecord(Guid.NewGuid(), invalidName, "true", "Tenant", "t1");

        Func<Task>[] calls =
        [
            async () => _ = await Repository.FindAsync(invalidName, "Tenant", "t1", AbortToken),
            async () => _ = await Repository.FindAllAsync(invalidName, "Tenant", "t1", AbortToken),
            async () => _ = await Repository.GetListAsync([invalidName], "Tenant", "t1", AbortToken),
            () => Repository.InsertAsync(badRecord, AbortToken),
            async () =>
                _ = await Repository.SaveIfVersionAsync([invalidName], "Tenant", "t1", "v1", [], [], [], AbortToken),
        ];

        // when / then
        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<ArgumentException>();
        }
    }

    private Task<string> _SaveAsync(IUnitOfWork unit, string version, params (string Name, string? Value)[] values)
    {
        return _Store()
            .SetAllVersionedEnlistedAsync(
                unit,
                values.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal),
                "Tenant",
                "t1",
                version,
                AbortToken
            );
    }

    private async Task<string> _VersionAsync(HashSet<string> names)
    {
        return FeatureValueVersion.Compute(
            "Tenant",
            "t1",
            names,
            await Repository.GetListAsync(names, "Tenant", "t1", AbortToken)
        );
    }

    private FeatureValueStore _Store()
    {
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());

        return new FeatureValueStore(
            Substitute.For<IFeatureDefinitionManager>(),
            Repository,
            guidGenerator,
            _cache,
            NullLogger<FeatureValueStore>.Instance
        );
    }

    private static FeatureValueRecord _Value(string name)
    {
        return new FeatureValueRecord(Guid.NewGuid(), name, "dark", "Tenant", "t1");
    }

    public sealed class FeaturesDbContext(DbContextOptions<FeaturesDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessFeatures(new FeaturesStorageOptions(), StorageNamingStyle.PascalCase);
        }
    }
}
