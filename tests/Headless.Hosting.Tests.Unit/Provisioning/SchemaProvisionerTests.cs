// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tests.Initialization;

namespace Tests.Provisioning;

public sealed class SchemaProvisionerTests : TestBase, IDisposable
{
    private readonly SqliteSchemaDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task should_offer_one_schema_resource_per_contribution_and_fail_verify_until_provisioned()
    {
        // given
        await using var provider = _Provider(_db.Contribution("Widgets", "s", _CreateWidgets));
        var resource = await _SingleAsync(provider);

        // when
        var beforeSetup = () => resource.VerifyAsync(AbortToken);

        // then
        resource.Kind.Should().Be("Schema");
        resource.Name.Should().Be("Sqlite/s/Widgets");
        await beforeSetup
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage("Steps 1 of Widgets are not applied. Run 'resources provision'*");
    }

    [Fact]
    public async Task should_create_the_tables_on_provision_so_verify_passes_and_status_count_the_steps()
    {
        // given
        await using var provider = _Provider(_db.Contribution("Widgets", "s", _CreateWidgets));

        // when
        await provider.ProvisionResourcesAsync(AbortToken);

        // then
        _db.Execute("INSERT INTO s_widgets (id) VALUES (1)");
        var resource = await _SingleAsync(provider);
        await resource.VerifyAsync(AbortToken);
        var status = await resource.GetStatusAsync(AbortToken);
        status
            .Should()
            .Equal(
                new("steps", "1"),
                new("applied", "1"),
                new("missing", "0"),
                new("changed", "0"),
                new("unknown", "0")
            );
    }

    [Fact]
    public async Task should_apply_an_export_only_contribution_the_host_never_verifies()
    {
        // given an additional outbox's contribution, which the host's own runner leaves to the outbox
        var template = _db.Contribution("Widgets", "s", _CreateWidgets);
        var exportOnly = new SchemaContribution(
            "Outbox",
            template.Dialect,
            template.CreateConnection,
            "s",
            [new("1", "outbox", "CREATE TABLE IF NOT EXISTS s_outbox (id INTEGER)")],
            exportOnly: true
        );
        await using var provider = _Provider(exportOnly);

        // when
        await provider.ProvisionResourcesAsync(AbortToken);

        // then
        _db.Execute("INSERT INTO s_outbox (id) VALUES (1)");
    }

    [Fact]
    public async Task should_fail_verify_naming_the_step_when_its_sql_changed_after_it_was_applied()
    {
        // given a database that recorded version 1 with other SQL
        await using (var original = _Provider(_db.Contribution("Widgets", "s", _CreateWidgets)))
        {
            await original.ProvisionResourcesAsync(AbortToken);
        }

        var edited = new SchemaStep("1", "widgets", "CREATE TABLE IF NOT EXISTS s_widgets (id INTEGER, name TEXT)");
        await using var provider = _Provider(_db.Contribution("Widgets", "s", edited));

        // when
        var act = async () => await (await _SingleAsync(provider)).VerifyAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<ResourceProvisioningException>().WithMessage("*were applied with different SQL*");
    }

    [Fact]
    public async Task should_report_purge_and_delete_as_unsupported_when_no_object_is_declared()
    {
        await using var provider = _Provider(_db.Contribution("Widgets", "s", _CreateWidgets));
        var resource = await _SingleAsync(provider);

        resource.CanPurge.Should().BeFalse();
        resource.CanDelete.Should().BeFalse();
    }

    [Fact]
    public async Task should_purge_rows_but_keep_host_state_tables_and_history()
    {
        // given
        await using var provider = _Provider(_Declared());
        await provider.ProvisionResourcesAsync(AbortToken);
        _db.Execute("INSERT INTO s_widgets (id) VALUES (1)");
        _db.Execute("INSERT INTO s_definitions (id) VALUES (1)");

        // when
        await provider.PurgeResourcesAsync(AbortToken);

        // then
        _Count("s_widgets").Should().Be(0);
        _Count("s_definitions").Should().Be(1, "a host-state table keeps its rows");
        _Count("s_history").Should().Be(1);
    }

