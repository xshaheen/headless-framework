// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Search.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Headless.Search;

/// <summary>Health-check registration extensions for PostgreSQL search.</summary>
[PublicAPI]
public static class PostgreSqlSearchHealthChecksExtensions
{
    /// <summary>The default registration name of the PostgreSQL search health check.</summary>
    public const string DefaultName = "search-postgresql";

    /// <summary>
    /// Registers an opt-in readiness health check that probes the database configured by
    /// <c>AddHeadlessSearch(setup =&gt; setup.UsePostgreSql(...))</c> to verify that <c>pg_trgm</c> produces trigrams
    /// for non-ASCII UTF-8 text (catching a misconfigured <c>LC_CTYPE = 'C'</c> database) and, when
    /// <paramref name="version" /> is supplied, that its search function is installed and returning the expected key.
    /// </summary>
    /// <param name="builder">The <see cref="IHealthChecksBuilder" /> to add the check to.</param>
    /// <param name="name">The health check name; defaults to <see cref="DefaultName" />.</param>
    /// <param name="version">
    /// The Arabic search rule version to verify, or <see langword="null" /> to verify only <c>pg_trgm</c> and UTF-8
    /// trigram support without requiring an <c>ar_norm</c> function. Defaults to <see cref="ArabicSearchVersion.V1" />.
    /// </param>
    /// <param name="requireTrigrams">
    /// When <see langword="true" /> (the default), verifies that <c>pg_trgm</c> is installed and produces trigrams for
    /// non-ASCII UTF-8 text. Set to <see langword="false" /> when the database does not use <c>pg_trgm</c>.
    /// </param>
    /// <param name="failureStatus">
    /// The <see cref="HealthStatus" /> reported when the probe fails; <see langword="null" /> means
    /// <see cref="HealthStatus.Unhealthy" />.
    /// </param>
    /// <param name="tags">Optional tags to filter the check by (for example <c>["ready"]</c>).</param>
    /// <param name="timeout">Optional per-check timeout.</param>
    /// <returns>The <paramref name="builder" /> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name" /> is <see langword="null" /> or whitespace, or both <paramref name="version" /> is
    /// <see langword="null" /> and <paramref name="requireTrigrams" /> is <see langword="false" />.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version" /> is not a defined version.</exception>
    public static IHealthChecksBuilder AddPostgreSqlSearch(
        this IHealthChecksBuilder builder,
        string name = DefaultName,
        ArabicSearchVersion? version = ArabicSearchVersion.V1,
        bool requireTrigrams = true,
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null
    )
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNullOrWhiteSpace(name);
        PostgreSqlSearch.ValidateProbeArguments(version, "headless", requireTrigrams);

        return builder.Add(
            new HealthCheckRegistration(
                name,
                provider => new PostgreSqlSearchHealthCheck(
                    provider.GetRequiredService<IOptions<PostgreSqlSearchOptions>>(),
                    version,
                    requireTrigrams
                ),
                failureStatus,
                tags,
                timeout
            )
        );
    }
}
