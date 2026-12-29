// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

[Collection<SqlServerPermissionsFixture>]
public sealed class SqlServerPermissionsStorageTests(SqlServerPermissionsFixture fixture) : TestBase
{
    private const string _Schema = "permissions_sql_raw";

    [Fact]
    public async Task should_keep_ordinally_distinct_provider_keys()
    {
        // given — two roles whose names differ only in case
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        var lower = new PermissionGrantRecord(Guid.NewGuid(), "Orders.View", "Role", "admin", isGranted: true);
        var upper = new PermissionGrantRecord(Guid.NewGuid(), "Orders.View", "Role", "Admin", isGranted: false);

        // when — every index accepts both rows
        await repository.InsertAsync(lower, AbortToken);
        (await repository.FindAsync("Orders.View", "Role", "Admin", AbortToken)).Should().BeNull();
        await repository.InsertAsync(upper, AbortToken);

        // then — each read and prefix match returns only its own role's grant
        ((await repository.FindAsync("Orders.View", "Role", "admin", AbortToken))?.Id).Should().Be(lower.Id);
        ((await repository.FindAsync("Orders.View", "Role", "Admin", AbortToken))?.Id).Should().Be(upper.Id);
        var byKeys = await repository.GetListAsync(["Orders.View"], "Role", ["Admin"], AbortToken);
        byKeys.Should().ContainSingle().Which.Id.Should().Be(upper.Id);
        var byPrefix = await repository.GetListByProviderKeyPrefixAsync("Role", "adm", AbortToken);
        byPrefix.Should().ContainSingle().Which.Id.Should().Be(lower.Id);
    }

    [Fact]
    public async Task should_keep_ordinally_distinct_permission_group_parent_and_provider_names()
    {
        // given — rows inserted under steps 1..6 before step 7 (ordinal names) is applied
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        var current = host.Services.GetRequiredService<SchemaContribution>();
        var ordinalNamesStep = current.Steps.FirstOrDefault(s =>
            string.Equals(s.Version, "7", StringComparison.Ordinal)
        );
        var earlier = new SchemaContribution(
            current.Feature,
            current.Dialect,
            current.CreateConnection,
            current.Schema,
            current.Steps.Where(s => !string.Equals(s.Version, "7", StringComparison.Ordinal)).ToList(),
            hostStateTables: current.HostStateTables,
            objects: current.Objects
        );
        await new SchemaRunner([earlier]).ApplyAsync(AbortToken);

        var grants = host.Services.GetRequiredService<IPermissionGrantRepository>();
        var definitions = host.Services.GetRequiredService<IPermissionDefinitionRecordRepository>();

        var upperGrant = new PermissionGrantRecord(Guid.NewGuid(), "Orders.Edit", "Role", "admin", isGranted: true);
        var upperTenantGrant = new PermissionGrantRecord(
            Guid.NewGuid(),
            "Orders.Edit",
            "Role",
            "admin",
            isGranted: true,
            tenantId: "t1"
        );
        var upperGroup = new PermissionGroupDefinitionRecord(Guid.NewGuid(), "Orders", "Orders");
        var upperParent = new PermissionDefinitionRecord(
            Guid.NewGuid(),
            "Orders",
            "Orders.Manage",
            parentName: null,
            displayName: "Manage",
            isEnabled: true
        );
        var upperChild = new PermissionDefinitionRecord(
            Guid.NewGuid(),
            "Orders",
            "Orders.Edit",
            parentName: "Orders.Manage",
            displayName: "Edit",
            isEnabled: true
        );

        await grants.InsertManyAsync([upperGrant, upperTenantGrant], AbortToken);
        await definitions.SaveAsync([upperGroup], [], [], [upperParent, upperChild], [], [], AbortToken);

        var provisioned = await new SchemaRunner([current]).ApplyAsync(AbortToken);
        provisioned.Mismatches.Should().BeEmpty();
        ordinalNamesStep.Should().NotBeNull();
        provisioned
            .AppliedSteps.Should()
            .Equal(new SchemaAppliedStep(_Schema, current.Feature, ordinalNamesStep!.Version));

        // Re-running the step must stay idempotent on its own result.
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await using var cmd = new SqlCommand(ordinalNamesStep.Sql, connection);
            await cmd.ExecuteNonQueryAsync(AbortToken);
        }

        var lowerGrant = new PermissionGrantRecord(Guid.NewGuid(), "orders.edit", "Role", "admin", isGranted: false);
        var lowerProviderGrant = new PermissionGrantRecord(
            Guid.NewGuid(),
            "Orders.Edit",
            "role",
            "admin",
            isGranted: false
        );
        var lowerTenantGrant = new PermissionGrantRecord(
            Guid.NewGuid(),
            "orders.edit",
            "Role",
            "admin",
            isGranted: false,
            tenantId: "t1"
        );
        var lowerGroup = new PermissionGroupDefinitionRecord(Guid.NewGuid(), "orders", "orders");
        var lowerParent = new PermissionDefinitionRecord(
            Guid.NewGuid(),
            "orders",
            "orders.manage",
            parentName: null,
            displayName: "manage",
            isEnabled: true
        );
        var lowerChild = new PermissionDefinitionRecord(
            Guid.NewGuid(),
            "orders",
            "orders.edit",
            parentName: "orders.manage",
            displayName: "edit",
            isEnabled: true
        );

        // when
        await grants.InsertManyAsync([lowerGrant, lowerProviderGrant, lowerTenantGrant], AbortToken);
        await definitions.SaveAsync([lowerGroup], [], [], [lowerParent, lowerChild], [], [], AbortToken);

