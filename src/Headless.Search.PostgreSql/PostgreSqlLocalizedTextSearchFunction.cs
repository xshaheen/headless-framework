// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Sql.PostgreSql;

namespace Headless.Search.PostgreSql;

/// <summary>
/// Renders calls and idempotent <c>IMMUTABLE STRICT PARALLEL SAFE</c> DDL for the PostgreSQL JSONB
/// <see cref="Name"/> function that flattens a <c>LocalizedText</c> <c>jsonb</c> column into deterministic,
/// space-separated text for stored generated search columns and trigram or Arabic normalization.
/// </summary>
public static class PostgreSqlLocalizedTextSearchFunction
{
    /// <summary>The unqualified PostgreSQL function name (<c>localized_text_v1</c>).</summary>
    public const string Name = "localized_text_v1";

    /// <summary>The schema-qualified function name, for example <c>"headless".localized_text_v1</c>.</summary>
    public static string QualifiedName(string schema)
    {
        Argument.IsNotNullOrWhiteSpace(schema);

        return $"{PostgreSqlDialect.Instance.Quote(schema)}.{Name}";
    }

    /// <summary>
    /// Formats a call against <paramref name="column"/>: <c>"headless".localized_text_v1("Name")</c>.
    /// </summary>
    public static string Call(string schema, string column)
    {
        Argument.IsNotNullOrWhiteSpace(schema);
        Argument.IsNotNullOrWhiteSpace(column);

        return $"{QualifiedName(schema)}({PostgreSqlDialect.Instance.Quote(column)})";
    }

    /// <summary>
    /// Renders the idempotent DDL that creates <c>localized_text_v1(jsonb)</c> in <paramref name="schema"/> when
    /// missing. Never uses <c>CREATE OR REPLACE</c>, because stored generated columns depend on the function.
    /// </summary>
    public static string CreateSql(string schema)
    {
        return CreateSql(schema, checkArgTypes: true);
    }

    internal static string CreateSql(string schema, bool checkArgTypes)
    {
        PostgreSqlSearchFunction.ValidateIdentifier(schema, nameof(schema));

        var escapedSchema = schema.Replace("'", "''", StringComparison.Ordinal);
        var qualifiedName = QualifiedName(schema);
        var argTypesClause = checkArgTypes ? " AND p.proargtypes = ARRAY['pg_catalog.jsonb'::regtype]::oidvector" : "";

        return $"""
            DO $localized_text_v1$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1
                    FROM pg_catalog.pg_proc p
                    JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = '{escapedSchema}' AND p.proname = '{Name}'{argTypesClause}
                ) THEN
                    CREATE FUNCTION {qualifiedName}(input jsonb) RETURNS text
                        LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
                        AS $fn$
                        SELECT CASE
                            WHEN jsonb_typeof(input) = 'object' THEN
                                COALESCE(
                                    (
                                        SELECT string_agg(btrim(e.value), ' ' ORDER BY e.key COLLATE "C")
                                        FROM jsonb_each_text(input) AS e(key, value)
                                        WHERE btrim(e.value) <> ''
                                    ),
                                    ''
                                )
                            ELSE ''
                        END
                        $fn$;
                END IF;
            END
            $localized_text_v1$;
            """;
    }
}
