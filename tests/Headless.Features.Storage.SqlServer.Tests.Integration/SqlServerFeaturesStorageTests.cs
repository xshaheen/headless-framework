// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Features;
using Headless.Hosting.Schema;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<SqlServerFeaturesFixture>]
public sealed class SqlServerFeaturesStorageTests(SqlServerFeaturesFixture fixture) : TestBase
{
    private const string _Schema = "features_sql_raw";

    [Fact]
    public async Task should_keep_ordinally_distinct_scope_keys()
    {
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var first = new FeatureValueRecord(Guid.NewGuid(), "Sample", "first", "Tenant", "org-a");
        var second = new FeatureValueRecord(Guid.NewGuid(), "Sample", "second", "Tenant", "Org-A");

        await repository.InsertAsync(first, AbortToken);
        await repository.InsertAsync(second, AbortToken);

        ((await repository.FindAsync("Sample", "Tenant", "org-a", AbortToken))?.Id).Should().Be(first.Id);
        ((await repository.FindAsync("Sample", "Tenant", "Org-A", AbortToken))?.Id).Should().Be(second.Id);
    }

    [Fact]
    public async Task should_keep_ordinally_distinct_feature_group_and_provider_names()
    {
        // given — upgrade from pre-step-4 schema holding existing rows, then re-run step 4 to verify idempotency
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        var current = host.Services.GetRequiredService<SchemaContribution>();
        var ordinalNamesStep = current.Steps[^1];
        var earlier = new SchemaContribution(
            current.Feature,
            current.Dialect,
            current.CreateConnection,
            current.Schema,
            [.. current.Steps.Take(current.Steps.Count - 1)],
            hostStateTables: current.HostStateTables,
            objects: current.Objects
        );
        await new SchemaRunner([earlier]).ApplyAsync(AbortToken);

        var values = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var definitions = host.Services.GetRequiredService<IFeatureDefinitionRecordRepository>();

        var upperFeature = new FeatureValueRecord(Guid.NewGuid(), "Reports.Export", "upper", "Plan", "t1");
        var upperNullKey = new FeatureValueRecord(Guid.NewGuid(), "Reports.Export", "upper-null", "Global", null);
        var upperGroup = new FeatureGroupDefinitionRecord(Guid.NewGuid(), "Billing", "Billing");
        var upperParent = new FeatureDefinitionRecord(Guid.NewGuid(), "Billing", "Billing.Manage", null, "Manage");
        var upperDef = new FeatureDefinitionRecord(
            Guid.NewGuid(),
            "Billing",
            "Billing.Export",
            "Billing.Manage",
            "Export"
        );

        await values.InsertAsync(upperFeature, AbortToken);
        await values.InsertAsync(upperNullKey, AbortToken);
        await definitions.SaveAsync([upperGroup], [], [], [upperParent, upperDef], [], [], AbortToken);

        var provisioned = await new SchemaRunner([current]).ApplyAsync(AbortToken);
        provisioned.Mismatches.Should().BeEmpty();
        provisioned
            .AppliedSteps.Should()
            .Equal(new SchemaAppliedStep(_Schema, current.Feature, ordinalNamesStep.Version));

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await using var cmd = new SqlCommand(ordinalNamesStep.Sql, connection);
            await cmd.ExecuteNonQueryAsync(AbortToken);
        }

        var lowerFeature = new FeatureValueRecord(Guid.NewGuid(), "reports.export", "lower", "Plan", "t1");
        var lowerProvider = new FeatureValueRecord(Guid.NewGuid(), "Reports.Export", "lower-prov", "plan", "t1");
        var lowerNullKey = new FeatureValueRecord(Guid.NewGuid(), "reports.export", "lower-null", "Global", null);
        var lowerGroup = new FeatureGroupDefinitionRecord(Guid.NewGuid(), "billing", "billing");
        var lowerParent = new FeatureDefinitionRecord(Guid.NewGuid(), "billing", "billing.manage", null, "manage");
        var lowerDef = new FeatureDefinitionRecord(
            Guid.NewGuid(),
            "billing",
            "billing.export",
            "billing.manage",
            "export"
        );

        // when
        await values.InsertAsync(lowerFeature, AbortToken);
        await values.InsertAsync(lowerProvider, AbortToken);
        await values.InsertAsync(lowerNullKey, AbortToken);
        await definitions.SaveAsync([lowerGroup], [], [], [lowerParent, lowerDef], [], [], AbortToken);

