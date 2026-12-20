// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.PostgreSql;

namespace Headless.Permissions.PostgreSql;

/// <summary>
/// The Permissions feature's schema contribution for PostgreSQL: the grant, definition, and group tables, then their
/// indexes, as idempotent steps the Headless schema runner applies.
/// </summary>
internal static class PostgreSqlPermissionsSchemaContribution
{
    public const string TablesStepVersion = "1";
    public const string IndexesStepVersion = "2";

    private static readonly RelationalPermissionsTables _Defaults = new(
        PostgreSqlDialect.Instance,
        new PermissionsStorageOptions()
    );

    public static SchemaContribution Create(PostgreSqlPermissionsOptions options, RelationalPermissionsTables tables)
    {
        var grantsName = tables.GrantsName;
        var definitionsName = tables.DefinitionsName;
        var groupsName = tables.GroupsName;
        var grantsTable = tables.Grants;
        var definitionsTable = tables.Definitions;
        var groupsTable = tables.Groups;
        var lengths = tables.Options;

        var tablesSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            CREATE TABLE IF NOT EXISTS {groupsTable} (
                "id" uuid NOT NULL,
                "name" character varying({lengths.PermissionGroupDefinitionsNameMaxLength}) NOT NULL,
                "display_name" character varying({lengths.PermissionGroupDefinitionsDisplayNameMaxLength}) NOT NULL,
                "extra_properties" text NOT NULL,
                CONSTRAINT "pk_{groupsName}" PRIMARY KEY ("id")
            );

            CREATE TABLE IF NOT EXISTS {definitionsTable} (
                "id" uuid NOT NULL,
                "group_name" character varying({lengths.PermissionGroupDefinitionsNameMaxLength}) NOT NULL,
                "name" character varying({lengths.PermissionDefinitionsNameMaxLength}) NOT NULL,
                "display_name" character varying({lengths.PermissionDefinitionsDisplayNameMaxLength}) NOT NULL,
                "is_enabled" boolean NOT NULL,
                "parent_name" character varying({lengths.PermissionDefinitionsNameMaxLength}),
                "providers" character varying({lengths.PermissionDefinitionsProvidersMaxLength}),
                "extra_properties" text NOT NULL,
                CONSTRAINT "pk_{definitionsName}" PRIMARY KEY ("id")
            );

            CREATE TABLE IF NOT EXISTS {grantsTable} (
                "id" uuid NOT NULL,
                "name" character varying({lengths.PermissionGrantsNameMaxLength}) NOT NULL,
                "provider_name" character varying({lengths.PermissionGrantsProviderNameMaxLength}) NOT NULL,
                "provider_key" character varying({lengths.PermissionGrantsProviderKeyMaxLength}) NOT NULL,
                "tenant_id" character varying({lengths.PermissionGrantsTenantIdMaxLength}),
                "is_granted" boolean NOT NULL DEFAULT TRUE,
                "created_at" timestamp with time zone NOT NULL,
                "updated_at" timestamp with time zone,
                CONSTRAINT "pk_{grantsName}" PRIMARY KEY ("id")
            );
            """
        );

        var indexesSql = $"""
            CREATE UNIQUE INDEX IF NOT EXISTS "ix_{groupsName}_name" ON {groupsTable} ("name");
            CREATE INDEX IF NOT EXISTS "ix_{definitionsName}_group_name" ON {definitionsTable} ("group_name");
            CREATE UNIQUE INDEX IF NOT EXISTS "ix_{definitionsName}_name" ON {definitionsTable} ("name");
            CREATE INDEX IF NOT EXISTS "ix_{grantsName}_tenant_id_provider_name_provider_key" ON {grantsTable} ("tenant_id", "provider_name", "provider_key");
            CREATE UNIQUE INDEX IF NOT EXISTS "ix_{grantsName}_tenant_id_name_provider_name_provider_key" ON {grantsTable} ("tenant_id", "name", "provider_name", "provider_key") WHERE "tenant_id" IS NOT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS "ix_{grantsName}_name_provider_name_provider_key_no_tenant" ON {grantsTable} ("name", "provider_name", "provider_key") WHERE "tenant_id" IS NULL;
            """;

        return new SchemaContribution(
            feature: SchemaContribution.FeatureId(
                "Permissions",
                (grantsName, _Defaults.GrantsName),
                (definitionsName, _Defaults.DefinitionsName),
                (groupsName, _Defaults.GroupsName)
            ),
            dialect: PostgreSqlSchemaDialect.Instance,
            createConnection: () => PostgreSqlDialect.Instance.CreateConnection(options.ConnectionString),
            schema: tables.Schema,
            steps:
            [
                new SchemaStep(TablesStepVersion, "Create the grant, definition, and group tables.", tablesSql),
                new SchemaStep(IndexesStepVersion, "Create the grant, definition, and group indexes.", indexesSql),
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
