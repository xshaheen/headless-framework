// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.SqlServer;

namespace Headless.Permissions.SqlServer;

/// <summary>
/// The Permissions feature's schema contribution for SQL Server: grant, definition, and group tables, indexes, ordinal tenant IDs and provider keys, and the scope lock table.
/// </summary>
internal static class SqlServerPermissionsSchemaContribution
{
    public const string StepVersion = "1";
    private const string _OrdinalScopeStepVersion = "2";
    private const string _TenantProviderIndexStepVersion = "3";
    public const string AdvisoryMetadataStepVersion = "4";
    private const string _OrdinalProviderKeyStepVersion = "5";
    private const string _ScopesStepVersion = "6";
    private const string _OrdinalNamesStepVersion = "7";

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

        // A grant lookup filters on the tenant first, so the provider index leads with it.
        var tenantProviderIndex =
            $"CREATE NONCLUSTERED INDEX [IX_{grantsName}_TenantId_ProviderName_ProviderKey] ON {grantsTable} ([TenantId] ASC, [ProviderName] ASC, [ProviderKey] ASC);";
        var tenantProviderIndexExists =
            $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{grantsName}_TenantId_ProviderName_ProviderKey' AND object_id = OBJECT_ID(N'{grantsObject}'))";
        var providerIndex =
            $"CREATE NONCLUSTERED INDEX [IX_{grantsName}_ProviderName_ProviderKey] ON {grantsTable} ([ProviderName] ASC, [ProviderKey] ASC);";
        var providerIndexExists =
            $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{grantsName}_ProviderName_ProviderKey' AND object_id = OBJECT_ID(N'{grantsObject}'))";

