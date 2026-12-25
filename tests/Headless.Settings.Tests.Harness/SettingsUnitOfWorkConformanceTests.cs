// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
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

namespace Tests;

/// <summary>
/// <c>unit.Settings</c> on every raw-ADO settings provider: a write commits or rolls back with the caller's unit, the
/// value cache keeps its pre-commit value until the unit commits, a value equal to the inherited one is stored, an
/// enlisted read sees what the unit already wrote, and a unit on another database is refused before any write. The
/// versioned scenarios also run on the EF Core store over the same tables: of two saves from one version, one succeeds,
/// whatever the units' isolation.
/// </summary>
public abstract class SettingsUnitOfWorkConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : ISettingsStorageFixture
{
    private const string _Schema = "settings_uow";
    private const string _Setting = "App.Theme";
    private const string _OtherSetting = "App.Locale";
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
        await using (var unit = await _BeginAsync(host, connection))
        {
            await unit.Settings.SetGlobalAsync(_Setting, "dark", AbortToken);

            // then an owned unit stays replayable, and the cache still holds the pre-commit value
            unit.IsRetryPrevented.Should().BeFalse();
            (await _GlobalAsync(manager)).Should().BeNull();

            await unit.CompleteAsync(AbortToken);
        }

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
        await using (var unit = await _BeginAsync(host, connection))
        {
            await unit.Settings.SetGlobalAsync(_Setting, "dark", AbortToken);
            await unit.RollbackAsync();
        }

