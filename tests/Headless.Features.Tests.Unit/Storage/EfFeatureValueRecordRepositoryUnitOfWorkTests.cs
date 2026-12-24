// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless;
using Headless.Caching;
using Headless.Features;
using Headless.Hosting;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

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
        await using (var unit = await Factory.BeginAsync(owner, AbortToken))
        {
            await Repository.SaveEnlistedAsync(unit, [value], [], [], AbortToken);
            _cache.ReceivedCalls().Should().BeEmpty();
            await unit.CompleteAsync(AbortToken);
        }

        // and a second unit updates it
        value.Value = "light";
        await using (var unit = await Factory.BeginAsync(owner, AbortToken))
        {
            await Repository.SaveEnlistedAsync(unit, [], [value], [], AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

        var afterUpdate = await Repository.GetListAsync("Tenant", "t1", AbortToken);

        // and a third deletes it
        await using (var unit = await Factory.BeginAsync(owner, AbortToken))
        {
            await Repository.SaveEnlistedAsync(unit, [], [], [value], AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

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
