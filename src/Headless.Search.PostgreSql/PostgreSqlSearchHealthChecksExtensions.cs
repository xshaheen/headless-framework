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
    /// for non-ASCII UTF-8 text (catching a misconfigured <c>LC_CTYPE = 'C'</c> database) and any SQL normalization
    /// functions added via <paramref name="configure" />.
    /// </summary>
    /// <param name="builder">The <see cref="IHealthChecksBuilder" /> to add the check to.</param>
    /// <param name="name">The health check name; defaults to <see cref="DefaultName" />.</param>
    /// <param name="configure">
    /// Optional callback configuring <see cref="PostgreSqlSearchReadinessOptions" /> (for example calling
    /// <see cref="PostgreSqlSearchReadinessOptions.RequireFunction(string, string, string, string?)" /> or
    /// <see cref="PostgreSqlArabicSearchReadinessExtensions.RequireArabicSearch" />, or toggling
    /// <see cref="PostgreSqlSearchReadinessOptions.RequireTrigrams" />). When omitted, verifies UTF-8 <c>pg_trgm</c>
    /// support only.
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
    /// <paramref name="name" /> is blank, the configured schema is blank, or no readiness checks are enabled.
    /// </exception>
    public static IHealthChecksBuilder AddPostgreSqlSearch(
        this IHealthChecksBuilder builder,
        string name = DefaultName,
        Action<PostgreSqlSearchReadinessOptions>? configure = null,
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null
    )
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNullOrWhiteSpace(name);

        var plan = PostgreSqlSearch.BuildPlan(configure);

        return builder.Add(
            new HealthCheckRegistration(
                name,
                provider => new PostgreSqlSearchHealthCheck(
                    provider.GetRequiredService<IOptions<PostgreSqlSearchOptions>>(),
                    plan
                ),
                failureStatus,
                tags,
                timeout
            )
        );
    }
}