        string sql(bool tenantLeadsProviderIndex) =>
            string.Create(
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

                {(tenantLeadsProviderIndex ? tenantProviderIndexExists : providerIndexExists)}
                    {(tenantLeadsProviderIndex ? tenantProviderIndex : providerIndex)}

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
        string ordinalScopeSql(bool tenantLeadsProviderIndex) =>
            string.Create(
                CultureInfo.InvariantCulture,
                $"""
                {(
                    tenantLeadsProviderIndex
                        ? $"DROP INDEX IF EXISTS [IX_{grantsName}_TenantId_ProviderName_ProviderKey] ON {grantsTable};\n"
                        : ""
                )}DROP INDEX IF EXISTS [IX_{grantsName}_TenantId_Name_ProviderName_ProviderKey] ON {grantsTable};
                DROP INDEX IF EXISTS [IX_{grantsName}_Name_ProviderName_ProviderKey_NoTenant] ON {grantsTable};
                ALTER TABLE {grantsTable} ALTER COLUMN [TenantId] nvarchar({lengths.PermissionGrantsTenantIdMaxLength}) COLLATE Latin1_General_100_BIN2 NULL;
                {(
                    tenantLeadsProviderIndex ? tenantProviderIndex + "\n" : ""
                )}CREATE UNIQUE NONCLUSTERED INDEX [IX_{grantsName}_TenantId_Name_ProviderName_ProviderKey] ON {grantsTable} ([TenantId] ASC, [Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [TenantId] IS NOT NULL;
                CREATE UNIQUE NONCLUSTERED INDEX [IX_{grantsName}_Name_ProviderName_ProviderKey_NoTenant] ON {grantsTable} ([Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [TenantId] IS NULL;
                """
            );

        var tenantProviderIndexSql = $"""
            DROP INDEX IF EXISTS [IX_{grantsName}_ProviderName_ProviderKey] ON {grantsTable};
            {tenantProviderIndexExists}
                {tenantProviderIndex}
            """;

        var advisoryMetadataSql = $"""
            IF COL_LENGTH(N'{definitionsObject}', N'IsSecurityCritical') IS NULL
                ALTER TABLE {definitionsTable} ADD [IsSecurityCritical] bit NOT NULL DEFAULT CAST(0 AS bit);
            IF COL_LENGTH(N'{definitionsObject}', N'DependsOn') IS NULL
                ALTER TABLE {definitionsTable} ADD [DependsOn] nvarchar(max) NULL;
            """;

        // A role name or user id is ordinal in cache keys and in the grant providers, independent of the database
        // collation. Every grant index holds the provider key, so all three are rebuilt around the change.
        var ordinalProviderKeySql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            DROP INDEX IF EXISTS [IX_{grantsName}_TenantId_ProviderName_ProviderKey] ON {grantsTable};
            DROP INDEX IF EXISTS [IX_{grantsName}_TenantId_Name_ProviderName_ProviderKey] ON {grantsTable};
            DROP INDEX IF EXISTS [IX_{grantsName}_Name_ProviderName_ProviderKey_NoTenant] ON {grantsTable};
            ALTER TABLE {grantsTable} ALTER COLUMN [ProviderKey] nvarchar({lengths.PermissionGrantsProviderKeyMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            {tenantProviderIndex}
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{grantsName}_TenantId_Name_ProviderName_ProviderKey] ON {grantsTable} ([TenantId] ASC, [Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [TenantId] IS NOT NULL;
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{grantsName}_Name_ProviderName_ProviderKey_NoTenant] ON {grantsTable} ([Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [TenantId] IS NULL;
            """
        );

        // One lock row per tenant and target: every write to its grants updates it first. The key columns match the grants
        // table's, so two keys that select the same grants share one row, and a host grant's null tenant is stored as an
        // empty string. Nonclustered, because a clustered key stops at 900 bytes and the grants table's indexes allow 1,700.
        var scopesSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            IF OBJECT_ID(N'{schema}.{tables.ScopesName}', N'U') IS NULL
                CREATE TABLE {tables.Scopes} (
                    [TenantId] nvarchar({lengths.PermissionGrantsTenantIdMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [ProviderName] nvarchar({lengths.PermissionGrantsProviderNameMaxLength}) NOT NULL,
                    [ProviderKey] nvarchar({lengths.PermissionGrantsProviderKeyMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [Revision] bigint NOT NULL,
                    CONSTRAINT [PK_{tables.ScopesName}] PRIMARY KEY NONCLUSTERED ([TenantId] ASC, [ProviderName] ASC, [ProviderKey] ASC)
                );
            """
        );

        // Permission, group, parent, and provider names are compared ordinally in memory, in cache keys, and on
        // PostgreSQL. Apply the same binary collation on SQL Server and rebuild the affected indexes and scope key.
        var ordinalNamesSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            DROP INDEX IF EXISTS [IX_{groupsName}_Name] ON {groupsTable};
            ALTER TABLE {groupsTable} ALTER COLUMN [Name] nvarchar({lengths.PermissionGroupDefinitionsNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{groupsName}_Name] ON {groupsTable} ([Name] ASC);

            DROP INDEX IF EXISTS [IX_{definitionsName}_GroupName] ON {definitionsTable};
            DROP INDEX IF EXISTS [IX_{definitionsName}_Name] ON {definitionsTable};
            ALTER TABLE {definitionsTable} ALTER COLUMN [GroupName] nvarchar({lengths.PermissionGroupDefinitionsNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            ALTER TABLE {definitionsTable} ALTER COLUMN [Name] nvarchar({lengths.PermissionDefinitionsNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            ALTER TABLE {definitionsTable} ALTER COLUMN [ParentName] nvarchar({lengths.PermissionDefinitionsNameMaxLength}) COLLATE Latin1_General_100_BIN2 NULL;
            CREATE NONCLUSTERED INDEX [IX_{definitionsName}_GroupName] ON {definitionsTable} ([GroupName] ASC);
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{definitionsName}_Name] ON {definitionsTable} ([Name] ASC);

            DROP INDEX IF EXISTS [IX_{grantsName}_TenantId_ProviderName_ProviderKey] ON {grantsTable};
            DROP INDEX IF EXISTS [IX_{grantsName}_TenantId_Name_ProviderName_ProviderKey] ON {grantsTable};
            DROP INDEX IF EXISTS [IX_{grantsName}_Name_ProviderName_ProviderKey_NoTenant] ON {grantsTable};
            ALTER TABLE {grantsTable} ALTER COLUMN [Name] nvarchar({lengths.PermissionGrantsNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            ALTER TABLE {grantsTable} ALTER COLUMN [ProviderName] nvarchar({lengths.PermissionGrantsProviderNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            {tenantProviderIndex}
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{grantsName}_TenantId_Name_ProviderName_ProviderKey] ON {grantsTable} ([TenantId] ASC, [Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [TenantId] IS NOT NULL;
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{grantsName}_Name_ProviderName_ProviderKey_NoTenant] ON {grantsTable} ([Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [TenantId] IS NULL;

            IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = N'PK_{tables.ScopesName}' AND parent_object_id = OBJECT_ID(N'{schema}.{tables.ScopesName}'))
                ALTER TABLE {tables.Scopes} DROP CONSTRAINT [PK_{tables.ScopesName}];
            ALTER TABLE {tables.Scopes} ALTER COLUMN [ProviderName] nvarchar({lengths.PermissionGrantsProviderNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            ALTER TABLE {tables.Scopes} ADD CONSTRAINT [PK_{tables.ScopesName}] PRIMARY KEY NONCLUSTERED ([TenantId] ASC, [ProviderName] ASC, [ProviderKey] ASC);
            """
        );

        return new SchemaContribution(
            feature: SchemaContribution.FeatureId(
                "Permissions",
                (grantsName, _Defaults.GrantsName),
                (definitionsName, _Defaults.DefinitionsName),
                (groupsName, _Defaults.GroupsName),
                (tables.ScopesName, _Defaults.ScopesName)
            ),
            dialect: SqlServerSchemaDialect.Instance,
            createConnection: () => SqlServerDialect.Instance.CreateConnection(options.ConnectionString),
            schema: schema,
            steps:
            [
                // Every release from 0.65.0 until these steps were restored shipped both with the tenant-led provider
                // index, an edit made in place, and databases they provisioned recorded those texts. The third step
                // builds that index everywhere else.
                new SchemaStep(
                    StepVersion,
                    "Create the grant, definition, and group tables and their indexes.",
                    sql(tenantLeadsProviderIndex: false),
                    [SchemaRunnerChecksum.ForSql(sql(tenantLeadsProviderIndex: true))]
                ),
                new SchemaStep(
                    _OrdinalScopeStepVersion,
                    "Compare grant tenant IDs ordinally.",
                    ordinalScopeSql(tenantLeadsProviderIndex: false),
                    [SchemaRunnerChecksum.ForSql(ordinalScopeSql(tenantLeadsProviderIndex: true))]
                ),
                new SchemaStep(
                    _TenantProviderIndexStepVersion,
                    "Replace the grant provider index with one that leads with the tenant.",
                    tenantProviderIndexSql
                ),
                new SchemaStep(
                    AdvisoryMetadataStepVersion,
                    "Add advisory dependency and security-critical metadata columns to permission definitions.",
                    advisoryMetadataSql
                ),
                new SchemaStep(
                    _OrdinalProviderKeyStepVersion,
                    "Compare grant provider keys ordinally.",
                    ordinalProviderKeySql
                ),
                new SchemaStep(_ScopesStepVersion, "Create the permission grant scope lock table.", scopesSql),
                new SchemaStep(
                    _OrdinalNamesStepVersion,
                    "Compare permission, group, parent, and provider names ordinally.",
                    ordinalNamesSql
                ),
            ],
            hostStateTables: [definitionsName, groupsName],
            objects:
            [
                SchemaObject.Table(groupsName),
                SchemaObject.Table(definitionsName),
                SchemaObject.Table(grantsName),
                SchemaObject.Table(tables.ScopesName),
            ]
        );
    }
}
