// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Transactions;
using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Primitives;
using Headless.Settings;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using IsolationLevel = System.Data.IsolationLevel;

namespace Tests;

#pragma warning disable HF2010 // The tests commit a rival save on purpose while a unit is open, to prove how the two meet.

/// <summary>
/// <c>unit.Settings</c> on every raw-ADO settings provider: a write commits or rolls back with the caller's unit, the
/// value cache keeps its pre-commit value until the unit commits, a value equal to the inherited one is stored, an
/// enlisted read sees what the unit already wrote, and a unit on another database is refused before any write. The
/// versioned scenarios also run on the EF Core store over the same tables: of two saves from one version, one succeeds,
/// whatever the units' isolation. On both stores, a definition save and every read given no unit stay outside a caller's
/// <see cref="TransactionScope" />.
/// </summary>
public abstract class SettingsUnitOfWorkConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : ISettingsStorageFixture
{
    private const string _Schema = "settings_uow";
    private const string _Setting = "App.Theme";
    private static readonly Setting<string?> _SettingKey = new(_Setting, SettingScope.User);
    private const string _OtherSetting = "App.Locale";
    private static readonly Setting<string?> _OtherSettingKey = Setting.FromRuntimeName<string?>(_OtherSetting);
    private static readonly string[] _Group = [_Setting, _OtherSetting];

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
        // given a warm cache that says the global value is unset
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<ISettingManager>();
        (await _GlobalAsync(manager)).Should().BeNull();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Settings.SetGlobalAsync(_SettingKey, "dark", AbortToken);

