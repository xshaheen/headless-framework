// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Search.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Headless.Search;

/// <summary>Health-check registration extensions for PostgreSQL Arabic search.</summary>
[PublicAPI]
public static class PostgreSqlArabicSearchHealthChecksExtensions
{
    /// <summary>The default registration name of the PostgreSQL Arabic search health check.</summary>
    public const string DefaultName = "search-postgresql";

    /// <summary>
    /// Registers an opt-in readiness health check that probes the database configured by
    /// <c>AddHeadlessSearch(setup =&gt; setup.UsePostgreSql(...))</c> to verify that <paramref name="version" />'s
    /// search function is installed and, by default, that <c>pg_trgm</c> produces trigrams for Arabic text (catching a
    /// misconfigured <c>LC_CTYPE = 'C'</c> database).
    /// </summary>
    /// <param name="builder">The <see cref="IHealthChecksBuilder" /> to add the check to.</param>
    /// <param name="name">The health check name; defaults to <see cref="DefaultName" />.</param>
    /// <param name="version">The rule version to verify; defaults to <see cref="ArabicSearchVersion.V1" />.</param>
    /// <param name="requireTrigrams">
    /// When <see langword="true" /> (the default), also verifies that <c>pg_trgm</c> is installed and produces trigrams
    /// for Arabic text. Set to <see langword="false" /> when the database does not use <c>pg_trgm</c>.
    /// </param>
    /// <param name="failureStatus">
    /// The <see cref="HealthStatus" /> reported when the probe fails; <see langword="null" /> means
    /// <see cref="HealthStatus.Unhealthy" />.
    /// </param>
    /// <param name="tags">Optional tags to filter the check by (for example <c>["ready"]</c>).</param>
    /// <param name="timeout">Optional per-check timeout.</param>
    /// <returns>The <paramref name="builder" /> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="name" /> is <see langword="null" /> or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version" /> is not a defined version.</exception>
    public static IHealthChecksBuilder AddPostgreSqlArabicSearch(
        this IHealthChecksBuilder builder,
        string name = DefaultName,
        ArabicSearchVersion version = ArabicSearchVersion.V1,
        bool requireTrigrams = true,
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null
    )
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNullOrWhiteSpace(name);
        _ = ArabicSearchRuleSet.For(version);

        return builder.Add(
            new HealthCheckRegistration(
                name,
                provider => new PostgreSqlArabicSearchHealthCheck(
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