    [Fact]
    public async Task should_purge_only_under_the_schema_lock()
    {
        // given — another runner holds the database's schema lock
        var runner = new SchemaRunner([_Declared()], timeProvider: _db.Clock, lockTimeout: TimeSpan.Zero);
        await runner.ApplyAsync(AbortToken);
        _db.Execute("INSERT INTO s_widgets (id) VALUES (1)");
        _db.LockUnavailable = true;

        // when
        var act = () => runner.PurgeAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<SchemaRunnerException>().WithMessage("*timed out*schema lock*");
        _Count("s_widgets").Should().Be(1, "a clear that cannot take the lock deletes nothing");
    }

    [Fact]
    public async Task should_read_the_history_again_when_a_connection_reports_the_existing_table_missing()
    {
        // given — the steps are applied, then the next history read reports the table missing
        var runner = new SchemaRunner([_Declared()], timeProvider: _db.Clock);
        await runner.ApplyAsync(AbortToken);
        _db.StaleHistoryReads = 1;

        // when
        var mismatches = await runner.VerifyAsync(AbortToken);

        // then — the catalog shows the table, so the runner reads it again and finds every step applied
        mismatches.Should().BeEmpty();
        _db.StaleHistoryReads.Should().BeNegative("the stale read was followed by a second read");
    }

    [Fact]
    public async Task should_drop_the_objects_and_forget_the_history_so_provision_recreates_them()
    {
        // given
        await using var provider = _Provider(_Declared());
        await provider.ProvisionResourcesAsync(AbortToken);
        _db.Execute("INSERT INTO s_widgets (id) VALUES (1)");

        // when
        await provider.DeleteResourcesAsync(AbortToken);

        // then
        _Count("s_history").Should().Be(0);
        FluentActions.Invoking(() => _db.Execute("SELECT * FROM s_widgets")).Should().Throw<Exception>();
        await FluentActions
            .Awaiting(async () => await (await _SingleAsync(provider)).VerifyAsync(AbortToken))
            .Should()
            .ThrowAsync<ResourceProvisioningException>();

        // and when
        await provider.ProvisionResourcesAsync(AbortToken);

        // then
        _Count("s_widgets").Should().Be(0);
        await (await _SingleAsync(provider)).VerifyAsync(AbortToken);
    }

    [Fact]
    public async Task should_delete_a_resource_that_was_never_provisioned()
    {
        await using var provider = _Provider(_Declared());

        var act = () => provider.DeleteResourcesAsync(AbortToken);

        await act.Should().NotThrowAsync("there is no history table yet, so nothing is recorded to forget");
    }

    private SchemaContribution _Declared()
    {
        var template = _db.Contribution("Widgets", "s", _CreateWidgets);

        return new SchemaContribution(
            "Widgets",
            template.Dialect,
            template.CreateConnection,
            "s",
            [
                new(
                    "1",
                    "widgets",
                    "CREATE TABLE IF NOT EXISTS s_definitions (id INTEGER PRIMARY KEY); "
                        + "CREATE TABLE IF NOT EXISTS s_widgets (id INTEGER, definition INTEGER REFERENCES s_definitions (id))"
                ),
            ],
            hostStateTables: ["s_definitions"],
            objects: [SchemaObject.Table("s_definitions"), SchemaObject.Table("s_widgets")]
        );
    }

    private long _Count(string table)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(_db.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table}";

        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task should_offer_a_feature_registered_twice_for_one_database_once()
    {
        await using var provider = _Provider(
            _db.Contribution("Widgets", "s", _CreateWidgets),
            _db.Contribution("Widgets", "s", _CreateWidgets)
        );

        (await _SingleAsync(provider)).Name.Should().Be("Sqlite/s/Widgets");
    }

    [Fact]
    public async Task should_name_the_database_only_when_one_feature_and_schema_live_in_two_databases()
    {
        // given
        using var other = new SqliteSchemaDatabase();
        await using var provider = _Provider(
            _db.Contribution("Widgets", "s", _CreateWidgets),
            other.Contribution("Widgets", "s", _CreateWidgets),
            _db.Contribution("Gadgets", "s", _CreateWidgets)
        );

        // when
        var names = (
            await provider.GetServices<IResourceProvisionerSource>().Single().GetProvisionersAsync(AbortToken)
        ).Select(r => r.Name);

        // then
        names.Should().HaveCount(3).And.OnlyHaveUniqueItems().And.Contain("Sqlite/s/Gadgets");
        names.Where(n => n.StartsWith("Sqlite/s/Widgets@", StringComparison.Ordinal)).Should().HaveCount(2);
    }

