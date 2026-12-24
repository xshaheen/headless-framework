// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog.PostgreSql;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Headless.AuditLog;

/// <summary>Health-check registration extensions for PostgreSQL monthly-partitioned audit logs.</summary>
[PublicAPI]
public static class AuditLogPostgreSqlHealthChecksExtensions
{
    /// <summary>The default registration name of the PostgreSQL audit-log partitions health check.</summary>
    public const string DefaultPartitionsCheckName = "auditlog-postgresql-partitions";

    /// <summary>
    /// Registers a health check that verifies the monthly partition horizon of the PostgreSQL audit log table
    /// configured via <c>UsePostgreSql(...)</c>.
    /// </summary>
    /// <param name="builder">The <see cref="IHealthChecksBuilder" /> to add the check to.</param>
    /// <param name="name">The health check name; defaults to <see cref="DefaultPartitionsCheckName" />.</param>
    /// <param name="failureStatus">
    /// The <see cref="HealthStatus" /> reported when the current month's partition is missing (without a DEFAULT
    /// partition) or the probe fails; <see langword="null" /> means <see cref="HealthStatus.Unhealthy" />.
    /// </param>
    /// <param name="tags">Optional tags to filter the check by.</param>
    /// <param name="timeout">Optional per-check timeout.</param>
    /// <returns>The <paramref name="builder" /> for chaining.</returns>
    public static IHealthChecksBuilder AddPostgreSqlAuditLogPartitions(
        this IHealthChecksBuilder builder,
        string name = DefaultPartitionsCheckName,
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null
    )
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNullOrWhiteSpace(name);

        return builder.Add(
            new HealthCheckRegistration(
                name,
                sp => new PostgreSqlAuditLogPartitionsHealthCheck(
                    sp.GetRequiredService<RelationalAuditLogTable>(),
                    sp.GetRequiredService<IOptions<AuditLogStorageOptions>>(),
                    sp.GetRequiredService<TimeProvider>()
                ),
                failureStatus,
                tags,
                timeout
            )
        );
    }
}

internal sealed class PostgreSqlAuditLogPartitionsHealthCheck(
    RelationalAuditLogTable table,
    IOptions<AuditLogStorageOptions> storageOptions,
    TimeProvider timeProvider
) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(context);

        try
        {
            await using var connection = table.Dialect.CreateConnection(table.Options.ConnectionString);

            return await PostgreSqlAuditLogPartitionHorizon
                .CheckHealthAsync(
                    connection,
                    table.Dialect,
                    table.Schema,
                    table.Name,
                    storageOptions.Value.PartitionMonthsAhead,
                    timeProvider.GetUtcNow(),
                    table.Options.CommandTimeoutSeconds,
                    context.Registration.FailureStatus,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Health check boundary: never leak raw driver/connection strings in description text.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return new HealthCheckResult(
                context.Registration.FailureStatus,
                PostgreSqlAuditLogPartitionHorizon.ProbeFailedDescription,
                exception
            );
        }
    }
}
