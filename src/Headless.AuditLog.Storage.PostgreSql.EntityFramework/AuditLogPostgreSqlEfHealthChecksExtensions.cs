// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog.PostgreSql;
using Headless.AuditLog.PostgreSql.EntityFramework;
using Headless.Checks;
using Headless.Hosting;
using Headless.Sql.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Headless.AuditLog;

/// <summary>Health-check registration extensions for EF Core PostgreSQL monthly-partitioned audit logs.</summary>
public static class AuditLogPostgreSqlEfHealthChecksExtensions
{
    /// <summary>
    /// Registers a health check that verifies the monthly partition horizon of the PostgreSQL audit log table owned by
    /// <typeparamref name="TContext" />.
    /// </summary>
    /// <typeparam name="TContext">The <see cref="DbContext" /> configured with <c>UsePostgreSqlEntityFramework&lt;TContext&gt;()</c>.</typeparam>
    /// <param name="builder">The <see cref="IHealthChecksBuilder" /> to add the check to.</param>
    /// <param name="name">
    /// The health check name; defaults to
    /// <see cref="AuditLogPostgreSqlHealthChecksExtensions.DefaultPartitionsCheckName" />.
    /// </param>
    /// <param name="failureStatus">
    /// The <see cref="HealthStatus" /> reported when the current month's partition is missing (without a DEFAULT
    /// partition) or the probe fails; <see langword="null" /> means <see cref="HealthStatus.Unhealthy" />.
    /// </param>
    /// <param name="tags">Optional tags to filter the check by.</param>
    /// <param name="timeout">Optional per-check timeout.</param>
    /// <returns>The <paramref name="builder" /> for chaining.</returns>
    public static IHealthChecksBuilder AddPostgreSqlAuditLogPartitions<TContext>(
        this IHealthChecksBuilder builder,
        string name = AuditLogPostgreSqlHealthChecksExtensions.DefaultPartitionsCheckName,
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null
    )
        where TContext : DbContext
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNullOrWhiteSpace(name);

        return builder.Add(
            new HealthCheckRegistration(
                name,
                sp => new PostgreSqlEfAuditLogPartitionsHealthCheck<TContext>(
                    sp.GetRequiredService<IDbContextFactory<TContext>>(),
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

internal sealed class PostgreSqlEfAuditLogPartitionsHealthCheck<TContext>(
    IDbContextFactory<TContext> dbFactory,
    IOptions<AuditLogStorageOptions> storageOptions,
    TimeProvider timeProvider
) : IHealthCheck
    where TContext : DbContext
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(context);

        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var options = storageOptions.Value;
            var entity = db.Model.FindEntityType(typeof(AuditLogEntry));
            var schema =
                entity is null ? options.Schema
                : entity.GetSchema() is { Length: > 0 } mappedSchema ? mappedSchema
                : "public";
            var tableName = entity?.GetTableName()
                ?? HeadlessStorageNaming.Resolve(
                    options.TableName,
                    StorageNamingStyle.SnakeCase,
                    AuditLogStorageNames.DefaultTableName
                );
            var connection = db.Database.GetDbConnection();
            var timeoutSeconds = db.Database.GetCommandTimeout() ?? 30;

            return await PostgreSqlAuditLogPartitionHorizon
                .CheckHealthAsync(
                    connection,
                    PostgreSqlDialect.Instance,
                    schema,
                    tableName,
                    options.PartitionMonthsAhead,
                    timeProvider.GetUtcNow(),
                    timeoutSeconds,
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
