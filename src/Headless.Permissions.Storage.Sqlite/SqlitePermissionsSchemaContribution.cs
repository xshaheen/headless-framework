// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.Sqlite;

namespace Headless.Permissions.Sqlite;

/// <summary>
/// The Permissions feature's schema contribution for SQLite: the grant, definition, group, and scope lock tables plus
/// their indexes, as one idempotent step the Headless schema runner applies.
/// </summary>
internal static class SqlitePermissionsSchemaContribution
{
    public const string StepVersion = "1";

    private static readonly RelationalPermissionsTables _Defaults = new(
        SqliteDialect.Instance,
        new PermissionsStorageOptions()
    );

    public static SchemaContribution Create(SqlitePermissionsOptions options, RelationalPermissionsTables tables)
    {
        var dialect = SqliteDialect.Instance;
        var schema = tables.Schema;
        var grantsName = tables.GrantsName;
        var definitionsName = tables.DefinitionsName;
        var groupsName = tables.GroupsName;
        var scopesName = tables.ScopesName;
        var grantsTable = tables.Grants;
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
                "name" TEXT NOT NULL CHECK (length("name") <= {lengths.PermissionGroupDefinitionsNameMaxLength}),
                "display_name" TEXT NOT NULL CHECK (length("display_name") <= {lengths.PermissionGroupDefinitionsDisplayNameMaxLength}),
                "extra_properties" TEXT NOT NULL,
                CONSTRAINT "pk_{groupsName}" PRIMARY KEY ("id")
            );

            CREATE TABLE IF NOT EXISTS {definitionsTable} (
                "id" TEXT NOT NULL,
                "group_name" TEXT NOT NULL CHECK (length("group_name") <= {lengths.PermissionGroupDefinitionsNameMaxLength}),
                "name" TEXT NOT NULL CHECK (length("name") <= {lengths.PermissionDefinitionsNameMaxLength}),
                "display_name" TEXT NOT NULL CHECK (length("display_name") <= {lengths.PermissionDefinitionsDisplayNameMaxLength}),
                "is_enabled" INTEGER NOT NULL,
                "parent_name" TEXT NULL CHECK ("parent_name" IS NULL OR length("parent_name") <= {lengths.PermissionDefinitionsNameMaxLength}),
                "providers" TEXT NULL CHECK ("providers" IS NULL OR length("providers") <= {lengths.PermissionDefinitionsProvidersMaxLength}),
                "is_security_critical" INTEGER NOT NULL DEFAULT 0,
                "depends_on" TEXT NULL,
                "extra_properties" TEXT NOT NULL,
                CONSTRAINT "pk_{definitionsName}" PRIMARY KEY ("id")
            );

            CREATE TABLE IF NOT EXISTS {grantsTable} (
                "id" TEXT NOT NULL,
                "name" TEXT NOT NULL CHECK (length("name") <= {lengths.PermissionGrantsNameMaxLength}),
                "provider_name" TEXT NOT NULL CHECK (length("provider_name") <= {lengths.PermissionGrantsProviderNameMaxLength}),
                "provider_key" TEXT NOT NULL CHECK (length("provider_key") <= {lengths.PermissionGrantsProviderKeyMaxLength}),
                "tenant_id" TEXT NULL CHECK ("tenant_id" IS NULL OR length("tenant_id") <= {lengths.PermissionGrantsTenantIdMaxLength}),
                "is_granted" INTEGER NOT NULL DEFAULT 1,
                "created_at" TEXT NOT NULL,
                "updated_at" TEXT NULL,
                CONSTRAINT "pk_{grantsName}" PRIMARY KEY ("id")
            );

            CREATE TABLE IF NOT EXISTS {scopesTable} (
                "tenant_id" TEXT NOT NULL CHECK (length("tenant_id") <= {lengths.PermissionGrantsTenantIdMaxLength}),
                "provider_name" TEXT NOT NULL CHECK (length("provider_name") <= {lengths.PermissionGrantsProviderNameMaxLength}),
                "provider_key" TEXT NOT NULL CHECK (length("provider_key") <= {lengths.PermissionGrantsProviderKeyMaxLength}),
                "revision" INTEGER NOT NULL,
                CONSTRAINT "pk_{scopesName}" PRIMARY KEY ("tenant_id", "provider_name", "provider_key")
            );

            CREATE UNIQUE INDEX IF NOT EXISTS {global($"ix_{groupsName}_name")} ON {groupsTable} ("name");
            CREATE INDEX IF NOT EXISTS {global(
                $"ix_{definitionsName}_group_name"
            )} ON {definitionsTable} ("group_name");
            CREATE UNIQUE INDEX IF NOT EXISTS {global($"ix_{definitionsName}_name")} ON {definitionsTable} ("name");
            CREATE INDEX IF NOT EXISTS {global(
                $"ix_{grantsName}_tenant_id_provider_name_provider_key"
            )} ON {grantsTable} ("tenant_id", "provider_name", "provider_key");
            CREATE UNIQUE INDEX IF NOT EXISTS {global(
                $"ix_{grantsName}_tenant_id_name_provider_name_provider_key"
            )} ON {grantsTable} ("tenant_id", "name", "provider_name", "provider_key") WHERE "tenant_id" IS NOT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS {global(
                $"ix_{grantsName}_name_provider_name_provider_key_no_tenant"
            )} ON {grantsTable} ("name", "provider_name", "provider_key") WHERE "tenant_id" IS NULL;
            """
        );

        return new SchemaContribution(
            feature: SchemaContribution.FeatureId(
                "Permissions",
                (grantsName, _Defaults.GrantsName),
                (definitionsName, _Defaults.DefinitionsName),
                (groupsName, _Defaults.GroupsName),
                (scopesName, _Defaults.ScopesName)
            ),
            dialect: SqliteSchemaDialect.Instance,
            createConnection: () => options.CreateConnection(dialect),
            schema: schema,
            steps: [new SchemaStep(StepVersion, "Create the grant, definition, group, and scope tables.", sql)],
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
                SchemaObject.Table(SqliteDialect.QualifiedName(schema, grantsName)),
                SchemaObject.Table(SqliteDialect.QualifiedName(schema, scopesName)),
            ]
        );
    }
}
