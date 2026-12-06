// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Search.PostgreSql;

namespace Headless.Search;

/// <summary>
/// Arabic-search extensions for <see cref="PostgreSqlSearchReadinessOptions" />.
/// </summary>
[PublicAPI]
public static class PostgreSqlArabicSearchReadinessExtensions
{
    private const string _ProbeInput = "أحمد";

    /// <summary>
    /// Adds a readiness probe verifying that the PostgreSQL normalization function for <paramref name="version" /> is
    /// installed and returns the expected normalized key.
    /// </summary>
    /// <param name="options">The readiness options to configure.</param>
    /// <param name="version">The Arabic search rule version to verify. Defaults to <see cref="ArabicSearchVersion.V1" />.</param>
    /// <param name="schema">
    /// Optional schema override. When <see langword="null" />, uses <see cref="PostgreSqlSearchReadinessOptions.Schema" />
    /// or the readiness check's default schema.
    /// </param>
    /// <returns>The same <paramref name="options" /> instance, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="schema" /> is provided and blank.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version" /> is not a defined version.</exception>
    public static PostgreSqlSearchReadinessOptions RequireArabicSearch(
        this PostgreSqlSearchReadinessOptions options,
        ArabicSearchVersion version = ArabicSearchVersion.V1,
        string? schema = null
    )
    {
        Argument.IsNotNull(options);
        _ = ArabicSearchRuleSet.For(version);

        var functionName = PostgreSqlArabicSearchFunction.Name(version);
        var expectedOutput = ArabicSearchNormalizer.Normalize(_ProbeInput, version);

        return options.RequireFunction(functionName, _ProbeInput, expectedOutput, schema);
    }
}
