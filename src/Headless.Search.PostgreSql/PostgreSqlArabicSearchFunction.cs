// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Sql.PostgreSql;

namespace Headless.Search.PostgreSql;

/// <summary>Renders the PostgreSQL function of one Arabic search rule version from its <see cref="ArabicSearchRuleSet" />.</summary>
internal static class PostgreSqlArabicSearchFunction
{
    /// <summary>The schema-qualified function name: <c>"headless".ar_norm_v1</c>.</summary>
    public static string QualifiedName(string schema, ArabicSearchVersion version)
    {
        Argument.IsNotNullOrWhiteSpace(schema);

        return $"{PostgreSqlDialect.Instance.Quote(schema)}.{Name(version)}";
    }

    /// <summary>The unqualified function name of <paramref name="version" />: <c>ar_norm_v1</c>.</summary>
    public static string Name(ArabicSearchVersion version)
    {
        return string.Create(CultureInfo.InvariantCulture, $"ar_norm_v{(int)ArabicSearchRuleSet.For(version).Version}");
    }

    /// <summary>
    /// The call that builds a stored key from <paramref name="column" />: <c>"headless".ar_norm_v1("name")</c>. The
    /// generated column and a later <c>SET EXPRESSION</c> must render it identically, or EF Core sees model drift.
    /// </summary>
    public static string Call(string schema, ArabicSearchVersion version, string column)
    {
        Argument.IsNotNullOrWhiteSpace(column);

        return $"{QualifiedName(schema, version)}({PostgreSqlDialect.Instance.Quote(column)})";
    }

    /// <summary>
    /// The idempotent DDL that creates the function when the schema lacks it. It never replaces an existing function:
    /// stored generated columns and indexes depend on it, and a replaced body would leave their values stale with no
    /// error. A rule change is a new version, so it is a new function.
    /// </summary>
    public static string CreateSql(string schema, ArabicSearchVersion version, bool checkArgTypes = true)
    {
        var rules = ArabicSearchRuleSet.For(version);

        return PostgreSqlSearchFunction.CreateSql(
            schema,
            Name(version),
            rules.Rules,
            quoteFunctionName: false,
            checkArgTypes: checkArgTypes
        );
    }
}