        // then
        (await _StoredAsync(host, SettingValueProviderNames.Global, null)).Should().BeEmpty();
        (await _GlobalAsync(host.Services.GetRequiredService<ISettingManager>())).Should().BeNull();
    }

    [Fact]
    public async Task should_store_a_value_equal_to_the_inherited_one()
    {
        // given
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<ISettingManager>();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when one unit writes the global value, then the same value for a tenant and a user
        await using (var unit = await _BeginAsync(host, connection))
        {
            await unit.Settings.SetGlobalAsync(_Setting, "dark", AbortToken);
            await unit.Settings.SetForTenantAsync(_Setting, "dark", "t1", cancellationToken: AbortToken);
            await unit.Settings.SetForUserAsync(_Setting, "dark", "u1", cancellationToken: AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

        // then every scope holds its own row, so a later global change reaches neither of the other two
        (await _StoredAsync(host, SettingValueProviderNames.Global, null)).Should().ContainSingle();
        (await _StoredAsync(host, SettingValueProviderNames.Tenant, "t1")).Should().ContainSingle();
        (await _StoredAsync(host, SettingValueProviderNames.User, "u1")).Should().ContainSingle();
        await manager.SetGlobalAsync(_Setting, "light", AbortToken);
        (await manager.GetForTenantAsync(_Setting, "t1", cancellationToken: AbortToken)).Should().Be("dark");
        (await manager.GetForUserAsync(_Setting, "u1", cancellationToken: AbortToken)).Should().Be("dark");

        // and null returns the tenant to the inherited value
        await manager.SetForTenantAsync(_Setting, null, "t1", cancellationToken: AbortToken);
        (await _StoredAsync(host, SettingValueProviderNames.Tenant, "t1")).Should().BeEmpty();
        (await manager.GetForTenantAsync(_Setting, "t1", cancellationToken: AbortToken)).Should().Be("light");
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
        await using var unit = await _BeginAsync(host, connection);

        // when
        await unit.Settings.SetGlobalAsync(_Setting, "dark", AbortToken);
        var single = await global.GetOrDefaultEnlistedAsync(unit, definition!, providerKey: null, AbortToken);
        var batch = await global.GetAllEnlistedAsync(unit, [definition!], providerKey: null, AbortToken);

        // then both see the value the unit has not committed yet
        single.Should().Be("dark");
        batch.Should().ContainSingle().Which.Value.Should().Be("dark");
    }

    [Fact]
    public async Task should_delete_a_scope_with_the_unit_and_clear_its_cache_after_commit()
    {
        // given a committed tenant value the cache already holds
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<ISettingManager>();
        await manager.SetForTenantAsync(_Setting, "light", "t1", cancellationToken: AbortToken);
        (await _TenantAsync(manager)).Should().Be("light");
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when
        await using (var unit = await _BeginAsync(host, connection))
        {
            await unit.Settings.DeleteAsync(SettingValueProviderNames.Tenant, "t1", AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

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
        await unit.Settings.SetGlobalAsync(_Setting, "dark", AbortToken);
        await transaction.CommitAsync(AbortToken);
        await unit.CompleteAsync(AbortToken);

        // then
        unit.IsRetryPrevented.Should().BeTrue();
        (await _StoredAsync(host, SettingValueProviderNames.Global, null)).Should().ContainSingle();
    }

    [Fact]
    public async Task should_refuse_a_unit_on_another_database_before_writing()
    {
        // given
        using var host = await _StartHostAsync();
        await using var connection = await _OpenAsync(fixture.OtherDatabaseConnectionString);
        await using var unit = await _BeginAsync(host, connection);

        // when
        var act = () => unit.Settings.SetGlobalAsync(_Setting, "dark", AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*configured for database*");
        unit.State.Should().Be(UnitOfWorkState.Active);
        (await _StoredAsync(host, SettingValueProviderNames.Global, null)).Should().BeEmpty();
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
        await manager.SetForTenantAsync(_Setting, "light", "t1", cancellationToken: AbortToken);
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
        await manager.SetForTenantAsync(_Setting, "light", "t1", cancellationToken: AbortToken);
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
            await manager.SetForTenantAsync(_Setting, "light", "t1", cancellationToken: AbortToken);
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
            await manager.SetForTenantAsync(_Setting, "light", "t1", cancellationToken: AbortToken);
        }

        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var unit = await _BeginAsync(host, connection);

        // when the injected save starts while the unit holds the group
        await _SaveAsync(unit, ("dark", null), read.Version);
        var losing = manager.SetVersionedAsync(
            _Values((null, "ar")),
            SettingValueProviderNames.Tenant,
            "t1",
            read.Version,
            AbortToken
        );
        await unit.CompleteAsync(AbortToken);

        // then
        var act = () => losing;
        await act.Should().ThrowExactlyAsync<VersionMismatchException>();
        (await _ReadGroupAsync(manager)).Values.Select(x => x.Value).Should().Equal("dark", null);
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
        return manager.GetVersionedAsync(_Group, SettingValueProviderNames.Tenant, "t1", cancellationToken: AbortToken);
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
    private async Task<IHost> _StartStoreHostAsync(bool entityFramework)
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

    private async Task<IHost> _StartHostAsync()
    {
        await using (var connection = await _OpenAsync(fixture.ConnectionString))
        {
            // The fixture drops only the feature's own tables, and SQL Server keeps a schema that still owns another one.
            await _ExecuteAsync(connection, null, $"DROP TABLE IF EXISTS {_Schema}.orders");
        }

        await fixture.DropSchemaAsync(_Schema, AbortToken);
        var host = fixture.CreateHost(_Schema, configureServices: services =>
        {
            services.AddSettingDefinitionProvider<ThemeSettingDefinitionProvider>();
            // The definition manager takes a lock only for the dynamic store, which these hosts leave off.
            services.AddSingleton(Substitute.For<IDistributedLock>());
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
        var value = await manager.GetAsync(
            _Setting,
            SettingValueProviderNames.Global,
            providerKey: null,
            fallback: false,
            AbortToken
        );

        return value.Value;
    }

    private async Task<string?> _TenantAsync(ISettingManager manager)
    {
        var value = await manager.GetAsync(
            _Setting,
            SettingValueProviderNames.Tenant,
            "t1",
            fallback: false,
            AbortToken
        );

        return value.Value;
    }

    private Task<List<SettingValueRecord>> _StoredAsync(IHost host, string providerName, string? providerKey)
    {
        return host
            .Services.GetRequiredService<ISettingValueRecordRepository>()
            .GetListAsync(providerName, providerKey, AbortToken);
    }

    [UsedImplicitly]
    private sealed class ThemeSettingDefinitionProvider : ISettingDefinitionProvider
    {
        public void Define(ISettingDefinitionContext context)
        {
            context.Add(new SettingDefinitionCreateOptions { Name = _Setting });
            context.Add(new SettingDefinitionCreateOptions { Name = _OtherSetting });
        }
    }
}
