// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Search.PostgreSql;

namespace Headless.Search;

/// <summary>Localized-text search extensions for <see cref="PostgreSqlSearchReadinessOptions" />.</summary>
[PublicAPI]
public static class PostgreSqlLocalizedTextSearchReadinessExtensions
{
    private const string _ProbeInput = "{\"ar\":\"القاهرة\",\"en\":\"Cairo\"}";
    private const string _ProbeExpected = "القاهرة Cairo";

    /// <summary>
    /// Adds a readiness probe verifying that <c>localized_text_v1(jsonb)</c> is installed and flattens a sample
    /// <c>LocalizedText</c> JSONB value as expected.
    /// </summary>
    /// <param name="options">The readiness options to configure.</param>
    /// <param name="schema">
    /// Optional schema override. When <see langword="null" />, uses <see cref="PostgreSqlSearchReadinessOptions.Schema" />
    /// or the readiness check's default schema.
    /// </param>
    /// <returns>The same <paramref name="options" /> instance, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="schema" /> is provided and blank.</exception>
    public static PostgreSqlSearchReadinessOptions RequireLocalizedTextSearch(
        this PostgreSqlSearchReadinessOptions options,
        string? schema = null
    )
    {
        Argument.IsNotNull(options);

        return options.RequireFunction(
            new PostgreSqlSearchFunctionProbe(
                PostgreSqlLocalizedTextSearchFunction.Name,
                _ProbeInput,
                _ProbeExpected,
                schema
            )
            {
                IsJsonbInput = true,
            }
        );
    }
}
