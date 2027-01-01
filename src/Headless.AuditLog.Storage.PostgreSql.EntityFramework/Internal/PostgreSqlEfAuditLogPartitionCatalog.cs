// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Internal;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Headless.AuditLog.PostgreSql.EntityFramework;

/// <summary>
/// Reads from the database what the application's migration made of the audit log table, because no option tells it:
/// <see cref="AuditLogStorageOptions.Partitioning"/> is refused on Entity Framework storage.
/// </summary>
internal sealed class PostgreSqlEfAuditLogPartitionCatalog<TContext>(
    IDbContextFactory<TContext> dbFactory,
    IOptions<AuditLogStorageOptions> storageOptions,
    TimeProvider timeProvider
)
    where TContext : DbContext
{
    /// <summary>
    /// Returns whether the table is partitioned and carries the functions
    /// <c>AddHeadlessPostgreSqlAuditLogPartitions</c> installs, or <see langword="null"/> when it does not exist. A
    /// table partitioned by other means is not the framework's to keep.
    /// </summary>
    public Task<bool?> IsPartitionedAsync(CancellationToken cancellationToken)
    {
        return AmbientTransaction.RunSuppressedAsync((self: this, cancellationToken), static async state =>
        {
            await using var context = await state
                .self._CreateContextAsync(state.cancellationToken)
                .ConfigureAwait(false);

            return await _IsPartitionedAsync(context, state.cancellationToken).ConfigureAwait(false);
        });
    }

    /// <summary>Returns whether every month the upkeep would create now has its partition.</summary>
    public Task<bool> HasEveryMonthAsync(CancellationToken cancellationToken)
    {
        return AmbientTransaction.RunSuppressedAsync((self: this, cancellationToken), static state =>
            state.self._HasEveryMonthAsync(state.cancellationToken)
        );
    }

    private Task<TContext> _CreateContextAsync(CancellationToken cancellationToken) =>
        dbFactory.CreateDbContextAsync(cancellationToken);

    private static async Task<bool?> _IsPartitionedAsync(TContext context, CancellationToken cancellationToken)
    {
        var (schema, table) = PostgreSqlEfAuditLogFunctions.TableOf(context);
        var function = PostgreSqlAuditLogSql.EnsurePartitionsFunction(table);

        var found = await context
            .RunStatementAsync(
                ct =>
                    context
                        .Database.SqlQuery<bool>(
                            $"""
                            SELECT c.relkind = 'p' AND EXISTS (
                                SELECT 1 FROM pg_catalog.pg_proc AS p
                                WHERE p.pronamespace = c.relnamespace AND p.proname = {function}
                            ) AS "Value"
                            FROM pg_catalog.pg_class AS c
                            JOIN pg_catalog.pg_namespace AS ns ON ns.oid = c.relnamespace
                            WHERE ns.nspname = {schema} AND c.relname = {table}
                            """
                        )
                        .ToListAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        return found.Count == 0 ? null : found[0];
    }

    private async Task<bool> _HasEveryMonthAsync(CancellationToken cancellationToken)
    {
        await using var context = await _CreateContextAsync(cancellationToken).ConfigureAwait(false);
        var (schema, table) = PostgreSqlEfAuditLogFunctions.TableOf(context);
        string[] expected =
        [
            .. PostgreSqlAuditLogPartitionHorizon
                .EnsuredMonths(timeProvider.GetUtcNow(), storageOptions.Value.PartitionMonthsAhead)
                .Select(month => PostgreSqlAuditLogPartitionHorizon.PartitionName(table, month)),
        ];

        var present = await context
            .RunStatementAsync(
                ct =>
                    context
                        .Database.SqlQuery<string>(
                            $"""
                            SELECT c.relname::text AS "Value"
                            FROM pg_catalog.pg_inherits AS i
                            JOIN pg_catalog.pg_class AS c ON c.oid = i.inhrelid
                            JOIN pg_catalog.pg_class AS parent ON parent.oid = i.inhparent
                            JOIN pg_catalog.pg_namespace AS ns
                                ON ns.oid = parent.relnamespace AND ns.oid = c.relnamespace
                            WHERE ns.nspname = {schema} AND parent.relname = {table}
                            """
                        )
                        .ToListAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        return !expected.Except(present, StringComparer.Ordinal).Any();
    }
}

/// <summary>The retention's way to the partitions of Entity Framework storage.</summary>
internal sealed class PostgreSqlEfAuditLogPartitionsExecutor<TContext>(
    IAuditLogPartitions<TContext> partitions,
    PostgreSqlEfAuditLogPartitionCatalog<TContext> catalog
) : IAuditLogPartitionsExecutor
    where TContext : DbContext
{
    // Only the database knows, and this is read without asking it.
    public bool CanBePartitioned => true;

    public async Task<bool> IsPartitionedAsync(CancellationToken cancellationToken) =>
        await catalog.IsPartitionedAsync(cancellationToken).ConfigureAwait(false) is true;

    public Task<int> EnsureAsync(CancellationToken cancellationToken) => partitions.EnsureAsync(cancellationToken);

    public Task<int> DropExpiredAsync(TimeSpan olderThan, CancellationToken cancellationToken) =>
        partitions.DropExpiredAsync(olderThan, cancellationToken);
}