            // then an owned unit stays replayable, and the cache still holds the pre-commit value
            unit.IsRetryPrevented.Should().BeFalse();
            (await _GlobalAsync(manager)).Should().BeNull();
        });

        // and the committed value is read once the unit committed
        (await _GlobalAsync(manager)).Should().Be("dark");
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
            await unit.Settings.SetGlobalAsync(_SettingKey, "dark", AbortToken);
            await unit.RollbackAsync();
        });

        // then
        (await _StoredAsync(host, SettingValueProviderNames.Global, null)).Should().BeEmpty();
        (await _GlobalAsync(host.Services.GetRequiredService<ISettingManager>())).Should().BeNull();
    }

    [Fact]
    public async Task should_delete_multiple_provider_keys_autonomously_and_inside_a_unit_including_large_batches()
    {
        // given — stored values across multiple tenant keys plus a batch > 2,100 keys (SQL Server parameter ceiling)
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<ISettingManager>();
        await manager.SetForTenantAndCommitAsync(_SettingKey, "v1", "batch-1", AbortToken);
        await manager.SetForTenantAndCommitAsync(_OtherSettingKey, "v2", "batch-2", AbortToken);
        await manager.SetForTenantAndCommitAsync(_SettingKey, "v3", "batch-3", AbortToken);
        await manager.SetForTenantAndCommitAsync(_SettingKey, "keep", "batch-keep", AbortToken);

        // Warm caches
        (await _ValueAsync(manager, SettingValueProviderNames.Tenant, "batch-1")).Should().Be("v1");
        (await _ValueAsync(manager, SettingValueProviderNames.Tenant, "batch-3")).Should().Be("v3");

        // Build > 2,100 distinct keys containing batch-1 and batch-2
        var largeBatch = new List<string>(2_200) { "batch-1", "batch-2" };

        for (var i = 0; i < 2_198; i++)
        {
            largeBatch.Add(string.Create(CultureInfo.InvariantCulture, $"missing-{i}"));
        }

        // when — autonomous multi-key delete over > 2,100 keys removes batch-1 and batch-2
        await manager.DeleteAndCommitAsync(SettingValueProviderNames.Tenant, largeBatch, AbortToken);

        // then
        (await _ValueAsync(manager, SettingValueProviderNames.Tenant, "batch-1")).Should().BeNull();
        (await _StoredAsync(host, SettingValueProviderNames.Tenant, "batch-2")).Should().BeEmpty();
        (await _ValueAsync(manager, SettingValueProviderNames.Tenant, "batch-3")).Should().Be("v3");

        // when — enlisted batch delete of batch-3 rolls back, then commits
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _RunAsync(host, connection, async rolledBack =>
        {
            await rolledBack.Settings.DeleteAsync(SettingValueProviderNames.Tenant, ["batch-3"], AbortToken);
            await rolledBack.RollbackAsync();
        });

        (await _ValueAsync(manager, SettingValueProviderNames.Tenant, "batch-3")).Should().Be("v3");

        await _RunAsync(host, connection, async committed =>
        {
            await committed.Settings.DeleteAsync(SettingValueProviderNames.Tenant, ["batch-3"], AbortToken);
        });

        // then — only batch-keep remains
        (await _ValueAsync(manager, SettingValueProviderNames.Tenant, "batch-3")).Should().BeNull();
        (await _ValueAsync(manager, SettingValueProviderNames.Tenant, "batch-keep")).Should().Be("keep");
    }

    [Fact]
    public async Task should_delete_by_provider_key_prefix_escaping_wildcards_autonomously_and_inside_a_unit()
    {
        // given — composite keys including SQL LIKE wildcards (%, _, [, \) and tenant-prefixed keys
        const string provider = WorkspaceSettingValueProvider.ProviderName;
        using var host = await _StartHostAsync(configureServices: services =>
        {
            services.AddSettingValueProvider<WorkspaceSettingValueProvider>();
            services.AddSingleton(_bus);
        });
        var manager = host.Services.GetRequiredService<ISettingManager>();
        await manager.SetAndCommitAsync(_SettingKey, "a", provider, "ws_1:user-a", AbortToken);
        await manager.SetAndCommitAsync(_OtherSettingKey, "b", provider, "ws_1:user-b", AbortToken);
        await manager.SetAndCommitAsync(_SettingKey, "c", provider, "wsX1:user-c", AbortToken);
        await manager.SetAndCommitAsync(_SettingKey, "d", provider, "ws%1:user-d", AbortToken);
        await manager.SetAndCommitAsync(_SettingKey, "e", provider, "ws_%_a[1]\\:user-e", AbortToken);
        await manager.SetAndCommitAsync(_SettingKey, "f", provider, "ws_XX_a1\\:user-f", AbortToken);
        await manager.SetAndCommitAsync(_SettingKey, "t1", provider, "tenant-a:ws-1:u1", AbortToken);
        await manager.SetAndCommitAsync(_SettingKey, "t10", provider, "tenant-a:ws-10:u1", AbortToken);
        await manager.SetAndCommitAsync(_SettingKey, "tb", provider, "tenant-b:ws-1:u1", AbortToken);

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
            await rolledBack.Settings.DeleteByProviderKeyPrefixAsync(provider, "tenant-a:ws-1:", AbortToken);
            await rolledBack.RollbackAsync();
        });

        (await _ValueAsync(manager, provider, "tenant-a:ws-1:u1")).Should().Be("t1");
        _bus.ReceivedCalls().Should().BeEmpty();

        // when — enlisted prefix delete commits: only tenant-a:ws-1:* is removed and announced after commit
        await _RunAsync(host, connection, async committed =>
        {
            await committed.Settings.DeleteByProviderKeyPrefixAsync(provider, "tenant-a:ws-1:", AbortToken);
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
        await _SeedScopesAsync(host.Services.GetRequiredService<ISettingManager>());
        _bus.ClearReceivedCalls();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when
        await fixture.RunUnitOfWorkAsync(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            async (unit, cancellationToken) =>
            {
                await _WriteScopesAsync(unit.Settings, cancellationToken);

                // then nothing is announced while the unit is open
                _bus.ReceivedCalls().Should().BeEmpty();
            },
            AbortToken
        );

        // and the commit stores every write and announces each one
        (await _ReadScopesAsync(host)).Should().Equal(_ScopesAfterWrites);
        _bus.ReceivedCalls().Should().HaveCount(8);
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
        await _SeedScopesAsync(host.Services.GetRequiredService<ISettingManager>());
        _bus.ClearReceivedCalls();
        var contexts = host.Services.GetRequiredService<IDbContextFactory<SettingsDbContext>>();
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
                    await _WriteScopesAsync(unit.Settings, cancellationToken);

                    // then the pass that rolled back announced nothing
                    _bus.ReceivedCalls().Should().BeEmpty();
                },
                cancellationToken: AbortToken
            );

        // and the pass that committed stores every write and announces each one once
        passes.Should().Be(2);
        (await _ReadScopesAsync(host)).Should().Equal(_ScopesAfterWrites);
        _bus.ReceivedCalls().Should().HaveCount(8);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_discard_every_scoped_write_when_the_unit_rolls_back(bool entityFramework)
    {
        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        await _SeedScopesAsync(host.Services.GetRequiredService<ISettingManager>());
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
                    await _WriteScopesAsync(unit.Settings, cancellationToken);
                    throw new TimeoutException("The block failed.");
                },
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<TimeoutException>();
        (await _ReadScopesAsync(host)).Should().Equal(before).And.HaveCount(3);
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_store_a_value_equal_to_the_inherited_one()
    {
        // given
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<ISettingManager>();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when one unit writes the global value, then the same value for a tenant and a user
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Settings.SetGlobalAsync(_SettingKey, "dark", AbortToken);
            await unit.Settings.SetForTenantAsync(_SettingKey, "dark", "t1", cancellationToken: AbortToken);
            await unit.Settings.SetForUserAsync(_SettingKey, "dark", "u1", cancellationToken: AbortToken);
        });

        // then every scope holds its own row, so a later global change reaches neither of the other two
        (await _StoredAsync(host, SettingValueProviderNames.Global, null)).Should().ContainSingle();
        (await _StoredAsync(host, SettingValueProviderNames.Tenant, "t1")).Should().ContainSingle();
        (await _StoredAsync(host, SettingValueProviderNames.User, "u1")).Should().ContainSingle();
        await manager.SetGlobalAndCommitAsync(_SettingKey, "light", AbortToken);
        (await manager.GetForTenantAsync(_SettingKey, "t1", cancellationToken: AbortToken)).Should().Be("dark");
        (await manager.GetForUserAsync(_SettingKey, "u1", cancellationToken: AbortToken)).Should().Be("dark");

        // and null returns the tenant to the inherited value
        await manager.SetForTenantAndCommitAsync(_SettingKey, null, "t1", cancellationToken: AbortToken);
        (await _StoredAsync(host, SettingValueProviderNames.Tenant, "t1")).Should().BeEmpty();
        (await manager.GetForTenantAsync(_SettingKey, "t1", cancellationToken: AbortToken)).Should().Be("light");
    }

    [Fact]
    public async Task should_read_what_the_unit_wrote_through_an_enlisted_read()
    {
        // given
        using var host = await _StartHostAsync();
        var definition = await host
            .Services.GetRequiredService<ISettingDefinitionManager>()
            .FindAsync(_Setting, AbortToken);
        var global = host
            .Services.GetRequiredService<ISettingValueProviderManager>()
            .Providers.Single(x => string.Equals(x.Name, SettingValueProviderNames.Global, StringComparison.Ordinal));
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _RunAsync(host, connection, async unit =>
        {
            // when
            await unit.Settings.SetGlobalAsync(_SettingKey, "dark", AbortToken);
            var single = await global.GetOrDefaultEnlistedAsync(unit, definition!, providerKey: null, AbortToken);
            var batch = await global.GetAllEnlistedAsync(unit, [definition!], providerKey: null, AbortToken);

            // then both see the value the unit has not committed yet
            single.Should().Be("dark");
            batch.Should().ContainSingle().Which.Value.Should().Be("dark");

            await unit.RollbackAsync();
        });
    }

    [Fact]
    public async Task should_delete_a_scope_with_the_unit_and_clear_its_cache_after_commit()
    {
        // given a committed tenant value the cache already holds
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<ISettingManager>();
        await manager.SetForTenantAndCommitAsync(_SettingKey, "light", "t1", cancellationToken: AbortToken);
        (await _TenantAsync(manager)).Should().Be("light");
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Settings.DeleteAsync(SettingValueProviderNames.Tenant, "t1", AbortToken);
        });

        // then
        (await _StoredAsync(host, SettingValueProviderNames.Tenant, "t1")).Should().BeEmpty();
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
        await unit.Settings.SetGlobalAsync(_SettingKey, "dark", AbortToken);
        await transaction.CommitAsync(AbortToken);
        await unit.CompleteAsync(AbortToken);

        // then
        unit.IsRetryPrevented.Should().BeTrue();
        (await _StoredAsync(host, SettingValueProviderNames.Global, null)).Should().ContainSingle();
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
            unit.Settings.SetForTenantAsync(_SettingKey, "dark", new string('t', 65), cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*SettingValuesProviderKeyMaxLength*");
        unit.IsRetryPrevented.Should().BeFalse();
        await unit.Settings.SetForTenantAsync(_SettingKey, "dark", "t1", cancellationToken: AbortToken);
        await transaction.CommitAsync(AbortToken);
        await unit.CompleteAsync(AbortToken);
        (await _StoredAsync(host, SettingValueProviderNames.Tenant, "t1")).Should().ContainSingle();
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
            var act = () => unit.Settings.SetGlobalAsync(_SettingKey, "dark", AbortToken);

            // then
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*configured for database*");
            unit.State.Should().Be(UnitOfWorkState.Active);
            (await _StoredAsync(host, SettingValueProviderNames.Global, null)).Should().BeEmpty();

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
        var manager = host.Services.GetRequiredService<ISettingManager>();
        await manager.SetForTenantAndCommitAsync(_SettingKey, "light", "t1", cancellationToken: AbortToken);
        (await _TenantAsync(manager)).Should().Be("light");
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
            version = await _SaveAsync(unit, ("dark", "ar"), read.Version);

            // then nothing shows outside the unit before the commit, and the unit cannot replay without the check
            unit.IsRetryPrevented.Should().BeTrue();
            (await _TenantAsync(manager)).Should().Be("light");
            _bus.ReceivedCalls().Should().BeEmpty();

            await transaction.CommitAsync(AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

        // and the commit publishes the values, the version, the announcement, and the caller's row together
        var stored = await _ReadGroupAsync(manager);
        stored.Values.Select(x => x.Value).Should().Equal("dark", "ar");
        stored.Version.Should().Be(version).And.NotBe(read.Version);
        (await _TenantAsync(manager)).Should().Be("dark");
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
        var manager = host.Services.GetRequiredService<ISettingManager>();
        await manager.SetForTenantAndCommitAsync(_SettingKey, "light", "t1", cancellationToken: AbortToken);
        var read = await _ReadGroupAsync(manager);
        _bus.ClearReceivedCalls();
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _ExecuteAsync(connection, null, $"CREATE TABLE {_Schema}.orders (id int NOT NULL)");

        // when
        await using (var transaction = await connection.BeginTransactionAsync(AbortToken))
        await using (var unit = _Enlist(host, connection, transaction))
        {
            await _ExecuteAsync(connection, transaction, $"INSERT INTO {_Schema}.orders (id) VALUES (1)");
            await _SaveAsync(unit, ("dark", "ar"), read.Version);
            await transaction.RollbackAsync(AbortToken);
            await unit.RollbackAsync();
        }

        // then
        (await _ReadGroupAsync(manager)).Should().BeEquivalentTo(read);
        (await _TenantAsync(manager)).Should().Be("light");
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
        var manager = host.Services.GetRequiredService<ISettingManager>();

        if (stored)
        {
            await manager.SetForTenantAndCommitAsync(_SettingKey, "light", "t1", cancellationToken: AbortToken);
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
        await _SaveAsync(first, ("dark", null), read.Version);
        var losing = saveSecondAsync();
        await _WaitUntilBlockedAsync(losing);
        await firstTransaction.CommitAsync(AbortToken);
        await first.CompleteAsync(AbortToken);

        // then
        var act = () => losing;
        (await act.Should().ThrowExactlyAsync<VersionMismatchException>())
            .Which.Error.Code.Should()
            .Be("g:setting_version_mismatch");
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal("dark", null);

        // Rolls back as soon as the save fails, as a caller does: on SQL Server the winner's cache refresh reads the group
        // after its commit, and would wait for the locks a losing unit still held.
        async Task saveSecondAsync()
        {
            try
            {
                await _SaveAsync(second, (null, "ar"), read.Version);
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
        var manager = host.Services.GetRequiredService<ISettingManager>();
        var read = await _ReadGroupAsync(manager);
        await using var firstConnection = await _OpenAsync(fixture.ConnectionString);
        await using var secondConnection = await _OpenAsync(fixture.ConnectionString);
        await using var first = await _BeginAsync(host, firstConnection);
        await using var second = await _BeginAsync(host, secondConnection);

        // when
        await _SaveAsync(first, ("dark", null), read.Version);
#pragma warning disable CA2025 // False positive: the save is awaited below, before its unit is disposed.
        var waiting = _SaveAsync(second, (null, "ar"), read.Version);
#pragma warning restore CA2025
        await _WaitUntilBlockedAsync(waiting);
        await first.RollbackAsync();
        var version = await waiting;
        await second.CompleteAsync(AbortToken);

        // then
        var stored = await _ReadGroupAsync(manager);
        stored.Version.Should().Be(version);
        stored.Values.Select(x => x.Value).Should().Equal(null, "ar");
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
        var manager = host.Services.GetRequiredService<ISettingManager>();

        if (stored)
        {
            await manager.SetForTenantAndCommitAsync(_SettingKey, "light", "t1", cancellationToken: AbortToken);
        }

        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        Task<string> losing = null!;
        await _RunAsync(host, connection, async unit =>
        {
            // when the injected save starts while the unit holds the group
            await _SaveAsync(unit, ("dark", null), read.Version);
            losing = manager.SetVersionedAndCommitAsync(
                _Values((null, "ar")),
                SettingValueProviderNames.Tenant,
                "t1",
                read.Version,
                AbortToken
            );
            await _WaitUntilBlockedAsync(losing);
        });

        // then
        var act = () => losing;
        await act.Should().ThrowExactlyAsync<VersionMismatchException>();
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal("dark", null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fail_a_versioned_save_that_waited_for_an_ordinary_write(bool entityFramework)
    {
        // given an ordinary write of a name the group had no value for, not committed yet
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<ISettingManager>();
        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        Task<string> losing = null!;
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Settings.SetForTenantAsync(_SettingKey, "dark", "t1", cancellationToken: AbortToken);

            // when a versioned save starts from the version read before it
            losing = manager.SetVersionedAndCommitAsync(
                _Values((null, "ar")),
                SettingValueProviderNames.Tenant,
                "t1",
                read.Version,
                AbortToken
            );
            await _WaitUntilBlockedAsync(losing);
        });

        // then
        var act = () => losing;
        await act.Should().ThrowExactlyAsync<VersionMismatchException>();
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal("dark", null);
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
        var manager = host.Services.GetRequiredService<ISettingManager>();

        if (scopeWrittenBefore)
        {
            // Cleared again, so only the lock row stays: two writes of one stored value would conflict without it.
            await manager.SetForTenantAndCommitAsync(_SettingKey, "light", "t1", cancellationToken: AbortToken);
            await manager.SetForTenantAndCommitAsync(_SettingKey, null, "t1", cancellationToken: AbortToken);
        }

        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var transaction = await fixture.BeginSnapshotAsync(connection, AbortToken);
        await using var unit = _Enlist(host, connection, transaction);
        await host
            .Services.GetRequiredService<ISettingValueRecordRepository>()
            .GetListEnlistedAsync(unit, SettingValueProviderNames.Tenant, "t1", AbortToken);
        await manager.SetForTenantAndCommitAsync(_SettingKey, "dark", "t1", cancellationToken: AbortToken);

        // when
        var act = async () => await _SaveAsync(unit, (null, "ar"), read.Version);

        // then
        await act.Should().ThrowExactlyAsync<VersionMismatchException>();
        await transaction.RollbackAsync(AbortToken);
        await unit.RollbackAsync();
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal("dark", null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_save_two_groups_of_one_scope_one_after_the_other(bool entityFramework)
    {
        // given two groups that share no name
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var manager = host.Services.GetRequiredService<ISettingManager>();
        var theme = await readAsync(_Setting);
        var locale = await readAsync(_OtherSetting);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        Task<string> waiting = null!;
        await _RunAsync(host, connection, async unit =>
        {
            // when the second save waits for the first
            await unit.Settings.SetVersionedAsync(
                new Dictionary<string, string?>(StringComparer.Ordinal) { [_Setting] = "dark" },
                SettingValueProviderNames.Tenant,
                "t1",
                theme.Version,
                AbortToken
            );
            waiting = manager.SetVersionedAndCommitAsync(
                new Dictionary<string, string?>(StringComparer.Ordinal) { [_OtherSetting] = "ar" },
                SettingValueProviderNames.Tenant,
                "t1",
                locale.Version,
                AbortToken
            );
            await _WaitUntilBlockedAsync(waiting);
        });
        await waiting;

        // then
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal("dark", "ar");

        Task<VersionedSettingValues> readAsync(string name)
        {
            return manager.GetVersionedAsync(
                [Setting.FromRuntimeName<string?>(name)],
                SettingValueProviderNames.Tenant,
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
        var manager = host.Services.GetRequiredService<ISettingManager>();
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
            await _SaveAsync(unit, ("dark", null), version);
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
        var manager = host.Services.GetRequiredService<ISettingManager>();
        var read = await _ReadGroupAsync(manager);
        using var probe = new CommandProbe(() =>
            manager.SetForTenantAndCommitAsync(_SettingKey, "dark", "t1", cancellationToken: AbortToken)
        );

        // when
        var version = await host
            .Services.GetRequiredService<ISettingValueRecordRepository>()
            .SaveIfVersionAsync(
                [.. _Group],
                SettingValueProviderNames.Tenant,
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
        var manager = host.Services.GetRequiredService<ISettingManager>();
        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var unit = _Enlist(host, connection, transaction);

        // when a rival saves the same group before the unit that changed nothing ends
        (await _SaveAsync(unit, (null, null), read.Version)).Should().Be(read.Version);
        var waiting = manager.SetVersionedAndCommitAsync(
            _Values((null, "ar")),
            SettingValueProviderNames.Tenant,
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
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal(null, "ar");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_keep_saved_definitions_when_a_callers_transaction_scope_rolls_back(bool entityFramework)
    {
        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(entityFramework);
        var definitions = host.Services.GetRequiredService<ISettingDefinitionRecordRepository>();
        var definition = new SettingDefinitionRecord(
            Guid.NewGuid(),
            _Setting,
            _Setting,
            description: null,
            defaultValue: null,
            providers: null,
            isVisibleToClients: false,
            isInherited: true,
            isEncrypted: false,
            SettingScope.Tenant
        );

        // when (the read comes first, because one that joined the scope would hold locks the save then waits for)
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            (await definitions.GetListAsync(AbortToken)).Should().BeEmpty();
            await definitions.SaveAsync([definition], [], [], AbortToken);
        }

        // then
        (await definitions.GetListAsync(AbortToken)).Should().ContainSingle().Which.Name.Should().Be(_Setting);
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
        var values = host.Services.GetRequiredService<ISettingValueRecordRepository>();
        var definitions = host.Services.GetRequiredService<ISettingDefinitionRecordRepository>();

        // when (a read that joined too would make this a distributed commit, which fails here on either database)
        var act = async () =>
        {
            using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
            await using var connection = await _OpenAsync(fixture.ConnectionString);
            await values.FindAsync(_Setting, SettingValueProviderNames.Tenant, "t1", AbortToken);
            await values.FindAllAsync(_Setting, SettingValueProviderNames.Tenant, "t1", AbortToken);
            await values.GetListAsync([.. _Group], SettingValueProviderNames.Tenant, "t1", AbortToken);
            await values.GetListAsync(SettingValueProviderNames.Tenant, "t1", AbortToken);
            await definitions.GetListAsync(AbortToken);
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

    private static Task<string> _SaveAsync(IUnitOfWork unit, (string? Theme, string? Locale) values, string version)
    {
        return unit.Settings.SetVersionedAsync(
            _Values(values),
            SettingValueProviderNames.Tenant,
            "t1",
            version,
            AbortToken
        );
    }

    private static Dictionary<string, string?> _Values((string? Theme, string? Locale) values)
    {
        return new(StringComparer.Ordinal) { [_Setting] = values.Theme, [_OtherSetting] = values.Locale };
    }

    private static Task<VersionedSettingValues> _ReadGroupAsync(ISettingManager manager)
    {
        return manager.GetVersionedAsync(
            [.. _Group.Select(name => Setting.FromRuntimeName<string?>(name))],
            SettingValueProviderNames.Tenant,
            "t1",
            cancellationToken: AbortToken
        );
    }

    /// <summary>What <see cref="_WriteScopesAsync"/> leaves over <see cref="_SeedScopesAsync"/>, in reading order.</summary>
    private static readonly string[] _ScopesAfterWrites =
    [
        " App.Theme=dark",
        "tenant-set App.Theme=blue",
        "tenant-set-all App.Locale=ar",
        "tenant-set-all App.Theme=red",
        "user-set App.Theme=blue",
        "user-set-all App.Locale=ar",
        "user-set-all App.Theme=red",
    ];

    private static async Task _SeedScopesAsync(ISettingManager manager)
    {
        await manager.SetGlobalAndCommitAsync(_OtherSettingKey, "en", AbortToken);
        await manager.SetForTenantAndCommitAsync(_SettingKey, "light", "tenant-unset", AbortToken);
        await manager.SetForUserAndCommitAsync(_SettingKey, "light", "user-unset", AbortToken);
    }

    /// <summary>Calls each write that names its scope once, every one on a scope of its own.</summary>
    private static async Task _WriteScopesAsync(UnitOfWorkSettings settings, CancellationToken cancellationToken)
    {
        await settings.SetAllGlobalAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { [_Setting] = "dark" },
            cancellationToken
        );
        await settings.UnsetGlobalAsync(_OtherSettingKey, cancellationToken);

        await settings.SetForTenantAsync(_SettingKey, "blue", "tenant-set", cancellationToken);
        await settings.SetAllForTenantAsync(_Values(("red", "ar")), "tenant-set-all", cancellationToken);
        await settings.UnsetForTenantAsync(_SettingKey, "tenant-unset", cancellationToken);

        await settings.SetForUserAsync(_SettingKey, "blue", "user-set", cancellationToken);
        await settings.SetAllForUserAsync(_Values(("red", "ar")), "user-set-all", cancellationToken);
        await settings.UnsetForUserAsync(_SettingKey, "user-unset", cancellationToken);
    }

    private static async Task<List<string>> _ReadScopesAsync(IHost host)
    {
        (string Provider, string? Key)[] scopes =
        [
            (SettingValueProviderNames.Global, null),
            (SettingValueProviderNames.Tenant, "tenant-set"),
            (SettingValueProviderNames.Tenant, "tenant-set-all"),
            (SettingValueProviderNames.Tenant, "tenant-unset"),
            (SettingValueProviderNames.User, "user-set"),
            (SettingValueProviderNames.User, "user-set-all"),
            (SettingValueProviderNames.User, "user-unset"),
        ];
        var repository = host.Services.GetRequiredService<ISettingValueRecordRepository>();
        List<string> rows = [];

        foreach (var (provider, key) in scopes)
        {
            var records = await repository.GetListAsync(provider, key, AbortToken);
            rows.AddRange(
                records.OrderBy(x => x.Name, StringComparer.Ordinal).Select(x => $"{key} {x.Name}={x.Value}")
            );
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
        builder.Services.AddDbContextFactory<SettingsDbContext>(options =>
            fixture.UseEntityFrameworkProvider(options, fixture.ConnectionString)
        );
        builder.Services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureStorage(options => options.Schema = _Schema);

            if (entityFramework)
            {
                setup.UseEntityFramework<SettingsDbContext>();
            }
            else
            {
                fixture.UseStorage(setup, fixture.ConnectionString);
            }
        });
        builder.Services.AddSettingDefinitionProvider<ThemeSettingDefinitionProvider>();
        builder.Services.AddSingleton(Substitute.For<IDistributedLock>());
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

    private sealed class SettingsDbContext(DbContextOptions<SettingsDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessSettings(this);
        }
    }

    private async Task<IHost> _StartHostAsync(Action<IServiceCollection>? configureServices = null)
    {
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        var host = fixture.CreateHost(_Schema, configureServices: services =>
        {
            services.AddSettingDefinitionProvider<ThemeSettingDefinitionProvider>();
            // The definition manager takes a lock only for the dynamic store, which these hosts leave off.
            services.AddSingleton(Substitute.For<IDistributedLock>());
            configureServices?.Invoke(services);
        });
        await host.StartAsync(AbortToken);

        return host;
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

    private async Task<string?> _GlobalAsync(ISettingManager manager)
    {
        var value = await manager.GetValueAsync(
            _SettingKey,
            SettingValueProviderNames.Global,
            providerKey: null,
            fallback: false,
            AbortToken
        );

        return value.Value;
    }

    private async Task<string?> _TenantAsync(ISettingManager manager)
    {
        return await _ValueAsync(manager, SettingValueProviderNames.Tenant, "t1");
    }

    private static async Task<string?> _ValueAsync(ISettingManager manager, string providerName, string? providerKey)
    {
        var value = await manager.GetValueAsync(_SettingKey, providerName, providerKey, fallback: false, AbortToken);

        return value.Value;
    }

    private sealed class WorkspaceSettingValueProvider(ISettingValueStore store) : StoreSettingValueProvider(store)
    {
        public const string ProviderName = "Workspace";

        public override string Name => ProviderName;

        public override SettingScope Scope => SettingScope.User;
    }

    private Task<List<SettingValueRecord>> _StoredAsync(IHost host, string providerName, string? providerKey)
    {
        return host
            .Services.GetRequiredService<ISettingValueRecordRepository>()
            .GetListAsync(providerName, providerKey, AbortToken);
    }

    private sealed class ThemeSettingDefinitionProvider : ISettingDefinitionProvider
    {
        public void Define(ISettingDefinitionContext context)
        {
            context.Add(_SettingKey, null);
            context.Add(_OtherSettingKey, null);
        }
    }
}
