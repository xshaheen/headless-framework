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
    public const string TenantProviderIndexStepVersion = "3";
    public const string AdvisoryMetadataStepVersion = "4";
    private const string _ScopesStepVersion = "5";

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

        // A grant lookup filters on the tenant first, so the provider index leads with it.
        var tenantProviderIndex =
            $"""CREATE INDEX IF NOT EXISTS "ix_{grantsName}_tenant_id_provider_name_provider_key" ON {grantsTable} ("tenant_id", "provider_name", "provider_key");""";
        var providerIndex =
            $"""CREATE INDEX IF NOT EXISTS "ix_{grantsName}_provider_name_provider_key" ON {grantsTable} ("provider_name", "provider_key");""";
        string indexesSql(bool tenantLeadsProviderIndex) => $"""
            CREATE UNIQUE INDEX IF NOT EXISTS "ix_{groupsName}_name" ON {groupsTable} ("name");
            CREATE INDEX IF NOT EXISTS "ix_{definitionsName}_group_name" ON {definitionsTable} ("group_name");
            CREATE UNIQUE INDEX IF NOT EXISTS "ix_{definitionsName}_name" ON {definitionsTable} ("name");
            {(tenantLeadsProviderIndex ? tenantProviderIndex : providerIndex)}
            CREATE UNIQUE INDEX IF NOT EXISTS "ix_{grantsName}_tenant_id_name_provider_name_provider_key" ON {grantsTable} ("tenant_id", "name", "provider_name", "provider_key") WHERE "tenant_id" IS NOT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS "ix_{grantsName}_name_provider_name_provider_key_no_tenant" ON {grantsTable} ("name", "provider_name", "provider_key") WHERE "tenant_id" IS NULL;
            """;

        var tenantProviderIndexSql = $"""
            DROP INDEX IF EXISTS {PostgreSqlDialect.Instance.Qualify(
                tables.Schema,
                $"ix_{grantsName}_provider_name_provider_key"
            )};
            {tenantProviderIndex}
            """;

        var advisoryMetadataSql = $"""
            ALTER TABLE {definitionsTable} ADD COLUMN IF NOT EXISTS "is_security_critical" boolean NOT NULL DEFAULT FALSE;
            ALTER TABLE {definitionsTable} ADD COLUMN IF NOT EXISTS "depends_on" text NULL;
            """;

        // One lock row per tenant and target: every write to its grants updates it first. The key columns match the grants
        // table's, so two keys that select the same grants share one row, and a host grant's null tenant is stored as an
        // empty string.
        var scopesSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            CREATE TABLE IF NOT EXISTS {tables.Scopes} (
                "tenant_id" character varying({lengths.PermissionGrantsTenantIdMaxLength}) NOT NULL,
                "provider_name" character varying({lengths.PermissionGrantsProviderNameMaxLength}) NOT NULL,
                "provider_key" character varying({lengths.PermissionGrantsProviderKeyMaxLength}) NOT NULL,
                "revision" bigint NOT NULL,
                CONSTRAINT "pk_{tables.ScopesName}" PRIMARY KEY ("tenant_id", "provider_name", "provider_key")
            );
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
            dialect: PostgreSqlSchemaDialect.Instance,
            createConnection: () => PostgreSqlDialect.Instance.CreateConnection(options.ConnectionString),
            schema: tables.Schema,
            steps:
            [
                new SchemaStep(TablesStepVersion, "Create the grant, definition, and group tables.", tablesSql),
                new SchemaStep(
                    IndexesStepVersion,
                    "Create the grant, definition, and group indexes.",
                    indexesSql(tenantLeadsProviderIndex: false),
                    // Every release from 0.65.0 until this step was restored shipped this step with the tenant-led
                    // provider index, an edit made in place, and databases they provisioned recorded that text. The
                    // next step builds that index everywhere else.
                    [SchemaRunnerChecksum.ForSql(indexesSql(tenantLeadsProviderIndex: true))]
                ),
                new SchemaStep(
                    TenantProviderIndexStepVersion,
                    "Replace the grant provider index with one that leads with the tenant.",
                    tenantProviderIndexSql
                ),
                new SchemaStep(
                    AdvisoryMetadataStepVersion,
                    "Add advisory dependency and security-critical metadata columns to permission definitions.",
                    advisoryMetadataSql
                ),
                new SchemaStep(_ScopesStepVersion, "Create the permission grant scope lock table.", scopesSql),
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
