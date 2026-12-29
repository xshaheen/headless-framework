// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Security.Claims;
using System.Transactions;
using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Features;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Primitives;
using Headless.Security;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using IsolationLevel = System.Data.IsolationLevel;

namespace Tests;

#pragma warning disable HF2010 // The tests commit a rival save on purpose while a unit is open, to prove how the two meet.

/// <summary>
/// <c>unit.Features</c> on every raw-ADO features provider: a write commits or rolls back with the caller's unit, the
/// value cache keeps its pre-commit value until the unit commits, a value equal to the inherited one is stored, an
/// enlisted read sees what the unit already wrote, and a unit on another database is refused before any write. The
/// versioned scenarios also run on the EF Core store over the same tables: of two saves from one version, one succeeds,
/// whatever the units' isolation. On both stores, a definition save and every read given no unit stay outside a caller's
/// <see cref="TransactionScope" />.
/// </summary>
public abstract class FeaturesUnitOfWorkConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : IFeaturesStorageFixture
{
    private const string _Schema = "features_uow";
    private const string _Feature = "Reports.Seats";
    private static readonly Feature<string?> _FeatureKey = new(_Feature);
    private const string _OtherFeature = "Reports.Exports";
    private const string _Edition = "pro";
    private static readonly string[] _Group = [_Feature, _OtherFeature];

    private readonly IBus _bus = Substitute.For<IBus>();

    /// <summary>Each store, over an empty group and one with a stored value, at each isolation level.</summary>
#pragma warning disable CA1000 // False positive: xUnit reads MemberData from a static member, and no caller names this generic type.
    public static TheoryData<bool, bool, IsolationLevel> EveryStoreGroupAndIsolation
#pragma warning restore CA1000
    {
        get
        {
            var data = new TheoryData<bool, bool, IsolationLevel>();

            foreach (var entityFramework in new[] { false, true })
            {
                foreach (var stored in new[] { false, true })
                {
                    data.Add(entityFramework, stored, IsolationLevel.ReadCommitted);
                    data.Add(entityFramework, stored, IsolationLevel.RepeatableRead);
                    data.Add(entityFramework, stored, IsolationLevel.Serializable);
                }
            }

            return data;
        }
    }

