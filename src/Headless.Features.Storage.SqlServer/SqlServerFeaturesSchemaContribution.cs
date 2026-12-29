// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.SqlServer;

namespace Headless.Features.SqlServer;

/// <summary>
/// The Features feature's schema contribution for SQL Server: value, definition, and group tables, indexes, and ordinal scope keys.
/// </summary>
internal static class SqlServerFeaturesSchemaContribution
{
    public const string StepVersion = "1";
    private const string _OrdinalScopeStepVersion = "2";
    private const string _ScopesStepVersion = "3";
    private const string _OrdinalNamesStepVersion = "4";

    private static readonly RelationalFeaturesTables _Defaults = new(
        SqlServerDialect.Instance,
        new FeaturesStorageOptions()
    );

    public static SchemaContribution Create(SqlServerFeaturesOptions options, RelationalFeaturesTables tables)
    {
        var valuesName = tables.ValuesName;
        var definitionsName = tables.DefinitionsName;
        var groupsName = tables.GroupsName;
        var valuesTable = tables.Values;
        var definitionsTable = tables.Definitions;
        var lengths = tables.Options;
        var groupsTable = tables.Groups;
        var schema = tables.Schema;
        var valuesObject = $"{schema}.{valuesName}";
        var definitionsObject = $"{schema}.{definitionsName}";
        var groupsObject = $"{schema}.{groupsName}";

        var sql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            IF OBJECT_ID(N'{groupsObject}', N'U') IS NULL
                CREATE TABLE {groupsTable} (
                    [Id] uniqueidentifier NOT NULL,
                    [Name] nvarchar({lengths.FeatureGroupDefinitionsNameMaxLength}) NOT NULL,
                    [DisplayName] nvarchar({lengths.FeatureGroupDefinitionsDisplayNameMaxLength}) NOT NULL,
                    [ExtraProperties] nvarchar(max) NOT NULL,
                    CONSTRAINT [PK_{groupsName}] PRIMARY KEY CLUSTERED ([Id] ASC)
                );

            IF OBJECT_ID(N'{definitionsObject}', N'U') IS NULL
                CREATE TABLE {definitionsTable} (
                    [Id] uniqueidentifier NOT NULL,
                    [GroupName] nvarchar({lengths.FeatureGroupDefinitionsNameMaxLength}) NOT NULL,
                    [Name] nvarchar({lengths.FeatureDefinitionsNameMaxLength}) NOT NULL,
                    [DisplayName] nvarchar({lengths.FeatureDefinitionsDisplayNameMaxLength}) NOT NULL,
                    [ParentName] nvarchar({lengths.FeatureDefinitionsNameMaxLength}) NULL,
                    [Description] nvarchar({lengths.FeatureDefinitionsDescriptionMaxLength}) NULL,
                    [DefaultValue] nvarchar({lengths.FeatureDefinitionsDefaultValueMaxLength}) NULL,
                    [IsVisibleToClients] bit NOT NULL,
                    [IsAvailableToHost] bit NOT NULL,
                    [Providers] nvarchar({lengths.FeatureDefinitionsProvidersMaxLength}) NULL,
                    [ExtraProperties] nvarchar(max) NOT NULL,
                    CONSTRAINT [PK_{definitionsName}] PRIMARY KEY CLUSTERED ([Id] ASC)
                );

            IF OBJECT_ID(N'{valuesObject}', N'U') IS NULL
                CREATE TABLE {valuesTable} (
                    [Id] uniqueidentifier NOT NULL,
                    [Name] nvarchar({lengths.FeatureValuesNameMaxLength}) NOT NULL,
                    [Value] nvarchar({lengths.FeatureValuesValueMaxLength}) NOT NULL,
                    [ProviderName] nvarchar({lengths.FeatureValuesProviderNameMaxLength}) NOT NULL,
                    [ProviderKey] nvarchar({lengths.FeatureValuesProviderKeyMaxLength}) NULL,
                    [CreatedAt] datetimeoffset NOT NULL,
                    [UpdatedAt] datetimeoffset NULL,
                    CONSTRAINT [PK_{valuesName}] PRIMARY KEY CLUSTERED ([Id] ASC)
                );

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{groupsName}_Name' AND object_id = OBJECT_ID(N'{groupsObject}'))
                CREATE UNIQUE NONCLUSTERED INDEX [IX_{groupsName}_Name] ON {groupsTable} ([Name] ASC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{definitionsName}_GroupName' AND object_id = OBJECT_ID(N'{definitionsObject}'))
                CREATE NONCLUSTERED INDEX [IX_{definitionsName}_GroupName] ON {definitionsTable} ([GroupName] ASC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{definitionsName}_Name' AND object_id = OBJECT_ID(N'{definitionsObject}'))
                CREATE UNIQUE NONCLUSTERED INDEX [IX_{definitionsName}_Name] ON {definitionsTable} ([Name] ASC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{valuesName}_ProviderName_ProviderKey' AND object_id = OBJECT_ID(N'{valuesObject}'))
                CREATE NONCLUSTERED INDEX [IX_{valuesName}_ProviderName_ProviderKey] ON {valuesTable} ([ProviderName] ASC, [ProviderKey] ASC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{valuesName}_Name_ProviderName_ProviderKey' AND object_id = OBJECT_ID(N'{valuesObject}'))
                CREATE UNIQUE NONCLUSTERED INDEX [IX_{valuesName}_Name_ProviderName_ProviderKey] ON {valuesTable} ([Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [ProviderKey] IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{valuesName}_Name_ProviderName_NullProviderKey' AND object_id = OBJECT_ID(N'{valuesObject}'))
                CREATE UNIQUE NONCLUSTERED INDEX [IX_{valuesName}_Name_ProviderName_NullProviderKey] ON {valuesTable} ([Name] ASC, [ProviderName] ASC) WHERE [ProviderKey] IS NULL;


            """
        );

        // A tenant identifier is ordinal in the catalog and in cache keys, independent of the database collation.
        var ordinalScopeSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            DROP INDEX IF EXISTS [IX_{valuesName}_ProviderName_ProviderKey] ON {valuesTable};
            DROP INDEX IF EXISTS [IX_{valuesName}_Name_ProviderName_ProviderKey] ON {valuesTable};
            DROP INDEX IF EXISTS [IX_{valuesName}_Name_ProviderName_NullProviderKey] ON {valuesTable};
            ALTER TABLE {valuesTable} ALTER COLUMN [ProviderKey] nvarchar({lengths.FeatureValuesProviderKeyMaxLength}) COLLATE Latin1_General_100_BIN2 NULL;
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
                    [ProviderName] nvarchar({lengths.FeatureValuesProviderNameMaxLength}) NOT NULL,
                    [ProviderKey] nvarchar({lengths.FeatureValuesProviderKeyMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [Revision] bigint NOT NULL,
                    CONSTRAINT [PK_{tables.ScopesName}] PRIMARY KEY NONCLUSTERED ([ProviderName] ASC, [ProviderKey] ASC)
                );
            """
        );

        // Feature, group, parent, and provider names are compared ordinally in memory, in cache keys, and on
        // PostgreSQL. Apply the same binary collation on SQL Server and rebuild the indexes and scope key around each
        // column change.
        var ordinalNamesSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            DROP INDEX IF EXISTS [IX_{groupsName}_Name] ON {groupsTable};
            ALTER TABLE {groupsTable} ALTER COLUMN [Name] nvarchar({lengths.FeatureGroupDefinitionsNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{groupsName}_Name] ON {groupsTable} ([Name] ASC);

            DROP INDEX IF EXISTS [IX_{definitionsName}_GroupName] ON {definitionsTable};
            DROP INDEX IF EXISTS [IX_{definitionsName}_Name] ON {definitionsTable};
            ALTER TABLE {definitionsTable} ALTER COLUMN [GroupName] nvarchar({lengths.FeatureGroupDefinitionsNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            ALTER TABLE {definitionsTable} ALTER COLUMN [Name] nvarchar({lengths.FeatureDefinitionsNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            ALTER TABLE {definitionsTable} ALTER COLUMN [ParentName] nvarchar({lengths.FeatureDefinitionsNameMaxLength}) COLLATE Latin1_General_100_BIN2 NULL;
            CREATE NONCLUSTERED INDEX [IX_{definitionsName}_GroupName] ON {definitionsTable} ([GroupName] ASC);
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{definitionsName}_Name] ON {definitionsTable} ([Name] ASC);

            DROP INDEX IF EXISTS [IX_{valuesName}_ProviderName_ProviderKey] ON {valuesTable};
            DROP INDEX IF EXISTS [IX_{valuesName}_Name_ProviderName_ProviderKey] ON {valuesTable};
            DROP INDEX IF EXISTS [IX_{valuesName}_Name_ProviderName_NullProviderKey] ON {valuesTable};
            ALTER TABLE {valuesTable} ALTER COLUMN [Name] nvarchar({lengths.FeatureValuesNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            ALTER TABLE {valuesTable} ALTER COLUMN [ProviderName] nvarchar({lengths.FeatureValuesProviderNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            CREATE NONCLUSTERED INDEX [IX_{valuesName}_ProviderName_ProviderKey] ON {valuesTable} ([ProviderName] ASC, [ProviderKey] ASC);
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{valuesName}_Name_ProviderName_ProviderKey] ON {valuesTable} ([Name] ASC, [ProviderName] ASC, [ProviderKey] ASC) WHERE [ProviderKey] IS NOT NULL;
            CREATE UNIQUE NONCLUSTERED INDEX [IX_{valuesName}_Name_ProviderName_NullProviderKey] ON {valuesTable} ([Name] ASC, [ProviderName] ASC) WHERE [ProviderKey] IS NULL;

            IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = N'PK_{tables.ScopesName}' AND parent_object_id = OBJECT_ID(N'{schema}.{tables.ScopesName}'))
                ALTER TABLE {tables.Scopes} DROP CONSTRAINT [PK_{tables.ScopesName}];
            ALTER TABLE {tables.Scopes} ALTER COLUMN [ProviderName] nvarchar({lengths.FeatureValuesProviderNameMaxLength}) COLLATE Latin1_General_100_BIN2 NOT NULL;
            ALTER TABLE {tables.Scopes} ADD CONSTRAINT [PK_{tables.ScopesName}] PRIMARY KEY NONCLUSTERED ([ProviderName] ASC, [ProviderKey] ASC);
            """
        );

        return new SchemaContribution(
            feature: SchemaContribution.FeatureId(
                "Features",
                (valuesName, _Defaults.ValuesName),
                (definitionsName, _Defaults.DefinitionsName),
                (groupsName, _Defaults.GroupsName),
                (tables.ScopesName, _Defaults.ScopesName)
            ),
            dialect: SqlServerSchemaDialect.Instance,
            createConnection: () => SqlServerDialect.Instance.CreateConnection(options.ConnectionString),
            schema: schema,
            steps:
            [
                new SchemaStep(StepVersion, "Create the value, definition, and group tables and their indexes.", sql),
                new SchemaStep(
                    _OrdinalScopeStepVersion,
                    "Compare feature value scope keys ordinally.",
                    ordinalScopeSql
                ),
                new SchemaStep(_ScopesStepVersion, "Create the feature value scope lock table.", scopesSql),
                new SchemaStep(
                    _OrdinalNamesStepVersion,
                    "Compare feature, group, parent, and provider names ordinally.",
                    ordinalNamesSql
                ),
            ],
            hostStateTables: [definitionsName, groupsName],
            objects:
            [
                SchemaObject.Table(groupsName),
                SchemaObject.Table(definitionsName),
                SchemaObject.Table(valuesName),
                SchemaObject.Table(tables.ScopesName),
            ]
        );
    }
}
