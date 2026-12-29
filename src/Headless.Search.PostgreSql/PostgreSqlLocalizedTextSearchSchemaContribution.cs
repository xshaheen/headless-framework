// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.PostgreSql;

namespace Headless.Search.PostgreSql;

/// <summary>The localized-text search schema contribution for PostgreSQL: creates <c>localized_text_v1(jsonb)</c>.</summary>
internal static class PostgreSqlLocalizedTextSearchSchemaContribution
{
    public const string Feature = "LocalizedTextSearch";

    public static SchemaContribution Create(PostgreSqlSearchOptions options)
    {
        // No SchemaObject is declared: dropping the function would cascade into generated columns.
        return new SchemaContribution(
            feature: SchemaContribution.FeatureId(Feature),
            dialect: PostgreSqlSchemaDialect.Instance,
            createConnection: () => PostgreSqlDialect.Instance.CreateConnection(options.ConnectionString),
            schema: options.Schema,
            steps:
            [
                // Shipped step 1 stays frozen so upgraded databases verify its recorded checksum; step 2 ensures
                // localized_text_v1(jsonb) is created even when an overload with different argument types already exists.
                new SchemaStep(
                    "1",
                    "Create localized_text_v1.",
                    PostgreSqlLocalizedTextSearchFunction.CreateSql(options.Schema, checkArgTypes: false)
                ),
                new SchemaStep(
                    "2",
                    "Ensure localized_text_v1(jsonb) exists regardless of same-named overloads.",
                    PostgreSqlLocalizedTextSearchFunction.CreateSql(options.Schema, checkArgTypes: true)
                ),
            ]
        );
    }
}