        // then — pre-upgrade rows and case-different rows are both distinct and readable
        var foundUpper = await grants.FindAsync("Orders.Edit", "Role", "admin", AbortToken);
        foundUpper.Should().NotBeNull();
        foundUpper!.Id.Should().Be(upperGrant.Id);
        foundUpper.IsGranted.Should().BeTrue();

        var foundLower = await grants.FindAsync("orders.edit", "Role", "admin", AbortToken);
        foundLower.Should().NotBeNull();
        foundLower!.Id.Should().Be(lowerGrant.Id);
        foundLower.IsGranted.Should().BeFalse();

        var foundLowerProvider = await grants.FindAsync("Orders.Edit", "role", "admin", AbortToken);
        foundLowerProvider.Should().NotBeNull();
        foundLowerProvider!.Id.Should().Be(lowerProviderGrant.Id);
        foundLowerProvider.IsGranted.Should().BeFalse();

        (await definitions.GetGroupsListAsync(AbortToken))
            .Select(x => x.Name)
            .Should()
            .BeEquivalentTo(["Orders", "orders"]);
        (await definitions.GetPermissionsListAsync(AbortToken))
            .Select(x => (x.GroupName, x.Name, x.ParentName))
            .Should()
            .BeEquivalentTo([
                ("Orders", "Orders.Manage", null),
                ("Orders", "Orders.Edit", "Orders.Manage"),
                ("orders", "orders.manage", null),
                ("orders", "orders.edit", "orders.manage"),
            ]);
    }

    [Fact]
    public async Task should_repair_missing_indexes_when_tables_already_exist()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        await _CreateTablesWithoutIndexesAsync();
        using var host = fixture.CreateHost(_Schema);

        // when
        await host.StartAsync(AbortToken);

        // then
        (await _IndexExistsAsync("PermissionGroupDefinitions", "IX_PermissionGroupDefinitions_Name"))
            .Should()
            .BeTrue();
        (await _IndexExistsAsync("PermissionDefinitions", "IX_PermissionDefinitions_GroupName")).Should().BeTrue();
        (await _IndexExistsAsync("PermissionDefinitions", "IX_PermissionDefinitions_Name")).Should().BeTrue();
        (await _IndexExistsAsync("PermissionGrants", "IX_PermissionGrants_TenantId_Name_ProviderName_ProviderKey"))
            .Should()
            .BeTrue();
        (await _IndexExistsAsync("PermissionGrants", "IX_PermissionGrants_Name_ProviderName_ProviderKey_NoTenant"))
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_chunk_sql_server_permission_grant_queries_and_deletes()
    {
        // given
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        using var host = fixture.CreateHost(_Schema);
        await host.StartAsync(AbortToken);
        var grantRepository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        var records = Enumerable
            .Range(0, 2101)
            .Select(index => new PermissionGrantRecord(
                Guid.NewGuid(),
                $"Bulk.Permission.{index}",
                "Role",
                "bulk-admin",
                isGranted: true
            ))
            .ToArray();

        // when
        await grantRepository.InsertManyAsync(records, AbortToken);
        var found = await grantRepository.GetListAsync(
            records.Select(x => x.Name).ToArray(),
            "Role",
            "bulk-admin",
            AbortToken
        );
        await grantRepository.DeleteManyAsync(records, AbortToken);
        var remaining = await grantRepository.GetListAsync("Role", "bulk-admin", AbortToken);

        // then
        found.Should().HaveCount(records.Length);
        remaining.Should().BeEmpty();
    }

    private async Task _CreateTablesWithoutIndexesAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand(
            $"""
            IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = N'{_Schema}') EXEC(N'CREATE SCHEMA [{_Schema}]');

            CREATE TABLE [{_Schema}].[PermissionGroupDefinitions] (
                [Id] uniqueidentifier NOT NULL,
                [Name] nvarchar(128) NOT NULL,
                [DisplayName] nvarchar(256) NOT NULL,
                [ExtraProperties] nvarchar(max) NOT NULL,
                CONSTRAINT [PK_PermissionGroupDefinitions] PRIMARY KEY CLUSTERED ([Id] ASC)
            );

            CREATE TABLE [{_Schema}].[PermissionDefinitions] (
                [Id] uniqueidentifier NOT NULL,
                [GroupName] nvarchar(128) NOT NULL,
                [Name] nvarchar(128) NOT NULL,
                [DisplayName] nvarchar(256) NOT NULL,
                [IsEnabled] bit NOT NULL,
                [ParentName] nvarchar(128) NULL,
                [Providers] nvarchar(128) NULL,
                [ExtraProperties] nvarchar(max) NOT NULL,
                CONSTRAINT [PK_PermissionDefinitions] PRIMARY KEY CLUSTERED ([Id] ASC)
            );

            CREATE TABLE [{_Schema}].[PermissionGrants] (
                [Id] uniqueidentifier NOT NULL,
                [Name] nvarchar(128) NOT NULL,
                [ProviderName] nvarchar(64) NOT NULL,
                [ProviderKey] nvarchar(64) NOT NULL,
                [TenantId] nvarchar(41) NULL,
                [IsGranted] bit NOT NULL DEFAULT CAST(1 AS bit),
                CONSTRAINT [PK_PermissionGrants] PRIMARY KEY CLUSTERED ([Id] ASC)
            );
            """,
            connection
        );
        await command.ExecuteNonQueryAsync(AbortToken);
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
                WHERE name = @index AND object_id = OBJECT_ID(@object)
            ) THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END
            """,
            connection
        );
        command.Parameters.AddWithValue("@index", indexName);
        command.Parameters.AddWithValue("@object", $"{_Schema}.{tableName}");

        return (bool)await command.ExecuteScalarAsync(AbortToken);
    }
}