        // then
        var foundUpperFeature = await values.FindAsync("Reports.Export", "Plan", "t1", AbortToken);
        foundUpperFeature.Should().NotBeNull();
        foundUpperFeature.Id.Should().Be(upperFeature.Id);
        foundUpperFeature.Value.Should().Be("upper");

        var foundLowerFeature = await values.FindAsync("reports.export", "Plan", "t1", AbortToken);
        foundLowerFeature.Should().NotBeNull();
        foundLowerFeature.Id.Should().Be(lowerFeature.Id);
        foundLowerFeature.Value.Should().Be("lower");

        var foundLowerProvider = await values.FindAsync("Reports.Export", "plan", "t1", AbortToken);
        foundLowerProvider.Should().NotBeNull();
        foundLowerProvider.Id.Should().Be(lowerProvider.Id);
        foundLowerProvider.Value.Should().Be("lower-prov");

        var foundUpperNullKey = await values.FindAsync("Reports.Export", "Global", null, AbortToken);
        foundUpperNullKey.Should().NotBeNull();
        foundUpperNullKey.Id.Should().Be(upperNullKey.Id);
        foundUpperNullKey.Value.Should().Be("upper-null");

        var foundLowerNullKey = await values.FindAsync("reports.export", "Global", null, AbortToken);
        foundLowerNullKey.Should().NotBeNull();
        foundLowerNullKey.Id.Should().Be(lowerNullKey.Id);
        foundLowerNullKey.Value.Should().Be("lower-null");

        (await definitions.GetGroupsListAsync(AbortToken))
            .Select(x => x.Name)
            .Should()
            .BeEquivalentTo(["Billing", "billing"]);
        (await definitions.GetFeaturesListAsync(AbortToken))
            .Select(x => (x.GroupName, x.Name, x.ParentName))
            .Should()
            .BeEquivalentTo([
                ("Billing", "Billing.Manage", null),
                ("Billing", "Billing.Export", "Billing.Manage"),
                ("billing", "billing.manage", null),
                ("billing", "billing.export", "billing.manage"),
            ]);

