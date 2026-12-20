// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.SqlServer;

namespace Headless.Permissions.SqlServer;

/// <summary>
/// The Permissions feature's schema contribution for SQL Server: grant, definition, and group tables, indexes, and ordinal tenant IDs.
/// </summary>
internal static class SqlServerPermissionsSchemaContribution
{
    public const string StepVersion = "1";
    private const string _OrdinalScopeStepVersion = "2";

    private static readonly RelationalPermissionsTables _Defaults = new(
        SqlServerDialect.Instance,
        new PermissionsStorageOptions()
    );

    public static SchemaContribution Create(SqlServerPermissionsOptions options, RelationalPermissionsTables tables)
    {
        var grantsName = tables.GrantsName;
        var definitionsName = tables.DefinitionsName;
        var groupsName = tables.GroupsName;
        var grantsTable = tables.Grants;
        var definitionsTable = tables.Definitions;
        var groupsTable = tables.Groups;
        var lengths = tables.Options;
        var schema = tables.Schema;
        var grantsObject = $"{schema}.{grantsName}";
        var definitionsObject = $"{schema}.{definitionsName}";
        var groupsObject = $"{schema}.{groupsName}";

        var sql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            IF OBJECT_ID(N'{groupsObject}', N'U') IS NULL
                CREATE TABLE {groupsTable} (
                    [Id] uniqueidentifier NOT NULL,
                    [Name] nvarchar({lengths.PermissionGroupDefinitionsNameMaxLength}) NOT NULL,
                    [DisplayName] nvarchar({lengths.PermissionGroupDefinitionsDisplayNameMaxLength}) NOT NULL,
                    [ExtraProperties] nvarchar(max) NOT NULL,
                    CONSTRAINT [PK_{groupsName}] PRIMARY KEY CLUSTERED ([Id] ASC)
                );

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{groupsName}_Name' AND object_id = OBJECT_ID(N'{groupsObject}'))
                CREATE UNIQUE NONCLUSTERED INDEX [IX_{groupsName}_Name] ON {groupsTable} ([Name] ASC);

            IF OBJECT_ID(N'{definitionsObject}', N'U') IS NULL
                CREATE TABLE {definitionsTable} (
                    [Id] uniqueidentifier NOT NULL,
                    [GroupName] nvarchar({lengths.PermissionGroupDefinitionsNameMaxLength}) NOT NULL,
                    [Name] nvarchar({lengths.PermissionDefinitionsNameMaxLength}) NOT NULL,
                    [DisplayName] nvarchar({lengths.PermissionDefinitionsDisplayNameMaxLength}) NOT NULL,
                    [IsEnabled] bit NOT NULL,
                    [ParentName] nvarchar({lengths.PermissionDefinitionsNameMaxLength}) NULL,
                    [Providers] nvarchar({lengths.PermissionDefinitionsProvidersMaxLength}) NULL,
                    [ExtraProperties] nvarchar(max) NOT NULL,
                    CONSTRAINT [PK_{definitionsName}] PRIMARY KEY CLUSTERED ([Id] ASC)
                );

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{definitionsName}_GroupName' AND object_id = OBJECT_ID(N'{definitionsObject}'))
                CREATE NONCLUSTERED INDEX [IX_{definitionsName}_GroupName] ON {definitionsTable} ([GroupName] ASC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{definitionsName}_Name' AND object_id = OBJECT_ID(N'{definitionsObject}'))
                CREATE UNIQUE NONCLUSTERED INDEX [IX_{definitionsName}_Name] ON {definitionsTable} ([Name] ASC);

            IF OBJECT_ID(N'{grantsObject}', N'U') IS NULL
                CREATE TABLE {grantsTable} (
                    [Id] uniqueidentifier NOT NULL,
                    [Name] nvarchar({lengths.PermissionGrantsNameMaxLength}) NOT NULL,
                    [ProviderName] nvarchar({lengths.PermissionGrantsProviderNameMaxLength}) NOT NULL,
                    [ProviderKey] nvarchar({lengths.PermissionGrantsProviderKeyMaxLength}) NOT NULL,
                    [TenantId] nvarchar({lengths.PermissionGrantsTenantIdMaxLength}) NULL,
                    [IsGranted] bit NOT NULL DEFAULT CAST(1 AS bit),
                    [CreatedAt] datetimeoffset NOT NULL,
                    [UpdatedAt] datetimeoffset NULL,
                    CONSTRAINT [PK_{grantsName}] PRIMARY KEY CLUSTERED ([Id] ASC)
                );

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{grantsName}_TenantId_ProviderName_ProviderKey' AND object_id = OBJECT_ID(N'{grantsObject}'))
                CREATE NONCLUSTERED INDEX [IX_{grantsName}_TenantId_ProviderName_ProviderKey] ON {grantsTable} ([TenantId] ASC, [ProviderName] ASC, [ProviderKey] ASC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{grantsName}_TenantId_Name_ProviderName_ProviderKey' AND object_id = OBJECT_ID(N'{grantsObject}'))
                CREATE UNIQUE NONCLUSTERED INDEX [IX_{grantsName}_TenantId_Name_ProviderName_ProviderKey] ON {grantsTable} ([TenantId] ASC, [Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [TenantId] IS NOT NULL;

            -- Mirror the PG sibling: a filtered unique index for host-scoped grants (TenantId
            -- IS NULL) so SqlServer's standard NULL-distinct semantics don't allow duplicate
            -- host grants for the same (Name, ProviderName, ProviderKey).
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{grantsName}_Name_ProviderName_ProviderKey_NoTenant' AND object_id = OBJECT_ID(N'{grantsObject}'))
                CREATE UNIQUE NONCLUSTERED INDEX [IX_{grantsName}_Name_ProviderName_ProviderKey_NoTenant] ON {grantsTable} ([Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [TenantId] IS NULL;

            -- Table-valued parameter types for batched id/name queries (single cached plan, no 2100-parameter
            -- ceiling, portable to older engines). The name type is a heap (no PK) so trailing-space / collation
            -- duplicate names cannot raise a PK violation the dynamic IN-list never had.

            """
        );

        // A tenant identifier is ordinal in the catalog and in cache keys, independent of the database collation.
        var ordinalScopeSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            DROP INDEX IF EXISTS [IX_{grantsName}_TenantId_ProviderName_ProviderKey] ON {grantsTable};
            DROP INDEX IF EXISTS [IX_{grantsName}_TenantId_Name_ProviderName_ProviderKey] ON {grantsTable};
            DROP INDEX IF EXISTS [IX_{grantsName}_Name_ProviderName_ProviderKey_NoTenant] ON {grantsTable};
            ALTER TABLE {grantsTable} ALTER COLUMN [TenantId] nvarchar({lengths.PermissionGrantsTenantIdMaxLength}) COLLATE Latin1_General_100_BIN2 NULL;
            CREATE NONCLUSTERED INDEX [IX_{grantsName}_TenantId_ProviderName_ProviderKey] ON {grantsTable} ([TenantId] ASC, [ProviderName] ASC, [ProviderKey] ASC);
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{grantsName}_TenantId_Name_ProviderName_ProviderKey] ON {grantsTable} ([TenantId] ASC, [Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [TenantId] IS NOT NULL;
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{grantsName}_Name_ProviderName_ProviderKey_NoTenant] ON {grantsTable} ([Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [TenantId] IS NULL;
            """
        );

        return new SchemaContribution(
            feature: SchemaContribution.FeatureId(
                "Permissions",
                (grantsName, _Defaults.GrantsName),
                (definitionsName, _Defaults.DefinitionsName),
                (groupsName, _Defaults.GroupsName)
            ),
            dialect: SqlServerSchemaDialect.Instance,
            createConnection: () => SqlServerDialect.Instance.CreateConnection(options.ConnectionString),
            schema: schema,
            steps:
            [
                new SchemaStep(StepVersion, "Create the grant, definition, and group tables and their indexes.", sql),
                new SchemaStep(_OrdinalScopeStepVersion, "Compare grant tenant IDs ordinally.", ordinalScopeSql),
            ],
            hostStateTables: [definitionsName, groupsName],
            objects:
            [
                SchemaObject.Table(groupsName),
                SchemaObject.Table(definitionsName),
                SchemaObject.Table(grantsName),
            ]
        );
    }
}