    [Fact]
    public async Task should_commit_with_the_unit_and_clear_the_warm_cache_only_after_commit()
    {
        // given a warm cache that says the tenant has no value
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        (await _TenantAsync(manager)).Should().BeNull();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Features.SetForTenantAsync(_FeatureKey, "10", "t1", cancellationToken: AbortToken);

            // then an owned unit stays replayable, and the cache still holds the pre-commit value
            unit.IsRetryPrevented.Should().BeFalse();
            (await _TenantAsync(manager)).Should().BeNull();
        });

        // and the committed value is read once the unit committed
        (await _TenantAsync(manager)).Should().Be("10");
    }

    [Fact]
    public async Task should_discard_the_write_when_the_unit_rolls_back()
    {
        // given
        using var host = await _StartHostAsync();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Features.SetForTenantAsync(_FeatureKey, "10", "t1", cancellationToken: AbortToken);
            await unit.RollbackAsync();
        });

        // then
        (await _StoredAsync(host, FeatureValueProviderNames.Tenant, "t1")).Should().BeEmpty();
        (await _TenantAsync(host.Services.GetRequiredService<IFeatureManager>())).Should().BeNull();
    }

    [Fact]
    public async Task should_delete_multiple_provider_keys_autonomously_and_inside_a_unit_including_large_batches()
    {
        // given — stored values across multiple tenant keys plus a batch > 2,100 keys (SQL Server parameter ceiling)
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        var otherFeature = Feature.FromRuntimeName<string?>(_OtherFeature);
        await manager.SetForTenantAndCommitAsync(_FeatureKey, "1", "batch-1", AbortToken);
        await manager.SetForTenantAndCommitAsync(otherFeature, "2", "batch-2", AbortToken);
        await manager.SetForTenantAndCommitAsync(_FeatureKey, "3", "batch-3", AbortToken);
        await manager.SetForTenantAndCommitAsync(_FeatureKey, "keep", "batch-keep", AbortToken);

        // Warm caches
        (await _ValueAsync(manager, FeatureValueProviderNames.Tenant, "batch-1")).Should().Be("1");
        (await _ValueAsync(manager, FeatureValueProviderNames.Tenant, "batch-3")).Should().Be("3");

        // Build > 2,100 distinct keys containing batch-1 and batch-2
        var largeBatch = new List<string>(2_200) { "batch-1", "batch-2" };

        for (var i = 0; i < 2_198; i++)
        {
            largeBatch.Add(string.Create(CultureInfo.InvariantCulture, $"missing-{i}"));
        }

        // when — autonomous multi-key delete over > 2,100 keys removes batch-1 and batch-2
        await manager.DeleteAndCommitAsync(FeatureValueProviderNames.Tenant, largeBatch, AbortToken);

        // then
        (await _ValueAsync(manager, FeatureValueProviderNames.Tenant, "batch-1")).Should().BeNull();
        (await _StoredAsync(host, FeatureValueProviderNames.Tenant, "batch-2")).Should().BeEmpty();
        (await _ValueAsync(manager, FeatureValueProviderNames.Tenant, "batch-3")).Should().Be("3");

        // when — enlisted batch delete of batch-3 rolls back, then commits
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _RunAsync(host, connection, async rolledBack =>
        {
            await rolledBack.Features.DeleteAsync(FeatureValueProviderNames.Tenant, ["batch-3"], AbortToken);
            await rolledBack.RollbackAsync();
        });

        (await _ValueAsync(manager, FeatureValueProviderNames.Tenant, "batch-3")).Should().Be("3");

        await _RunAsync(host, connection, async committed =>
        {
            await committed.Features.DeleteAsync(FeatureValueProviderNames.Tenant, ["batch-3"], AbortToken);
        });

        // then — only batch-keep remains
        (await _ValueAsync(manager, FeatureValueProviderNames.Tenant, "batch-3")).Should().BeNull();
        (await _ValueAsync(manager, FeatureValueProviderNames.Tenant, "batch-keep")).Should().Be("keep");
    }

    [Fact]
    public async Task should_delete_by_provider_key_prefix_escaping_wildcards_autonomously_and_inside_a_unit()
    {
        // given — composite keys including SQL LIKE wildcards (%, _, [, \) and tenant-prefixed keys
        const string provider = WorkspaceFeatureValueProvider.ProviderName;
        using var host = await _StartHostAsync(configureServices: services =>
        {
            services.AddFeatureValueProvider<WorkspaceFeatureValueProvider>();
            services.AddSingleton(_bus);
        });
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        var otherFeature = Feature.FromRuntimeName<string?>(_OtherFeature);
        await manager.SetAndCommitAsync(_FeatureKey, "a", provider, "ws_1:user-a", AbortToken);
        await manager.SetAndCommitAsync(otherFeature, "b", provider, "ws_1:user-b", AbortToken);
        await manager.SetAndCommitAsync(_FeatureKey, "c", provider, "wsX1:user-c", AbortToken);
        await manager.SetAndCommitAsync(_FeatureKey, "d", provider, "ws%1:user-d", AbortToken);
        await manager.SetAndCommitAsync(_FeatureKey, "e", provider, "ws_%_a[1]\\:user-e", AbortToken);
        await manager.SetAndCommitAsync(_FeatureKey, "f", provider, "ws_XX_a1\\:user-f", AbortToken);
        await manager.SetAndCommitAsync(_FeatureKey, "t1", provider, "tenant-a:ws-1:u1", AbortToken);
        await manager.SetAndCommitAsync(_FeatureKey, "t10", provider, "tenant-a:ws-10:u1", AbortToken);
        await manager.SetAndCommitAsync(_FeatureKey, "tb", provider, "tenant-b:ws-1:u1", AbortToken);

        // Warm caches
        (await _ValueAsync(manager, provider, "ws_1:user-a")).Should().Be("a");
        (await _ValueAsync(manager, provider, "wsX1:user-c")).Should().Be("c");
        (await _ValueAsync(manager, provider, "ws%1:user-d")).Should().Be("d");
        (await _ValueAsync(manager, provider, "ws_%_a[1]\\:user-e")).Should().Be("e");
        (await _ValueAsync(manager, provider, "ws_XX_a1\\:user-f")).Should().Be("f");
        (await _ValueAsync(manager, provider, "tenant-a:ws-1:u1")).Should().Be("t1");
        _bus.ClearReceivedCalls();

        // when — built-in single-identity providers are refused before running SQL
        foreach (var builtIn in new[] { "Global", "Tenant", "Edition", "User" })
        {
            var refused = () => manager.DeleteByProviderKeyPrefixAndCommitAsync(builtIn, "ws_", AbortToken);
            await refused.Should().ThrowAsync<NotSupportedException>();
        }

        // when — autonomous prefix delete matches literal '_' and leaves 'wsX1' and 'ws%1' intact
        await manager.DeleteByProviderKeyPrefixAndCommitAsync(provider, "ws_1:", AbortToken);

        // then
        (await _ValueAsync(manager, provider, "ws_1:user-a")).Should().BeNull();
        (await _StoredAsync(host, provider, "ws_1:user-b")).Should().BeEmpty();
        (await _ValueAsync(manager, provider, "wsX1:user-c")).Should().Be("c");
        (await _ValueAsync(manager, provider, "ws%1:user-d")).Should().Be("d");
        _bus.ReceivedCalls().Should().HaveCount(2);

        // when — autonomous prefix delete matches literal '%', '_', '[', and '\'
        await manager.DeleteByProviderKeyPrefixAndCommitAsync(provider, "ws_%_a[1]\\:", AbortToken);

        // then
        (await _ValueAsync(manager, provider, "ws_%_a[1]\\:user-e")).Should().BeNull();
        (await _ValueAsync(manager, provider, "ws_XX_a1\\:user-f")).Should().Be("f");

        // when — enlisted prefix delete rolls back: rows, warm cache, and announcements stay untouched
        _bus.ClearReceivedCalls();
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _RunAsync(host, connection, async rolledBack =>
        {
            await rolledBack.Features.DeleteByProviderKeyPrefixAsync(provider, "tenant-a:ws-1:", AbortToken);
            await rolledBack.RollbackAsync();
        });

        (await _ValueAsync(manager, provider, "tenant-a:ws-1:u1")).Should().Be("t1");
        _bus.ReceivedCalls().Should().BeEmpty();

        // when — enlisted prefix delete commits: only tenant-a:ws-1:* is removed and announced after commit
        await _RunAsync(host, connection, async committed =>
        {
            await committed.Features.DeleteByProviderKeyPrefixAsync(provider, "tenant-a:ws-1:", AbortToken);
            _bus.ReceivedCalls().Should().BeEmpty();
        });

        // then
        (await _ValueAsync(manager, provider, "tenant-a:ws-1:u1")).Should().BeNull();
        (await _ValueAsync(manager, provider, "tenant-a:ws-10:u1")).Should().Be("t10");
        (await _ValueAsync(manager, provider, "tenant-b:ws-1:u1")).Should().Be("tb");
        _bus.ReceivedCalls().Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_commit_every_scoped_write_with_the_unit_and_announce_only_after_the_commit(
        bool entityFramework
    )
    {
        // given scopes with a stored value for the writes that remove one
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        await _SeedScopesAsync(host.Services.GetRequiredService<IFeatureManager>());
        _bus.ClearReceivedCalls();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when
        await fixture.RunUnitOfWorkAsync(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            async (unit, cancellationToken) =>
            {
                await _WriteScopesAsync(unit.Features, cancellationToken);

                // then nothing is announced while the unit is open
                _bus.ReceivedCalls().Should().BeEmpty();
            },
            AbortToken
        );

        // and the commit stores every write and announces each one
        (await _ReadScopesAsync(host)).Should().Equal(_ScopesAfterWrites);
        _bus.ReceivedCalls().Should().HaveCount(16);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_store_and_announce_every_scoped_write_once_when_the_block_is_rehearsed(
        bool entityFramework
    )
    {
        // given a host that rehearses, as an application does in Test
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework, rehearses: true);
        await _SeedScopesAsync(host.Services.GetRequiredService<IFeatureManager>());
        _bus.ClearReceivedCalls();
        var contexts = host.Services.GetRequiredService<IDbContextFactory<FeaturesDbContext>>();
        await using var db = await contexts.CreateDbContextAsync(AbortToken);
        var passes = 0;

        // when
        await host
            .Services.GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                db,
                async (unit, cancellationToken) =>
                {
                    passes++;
                    await _WriteScopesAsync(unit.Features, cancellationToken);

                    // then the pass that rolled back announced nothing
                    _bus.ReceivedCalls().Should().BeEmpty();
                },
                cancellationToken: AbortToken
            );

        // and the pass that committed stores every write and announces each one once
        passes.Should().Be(2);
        (await _ReadScopesAsync(host)).Should().Equal(_ScopesAfterWrites);
        _bus.ReceivedCalls().Should().HaveCount(16);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_discard_every_scoped_write_when_the_unit_rolls_back(bool entityFramework)
    {
        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        await _SeedScopesAsync(host.Services.GetRequiredService<IFeatureManager>());
        var before = await _ReadScopesAsync(host);
        _bus.ClearReceivedCalls();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when the block throws after its last write
        var act = async () =>
            await fixture.RunUnitOfWorkAsync(
                host.Services.GetRequiredService<IUnitOfWorkFactory>(),
                connection,
                async (unit, cancellationToken) =>
                {
                    await _WriteScopesAsync(unit.Features, cancellationToken);
                    throw new TimeoutException("The block failed.");
                },
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<TimeoutException>();
        (await _ReadScopesAsync(host)).Should().Equal(before).And.HaveCount(4);
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_store_a_value_equal_to_the_inherited_one()
    {
        // given
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when one unit writes the edition value, then the same value for a tenant
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Features.SetForEditionAsync(_FeatureKey, "25", _Edition, cancellationToken: AbortToken);
            await unit.Features.SetForTenantAsync(_FeatureKey, "25", "t1", cancellationToken: AbortToken);
        });

        // then both hold their own row, so a later edition change does not reach the tenant
        (await _StoredAsync(host, FeatureValueProviderNames.Edition, _Edition)).Should().ContainSingle();
        (await _StoredAsync(host, FeatureValueProviderNames.Tenant, "t1")).Should().ContainSingle();
        await manager.SetForEditionAndCommitAsync(_FeatureKey, "50", _Edition);
        (await manager.GetForTenantAsync(_FeatureKey, "t1")).Should().Be("25");

        // and null returns the tenant to its edition
        await manager.SetForTenantAndCommitAsync(_FeatureKey, null, "t1");
        (await _StoredAsync(host, FeatureValueProviderNames.Tenant, "t1")).Should().BeEmpty();
        (await manager.GetForTenantAsync(_FeatureKey, "t1")).Should().Be("50");
    }

    [Fact]
    public async Task should_read_what_the_unit_wrote_through_an_enlisted_read()
    {
        // given
        using var host = await _StartHostAsync();
        var definition = await host
            .Services.GetRequiredService<IFeatureDefinitionManager>()
            .FindAsync(_Feature, AbortToken);
        var tenant = host
            .Services.GetRequiredService<IFeatureValueProviderManager>()
            .ValueProviders.Single(x =>
                string.Equals(x.Name, FeatureValueProviderNames.Tenant, StringComparison.Ordinal)
            );
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _RunAsync(host, connection, async unit =>
        {
            // when
            await unit.Features.SetForTenantAsync(_FeatureKey, "10", "t1", cancellationToken: AbortToken);
            var single = await tenant.GetOrDefaultEnlistedAsync(unit, definition!, "t1", AbortToken);
            var batch = await tenant.GetAllEnlistedAsync(unit, [definition!], "t1", AbortToken);

            // then both see the value the unit has not committed yet
            single.Should().Be("10");
            batch.Should().ContainSingle().Which.Value.Should().Be("10");

            await unit.RollbackAsync();
        });
    }

    [Fact]
    public async Task should_delete_a_scope_with_the_unit_and_clear_its_cache_after_commit()
    {
        // given a committed tenant value the cache already holds
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        await manager.SetForTenantAndCommitAsync(_FeatureKey, "10", "t1");
        (await _TenantAsync(manager)).Should().Be("10");
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Features.DeleteAsync(FeatureValueProviderNames.Tenant, "t1", AbortToken);
        });

        // then
        (await _StoredAsync(host, FeatureValueProviderNames.Tenant, "t1")).Should().BeEmpty();
        (await _TenantAsync(manager)).Should().BeNull();
    }

    [Fact]
    public async Task should_mark_an_observed_unit_not_replayable_and_commit_with_the_callers_transaction()
    {
        // given a transaction the caller commits itself
        using var host = await _StartHostAsync();
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var unit = fixture.EnlistUnitOfWork(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            transaction
        );

        // when
        await unit.Features.SetForTenantAsync(_FeatureKey, "10", "t1", cancellationToken: AbortToken);
        await transaction.CommitAsync(AbortToken);
        await unit.CompleteAsync(AbortToken);

        // then
        unit.IsRetryPrevented.Should().BeTrue();
        (await _StoredAsync(host, FeatureValueProviderNames.Tenant, "t1")).Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_leave_an_observed_unit_replayable_and_usable_when_a_key_does_not_fit(bool entityFramework)
    {
        // given a transaction the caller commits itself
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var unit = fixture.EnlistUnitOfWork(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            transaction
        );

        // when
        var act = () =>
            unit.Features.SetForTenantAsync(_FeatureKey, "10", new string('t', 65), cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*FeatureValuesProviderKeyMaxLength*");
        unit.IsRetryPrevented.Should().BeFalse();
        await unit.Features.SetForTenantAsync(_FeatureKey, "10", "t1", cancellationToken: AbortToken);
        await transaction.CommitAsync(AbortToken);
        await unit.CompleteAsync(AbortToken);
        (await _StoredAsync(host, FeatureValueProviderNames.Tenant, "t1")).Should().ContainSingle();
    }

    [Fact]
    public async Task should_refuse_a_unit_on_another_database_before_writing()
    {
        // given
        using var host = await _StartHostAsync();
        await using var connection = await _OpenAsync(fixture.OtherDatabaseConnectionString);
        await _RunAsync(host, connection, async unit =>
        {
            // when
            var act = () => unit.Features.SetForTenantAsync(_FeatureKey, "10", "t1", cancellationToken: AbortToken);

            // then
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*configured for database*");
            unit.State.Should().Be(UnitOfWorkState.Active);
            (await _StoredAsync(host, FeatureValueProviderNames.Tenant, "t1")).Should().BeEmpty();

            await unit.RollbackAsync();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_commit_a_versioned_save_with_the_callers_own_writes(bool entityFramework)
    {
        // given a group with one stored value, a warm cache, and a table the caller owns
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        await manager.SetForTenantAndCommitAsync(_FeatureKey, "10", "t1");
        (await _TenantAsync(manager)).Should().Be("10");
        var read = await _ReadGroupAsync(manager);
        _bus.ClearReceivedCalls();
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _ExecuteAsync(connection, null, $"CREATE TABLE {_Schema}.orders (id int NOT NULL)");
        string version;

        // when
        await using (var transaction = await connection.BeginTransactionAsync(AbortToken))
        await using (var unit = _Enlist(host, connection, transaction))
        {
            await _ExecuteAsync(connection, transaction, $"INSERT INTO {_Schema}.orders (id) VALUES (1)");
            version = await _SaveAsync(unit, ("20", "30"), read.Version);

            // then nothing shows outside the unit before the commit, and the unit cannot replay without the check
            unit.IsRetryPrevented.Should().BeTrue();
            (await _TenantAsync(manager)).Should().Be("10");
            _bus.ReceivedCalls().Should().BeEmpty();

            await transaction.CommitAsync(AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

        // and the commit publishes the values, the version, the announcement, and the caller's row together
        var stored = await _ReadGroupAsync(manager);
        stored.Values.Select(x => x.Value).Should().Equal("20", "30");
        stored.Version.Should().Be(version).And.NotBe(read.Version);
        (await _TenantAsync(manager)).Should().Be("20");
        _bus.ReceivedCalls().Should().ContainSingle();
        (await _CountOrdersAsync(connection)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_discard_a_versioned_save_when_the_unit_rolls_back(bool entityFramework)
    {
        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        await manager.SetForTenantAndCommitAsync(_FeatureKey, "10", "t1");
        var read = await _ReadGroupAsync(manager);
        _bus.ClearReceivedCalls();
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _ExecuteAsync(connection, null, $"CREATE TABLE {_Schema}.orders (id int NOT NULL)");

        // when
        await using (var transaction = await connection.BeginTransactionAsync(AbortToken))
        await using (var unit = _Enlist(host, connection, transaction))
        {
            await _ExecuteAsync(connection, transaction, $"INSERT INTO {_Schema}.orders (id) VALUES (1)");
            await _SaveAsync(unit, ("20", "30"), read.Version);
            await transaction.RollbackAsync(AbortToken);
            await unit.RollbackAsync();
        }

        // then
        (await _ReadGroupAsync(manager)).Should().BeEquivalentTo(read);
        (await _TenantAsync(manager)).Should().Be("10");
        _bus.ReceivedCalls().Should().BeEmpty();
        (await _CountOrdersAsync(connection)).Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(EveryStoreGroupAndIsolation))]
    public async Task should_let_one_of_two_enlisted_saves_from_the_same_version_succeed(
        bool entityFramework,
        bool stored,
        IsolationLevel isolation
    )
    {
        // given two transactions that both began, and on PostgreSQL took their snapshot, before either saved
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<IFeatureManager>();

        if (stored)
        {
            await manager.SetForTenantAndCommitAsync(_FeatureKey, "10", "t1");
        }

        var read = await _ReadGroupAsync(manager);
        await using var firstConnection = await _OpenAsync(fixture.ConnectionString);
        await using var secondConnection = await _OpenAsync(fixture.ConnectionString);
        await using var firstTransaction = await firstConnection.BeginTransactionAsync(isolation, AbortToken);
        await using var secondTransaction = await secondConnection.BeginTransactionAsync(isolation, AbortToken);
        await _ExecuteAsync(firstConnection, firstTransaction, "SELECT 1");
        await _ExecuteAsync(secondConnection, secondTransaction, "SELECT 1");
        await using var first = _Enlist(host, firstConnection, firstTransaction);
        await using var second = _Enlist(host, secondConnection, secondTransaction);

        // when each sets a different name and leaves the other empty, so over an empty group they write no common row
        await _SaveAsync(first, ("20", null), read.Version);
        var losing = saveSecondAsync();
        await _WaitUntilBlockedAsync(losing);
        await firstTransaction.CommitAsync(AbortToken);
        await first.CompleteAsync(AbortToken);

        // then
        var act = () => losing;
        (await act.Should().ThrowExactlyAsync<VersionMismatchException>())
            .Which.Error.Code.Should()
            .Be("g:feature_version_mismatch");
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal("20", null);

        // Rolls back as soon as the save fails, as a caller does: on SQL Server the winner's cache refresh reads the group
        // after its commit, and would wait for the locks a losing unit still held.
        async Task saveSecondAsync()
        {
            try
            {
                await _SaveAsync(second, (null, "30"), read.Version);
            }
            finally
            {
                await secondTransaction.RollbackAsync(AbortToken);
                await second.RollbackAsync();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_let_the_waiting_save_succeed_when_the_first_unit_rolls_back(bool entityFramework)
    {
        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        var read = await _ReadGroupAsync(manager);
        await using var firstConnection = await _OpenAsync(fixture.ConnectionString);
        await using var secondConnection = await _OpenAsync(fixture.ConnectionString);
        await using var first = await _BeginAsync(host, firstConnection);
        await using var second = await _BeginAsync(host, secondConnection);

        // when
        await _SaveAsync(first, ("20", null), read.Version);
#pragma warning disable CA2025 // False positive: the save is awaited below, before its unit is disposed.
        var waiting = _SaveAsync(second, (null, "30"), read.Version);
#pragma warning restore CA2025
        await _WaitUntilBlockedAsync(waiting);
        await first.RollbackAsync();
        var version = await waiting;
        await second.CompleteAsync(AbortToken);

        // then
        var stored = await _ReadGroupAsync(manager);
        stored.Version.Should().Be(version);
        stored.Values.Select(x => x.Value).Should().Equal(null, "30");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_let_an_enlisted_save_win_over_an_injected_save_from_the_same_version(
        bool entityFramework,
        bool stored
    )
    {
        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<IFeatureManager>();

        if (stored)
        {
            await manager.SetForTenantAndCommitAsync(_FeatureKey, "10", "t1");
        }

        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        Task<string> losing = null!;
        await _RunAsync(host, connection, async unit =>
        {
            // when the injected save starts while the unit holds the group
            await _SaveAsync(unit, ("20", null), read.Version);
            losing = manager.SetVersionedAndCommitAsync(
                _Values((null, "30")),
                FeatureValueProviderNames.Tenant,
                "t1",
                read.Version,
                AbortToken
            );
            await _WaitUntilBlockedAsync(losing);
        });

        // then
        var act = () => losing;
        await act.Should().ThrowExactlyAsync<VersionMismatchException>();
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal("20", null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fail_a_versioned_save_that_waited_for_an_ordinary_write(bool entityFramework)
    {
        // given an ordinary write of a name the group had no value for, not committed yet
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        Task<string> losing = null!;
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Features.SetForTenantAsync(_FeatureKey, "20", "t1", cancellationToken: AbortToken);

            // when a versioned save starts from the version read before it
            losing = manager.SetVersionedAndCommitAsync(
                _Values((null, "30")),
                FeatureValueProviderNames.Tenant,
                "t1",
                read.Version,
                AbortToken
            );
            await _WaitUntilBlockedAsync(losing);
        });

        // then
        var act = () => losing;
        await act.Should().ThrowExactlyAsync<VersionMismatchException>();
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal("20", null);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_fail_a_versioned_save_whose_snapshot_hides_a_newer_write(
        bool entityFramework,
        bool scopeWrittenBefore
    )
    {
        // given a transaction whose snapshot was taken before another write committed, so every read it makes still
        // returns the version the caller holds
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<IFeatureManager>();

        if (scopeWrittenBefore)
        {
            // Cleared again, so only the lock row stays: two writes of one stored value would conflict without it.
            await manager.SetForTenantAndCommitAsync(_FeatureKey, "10", "t1");
            await manager.SetForTenantAndCommitAsync(_FeatureKey, null, "t1");
        }

        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var transaction = await fixture.BeginSnapshotAsync(connection, AbortToken);
        await using var unit = _Enlist(host, connection, transaction);
        await host
            .Services.GetRequiredService<IFeatureValueRecordRepository>()
            .GetListEnlistedAsync(unit, FeatureValueProviderNames.Tenant, "t1", AbortToken);
        await manager.SetForTenantAndCommitAsync(_FeatureKey, "20", "t1");

        // when
        var act = async () => await _SaveAsync(unit, (null, "30"), read.Version);

        // then
        await act.Should().ThrowExactlyAsync<VersionMismatchException>();
        await transaction.RollbackAsync(AbortToken);
        await unit.RollbackAsync();
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal("20", null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_save_two_groups_of_one_scope_one_after_the_other(bool entityFramework)
    {
        // given two groups that share no name
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        var seats = await readAsync(_Feature);
        var exports = await readAsync(_OtherFeature);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        Task<string> waiting = null!;
        await _RunAsync(host, connection, async unit =>
        {
            // when the second save waits for the first
            await unit.Features.SetVersionedAsync(
                new Dictionary<string, string?>(StringComparer.Ordinal) { [_Feature] = "20" },
                FeatureValueProviderNames.Tenant,
                "t1",
                seats.Version,
                AbortToken
            );
            waiting = manager.SetVersionedAndCommitAsync(
                new Dictionary<string, string?>(StringComparer.Ordinal) { [_OtherFeature] = "30" },
                FeatureValueProviderNames.Tenant,
                "t1",
                exports.Version,
                AbortToken
            );
            await _WaitUntilBlockedAsync(waiting);
        });
        await waiting;

        // then
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal("20", "30");

        Task<VersionedFeatureValues> readAsync(string name)
        {
            return manager.GetVersionedAsync(
                [Feature.FromRuntimeName<string?>(name)],
                FeatureValueProviderNames.Tenant,
                "t1",
                cancellationToken: AbortToken
            );
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_never_write_a_row_for_a_name_that_stays_empty(bool entityFramework)
    {
        // given a trigger that counts every row a statement touches in the values table
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _ExecuteAsync(connection, null, $"CREATE TABLE {_Schema}.orders (id int NOT NULL)");

        foreach (var statement in fixture.CountValueWritesSql(_Schema, $"{_Schema}.orders"))
        {
            await _ExecuteAsync(connection, null, statement);
        }

        var read = await _ReadGroupAsync(manager);

        // when one save changes nothing and one sets a single name
        await _RunAsync(host, connection, async unit =>
        {
            var version = await _SaveAsync(unit, (null, null), read.Version);
            await _SaveAsync(unit, ("20", null), version);
        });

        // then
        (await _CountOrdersAsync(connection)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_return_the_checked_version_when_another_write_commits_during_an_unchanged_save(
        bool entityFramework
    )
    {
        // given an ordinary write that commits right after the save read the group to check its version
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        var read = await _ReadGroupAsync(manager);
        using var probe = new CommandProbe(() => manager.SetForTenantAndCommitAsync(_FeatureKey, "20", "t1"));

        // when
        var version = await host
            .Services.GetRequiredService<IFeatureValueRecordRepository>()
            .SaveIfVersionAsync(
                [.. _Group],
                FeatureValueProviderNames.Tenant,
                "t1",
                read.Version,
                [],
                [],
                [],
                AbortToken
            );

        // then the caller does not get the version of values it never saw, so its next save still fails
        probe.Fired.Should().BeTrue();
        version.Should().Be(read.Version).And.NotBe((await _ReadGroupAsync(manager)).Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_hold_the_scope_of_an_unchanged_enlisted_save_until_the_unit_ends(bool entityFramework)
    {
        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<IFeatureManager>();
        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var unit = _Enlist(host, connection, transaction);

        // when a rival saves the same group before the unit that changed nothing ends
        (await _SaveAsync(unit, (null, null), read.Version)).Should().Be(read.Version);
        var waiting = manager.SetVersionedAndCommitAsync(
            _Values((null, "30")),
            FeatureValueProviderNames.Tenant,
            "t1",
            read.Version,
            AbortToken
        );
        await _WaitUntilBlockedAsync(waiting);
        await transaction.CommitAsync(AbortToken);
        await unit.CompleteAsync(AbortToken);
        await waiting;

        // then a replay cannot skip the check either
        unit.IsRetryPrevented.Should().BeTrue();
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal(null, "30");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_keep_saved_definitions_when_a_callers_transaction_scope_rolls_back(bool entityFramework)
    {
        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var definitions = host.Services.GetRequiredService<IFeatureDefinitionRecordRepository>();
        var group = new FeatureGroupDefinitionRecord(Guid.NewGuid(), "Reports", "Reports");
        var feature = new FeatureDefinitionRecord(Guid.NewGuid(), "Reports", _Feature, null, _Feature);

        // when (the reads come first, because one that joined the scope would hold locks the save then waits for)
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            (await definitions.GetGroupsListAsync(AbortToken)).Should().BeEmpty();
            (await definitions.GetFeaturesListAsync(AbortToken)).Should().BeEmpty();
            await definitions.SaveAsync([group], [], [], [feature], [], [], AbortToken);
        }

        // then
        (await definitions.GetFeaturesListAsync(AbortToken)).Should().ContainSingle().Which.Name.Should().Be(_Feature);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_let_a_callers_transaction_scope_commit_when_the_stores_are_read_inside_it(
        bool entityFramework
    )
    {
        // given (the caller's own connection joins the scope, as a repository's connection does)
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var values = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var definitions = host.Services.GetRequiredService<IFeatureDefinitionRecordRepository>();

        // when (a read that joined too would make this a distributed commit, which fails here on either database)
        var act = async () =>
        {
            using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
            await using var connection = await _OpenAsync(fixture.ConnectionString);
            await values.FindAsync(_Feature, FeatureValueProviderNames.Tenant, "t1", AbortToken);
            await values.FindAllAsync(_Feature, FeatureValueProviderNames.Tenant, "t1", AbortToken);
            await values.GetListAsync([.. _Group], FeatureValueProviderNames.Tenant, "t1", AbortToken);
            await values.GetListAsync(FeatureValueProviderNames.Tenant, "t1", AbortToken);
            await definitions.GetGroupsListAsync(AbortToken);
            await definitions.GetFeaturesListAsync(AbortToken);
            scope.Complete();
        };

        // then
        await act.Should().NotThrowAsync();
    }

    /// <summary>
    /// Waits until the database reports <paramref name="sessions"/> sessions blocked by another one, so a test releases
    /// the holder only after its rivals wait. It stops early when a rival already finished, which the assertion reports.
    /// </summary>
    private async Task _WaitUntilBlockedAsync(Task rival, int sessions = 1)
    {
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var command = connection.CreateCommand();
        command.CommandText = fixture.BlockedSessionsSql;

        while (Convert.ToInt32(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture) < sessions)
        {
            rival.IsCompleted.Should().BeFalse("the rival must wait for the unit that holds the scope");
        }
    }

    private static Task<string> _SaveAsync(IUnitOfWork unit, (string? Seats, string? Exports) values, string version)
    {
        return unit.Features.SetVersionedAsync(
            _Values(values),
            FeatureValueProviderNames.Tenant,
            "t1",
            version,
            AbortToken
        );
    }

    private static Dictionary<string, string?> _Values((string? Seats, string? Exports) values)
    {
        return new(StringComparer.Ordinal) { [_Feature] = values.Seats, [_OtherFeature] = values.Exports };
    }

    private static Task<VersionedFeatureValues> _ReadGroupAsync(IFeatureManager manager)
    {
        return manager.GetVersionedAsync(
            [.. _Group.Select(Feature.FromRuntimeName<string?>)],
            FeatureValueProviderNames.Tenant,
            "t1",
            cancellationToken: AbortToken
        );
    }

    private static readonly string[] _ScopeWrites =
    [
        "set",
        "set-all",
        "grant",
        "grant-all",
        "revoke",
        "revoke-all",
        "unset",
        "delete",
    ];

    /// <summary>What <see cref="_WriteScopesAsync"/> leaves over <see cref="_SeedScopesAsync"/>, in reading order.</summary>
    private static readonly string[] _ScopesAfterWrites =
    [
        "tenant-set Reports.Seats=5",
        "tenant-set-all Reports.Exports=7",
        "tenant-set-all Reports.Seats=6",
        "tenant-grant Reports.Seats=true",
        "tenant-grant-all Reports.Exports=true",
        "tenant-grant-all Reports.Seats=true",
        "tenant-revoke Reports.Seats=false",
        "tenant-revoke-all Reports.Exports=false",
        "tenant-revoke-all Reports.Seats=false",
        "edition-set Reports.Seats=5",
        "edition-set-all Reports.Exports=7",
        "edition-set-all Reports.Seats=6",
        "edition-grant Reports.Seats=true",
        "edition-grant-all Reports.Exports=true",
        "edition-grant-all Reports.Seats=true",
        "edition-revoke Reports.Seats=false",
        "edition-revoke-all Reports.Exports=false",
        "edition-revoke-all Reports.Seats=false",
    ];

    private static async Task _SeedScopesAsync(IFeatureManager manager)
    {
        await manager.SetForTenantAndCommitAsync(_FeatureKey, "1", "tenant-unset", AbortToken);
        await manager.SetForTenantAndCommitAsync(_FeatureKey, "1", "tenant-delete", AbortToken);
        await manager.SetForEditionAndCommitAsync(_FeatureKey, "1", "edition-unset", AbortToken);
        await manager.SetForEditionAndCommitAsync(_FeatureKey, "1", "edition-delete", AbortToken);
    }

    /// <summary>Calls each write that names its scope once, every one on a scope of its own.</summary>
    private static async Task _WriteScopesAsync(UnitOfWorkFeatures features, CancellationToken cancellationToken)
    {
        var on = Feature.FromRuntimeName<bool>(_Feature);
        var other = Feature.FromRuntimeName<bool>(_OtherFeature);

        await features.SetForTenantAsync(_FeatureKey, "5", "tenant-set", cancellationToken);
        await features.SetAllForTenantAsync(_Values(("6", "7")), "tenant-set-all", cancellationToken);
        await features.GrantToTenantAsync(on, "tenant-grant", cancellationToken);
        await features.GrantToTenantAsync([on, other], "tenant-grant-all", cancellationToken);
        await features.RevokeFromTenantAsync(on, "tenant-revoke", cancellationToken);
        await features.RevokeFromTenantAsync([on, other], "tenant-revoke-all", cancellationToken);
        await features.UnsetForTenantAsync(_FeatureKey, "tenant-unset", cancellationToken);
        await features.DeleteForTenantAsync("tenant-delete", cancellationToken);

        await features.SetForEditionAsync(_FeatureKey, "5", "edition-set", cancellationToken);
        await features.SetAllForEditionAsync(_Values(("6", "7")), "edition-set-all", cancellationToken);
        await features.GrantToEditionAsync(on, "edition-grant", cancellationToken);
        await features.GrantToEditionAsync([on, other], "edition-grant-all", cancellationToken);
        await features.RevokeFromEditionAsync(on, "edition-revoke", cancellationToken);
        await features.RevokeFromEditionAsync([on, other], "edition-revoke-all", cancellationToken);
        await features.UnsetForEditionAsync(_FeatureKey, "edition-unset", cancellationToken);
        await features.DeleteForEditionAsync("edition-delete", cancellationToken);
    }

    private static async Task<List<string>> _ReadScopesAsync(IHost host)
    {
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        List<string> rows = [];

        foreach (var providerName in new[] { FeatureValueProviderNames.Tenant, FeatureValueProviderNames.Edition })
        {
            foreach (var write in _ScopeWrites)
            {
                var key = $"{providerName.ToLowerInvariant()}-{write}";
                var records = await repository.GetListAsync(providerName, key, AbortToken);
                rows.AddRange(
                    records.OrderBy(x => x.Name, StringComparer.Ordinal).Select(x => $"{key} {x.Name}={x.Value}")
                );
            }
        }

        return rows;
    }

    private IUnitOfWork _Enlist(IHost host, DbConnection connection, DbTransaction transaction)
    {
        return fixture.EnlistUnitOfWork(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            transaction
        );
    }

#pragma warning disable CA2100 // Test SQL over constants.
    private static async Task _ExecuteAsync(DbConnection connection, DbTransaction? transaction, string sql)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private static async Task<int> _CountOrdersAsync(DbConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {_Schema}.orders";

        return Convert.ToInt32(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture);
    }
#pragma warning restore CA2100

    /// <summary>
    /// Returns a host over the tables <see cref="_StartHostAsync"/> created: the same raw-ADO store, or the EF Core store
    /// mapped to them.
    /// </summary>
    private async Task<IHost> _StartStoreHostAsync(bool entityFramework, bool rehearses = false)
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = EnvironmentNames.Test }
        );
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
        builder.Services.AddDbContextFactory<FeaturesDbContext>(options =>
            fixture.UseEntityFrameworkProvider(options, fixture.ConnectionString)
        );
        builder.Services.AddHeadlessFeatures(setup =>
        {
            setup.ConfigureStorage(options => options.Schema = _Schema);

            if (entityFramework)
            {
                setup.UseEntityFramework<FeaturesDbContext>();
            }
            else
            {
                fixture.UseStorage(setup, fixture.ConnectionString);
            }
        });
        _AddFeatureServices(builder.Services);
        builder.Services.AddSingleton(_bus);

        if (rehearses)
        {
            // The test projects turn the rehearsal off for the whole process.
            builder.Services.Configure<UnitOfWorkRehearsalOptions>(options => options.Enabled = true);
        }

        var host = builder.Build();
        await host.StartAsync(AbortToken);

        return host;
    }

    private sealed class FeaturesDbContext(DbContextOptions<FeaturesDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessFeatures(this);
        }
    }

    private async Task<IHost> _StartHostAsync(Action<IServiceCollection>? configureServices = null)
    {
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        var host = fixture.CreateHost(_Schema, configureServices: services =>
        {
            _AddFeatureServices(services);
            configureServices?.Invoke(services);
        });
        await host.StartAsync(AbortToken);

        return host;
    }

    private static void _AddFeatureServices(IServiceCollection services)
    {
        services.AddFeatureDefinitionProvider<SeatsFeatureDefinitionProvider>();
        // The Edition provider reads the edition from the current principal when the key is left out. The principal
        // belongs to no tenant, so a write for a tenant learns that tenant's edition from the resolver instead.
        var principal = Substitute.For<ICurrentPrincipalAccessor>();
        principal.Principal.Returns(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(UserClaimTypes.EditionId, _Edition)]))
        );
        services.AddSingleton(principal);
        var editions = Substitute.For<ITenantEditionResolver>();
        editions.GetEditionIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_Edition);
        services.AddSingleton(editions);
        // The definition manager takes a lock only for the dynamic store, which these hosts leave off.
        services.AddSingleton(Substitute.For<IDistributedLock>());
    }

    private async Task<DbConnection> _OpenAsync(string connectionString)
    {
        var connection = fixture.CreateConnection(connectionString);
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private Task _RunAsync(IHost host, DbConnection connection, Func<IUnitOfWork, Task> operation)
    {
        return fixture.RunUnitOfWorkAsync(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            operation,
            AbortToken
        );
    }

    private ValueTask<IUnitOfWork> _BeginAsync(IHost host, DbConnection connection)
    {
        return fixture.BeginUnitOfWorkAsync(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            AbortToken
        );
    }

    private async Task<string?> _TenantAsync(IFeatureManager manager)
    {
        return await _ValueAsync(manager, FeatureValueProviderNames.Tenant, "t1");
    }

    private static async Task<string?> _ValueAsync(IFeatureManager manager, string providerName, string? providerKey)
    {
        var value = await manager.GetValueAsync(_FeatureKey, providerName, providerKey, fallback: false, AbortToken);

        return value.Value;
    }

    private sealed class WorkspaceFeatureValueProvider(IFeatureValueStore store) : StoreFeatureValueProvider(store)
    {
        public const string ProviderName = "Workspace";

        public override string Name => ProviderName;
    }

    private Task<List<FeatureValueRecord>> _StoredAsync(IHost host, string providerName, string? providerKey)
    {
        return host
            .Services.GetRequiredService<IFeatureValueRecordRepository>()
            .GetListAsync(providerName, providerKey, AbortToken);
    }

    private sealed class SeatsFeatureDefinitionProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context)
        {
            var reports = context.AddGroup("Reports");
            reports.AddChild(_FeatureKey, null);
            reports.AddChild(Feature.FromRuntimeName<string?>(_OtherFeature), null);
        }
    }
}
