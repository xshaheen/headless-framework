// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Internal;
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
    public Task<int> EnsureAsync(CancellationToken cancellationToken = default)
    {
        // The change commits on its own, so the caller's TransactionScope must not be able to undo it.
        return AmbientTransaction.RunSuppressedAsync((self: this, cancellationToken), static state =>
            state.self._EnsureCoreAsync(state.cancellationToken)
        );
    }

    public async Task<int> DropExpiredAsync(TimeSpan olderThan, CancellationToken cancellationToken = default)
    {
        Argument.IsPositive(olderThan);

        if (PostgreSqlAuditLogPartitionCommands.DropCutoff(timeProvider.GetUtcNow(), olderThan) is not { } cutoff)
        {
            return 0;
        }

        // The change commits on its own, so the caller's TransactionScope must not be able to undo it.
        return await AmbientTransaction
            .RunSuppressedAsync((self: this, cutoff: cutoff.UtcDateTime, cancellationToken), static state =>
                state.self._DropExpiredCoreAsync(state.cutoff, state.cancellationToken)
            )
            .ConfigureAwait(false);
    }

    private async Task<int> _EnsureCoreAsync(CancellationToken cancellationToken)
    {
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

    private async Task<int> _DropExpiredCoreAsync(DateTime cutoff, CancellationToken cancellationToken)
    {
        await using var context = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        return await PostgreSqlEfAuditLogFunctions
            .CallAsync(context, PostgreSqlAuditLogSql.DropPartitionsFunction, [cutoff], cancellationToken)
            .ConfigureAwait(false);
    }
}
