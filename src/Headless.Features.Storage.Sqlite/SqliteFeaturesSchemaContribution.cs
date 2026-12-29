// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.Sqlite;

namespace Headless.Features.Sqlite;

/// <summary>
/// The Features feature's schema contribution for SQLite: the value, definition, group, and scope lock tables plus
/// their indexes, as one idempotent step the Headless schema runner applies.
/// </summary>
internal static class SqliteFeaturesSchemaContribution
{
    public const string StepVersion = "1";

    private static readonly RelationalFeaturesTables _Defaults = new(
        SqliteDialect.Instance,
        new FeaturesStorageOptions()
    );

    public static SchemaContribution Create(SqliteFeaturesOptions options, RelationalFeaturesTables tables)
    {
        var dialect = SqliteDialect.Instance;
        var schema = tables.Schema;
        var valuesName = tables.ValuesName;
        var definitionsName = tables.DefinitionsName;
        var groupsName = tables.GroupsName;
        var scopesName = tables.ScopesName;
        var valuesTable = tables.Values;
        var definitionsTable = tables.Definitions;
        var groupsTable = tables.Groups;
        var scopesTable = tables.Scopes;
        var lengths = tables.Options;

        // Index names are global to a SQLite file, so they carry the schema prefix like the tables.
        string global(string name) => dialect.Quote(SqliteDialect.QualifiedName(schema, name));

        // TEXT compares with SQLite's BINARY collation, matching PostgreSQL's ordinal comparison and SQL Server's BIN2
        // collation. CHECK constraints enforce every configured MaxLength so over-long values fail at the database
        // boundary just as they do on PostgreSQL and SQL Server.
        var sql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            CREATE TABLE IF NOT EXISTS {groupsTable} (
                "id" TEXT NOT NULL,
                "name" TEXT NOT NULL CHECK (length("name") <= {lengths.FeatureGroupDefinitionsNameMaxLength}),
                "display_name" TEXT NOT NULL CHECK (length("display_name") <= {lengths.FeatureGroupDefinitionsDisplayNameMaxLength}),
                "extra_properties" TEXT NOT NULL,
                CONSTRAINT "pk_{groupsName}" PRIMARY KEY ("id")
            );

            CREATE TABLE IF NOT EXISTS {definitionsTable} (
                "id" TEXT NOT NULL,
                "group_name" TEXT NOT NULL CHECK (length("group_name") <= {lengths.FeatureGroupDefinitionsNameMaxLength}),
                "name" TEXT NOT NULL CHECK (length("name") <= {lengths.FeatureDefinitionsNameMaxLength}),
                "display_name" TEXT NOT NULL CHECK (length("display_name") <= {lengths.FeatureDefinitionsDisplayNameMaxLength}),
                "parent_name" TEXT NULL CHECK ("parent_name" IS NULL OR length("parent_name") <= {lengths.FeatureDefinitionsNameMaxLength}),
                "description" TEXT NULL CHECK ("description" IS NULL OR length("description") <= {lengths.FeatureDefinitionsDescriptionMaxLength}),
                "default_value" TEXT NULL CHECK ("default_value" IS NULL OR length("default_value") <= {lengths.FeatureDefinitionsDefaultValueMaxLength}),
                "is_visible_to_clients" INTEGER NOT NULL,
                "is_available_to_host" INTEGER NOT NULL,
                "providers" TEXT NULL CHECK ("providers" IS NULL OR length("providers") <= {lengths.FeatureDefinitionsProvidersMaxLength}),
                "extra_properties" TEXT NOT NULL,
                CONSTRAINT "pk_{definitionsName}" PRIMARY KEY ("id")
            );

            CREATE TABLE IF NOT EXISTS {valuesTable} (
                "id" TEXT NOT NULL,
                "name" TEXT NOT NULL CHECK (length("name") <= {lengths.FeatureValuesNameMaxLength}),
                "value" TEXT NOT NULL CHECK (length("value") <= {lengths.FeatureValuesValueMaxLength}),
                "provider_name" TEXT NOT NULL CHECK (length("provider_name") <= {lengths.FeatureValuesProviderNameMaxLength}),
                "provider_key" TEXT NULL CHECK ("provider_key" IS NULL OR length("provider_key") <= {lengths.FeatureValuesProviderKeyMaxLength}),
                "created_at" TEXT NOT NULL,
                "updated_at" TEXT NULL,
                CONSTRAINT "pk_{valuesName}" PRIMARY KEY ("id")
            );

            CREATE TABLE IF NOT EXISTS {scopesTable} (
                "provider_name" TEXT NOT NULL CHECK (length("provider_name") <= {lengths.FeatureValuesProviderNameMaxLength}),
                "provider_key" TEXT NOT NULL CHECK (length("provider_key") <= {lengths.FeatureValuesProviderKeyMaxLength}),
                "revision" INTEGER NOT NULL,
                CONSTRAINT "pk_{scopesName}" PRIMARY KEY ("provider_name", "provider_key")
            );

            CREATE UNIQUE INDEX IF NOT EXISTS {global($"ix_{groupsName}_name")} ON {groupsTable} ("name");
            CREATE INDEX IF NOT EXISTS {global(
                $"ix_{definitionsName}_group_name"
            )} ON {definitionsTable} ("group_name");
            CREATE UNIQUE INDEX IF NOT EXISTS {global($"ix_{definitionsName}_name")} ON {definitionsTable} ("name");
            CREATE INDEX IF NOT EXISTS {global(
                $"ix_{valuesName}_provider_name_provider_key"
            )} ON {valuesTable} ("provider_name", "provider_key");
            CREATE UNIQUE INDEX IF NOT EXISTS {global(
                $"ix_{valuesName}_name_provider_name_provider_key"
            )} ON {valuesTable} ("name", "provider_name", "provider_key") WHERE "provider_key" IS NOT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS {global(
                $"ix_{valuesName}_name_provider_name_null_provider_key"
            )} ON {valuesTable} ("name", "provider_name") WHERE "provider_key" IS NULL;
            """
        );

        return new SchemaContribution(
            feature: SchemaContribution.FeatureId(
                "Features",
                (valuesName, _Defaults.ValuesName),
                (definitionsName, _Defaults.DefinitionsName),
                (groupsName, _Defaults.GroupsName),
                (scopesName, _Defaults.ScopesName)
            ),
            dialect: SqliteSchemaDialect.Instance,
            createConnection: () => options.CreateConnection(dialect),
            schema: schema,
            steps: [new SchemaStep(StepVersion, "Create the value, definition, group, and scope tables.", sql)],
            // SQLite has no schemas: the schema is a prefix of each table's name, so the stored table is named with it.
            hostStateTables:
            [
                SqliteDialect.QualifiedName(schema, definitionsName),
                SqliteDialect.QualifiedName(schema, groupsName),
            ],
            objects:
            [
                SchemaObject.Table(SqliteDialect.QualifiedName(schema, groupsName)),
                SchemaObject.Table(SqliteDialect.QualifiedName(schema, definitionsName)),
                SchemaObject.Table(SqliteDialect.QualifiedName(schema, valuesName)),
                SchemaObject.Table(SqliteDialect.QualifiedName(schema, scopesName)),
            ]
        );
    }
}
