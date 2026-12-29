// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Headless.Search.PostgreSql;

/// <summary>
/// Opt-in readiness health check for PostgreSQL search, verifying UTF-8-aware <c>pg_trgm</c> trigram generation and
/// any configured SQL normalization functions. Registered by
/// <see cref="PostgreSqlSearchHealthChecksExtensions.AddPostgreSqlSearch" />.
/// </summary>
internal sealed class PostgreSqlSearchHealthCheck(
    IOptionsMonitor<PostgreSqlSearchOptions> options,
    PostgreSqlSearch.ReadinessPlan plan
) : IHealthCheck
{
    internal const string OptionsResolutionFailedDescription =
        "PostgreSQL search options could not be materialized — check the UsePostgreSql registration and configuration.";

    internal const string NotConfiguredDescription =
        "PostgreSQL search is not configured. Register AddHeadlessSearch(setup => setup.UsePostgreSql(...)) or "
        + "remove this health check.";

    internal const string ProbeFailedDescription = "The PostgreSQL search readiness probe failed.";

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(context);

        PostgreSqlSearchOptions settings;

        try
        {
            settings = options.CurrentValue;
        }
#pragma warning disable CA1031 // A health check is a reporting boundary: invalid options report failure status instead of crashing activation.
        catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return new HealthCheckResult(
                context.Registration.FailureStatus,
                OptionsResolutionFailedDescription,
                exception
            );
        }

        if (settings.DataSource is null && string.IsNullOrWhiteSpace(settings.ConnectionString))
        {
            return HealthCheckResult.Degraded(NotConfiguredDescription);
        }

        try
        {
            await using var connection = settings.CreateConnection();
            var failure = await PostgreSqlSearch
                .CheckReadinessAsync(connection, plan, settings.Schema, cancellationToken)
                .ConfigureAwait(false);

            return failure is { } error
                ? new HealthCheckResult(context.Registration.FailureStatus, error.Message, error.Exception)
                : HealthCheckResult.Healthy();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A health check is a reporting boundary: unexpected driver exceptions stay out of the anonymous description text.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return new HealthCheckResult(context.Registration.FailureStatus, ProbeFailedDescription, exception);
        }
    }
}