    [Fact]
    public async Task should_fail_a_host_start_naming_resources_provision_when_a_step_is_missing()
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        var contribution = _db.Contribution("Widgets", "s", _CreateWidgets);
        builder.Services.AddHeadlessSchemaContribution(_ => contribution);
        using var host = builder.Build();

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<ResourceProvisioningException>().WithMessage("*Schema Sqlite/s/Widgets*"))
            .WithInnerException<ResourceProvisioningException>()
            .WithMessage("Steps 1 of Widgets are not applied. Run 'resources provision'*");
    }

    [Fact]
    public async Task should_verify_only_after_provisioning_when_the_host_starts_its_services_concurrently()
    {
        // given a host that runs every StartingAsync at once, the verify included
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.Configure<HostOptions>(options => options.ServicesStartConcurrently = true);
        var contribution = _db.Contribution("Widgets", "s", _CreateWidgets);
        builder.Services.AddHeadlessSchemaContribution(_ => contribution);
        builder.Services.AddDeployStepsOnStartup();
        using var host = builder.Build();

        // when
        await host.StartAsync(AbortToken);

        // then
        _db.Execute("INSERT INTO s_widgets (id) VALUES (1)");
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_verify_every_feature_of_one_database_in_one_pass_when_the_host_starts()
    {
        // given two provisioned features in one schema of one database
        var widgets = _db.Contribution("Widgets", "s", _CreateWidgets);
        var gadgets = _db.Contribution("Gadgets", "s", _CreateGadgets);
        await using (var deploy = _Provider(widgets, gadgets))
        {
            await deploy.ProvisionResourcesAsync(AbortToken);
        }

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddHeadlessSchemaContribution(_ => widgets);
        builder.Services.AddHeadlessSchemaContribution(_ => gadgets);
        using var host = builder.Build();
        var before = _db.ConnectionsOpened;

        // when
        await host.StartAsync(AbortToken);

        // then: one history read answers both features, not one per feature
        (_db.ConnectionsOpened - before).Should().Be(1);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_start_and_log_a_step_this_host_does_not_register()
    {
        // given a newer deployment applied a second step of a feature this host knows
        var newer = new SchemaStep("2", "widget names", "CREATE TABLE IF NOT EXISTS s_widget_names (id INTEGER)");
        await using (var deploy = _Provider(_db.Contribution("Widgets", "s", _CreateWidgets, newer)))
        {
            await deploy.ProvisionResourcesAsync(AbortToken);
        }

        using var logs = new RecordingLoggerProvider();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.AddProvider(logs);
        var contribution = _db.Contribution("Widgets", "s", _CreateWidgets);
        builder.Services.AddHeadlessSchemaContribution(_ => contribution);
        using var host = builder.Build();

        // when: an older replica starts during a rolling deploy
        await host.StartAsync(AbortToken);
        await host.StopAsync(AbortToken);

        // then
        logs.Entries.Should()
            .ContainSingle(e => e.EventId.Id == 10)
            .Which.Should()
            .Match<RecordedLogEntry>(e =>
                e.EventId.Name == "SchemaRunnerUnknownStep"
                && e.Level == LogLevel.Warning
                && e.Message.Contains("Widgets/2", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_isolate_verify_mismatches_across_dialects_sharing_schema_and_feature()
    {
        // given: same schema and feature on two different dialects, only the first is provisioned
        using var secondDb = new SqliteSchemaDatabase();
        var healthy = _db.Contribution("Fencing", "headless", _CreateWidgets);
        var unprovisionedOtherDialect = new SchemaContribution(
            "Fencing",
            new RenamedDialect(secondDb.Dialect, "OtherSql"),
            secondDb.Contribution("Fencing", "headless", _CreateWidgets).CreateConnection,
            "headless",
            [_CreateWidgets]
        );
        await new SchemaRunner([healthy], timeProvider: _db.Clock).ApplyAsync(AbortToken);

        await using var provider = _Provider(healthy, unprovisionedOtherDialect);
        var provisioners = await provider
            .GetServices<IResourceProvisionerSource>()
            .Single()
            .GetProvisionersAsync(AbortToken);
        var healthyProvisioner = provisioners.Single(p =>
            string.Equals(p.Name, "Sqlite/headless/Fencing", StringComparison.Ordinal)
        );
        var otherProvisioner = provisioners.Single(p =>
            string.Equals(p.Name, "OtherSql/headless/Fencing", StringComparison.Ordinal)
        );

        // when & then
        await healthyProvisioner.VerifyAsync(AbortToken);
        var failOther = () => otherProvisioner.VerifyAsync(AbortToken);
        await failOther.Should().ThrowAsync<ResourceProvisioningException>();
    }

    [Fact]
    public async Task should_verify_only_the_selected_database_without_opening_other_databases()
    {
        // given: healthy DB A and unreachable DB B
        var healthy = _db.Contribution("Widgets", "s", _CreateWidgets);
        await new SchemaRunner([healthy], timeProvider: _db.Clock).ApplyAsync(AbortToken);

        var unreachableOpened = false;
        var unreachable = new SchemaContribution(
            "Gadgets",
            new UnreachableDialect(),
            () => new UnreachableDbConnection(() => unreachableOpened = true),
            "s",
            [_CreateGadgets]
        );

        await using var provider = _Provider(healthy, unreachable);
        var provisioners = await provider
            .GetServices<IResourceProvisionerSource>()
            .Single()
            .GetProvisionersAsync(AbortToken);
        var selected = provisioners.Single(p => string.Equals(p.Name, "Sqlite/s/Widgets", StringComparison.Ordinal));

        // when
        await selected.VerifyAsync(AbortToken);

        // then
        unreachableOpened.Should().BeFalse("verifying database A must not touch unselected database B");
    }

    [Fact]
    public async Task should_invalidate_cached_verification_after_provision_and_delete_on_reused_provisioner()
    {
        // given — reuse the same provisioner across Verify -> Provision -> Verify -> Delete -> Verify
        await using var provider = _Provider(_Declared());
        var resource = await _SingleAsync(provider);

        // when / then — before provisioning, VerifyAsync fails
        await FluentActions
            .Awaiting(() => resource.VerifyAsync(AbortToken))
            .Should()
            .ThrowAsync<ResourceProvisioningException>();

        // when / then — after ProvisionAsync on the same instance, VerifyAsync must succeed
        await resource.ProvisionAsync(AbortToken);
        await resource.VerifyAsync(AbortToken);

        // when / then — after DeleteAsync on the same instance, VerifyAsync must fail again
        await resource.DeleteAsync(AbortToken);
        await FluentActions
            .Awaiting(() => resource.VerifyAsync(AbortToken))
            .Should()
            .ThrowAsync<ResourceProvisioningException>();
    }

    [Fact]
    public async Task should_honor_each_concurrent_callers_cancellation_token_during_shared_verify()
    {
        // given — two features share one HostVerification on a connection that blocks in OpenAsync until released
        var widgetsTemplate = _db.Contribution("Widgets", "s", _CreateWidgets);
        var gadgetsTemplate = _db.Contribution("Gadgets", "s", _CreateGadgets);
        await new SchemaRunner([widgetsTemplate, gadgetsTemplate], timeProvider: _db.Clock).ApplyAsync(AbortToken);

        var openEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        System.Data.Common.DbConnection createGated() =>
            new GatedDbConnection(widgetsTemplate.CreateConnection(), openEntered, allowOpen);

        var widgets = new SchemaContribution("Widgets", widgetsTemplate.Dialect, createGated, "s", [_CreateWidgets]);
        var gadgets = new SchemaContribution("Gadgets", gadgetsTemplate.Dialect, createGated, "s", [_CreateGadgets]);

        await using var provider = _Provider(widgets, gadgets);
        var provisioners = await provider
            .GetServices<IResourceProvisionerSource>()
            .Single()
            .GetProvisionersAsync(AbortToken);
        var widgetsProvisioner = provisioners.Single(static p =>
            string.Equals(p.Name, "Sqlite/s/Widgets", StringComparison.Ordinal)
        );
        var gadgetsProvisioner = provisioners.Single(static p =>
            string.Equals(p.Name, "Sqlite/s/Gadgets", StringComparison.Ordinal)
        );

        using var cts1 = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when — caller 1 starts the shared verify, caller 2 joins, then caller 1 cancels while caller 2 stays active
        var verify1 = widgetsProvisioner.VerifyAsync(cts1.Token);
        await openEntered.Task.WaitAsync(AbortToken);

        var verify2 = gadgetsProvisioner.VerifyAsync(cts2.Token);
        await cts1.CancelAsync();

        // then — caller 1 cancels immediately without canceling caller 2's shared verification
        await FluentActions.Awaiting(() => verify1).Should().ThrowAsync<OperationCanceledException>();
        verify2.IsCompleted.Should().BeFalse();

        allowOpen.SetResult();
        await verify2;

        // and when — caller 2 cancels while caller 1 stays active on a subsequent pass
        var openEntered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowOpen2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Data.Common.DbConnection createGated2() =>
            new GatedDbConnection(widgetsTemplate.CreateConnection(), openEntered2, allowOpen2);
        var widgets2 = new SchemaContribution("Widgets", widgetsTemplate.Dialect, createGated2, "s", [_CreateWidgets]);
        var gadgets2 = new SchemaContribution("Gadgets", gadgetsTemplate.Dialect, createGated2, "s", [_CreateGadgets]);

        await using var provider2 = _Provider(widgets2, gadgets2);
        var provisioners2 = await provider2
            .GetServices<IResourceProvisionerSource>()
            .Single()
            .GetProvisionersAsync(AbortToken);
        var w2 = provisioners2.Single(static p => string.Equals(p.Name, "Sqlite/s/Widgets", StringComparison.Ordinal));
        var g2 = provisioners2.Single(static p => string.Equals(p.Name, "Sqlite/s/Gadgets", StringComparison.Ordinal));

        using var cts3 = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var cts4 = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        var verify3 = w2.VerifyAsync(cts3.Token);
        await openEntered2.Task.WaitAsync(AbortToken);
        var verify4 = g2.VerifyAsync(cts4.Token);

        await cts4.CancelAsync();

        await FluentActions.Awaiting(() => verify4).Should().ThrowAsync<OperationCanceledException>();
        verify3.IsCompleted.Should().BeFalse();

        allowOpen2.SetResult();
        await verify3;
    }

    private sealed class GatedDbConnection(
        System.Data.Common.DbConnection inner,
        TaskCompletionSource openEntered,
        TaskCompletionSource allowOpen
    ) : System.Data.Common.DbConnection
    {
        [AllowNull]
        public override string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value;
        }

        public override string Database => inner.Database;
        public override string DataSource => inner.DataSource;
        public override string ServerVersion => inner.ServerVersion;
        public override System.Data.ConnectionState State => inner.State;

        public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);

        public override void Close() => inner.Close();

        public override void Open() => inner.Open();

        public override async Task OpenAsync(CancellationToken cancellationToken)
        {
            openEntered.TrySetResult();
            await allowOpen.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await inner.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        protected override System.Data.Common.DbTransaction BeginDbTransaction(
            System.Data.IsolationLevel isolationLevel
        ) => inner.BeginTransaction(isolationLevel);

        protected override System.Data.Common.DbCommand CreateDbCommand() => inner.CreateCommand();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class UnreachableDbConnection(Action onOpen) : System.Data.Common.DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = "unreachable";
        public override string Database => "unreachable";
        public override string DataSource => "unreachable";
        public override string ServerVersion => "1.0";
        public override System.Data.ConnectionState State => System.Data.ConnectionState.Closed;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close() { }

        public override void Open()
        {
            onOpen();
            throw new InvalidOperationException("Database B is down");
        }

        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            onOpen();
            throw new InvalidOperationException("Database B is down");
        }

        protected override System.Data.Common.DbTransaction BeginDbTransaction(
            System.Data.IsolationLevel isolationLevel
        ) => throw new NotSupportedException();

        protected override System.Data.Common.DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    private sealed class RenamedDialect(ISchemaDialect inner, string name) : ISchemaDialect
    {
        public string Name => name;
        public string? ScriptBatchSeparator => inner.ScriptBatchSeparator;

        public string DatabaseIdentity(System.Data.Common.DbConnection connection) =>
            inner.DatabaseIdentity(connection);

        public System.Data.Common.DbParameter CreateStringParameter(string paramName, string value) =>
            inner.CreateStringParameter(paramName, value);

        public string TryAcquireLockSql => inner.TryAcquireLockSql;
        public string ReleaseLockSql => inner.ReleaseLockSql;

        public string HistoryTableSql(string schema) => inner.HistoryTableSql(schema);

        public string HistoryTableName(string schema) => inner.HistoryTableName(schema);

        public string ReadHistorySql(string schema) => inner.ReadHistorySql(schema);

        public string HistoryTableExistsSql(string schema) => inner.HistoryTableExistsSql(schema);

        public string InsertHistorySql(string schema) => inner.InsertHistorySql(schema);

        public bool IsAlreadyCreatedRace(Exception exception) => inner.IsAlreadyCreatedRace(exception);

        public bool IsObjectNotFound(Exception exception) => inner.IsObjectNotFound(exception);

        public bool IsLockBusy(Exception exception) => inner.IsLockBusy(exception);

        public string DeleteRowsSql(string schema, string table) => inner.DeleteRowsSql(schema, table);

        public string DropObjectSql(string schema, SchemaObject schemaObject) =>
            inner.DropObjectSql(schema, schemaObject);

        public string DeleteFeatureHistorySql(string schema) => inner.DeleteFeatureHistorySql(schema);
    }

    private sealed class UnreachableDialect : ISchemaDialect
    {
        public string Name => "UnreachableSql";
        public string? ScriptBatchSeparator => null;

        public string DatabaseIdentity(System.Data.Common.DbConnection connection) => "unreachable-db";

        public System.Data.Common.DbParameter CreateStringParameter(string name, string value) =>
            throw new NotSupportedException();

        public string TryAcquireLockSql => throw new NotSupportedException();
        public string ReleaseLockSql => throw new NotSupportedException();

        public string HistoryTableSql(string schema) => throw new NotSupportedException();

        public string HistoryTableName(string schema) => throw new NotSupportedException();

        public string ReadHistorySql(string schema) => throw new NotSupportedException();

        public string HistoryTableExistsSql(string schema) => throw new NotSupportedException();

        public string InsertHistorySql(string schema) => throw new NotSupportedException();

        public bool IsAlreadyCreatedRace(Exception exception) => false;

        public bool IsObjectNotFound(Exception exception) => false;

        public bool IsLockBusy(Exception exception) => false;

        public string DeleteRowsSql(string schema, string table) => throw new NotSupportedException();

        public string DropObjectSql(string schema, SchemaObject schemaObject) => throw new NotSupportedException();

        public string DeleteFeatureHistorySql(string schema) => throw new NotSupportedException();
    }

    private static SchemaStep _CreateGadgets =>
        new("1", "gadgets", "CREATE TABLE IF NOT EXISTS s_gadgets (id INTEGER)");

    private static SchemaStep _CreateWidgets =>
        new("1", "widgets", "CREATE TABLE IF NOT EXISTS s_widgets (id INTEGER)");

    private static ServiceProvider _Provider(params SchemaContribution[] contributions)
    {
        var services = new ServiceCollection();

        foreach (var contribution in contributions)
        {
            services.AddHeadlessSchemaContribution(_ => contribution);
        }

        return services.BuildServiceProvider();
    }

    private static async Task<IResourceProvisioner> _SingleAsync(IServiceProvider provider) =>
        (
            await provider
                .GetServices<IResourceProvisionerSource>()
                .Should()
                .ContainSingle()
                .Which.GetProvisionersAsync(AbortToken)
        )
            .Should()
            .ContainSingle()
            .Which;
}
