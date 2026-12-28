// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Hosting.Schema;
using Headless.Settings;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<SqlServerSettingsFixture>]
public sealed class SqlServerSettingsStorageTests(SqlServerSettingsFixture fixture) : TestBase
{
    private const string _Schema = "settings_sql_raw";

    [Fact]
    public async Task should_keep_ordinally_distinct_scope_keys()
    {
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<ISettingValueRecordRepository>();
        var first = new SettingValueRecord(Guid.NewGuid(), "Sample", "first", "Tenant", "org-a");
        var second = new SettingValueRecord(Guid.NewGuid(), "Sample", "second", "Tenant", "Org-A");

        await repository.InsertAsync(first, AbortToken);
        await repository.InsertAsync(second, AbortToken);

        ((await repository.FindAsync("Sample", "Tenant", "org-a", AbortToken))?.Id).Should().Be(first.Id);
        ((await repository.FindAsync("Sample", "Tenant", "Org-A", AbortToken))?.Id).Should().Be(second.Id);
    }

    [Fact]
    public async Task should_keep_ordinally_distinct_setting_and_provider_names()
    {
        // given — upgrade from pre-step-5 schema holding existing rows, then re-run step 5 to verify idempotency
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        var current = host.Services.GetRequiredService<SchemaContribution>();
        var ordinalNamesStep = current.Steps.Single(static s =>
            string.Equals(s.Version, "5", StringComparison.Ordinal)
        );
        var definitionScopeStep = current.Steps.Single(static s =>
            string.Equals(s.Version, "6", StringComparison.Ordinal)
        );
        var earlier = new SchemaContribution(
            current.Feature,
            current.Dialect,
            current.CreateConnection,
            current.Schema,
            [.. current.Steps.TakeWhile(static s => !string.Equals(s.Version, "5", StringComparison.Ordinal))],
            hostStateTables: current.HostStateTables,
            objects: current.Objects
        );
        await new SchemaRunner([earlier]).ApplyAsync(AbortToken);

        var values = host.Services.GetRequiredService<ISettingValueRecordRepository>();
        var definitions = host.Services.GetRequiredService<ISettingDefinitionRecordRepository>();

        var upperSetting = new SettingValueRecord(Guid.NewGuid(), "App.Theme", "upper", "Plan", "t1");
        var upperNullKey = new SettingValueRecord(Guid.NewGuid(), "App.Theme", "upper-null", "Global", null);

        await values.InsertAsync(upperSetting, AbortToken);
        await values.InsertAsync(upperNullKey, AbortToken);

        // Pre-step-5 definitions table does not yet have the Scope column added by step 6.
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await using var insertCmd = new SqlCommand(
                $$"""
                INSERT INTO [{{_Schema}}].[SettingDefinitions]
                    ([Id], [Name], [DisplayName], [Description], [DefaultValue], [IsVisibleToClients], [IsInherited], [IsEncrypted], [Providers], [ExtraProperties])
                VALUES
                    (@Id, N'App.Theme', N'Theme', NULL, NULL, 0, 1, 0, NULL, N'{}')
                """,
                connection
            );
            insertCmd.Parameters.AddWithValue("@Id", Guid.NewGuid());
            await insertCmd.ExecuteNonQueryAsync(AbortToken);
        }

