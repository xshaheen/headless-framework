// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless;
using Headless.Caching;
using Headless.Hosting;
using Headless.Settings;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Storage;

/// <summary>
/// The EF setting value repository's enlisted members on a real SQLite unit: they read the unit's own uncommitted rows, roll
/// back with it, and clear the value cache only after it commits.
/// </summary>
public sealed class EfSettingValueRecordRepositoryUnitOfWorkTests
    : EntityFrameworkVersionedRepositoryConformanceTests<
        EfSettingValueRecordRepositoryUnitOfWorkTests.SettingsDbContext,
        SettingValueRecord
    >
{
    private readonly ICache<SettingValueCacheItem> _cache = Substitute.For<ICache<SettingValueCacheItem>>();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

    private ISettingValueRecordRepository Repository => Services.GetRequiredService<ISettingValueRecordRepository>();

    protected override void ConfigureStorage(IServiceCollection services)
    {
        _cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, CacheValue<SettingValueCacheItem>>(StringComparer.Ordinal));
        _cache
            .TryInsertAllAsync(
                Arg.Any<IDictionary<string, SettingValueCacheItem>>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => call.ArgAt<IDictionary<string, SettingValueCacheItem>>(0).Count);

        services.AddSingleton<TimeProvider>(_clock);
        services.AddHeadlessSettings(setup => setup.UseEntityFramework<SettingsDbContext>());
        services.AddSingleton(_cache);
    }

    protected override SettingsDbContext CreateContext(DbContextOptions<SettingsDbContext> options) => new(options);

    protected override SettingValueRecord CreateRecord(string name) => _Value(name);

    protected override Task InsertEnlistedAsync(IUnitOfWork unit, IReadOnlyCollection<SettingValueRecord> records)
    {
        return Repository.SaveEnlistedAsync(unit, records, [], [], AbortToken);
    }

    protected override Task<List<SettingValueRecord>> GetListEnlistedAsync(
        IUnitOfWork unit,
        IReadOnlyCollection<string>? names
    )
    {
        return names is null
            ? Repository.GetListEnlistedAsync(unit, "Tenant", "t1", AbortToken)
            : Repository.GetListEnlistedAsync(unit, [.. names], "Tenant", "t1", AbortToken);
    }

    protected override Task<List<SettingValueRecord>> GetListAsync(IReadOnlyCollection<string>? names = null)
    {
        return names is null
            ? Repository.GetListAsync("Tenant", "t1", AbortToken)
            : Repository.GetListAsync([.. names], "Tenant", "t1", AbortToken);
    }

    protected override string ComputeVersion(
        IReadOnlyCollection<string> names,
        IReadOnlyCollection<SettingValueRecord> records
    )
    {
        return SettingValueVersion.Compute("Tenant", "t1", names, records);
    }

    protected override Task<string> SaveIfVersionAsync(
        IReadOnlyCollection<string> names,
        string expectedVersion,
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> deleted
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
                    Arg.Any<IDictionary<string, SettingValueCacheItem>>(),
                    Arg.Any<TimeSpan?>(),
                    Arg.Any<CancellationToken>()
                )
            )
            .Do(_ => throw exception);
    }

    protected override void AssertCacheUntouched() => _cache.ReceivedCalls().Should().BeEmpty();

    [Fact]
    public async Task should_refresh_the_cache_once_after_a_store_batch_commits()
    {
        const string name = "App.Theme";
        await using var owner = await CreateOwnerAsync();
        await Repository.InsertAsync(_Value(name), AbortToken);
        _cache.ClearReceivedCalls();
        var store = new SettingValueStore(
            Repository,
            Substitute.For<ISettingDefinitionManager>(),
            Substitute.For<IGuidGenerator>(),
            _cache,
            Options.Create(new SettingManagementOptions()),
            NullLogger<SettingValueStore>.Instance
        );
        await Factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                await store.SetAllEnlistedAsync(
                    unit,
                    new Dictionary<string, string?>(StringComparer.Ordinal) { [name] = "light" },
                    "Tenant",
                    "t1",
                    AbortToken
                );
                _cache.ReceivedCalls().Should().BeEmpty();
            },
            AbortToken
        );

        var expectedKey = SettingValueCacheItem.CalculateCacheKey(name, "Tenant", "t1");
        await _cache
            .Received(1)
            .TryInsertAllAsync(
                Arg.Is<IDictionary<string, SettingValueCacheItem>>(items =>
                    items.ContainsKey(expectedKey) && items[expectedKey].Value == "light"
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
        var value = _Value("App.Theme");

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
        var key = SettingValueCacheItem.CalculateCacheKey("App.Theme", "Tenant", "t1");
        await _cache
            .Received(3)
            .TryInsertAllAsync(
                Arg.Is<IDictionary<string, SettingValueCacheItem>>(items => items.ContainsKey(key)),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_write_the_stored_value_to_the_cache_on_a_direct_write()
    {
        // given
        await using var owner = await CreateOwnerAsync();
        var value = _Value("App.Theme");
        var key = SettingValueCacheItem.CalculateCacheKey("App.Theme", "Tenant", "t1");
        var written = new List<string?>();
        _cache
            .When(x =>
                x.TryInsertAllAsync(
                    Arg.Any<IDictionary<string, SettingValueCacheItem>>(),
                    Arg.Any<TimeSpan?>(),
                    Arg.Any<CancellationToken>()
                )
            )
            .Do(call =>
            {
                if (call.ArgAt<IDictionary<string, SettingValueCacheItem>>(0).TryGetValue(key, out var item))
                {
                    written.Add(item.Value);
                }
            });

        // when the row is inserted, updated, saved in a batch, and deleted outside a unit
        await Repository.InsertAsync(value, AbortToken);
        value.Value = "light";
        await Repository.UpdateAsync(value, AbortToken);
        value.Value = "blue";
        await Repository.SaveAsync([], [value], [], AbortToken);
        await Repository.DeleteAsync([value], AbortToken);

        // then each write stores what it wrote (a delete stores an empty entry) instead of removing the entry
        written.Should().Equal("dark", "light", "blue", null);
        await _cache.DidNotReceive().RemoveAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_keep_the_stored_value_as_the_original_value_of_every_update()
    {
        // given
        await using var owner = await CreateOwnerAsync();
        var value = _Value("App.Theme");
        await Repository.InsertAsync(value, AbortToken);
        HashSet<string> names = ["App.Theme"];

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
        var stored = _Value("App.Theme");
        await Repository.InsertAsync(stored, AbortToken);
        HashSet<string> names = ["App.Theme", "App.Locale"];
        var version = SettingValueVersion.Compute(
            "Tenant",
            "t1",
            names,
            await Repository.GetListAsync(names, "Tenant", "t1", AbortToken)
        );
        var added = _Value("App.Locale");
        stored.Value = "light";

        // when one save presents the version, and a second presents the same, now stale, one
        await Repository.SaveIfVersionAsync(names, "Tenant", "t1", version, [added], [stored], [], AbortToken);
        var replay = () => Repository.SaveIfVersionAsync(names, "Tenant", "t1", version, [], [], [added], AbortToken);

        // then the first commits, and the second fails and writes nothing
        await replay.Should().ThrowExactlyAsync<DBConcurrencyException>();
        var current = await Repository.GetListAsync(names, "Tenant", "t1", AbortToken);
        current
            .Select(x => (x.Name, x.Value))
            .Should()
            .BeEquivalentTo([("App.Theme", "light"), ("App.Locale", "dark")]);
        SettingValueVersion.Compute("Tenant", "t1", names, current).Should().NotBe(version);
    }

    [Fact]
    public async Task should_drop_the_entry_when_the_cache_refresh_after_a_direct_write_fails()
    {
        // given a cache that rejects every write
        await using var owner = await CreateOwnerAsync();
        var key = SettingValueCacheItem.CalculateCacheKey("App.Theme", "Tenant", "t1");
        FailCacheWrites(new InvalidOperationException("cache down"));

        // when
        var act = () => Repository.InsertAsync(_Value("App.Theme"), AbortToken);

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
        HashSet<string> names = ["App.Theme"];
        var key = SettingValueCacheItem.CalculateCacheKey("App.Theme", "Tenant", "t1");
        FailCacheWrites(new InvalidOperationException("cache down"));

        // when
        await Repository.SaveIfVersionAsync(
            names,
            "Tenant",
            "t1",
            SettingValueVersion.Compute("Tenant", "t1", names, []),
            [_Value("App.Theme")],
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
        await Repository.InsertAsync(_Value("App.Theme"), AbortToken);
        _cache.ClearReceivedCalls();
        HashSet<string> names = ["App.Theme", .. Enumerable.Range(0, 150).Select(i => $"App.Absent{i}")];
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
        HashSet<string> names = ["App.Theme", "App.Locale"];
        var version = await _VersionAsync(names);
        // The driver retries a busy database until the command timeout, even when only a new snapshot could succeed.
        await using var otherConnection = new SqliteConnection(
            $"{owner.Database.GetConnectionString()};Default Timeout={(staleSnapshot ? 1 : 30)}"
        );
        await otherConnection.OpenAsync(AbortToken);
        await using var other = CreateContext(
            new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite(otherConnection).Options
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
            await _SaveAsync(first, version, ("App.Theme", "dark"), ("App.Locale", null));
            await first.CompleteAsync(AbortToken);
            await _ShouldConflictAsync(_SaveAsync(second, version, ("App.Theme", null), ("App.Locale", "ar")));
            await second.RollbackAsync();
        }
        else
        {
            await _SaveAsync(first, version, ("App.Theme", "dark"), ("App.Locale", null));
            var losing = Task.Run(
                async () =>
                {
                    await using var second = await Factory.BeginAsync(other, AbortToken);

                    return await _SaveAsync(second, version, ("App.Theme", null), ("App.Locale", "ar"));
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
    public async Task should_delete_idempotently_when_rows_are_already_gone_and_report_only_stored_deletes_to_interceptor()
    {
        // given three stored settings
        await using var owner = await CreateOwnerAsync();
        var first = _Value("App.A");
        var second = _Value("App.B");
        var third = _Value("App.C");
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
            .OfType<SettingValueRecord>()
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
        // given a stored setting value
        await using var owner = await CreateOwnerAsync();
        var stored = _Value("App.Overlap");
        await Repository.InsertAsync(stored, AbortToken);

        var reinserted = new SettingValueRecord(
            stored.Id,
            stored.Name,
            "inserted",
            stored.ProviderName,
            stored.ProviderKey
        );
        var updated = new SettingValueRecord(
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
        var valid = _Value("App.Valid");
        var padded = new SettingValueRecord(Guid.NewGuid(), "App.Bad", "dark", "Tenant", "t1 ");

        // when / then
        await FluentActions
            .Awaiting(() => Repository.FindAsync("App.Valid", "Tenant ", "t1", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerName");
        await FluentActions
            .Awaiting(() => Repository.FindAsync("App.Valid", "Tenant", "t1 ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.FindAllAsync("App.Valid", "Tenant", "t1 ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.GetListAsync(["App.Valid"], "Tenant", "t1 ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.GetListAsync("Tenant", "t1 ", AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() => Repository.GetListEnlistedAsync(unit, ["App.Valid"], "Tenant", "t1 ", AbortToken))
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
            .Awaiting(() => Repository.SaveIfVersionAsync(["App.Valid"], "Tenant", "t1 ", "v1", [], [], [], AbortToken))
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("providerKey");
        await FluentActions
            .Awaiting(() =>
                Repository.SaveIfVersionEnlistedAsync(
                    unit,
                    ["App.Valid"],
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
        var record = new SettingValueRecord(Guid.NewGuid(), "App.Theme", "light", "Tenant", "t1");

        // when inserting on a plain DbContext
        await Repository.InsertAsync(record, AbortToken);
        var inserted = await Repository.FindAsync("App.Theme", "Tenant", "t1", AbortToken);

        // then CreatedAt is stamped and UpdatedAt is null
        inserted.Should().NotBeNull();
        inserted!.CreatedAt.Should().Be(t0);
        inserted.UpdatedAt.Should().BeNull();

        // when updating via a detached record whose CreatedAt is default
        _clock.Advance(TimeSpan.FromMinutes(10));
        var t1 = _clock.GetUtcNow();
        var detachedUpdate = new SettingValueRecord(record.Id, "App.Theme", "dark", "Tenant", "t1");
        await Repository.UpdateAsync(detachedUpdate, AbortToken);
        var updated = await Repository.FindAsync("App.Theme", "Tenant", "t1", AbortToken);

        // then CreatedAt is preserved and UpdatedAt is stamped from TimeProvider
        updated.Should().NotBeNull();
        updated!.Value.Should().Be("dark");
        updated.CreatedAt.Should().Be(t0);
        updated.UpdatedAt.Should().Be(t1);

        // when updating through SaveIfVersionAsync with a detached record whose CreatedAt is default
        _clock.Advance(TimeSpan.FromMinutes(10));
        var t2 = _clock.GetUtcNow();
        var version = await _VersionAsync(["App.Theme"]);
        var versionedDetached = new SettingValueRecord(record.Id, "App.Theme", "high-contrast", "Tenant", "t1");
        await Repository.SaveIfVersionAsync(
            ["App.Theme"],
            "Tenant",
            "t1",
            version,
            [],
            [versionedDetached],
            [],
            AbortToken
        );
        var versionedUpdated = await Repository.FindAsync("App.Theme", "Tenant", "t1", AbortToken);

        // then SaveIfVersionAsync also preserves CreatedAt and stamps UpdatedAt
        versionedUpdated.Should().NotBeNull();
        versionedUpdated!.Value.Should().Be("high-contrast");
        versionedUpdated.CreatedAt.Should().Be(t0);
        versionedUpdated.UpdatedAt.Should().Be(t2);
    }

    [Theory]
    [InlineData("App.Theme ")]
    [InlineData("App\0Theme")]
    public async Task should_reject_non_portable_setting_name_across_reads_and_writes(string invalidName)
    {
        // given
        var badRecord = new SettingValueRecord(Guid.NewGuid(), invalidName, "v", "Tenant", "t1");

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
        return SettingValueVersion.Compute(
            "Tenant",
            "t1",
            names,
            await Repository.GetListAsync(names, "Tenant", "t1", AbortToken)
        );
    }

    private SettingValueStore _Store()
    {
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());

        return new SettingValueStore(
            Repository,
            Substitute.For<ISettingDefinitionManager>(),
            guidGenerator,
            _cache,
            Options.Create(new SettingManagementOptions()),
            NullLogger<SettingValueStore>.Instance
        );
    }

    private static SettingValueRecord _Value(string name)
    {
        return new SettingValueRecord(Guid.NewGuid(), name, "dark", "Tenant", "t1");
    }

    public sealed class SettingsDbContext(DbContextOptions<SettingsDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessSettings(new SettingsStorageOptions(), StorageNamingStyle.PascalCase);
        }
    }
}
