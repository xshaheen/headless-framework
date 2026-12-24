// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;

namespace Headless.Search.PostgreSql;

/// <summary>
/// Configures what PostgreSQL search readiness checks verify: <c>pg_trgm</c> UTF-8 trigram support and any SQL
/// normalization functions the application depends on.
/// </summary>
[PublicAPI]
public sealed class PostgreSqlSearchReadinessOptions
{
    private readonly List<PostgreSqlSearchFunctionProbe> _functions = [];

    /// <summary>
    /// The default schema used for function probes that do not specify their own schema. When <see langword="null" />,
    /// <see cref="PostgreSqlSearchHealthChecksExtensions.AddPostgreSqlSearch" /> uses
    /// <see cref="PostgreSqlSearchOptions.Schema" /> and <see cref="PostgreSqlSearch" /> uses
    /// <see cref="HeadlessStorageDefaults.Schema" />.
    /// </summary>
    public string? Schema { get; set; }

    /// <summary>
    /// When <see langword="true" /> (the default), verifies that <c>pg_trgm</c> is installed on the
    /// <c>search_path</c> and produces trigrams for non-ASCII UTF-8 text (catching a misconfigured
    /// <c>LC_CTYPE = 'C'</c> database). Set to <see langword="false" /> when the database does not use <c>pg_trgm</c>.
    /// </summary>
    public bool RequireTrigrams { get; set; } = true;

    /// <summary>The SQL normalization functions to verify during the readiness probe.</summary>
    public IReadOnlyList<PostgreSqlSearchFunctionProbe> Functions => _functions;

    /// <summary>Adds a SQL normalization function probe to verify.</summary>
    /// <param name="probe">The function probe to add.</param>
    /// <returns>This options instance, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="probe" /> is <see langword="null" />.</exception>
    public PostgreSqlSearchReadinessOptions RequireFunction(PostgreSqlSearchFunctionProbe probe)
    {
        Argument.IsNotNull(probe);

        _functions.Add(probe);

        return this;
    }

    /// <summary>Adds a SQL normalization function probe to verify.</summary>
    /// <param name="functionName">The unqualified PostgreSQL function name.</param>
    /// <param name="sampleInput">The sample input text passed to the function.</param>
    /// <param name="expectedOutput">The expected text returned by the function.</param>
    /// <param name="schema">Optional schema override for this function.</param>
    /// <returns>This options instance, for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="functionName" /> is blank, or <paramref name="schema" /> is provided and blank.
    /// </exception>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="sampleInput" /> or <paramref name="expectedOutput" /> is <see langword="null" />.
    /// </exception>
    public PostgreSqlSearchReadinessOptions RequireFunction(
        string functionName,
        string sampleInput,
        string expectedOutput,
        string? schema = null
    )
    {
        return RequireFunction(new PostgreSqlSearchFunctionProbe(functionName, sampleInput, expectedOutput, schema));
    }
}
