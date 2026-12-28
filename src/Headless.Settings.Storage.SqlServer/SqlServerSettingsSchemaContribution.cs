// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.SqlServer;

namespace Headless.Settings.SqlServer;

/// <summary>
/// The Settings feature's schema contribution for SQL Server: definition and value tables, indexes, ordinal
/// scope keys, and the scope lock table.
/// </summary>
internal static class SqlServerSettingsSchemaContribution
{
    public const string TablesStepVersion = "1";
    public const string IndexesStepVersion = "2";
    private const string _OrdinalScopeStepVersion = "3";
    private const string _ScopesStepVersion = "4";
    private const string _OrdinalNamesStepVersion = "5";
    private const string _DefinitionScopeStepVersion = "6";

    private static readonly RelationalSettingsTables _Defaults = new(
        SqlServerDialect.Instance,
        new SettingsStorageOptions()
    );

    public static SchemaContribution Create(SqlServerSettingsOptions providerOptions, RelationalSettingsTables tables)
    {
        var schema = tables.Schema;
        var valuesName = tables.ValuesName;
        var definitionsName = tables.DefinitionsName;
        var valuesTable = tables.Values;
        var definitionsTable = tables.Definitions;
        var lengths = tables.Options;
        var valuesObject = $"{schema}.{valuesName}";
        var definitionsObject = $"{schema}.{definitionsName}";

        var tablesSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            IF OBJECT_ID(N'{definitionsObject}', N'U') IS NULL
                CREATE TABLE {definitionsTable} (
                    [Id] uniqueidentifier NOT NULL,
                    [Name] nvarchar({lengths.SettingDefinitionsNameMaxLength}) NOT NULL,
                    [DisplayName] nvarchar({lengths.SettingDefinitionsDisplayNameMaxLength}) NOT NULL,
                    [Description] nvarchar({lengths.SettingDefinitionsDescriptionMaxLength}) NULL,
                    [DefaultValue] nvarchar({lengths.SettingDefinitionsDefaultValueMaxLength}) NULL,
                    [IsVisibleToClients] bit NOT NULL,
                    [IsInherited] bit NOT NULL,
                    [IsEncrypted] bit NOT NULL,
                    [Providers] nvarchar({lengths.SettingDefinitionsProvidersMaxLength}) NULL,
                    [ExtraProperties] nvarchar(max) NOT NULL,
                    CONSTRAINT [PK_{definitionsName}] PRIMARY KEY CLUSTERED ([Id] ASC)
                );

            IF OBJECT_ID(N'{valuesObject}', N'U') IS NULL
                CREATE TABLE {valuesTable} (
                    [Id] uniqueidentifier NOT NULL,
                    [Name] nvarchar({lengths.SettingValuesNameMaxLength}) NOT NULL,
                    [Value] nvarchar({lengths.SettingValuesValueMaxLength}) NOT NULL,
                    [ProviderName] nvarchar({lengths.SettingValuesProviderNameMaxLength}) NOT NULL,
                    [ProviderKey] nvarchar({lengths.SettingValuesProviderKeyMaxLength}) NULL,
                    [CreatedAt] datetimeoffset NOT NULL,
                    [UpdatedAt] datetimeoffset NULL,
                    CONSTRAINT [PK_{valuesName}] PRIMARY KEY CLUSTERED ([Id] ASC)
                );
            """
        );

        // Mirror the PG sibling: two filtered unique indexes split on (ProviderKey IS NOT NULL) and
        // (ProviderKey IS NULL). SqlServer's standard NULL-distinct semantics let duplicate (Name, ProviderName)
        // host-scope rows slip past a plain unique index without the filter.
        var indexesSql = $"""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{definitionsName}_Name' AND object_id = OBJECT_ID(N'{definitionsObject}'))
                CREATE UNIQUE NONCLUSTERED INDEX [IX_{definitionsName}_Name] ON {definitionsTable} ([Name] ASC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{valuesName}_ProviderName_ProviderKey' AND object_id = OBJECT_ID(N'{valuesObject}'))
                CREATE NONCLUSTERED INDEX [IX_{valuesName}_ProviderName_ProviderKey] ON {valuesTable} ([ProviderName] ASC, [ProviderKey] ASC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{valuesName}_Name_ProviderName_ProviderKey' AND object_id = OBJECT_ID(N'{valuesObject}'))
                CREATE UNIQUE NONCLUSTERED INDEX [IX_{valuesName}_Name_ProviderName_ProviderKey] ON {valuesTable} ([Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [ProviderKey] IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{valuesName}_Name_ProviderName_NullProviderKey' AND object_id = OBJECT_ID(N'{valuesObject}'))
                CREATE UNIQUE NONCLUSTERED INDEX [IX_{valuesName}_Name_ProviderName_NullProviderKey] ON {valuesTable} ([Name] ASC, [ProviderName] ASC) WHERE [ProviderKey] IS NULL;
            """;

        // A tenant identifier is ordinal in the catalog and in cache keys, independent of the database collation.
        var ordinalScopeSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            DROP INDEX IF EXISTS [IX_{valuesName}_ProviderName_ProviderKey] ON {valuesTable};
            DROP INDEX IF EXISTS [IX_{valuesName}_Name_ProviderName_ProviderKey] ON {valuesTable};
            DROP INDEX IF EXISTS [IX_{valuesName}_Name_ProviderName_NullProviderKey] ON {valuesTable};
            ALTER TABLE {valuesTable} ALTER COLUMN [ProviderKey] nvarchar({lengths.SettingValuesProviderKeyMaxLength}) COLLATE Latin1_General_100_BIN2 NULL;
            CREATE NONCLUSTERED INDEX [IX_{valuesName}_ProviderName_ProviderKey] ON {valuesTable} ([ProviderName] ASC, [ProviderKey] ASC);
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{valuesName}_Name_ProviderName_ProviderKey] ON {valuesTable} ([Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [ProviderKey] IS NOT NULL;
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{valuesName}_Name_ProviderName_NullProviderKey] ON {valuesTable} ([Name] ASC, [ProviderName] ASC) WHERE [ProviderKey] IS NULL;
            """
        );

        // One lock row per scope: every write to a scope's values updates it first. The key columns match the values
        // table's, so two keys that select the same values share one row, and a null key is stored as an empty string.
        // Nonclustered, because a clustered key stops at 900 bytes and the values table's indexes allow 1,700.
        var scopesSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            IF OBJECT_ID(N'{schema}.{tables.ScopesName}', N'U') IS NULL
                CREATE TABLE {tables.Scopes} (
                    [ProviderName] nvarchar({lengths.SettingValuesProviderNameMaxLength}) NOT NULL,
                    [ProviderKey] nvarchar({lengths.SettingValuesProviderKeyMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [Revision] bigint NOT NULL,
                    CONSTRAINT [PK_{tables.ScopesName}] PRIMARY KEY NONCLUSTERED ([ProviderName] ASC, [ProviderKey] ASC)
                );
            """
        );

        // Setting and provider names are compared ordinally in memory, in cache keys, and on PostgreSQL.
        // Apply the same binary collation on SQL Server and rebuild the indexes and scope key around each column change.
        var ordinalNamesSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            DROP INDEX IF EXISTS [IX_{definitionsName}_Name] ON {definitionsTable};
            ALTER TABLE {definitionsTable} ALTER COLUMN [Name] nvarchar({lengths.SettingDefinitionsNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{definitionsName}_Name] ON {definitionsTable} ([Name] ASC);

            DROP INDEX IF EXISTS [IX_{valuesName}_ProviderName_ProviderKey] ON {valuesTable};
            DROP INDEX IF EXISTS [IX_{valuesName}_Name_ProviderName_ProviderKey] ON {valuesTable};
            DROP INDEX IF EXISTS [IX_{valuesName}_Name_ProviderName_NullProviderKey] ON {valuesTable};
            ALTER TABLE {valuesTable} ALTER COLUMN [Name] nvarchar({lengths.SettingValuesNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            ALTER TABLE {valuesTable} ALTER COLUMN [ProviderName] nvarchar({lengths.SettingValuesProviderNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            CREATE NONCLUSTERED INDEX [IX_{valuesName}_ProviderName_ProviderKey] ON {valuesTable} ([ProviderName] ASC, [ProviderKey] ASC);
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{valuesName}_Name_ProviderName_ProviderKey] ON {valuesTable} ([Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [ProviderKey] IS NOT NULL;
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{valuesName}_Name_ProviderName_NullProviderKey] ON {valuesTable} ([Name] ASC, [ProviderName] ASC) WHERE [ProviderKey] IS NULL;

            IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = N'PK_{tables.ScopesName}' AND parent_object_id = OBJECT_ID(N'{schema}.{tables.ScopesName}'))
                ALTER TABLE {tables.Scopes} DROP CONSTRAINT [PK_{tables.ScopesName}];
            ALTER TABLE {tables.Scopes} ALTER COLUMN [ProviderName] nvarchar({lengths.SettingValuesProviderNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            ALTER TABLE {tables.Scopes} ADD CONSTRAINT [PK_{tables.ScopesName}] PRIMARY KEY NONCLUSTERED ([ProviderName] ASC, [ProviderKey] ASC);
            """
        );

        // 3 is the user level, which allows a value at every level, as every definition did before this column.
        var definitionScopeSql = $"""
            IF COL_LENGTH(N'{definitionsObject}', N'Scope') IS NULL
                ALTER TABLE {definitionsTable} ADD [Scope] int NOT NULL CONSTRAINT [DF_{definitionsName}_Scope] DEFAULT 3;
            """;

        return new SchemaContribution(
            feature: SchemaContribution.FeatureId(
                "Settings",
                (valuesName, _Defaults.ValuesName),
                (definitionsName, _Defaults.DefinitionsName),
                (tables.ScopesName, _Defaults.ScopesName)
            ),
            dialect: SqlServerSchemaDialect.Instance,
            createConnection: () => SqlServerDialect.Instance.CreateConnection(providerOptions.ConnectionString),
            schema: schema,
            steps:
            [
                new SchemaStep(TablesStepVersion, "Create the setting definition and value tables.", tablesSql),
                new SchemaStep(
                    IndexesStepVersion,
                    "Create the setting definition and value unique indexes.",
                    indexesSql
                ),
                new SchemaStep(
                    _OrdinalScopeStepVersion,
                    "Compare setting value scope keys ordinally.",
                    ordinalScopeSql
                ),
                new SchemaStep(_ScopesStepVersion, "Create the setting value scope lock table.", scopesSql),
                new SchemaStep(
                    _OrdinalNamesStepVersion,
                    "Compare setting and provider names ordinally.",
                    ordinalNamesSql
                ),
                new SchemaStep(
                    _DefinitionScopeStepVersion,
                    "Add the scope of a setting definition.",
                    definitionScopeSql
                ),
            ],
            hostStateTables: [definitionsName],
            objects:
            [
                SchemaObject.Table(definitionsName),
                SchemaObject.Table(valuesName),
                SchemaObject.Table(tables.ScopesName),
            ]
        );
    }
}