        var provisioned = await new SchemaRunner([current]).ApplyAsync(AbortToken);
        provisioned.Mismatches.Should().BeEmpty();
        provisioned
            .AppliedSteps.Should()
            .Equal(
                new SchemaAppliedStep(_Schema, current.Feature, ordinalNamesStep.Version),
                new SchemaAppliedStep(_Schema, current.Feature, definitionScopeStep.Version)
            );

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await using var cmd = new SqlCommand(ordinalNamesStep.Sql, connection);
            await cmd.ExecuteNonQueryAsync(AbortToken);
        }

        var lowerSetting = new SettingValueRecord(Guid.NewGuid(), "app.theme", "lower", "Plan", "t1");
        var lowerProvider = new SettingValueRecord(Guid.NewGuid(), "App.Theme", "lower-prov", "plan", "t1");
        var lowerNullKey = new SettingValueRecord(Guid.NewGuid(), "app.theme", "lower-null", "Global", null);
        var lowerDef = new SettingDefinitionRecord(
            Guid.NewGuid(),
            "app.theme",
            "theme",
            null,
            null,
            null,
            false,
            true,
            false,
            SettingScope.User
        );

        // when
        await values.InsertAsync(lowerSetting, AbortToken);
        await values.InsertAsync(lowerProvider, AbortToken);
        await values.InsertAsync(lowerNullKey, AbortToken);
        await definitions.SaveAsync([lowerDef], [], [], AbortToken);

        // then
        var foundUpperSetting = await values.FindAsync("App.Theme", "Plan", "t1", AbortToken);
        foundUpperSetting.Should().NotBeNull();
        foundUpperSetting.Id.Should().Be(upperSetting.Id);
        foundUpperSetting.Value.Should().Be("upper");

        var foundLowerSetting = await values.FindAsync("app.theme", "Plan", "t1", AbortToken);
        foundLowerSetting.Should().NotBeNull();
        foundLowerSetting.Id.Should().Be(lowerSetting.Id);
        foundLowerSetting.Value.Should().Be("lower");

        var foundLowerProvider = await values.FindAsync("App.Theme", "plan", "t1", AbortToken);
        foundLowerProvider.Should().NotBeNull();
        foundLowerProvider.Id.Should().Be(lowerProvider.Id);
        foundLowerProvider.Value.Should().Be("lower-prov");

        var foundUpperNullKey = await values.FindAsync("App.Theme", "Global", null, AbortToken);
        foundUpperNullKey.Should().NotBeNull();
        foundUpperNullKey.Id.Should().Be(upperNullKey.Id);
        foundUpperNullKey.Value.Should().Be("upper-null");

        var foundLowerNullKey = await values.FindAsync("app.theme", "Global", null, AbortToken);
        foundLowerNullKey.Should().NotBeNull();
        foundLowerNullKey.Id.Should().Be(lowerNullKey.Id);
        foundLowerNullKey.Value.Should().Be("lower-null");

        (await definitions.GetListAsync(AbortToken))
            .Select(x => x.Name)
            .Should()
            .BeEquivalentTo(["App.Theme", "app.theme"]);
    }

    [Fact]
    public async Task should_create_missing_indexes_when_tables_already_exist()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        await _CreateTablesWithoutIndexesAsync();
        using var host = fixture.CreateHost(_Schema);

        // when
        await host.StartAsync(AbortToken);

        // then
        (await _IndexExistsAsync("SettingDefinitions", "IX_SettingDefinitions_Name")).Should().BeTrue();
        (await _IndexExistsAsync("SettingValues", "IX_SettingValues_Name_ProviderName_ProviderKey")).Should().BeTrue();
    }

    [Fact]
    public async Task should_return_empty_list_when_name_filter_is_empty()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<ISettingValueRecordRepository>();

        // when
        var values = await repository.GetListAsync([], "Global", null, AbortToken);

        // then
        values.Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_setting_values_in_chunks_when_count_exceeds_sql_server_parameter_limit()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        await _BulkInsertSettingValuesAsync(totalRows: 2101);
        var repository = host.Services.GetRequiredService<ISettingValueRecordRepository>();
        var stored = await repository.GetListAsync("Global", "bulk", AbortToken);

        // when
        await repository.DeleteAsync(stored, AbortToken);
        var remaining = await repository.GetListAsync("Global", "bulk", AbortToken);

        // then
        stored.Should().HaveCount(2101);
        remaining.Should().BeEmpty();
    }

    [Fact]
    public async Task should_size_lookup_parameters_to_the_configured_columns()
    {
        // given — widths no other test configures, in a schema of its own, so the captured statement is this test's
        const string schema = "settings_sql_parameters";
        var providerKey = "ws_" + new string('a', 32) + ":usr_" + new string('b', 32);
        await fixture.DropSchemaAsync(schema, AbortToken);
        using var host = fixture.CreateHost(schema, configureServices: services =>
            services.Configure<SettingsStorageOptions>(options =>
            {
                options.SettingValuesNameMaxLength = 133;
                options.SettingValuesProviderNameMaxLength = 67;
                options.SettingValuesProviderKeyMaxLength = 131;
            })
        );
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<ISettingValueRecordRepository>();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // The statement is read from this database's Query Store, not the server's plan cache: a read of the plan
        // cache walks every database's plans on the shared server and fails while another test's database is in
        // transition.
        try
        {
            await SqlServerQueryStore.EnableAsync(connection, AbortToken);

            // when
            await repository.FindAsync("Name", "Tenant", providerKey, AbortToken);

            // then — the statement SQL Server ran declares each lookup parameter at its column's width; a parameter
            // sized by the default constant would bind the longer key unsized, as nvarchar(max), and miss the plan
            var statements = await SqlServerQueryStore.ReadAsync(connection, $"[{schema}]", AbortToken);

            statements
                .Select(x => x.QueryText)
                .Should()
                .Contain(x =>
                    x.Contains("@Name nvarchar(133)", StringComparison.Ordinal)
                    && x.Contains("@ProviderName nvarchar(67)", StringComparison.Ordinal)
                    && x.Contains("@ProviderKey nvarchar(131)", StringComparison.Ordinal)
                );
        }
        finally
        {
            // The test's token may already be cancelled; the disable is bounded by its own command timeout.
            await SqlServerQueryStore.DisableAsync(connection, CancellationToken.None);
        }
    }

    private async Task<bool> _IndexExistsAsync(string tableName, string indexName)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN EXISTS (
                SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(@qualifiedTable) AND name = @index
            ) THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END
            """,
            connection
        );
        command.Parameters.AddWithValue("@qualifiedTable", $"{_Schema}.{tableName}");
        command.Parameters.AddWithValue("@index", indexName);

        return (bool)await command.ExecuteScalarAsync(AbortToken);
    }

    private async Task _CreateTablesWithoutIndexesAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand(
            $"""
            IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = N'{_Schema}') EXEC(N'CREATE SCHEMA [{_Schema}]');

            CREATE TABLE [{_Schema}].[SettingDefinitions] (
                [Id] uniqueidentifier NOT NULL,
                [Name] nvarchar(128) NOT NULL,
                [DisplayName] nvarchar(256) NOT NULL,
                [Description] nvarchar(512) NULL,
                [DefaultValue] nvarchar(2000) NULL,
                [IsVisibleToClients] bit NOT NULL,
                [IsInherited] bit NOT NULL,
                [IsEncrypted] bit NOT NULL,
                [Providers] nvarchar(1024) NULL,
                [ExtraProperties] nvarchar(max) NOT NULL,
                CONSTRAINT [PK_SettingDefinitions] PRIMARY KEY CLUSTERED ([Id] ASC)
            );

            CREATE TABLE [{_Schema}].[SettingValues] (
                [Id] uniqueidentifier NOT NULL,
                [Name] nvarchar(128) NOT NULL,
                [Value] nvarchar(2000) NOT NULL,
                [ProviderName] nvarchar(64) NOT NULL,
                [ProviderKey] nvarchar(64) NULL,
                [CreatedAt] datetimeoffset NOT NULL,
                [UpdatedAt] datetimeoffset NULL,
                CONSTRAINT [PK_SettingValues] PRIMARY KEY CLUSTERED ([Id] ASC)
            );
            """,
            connection
        );
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private async Task _BulkInsertSettingValuesAsync(int totalRows)
    {
        using var table = new DataTable();
        table.Columns.Add("Id", typeof(Guid));
        table.Columns.Add("Name", typeof(string));
        table.Columns.Add("Value", typeof(string));
        table.Columns.Add("ProviderName", typeof(string));
        table.Columns.Add("ProviderKey", typeof(string));
        table.Columns.Add("CreatedAt", typeof(DateTimeOffset));

        var createdAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        for (var i = 0; i < totalRows; i++)
        {
            table.Rows.Add(Guid.NewGuid(), $"Setting_{i:D4}", "true", "Global", "bulk", createdAt);
        }

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        using var bulkCopy = new SqlBulkCopy(connection);

        bulkCopy.DestinationTableName = $"[{_Schema}].[SettingValues]";
        bulkCopy.ColumnMappings.Add("Id", "Id");
        bulkCopy.ColumnMappings.Add("Name", "Name");
        bulkCopy.ColumnMappings.Add("Value", "Value");
        bulkCopy.ColumnMappings.Add("ProviderName", "ProviderName");
        bulkCopy.ColumnMappings.Add("ProviderKey", "ProviderKey");
        bulkCopy.ColumnMappings.Add("CreatedAt", "CreatedAt");

        await bulkCopy.WriteToServerAsync(table, AbortToken);
    }
}
