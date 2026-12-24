// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.PostgreSql;

namespace Headless.Search.PostgreSql;

/// <summary>
/// Builds a PostgreSQL <see cref="SchemaContribution" /> that creates a custom <see cref="SearchRuleSet" /> function.
/// </summary>
internal static class PostgreSqlSearchSchemaContribution
{
    public static SchemaContribution Create(
        PostgreSqlSearchOptions options,
        string feature,
        string stepVersion,
        string functionName,
        SearchRuleSet rules
    )
    {
        // No SchemaObject is declared: dropping a function would cascade into the application's generated columns,
        // so purge and delete stay unsupported for this contribution.
        return new SchemaContribution(
            feature: SchemaContribution.FeatureId(feature),
            dialect: PostgreSqlSchemaDialect.Instance,
            createConnection: () => PostgreSqlDialect.Instance.CreateConnection(options.ConnectionString),
            schema: options.Schema,
            steps:
            [
                new SchemaStep(
                    stepVersion,
                    $"Create {functionName}.",
                    PostgreSqlSearchFunction.CreateSql(options.Schema, functionName, rules)
                ),
            ]
        );
    }
}
