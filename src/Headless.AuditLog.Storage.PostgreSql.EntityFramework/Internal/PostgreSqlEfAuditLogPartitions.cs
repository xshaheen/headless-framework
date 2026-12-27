// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.Checks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Headless.AuditLog.PostgreSql.EntityFramework;

// The partition functions come from the application's migration (AddHeadlessPostgreSqlAuditLogPartitions).
internal sealed class PostgreSqlEfAuditLogPartitions<TContext>(
    IDbContextFactory<TContext> dbFactory,
    IOptions<AuditLogStorageOptions> storageOptions,
    TimeProvider timeProvider
) : IAuditLogPartitions<TContext>
    where TContext : DbContext
{
    public async Task<int> EnsureAsync(CancellationToken cancellationToken = default)
    {
        // The change commits on its own, so the caller's TransactionScope must not be able to undo it.
        using var _ = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var context = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        return await PostgreSqlEfAuditLogFunctions
            .CallAsync(
                context,
                PostgreSqlAuditLogSql.EnsurePartitionsFunction,
                [timeProvider.GetUtcNow().UtcDateTime, storageOptions.Value.PartitionMonthsAhead],
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<int> DropExpiredAsync(TimeSpan olderThan, CancellationToken cancellationToken = default)
    {
        Argument.IsPositive(olderThan);

        // The change commits on its own, so the caller's TransactionScope must not be able to undo it.
        using var _ = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var context = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        return await PostgreSqlEfAuditLogFunctions
            .CallAsync(
                context,
                PostgreSqlAuditLogSql.DropPartitionsFunction,
                [(timeProvider.GetUtcNow() - olderThan).UtcDateTime],
                cancellationToken
            )
            .ConfigureAwait(false);
    }
}
