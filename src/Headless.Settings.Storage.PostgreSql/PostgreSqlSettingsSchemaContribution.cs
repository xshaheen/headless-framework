// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.PostgreSql;

namespace Headless.Settings.PostgreSql;

/// <summary>
/// The Settings feature's schema contribution for PostgreSQL: the definition and value tables, their unique indexes,
/// and the scope lock table, as idempotent steps the Headless schema runner applies.
/// </summary>
internal static class PostgreSqlSettingsSchemaContribution
{
    public const string TablesStepVersion = "1";
    public const string IndexesStepVersion = "2";
    private const string _ScopesStepVersion = "3";
    private const string _DefinitionScopeStepVersion = "4";

    private static readonly RelationalSettingsTables _Defaults = new(
        PostgreSqlDialect.Instance,
        new SettingsStorageOptions()
    );

    public static SchemaContribution Create(PostgreSqlSettingsOptions providerOptions, RelationalSettingsTables tables)
    {
        var valuesName = tables.ValuesName;
        var definitionsName = tables.DefinitionsName;
        var valuesTable = tables.Values;
        var definitionsTable = tables.Definitions;
        var lengths = tables.Options;

        var tablesSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            CREATE TABLE IF NOT EXISTS {definitionsTable} (
                "id" uuid NOT NULL,
                "name" character varying({lengths.SettingDefinitionsNameMaxLength}) NOT NULL,
                "display_name" character varying({lengths.SettingDefinitionsDisplayNameMaxLength}) NOT NULL,
                "description" character varying({lengths.SettingDefinitionsDescriptionMaxLength}),
                "default_value" character varying({lengths.SettingDefinitionsDefaultValueMaxLength}),
                "is_visible_to_clients" boolean NOT NULL,
                "is_inherited" boolean NOT NULL,
                "is_encrypted" boolean NOT NULL,
                "providers" character varying({lengths.SettingDefinitionsProvidersMaxLength}),
                "extra_properties" text NOT NULL,
                CONSTRAINT "pk_{definitionsName}" PRIMARY KEY ("id")
            );

            CREATE TABLE IF NOT EXISTS {valuesTable} (
                "id" uuid NOT NULL,
                "name" character varying({lengths.SettingValuesNameMaxLength}) NOT NULL,
                "value" character varying({lengths.SettingValuesValueMaxLength}) NOT NULL,
                "provider_name" character varying({lengths.SettingValuesProviderNameMaxLength}) NOT NULL,
                "provider_key" character varying({lengths.SettingValuesProviderKeyMaxLength}),
                "created_at" timestamp with time zone NOT NULL,
                "updated_at" timestamp with time zone,
                CONSTRAINT "pk_{valuesName}" PRIMARY KEY ("id")
            );
            """
        );

        // Two partial unique indexes split on provider_key nullability: a plain unique index treats NULLs as
        // distinct, so duplicate (name, provider_name) host-scope rows would slip past it.
        var indexesSql = $"""
            CREATE UNIQUE INDEX IF NOT EXISTS "ix_{definitionsName}_name" ON {definitionsTable} ("name");
            CREATE INDEX IF NOT EXISTS "ix_{valuesName}_provider_name_provider_key" ON {valuesTable} ("provider_name", "provider_key");
            CREATE UNIQUE INDEX IF NOT EXISTS "ix_{valuesName}_name_provider_name_provider_key" ON {valuesTable} ("name", "provider_name", "provider_key") WHERE "provider_key" IS NOT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS "ix_{valuesName}_name_provider_name_null_provider_key" ON {valuesTable} ("name", "provider_name") WHERE "provider_key" IS NULL;
            """;

        // One lock row per scope: every write to a scope's values updates it first. The key columns match the values
        // table's, so two keys that select the same values share one row, and a null key is stored as an empty string.
        var scopesSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            CREATE TABLE IF NOT EXISTS {tables.Scopes} (
                "provider_name" character varying({lengths.SettingValuesProviderNameMaxLength}) NOT NULL,
                "provider_key" character varying({lengths.SettingValuesProviderKeyMaxLength}) NOT NULL,
                "revision" bigint NOT NULL,
                CONSTRAINT "pk_{tables.ScopesName}" PRIMARY KEY ("provider_name", "provider_key")
            );
            """
        );

        // 3 is the user level, which allows a value at every level, as every definition did before this column.
        var definitionScopeSql = $"""
            ALTER TABLE {definitionsTable} ADD COLUMN IF NOT EXISTS "scope" integer NOT NULL DEFAULT 3;
            """;

        return new SchemaContribution(
            feature: SchemaContribution.FeatureId(
                "Settings",
                (valuesName, _Defaults.ValuesName),
                (definitionsName, _Defaults.DefinitionsName),
                (tables.ScopesName, _Defaults.ScopesName)
            ),
            dialect: PostgreSqlSchemaDialect.Instance,
            createConnection: () => PostgreSqlDialect.Instance.CreateConnection(providerOptions.ConnectionString),
            schema: tables.Schema,
            steps:
            [
                new SchemaStep(TablesStepVersion, "Create the setting definition and value tables.", tablesSql),
                new SchemaStep(
                    IndexesStepVersion,
                    "Create the setting definition and value unique indexes.",
                    indexesSql
                ),
                new SchemaStep(_ScopesStepVersion, "Create the setting value scope lock table.", scopesSql),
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