        // ParentName must compare ordinally in SQL Server queries and carry the binary collation.
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);

            await using var matchCmd = new SqlCommand(
                $"SELECT [Name] FROM [{_Schema}].[FeatureDefinitions] WHERE [ParentName] = N'Billing.Manage'",
                connection
            );
            var matched = new List<string>();
            await using (var reader = await matchCmd.ExecuteReaderAsync(AbortToken))
            {
                while (await reader.ReadAsync(AbortToken))
                {
                    matched.Add(reader.GetString(0));
                }
            }

            matched.Should().Equal("Billing.Export");

            await using var collationCmd = new SqlCommand(
                $"SELECT collation_name FROM sys.columns "
                    + $"WHERE object_id = OBJECT_ID(N'{_Schema}.FeatureDefinitions') AND name = N'ParentName'",
                connection
            );
            (await collationCmd.ExecuteScalarAsync(AbortToken)).Should().Be("Latin1_General_100_BIN2");
        }
    }

    [Fact]
    public async Task should_persist_all_definitions_across_multiple_chunks_when_batch_exceeds_chunk_size()
    {
        // given — chunk size is 100 rows; 150 forces two chunks
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var definitionRepository = host.Services.GetRequiredService<IFeatureDefinitionRecordRepository>();

        const int totalGroups = 150;
        const int totalFeatures = 150;
        var groups = Enumerable
            .Range(0, totalGroups)
            .Select(i => new FeatureGroupDefinitionRecord(Guid.NewGuid(), $"Group_{i:D4}", $"Group {i}"))
            .ToList();
        var features = Enumerable
            .Range(0, totalFeatures)
            .Select(i => new FeatureDefinitionRecord(
                Guid.NewGuid(),
                groups[i % totalGroups].Name,
                $"Feature_{i:D4}",
                null,
                $"Feature {i}"
            ))
            .ToList();

        // when
        await definitionRepository.SaveAsync(groups, [], [], features, [], [], AbortToken);
        var storedGroups = await definitionRepository.GetGroupsListAsync(AbortToken);
        var storedFeatures = await definitionRepository.GetFeaturesListAsync(AbortToken);

        // then
        storedGroups.Should().HaveCount(totalGroups);
        storedFeatures.Should().HaveCount(totalFeatures);
        storedGroups.Select(g => g.Name).Should().BeEquivalentTo(groups.Select(g => g.Name));
        storedFeatures.Select(f => f.Name).Should().BeEquivalentTo(features.Select(f => f.Name));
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
        (await _IndexExistsAsync("FeatureGroupDefinitions", "IX_FeatureGroupDefinitions_Name")).Should().BeTrue();
        (await _IndexExistsAsync("FeatureDefinitions", "IX_FeatureDefinitions_GroupName")).Should().BeTrue();
        (await _IndexExistsAsync("FeatureDefinitions", "IX_FeatureDefinitions_Name")).Should().BeTrue();
        (await _IndexExistsAsync("FeatureValues", "IX_FeatureValues_ProviderName_ProviderKey")).Should().BeTrue();
        (await _IndexExistsAsync("FeatureValues", "IX_FeatureValues_Name_ProviderName_ProviderKey")).Should().BeTrue();
    }

    [Fact]
    public async Task should_delete_feature_values_in_chunks_when_count_exceeds_sql_server_parameter_limit()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        await _BulkInsertFeatureValuesAsync(totalRows: 2101);
        var valueRepository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
        var stored = await valueRepository.GetListAsync("Edition", "bulk", AbortToken);

        // when
        await valueRepository.DeleteAsync(stored, AbortToken);
        var remaining = await valueRepository.GetListAsync("Edition", "bulk", AbortToken);

        // then
        stored.Should().HaveCount(2101);
        remaining.Should().BeEmpty();
    }

    [Fact]
    public async Task should_size_lookup_parameters_to_the_configured_columns()
    {
        // given — widths no other test configures, in a schema of its own, so the captured statement is this test's
        const string schema = "features_sql_parameters";
        var providerKey = "ws_" + new string('a', 32) + ":usr_" + new string('b', 32);
        await fixture.DropSchemaAsync(schema, AbortToken);
        using var host = fixture.CreateHost(schema, configureServices: services =>
            services.Configure<FeaturesStorageOptions>(options =>
            {
                options.FeatureValuesNameMaxLength = 133;
                options.FeatureValuesProviderNameMaxLength = 67;
                options.FeatureValuesProviderKeyMaxLength = 131;
            })
        );
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IFeatureValueRecordRepository>();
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

            CREATE TABLE [{_Schema}].[FeatureGroupDefinitions] (
                [Id] uniqueidentifier NOT NULL,
                [Name] nvarchar(128) NOT NULL,
                [DisplayName] nvarchar(256) NOT NULL,
                [ExtraProperties] nvarchar(max) NOT NULL,
                CONSTRAINT [PK_FeatureGroupDefinitions] PRIMARY KEY CLUSTERED ([Id] ASC)
            );

            CREATE TABLE [{_Schema}].[FeatureDefinitions] (
                [Id] uniqueidentifier NOT NULL,
                [GroupName] nvarchar(128) NOT NULL,
                [Name] nvarchar(128) NOT NULL,
                [DisplayName] nvarchar(256) NOT NULL,
                [ParentName] nvarchar(128) NULL,
                [Description] nvarchar(256) NULL,
                [DefaultValue] nvarchar(256) NULL,
                [IsVisibleToClients] bit NOT NULL,
                [IsAvailableToHost] bit NOT NULL,
                [Providers] nvarchar(256) NULL,
                [ExtraProperties] nvarchar(max) NOT NULL,
                CONSTRAINT [PK_FeatureDefinitions] PRIMARY KEY CLUSTERED ([Id] ASC)
            );

            CREATE TABLE [{_Schema}].[FeatureValues] (
                [Id] uniqueidentifier NOT NULL,
                [Name] nvarchar(128) NOT NULL,
                [Value] nvarchar(128) NOT NULL,
                [ProviderName] nvarchar(64) NOT NULL,
                [ProviderKey] nvarchar(64) NULL,
                CONSTRAINT [PK_FeatureValues] PRIMARY KEY CLUSTERED ([Id] ASC)
            );
            """,
            connection
        );
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private async Task _BulkInsertFeatureValuesAsync(int totalRows)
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
            table.Rows.Add(Guid.NewGuid(), $"Feature_{i:D4}", "true", "Edition", "bulk", createdAt);
        }

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        using var bulkCopy = new SqlBulkCopy(connection);
        bulkCopy.DestinationTableName = $"[{_Schema}].[FeatureValues]";
        bulkCopy.ColumnMappings.Add("Id", "Id");
        bulkCopy.ColumnMappings.Add("Name", "Name");
        bulkCopy.ColumnMappings.Add("Value", "Value");
        bulkCopy.ColumnMappings.Add("ProviderName", "ProviderName");
        bulkCopy.ColumnMappings.Add("ProviderKey", "ProviderKey");
        bulkCopy.ColumnMappings.Add("CreatedAt", "CreatedAt");

        await bulkCopy.WriteToServerAsync(table, AbortToken);
    }
}
