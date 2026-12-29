// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Checks;
using Headless.Internal;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.AuditLog;

// The EF table comes from the application's migrations, so it carries an append-only trigger only when a migration
// added one. This class knows nothing about the database: it deletes the expired rows and nothing else. The
// database-specific packages derive from it to let that delete through their trigger, or to call the owner's function.
internal class EfAuditLogRetention<TContext>(
    IDbContextFactory<TContext> dbFactory,
    IOptions<AuditLogStorageOptions> storageOptions,
    TimeProvider timeProvider,
    AuditLogMetrics metrics,
    ILogger<EfAuditLogRetention<TContext>>? logger = null
) : IAuditLogRetention<TContext>
    where TContext : DbContext
{
    public async Task<int> PurgeAsync(TimeSpan olderThan, int limit, CancellationToken cancellationToken = default)
    {
        Argument.IsPositive(olderThan);
        Argument.IsPositive(limit);

        var now = timeProvider.GetUtcNow();

        if (olderThan >= now - DateTimeOffset.MinValue)
        {
            return 0;
        }

        var cutoff = (now - olderThan).UtcDateTime;

        // The purge commits on its own, so the caller's TransactionScope must not be able to undo it.
        var deleted = await AmbientTransaction
            .RunSuppressedAsync((self: this, cutoff, limit, cancellationToken), static state =>
                state.self._PurgeCoreAsync(state.cutoff, state.limit, state.cancellationToken)
            )
            .ConfigureAwait(false);

        if (deleted > 0)
        {
            metrics.RowsPurged(AuditLogMetrics.StorageEntityFramework, deleted);
            (logger ?? NullLogger<EfAuditLogRetention<TContext>>.Instance).PurgedEntries(
                deleted,
                AuditLogMetrics.StorageEntityFramework
            );
        }

        return deleted;
    }

    private async Task<int> _PurgeCoreAsync(DateTime cutoff, int limit, CancellationToken cancellationToken)
    {
        await using var context = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        if (storageOptions.Value.PurgeAuthority is AuditLogPurgeAuthority.Owner)
        {
            return await RelationalAuditLogCancellation
                .ObserveAsync(PurgeAsOwnerAsync(context, cutoff, limit, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }

        // A retrying execution strategy refuses a transaction it did not start, so the whole purge is one retriable
        // unit that opens its own. A retry after a commit whose acknowledgement was lost deletes the next batch and
        // returns only that batch's count; the purge is repeated until nothing is left either way.
        return await RelationalAuditLogCancellation
            .ObserveAsync(
                context.RunStatementAsync(
                    ct => RelationalAuditLogCancellation.ObserveAsync(_PurgeAsync(context, cutoff, limit, ct), ct),
                    cancellationToken
                ),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>Purges through the function that runs with the table owner's rights.</summary>
    /// <exception cref="NotSupportedException">The database has no owner-held purge.</exception>
    protected virtual Task<int> PurgeAsOwnerAsync(
        TContext context,
        DateTime cutoff,
        int limit,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException(
            $"{nameof(AuditLogPurgeAuthority.Owner)} purge authority is supported on PostgreSQL only."
        );
    }

    /// <summary>
    /// Runs inside the purge's transaction, before the delete: lets the delete through an append-only trigger.
    /// </summary>
    protected virtual Task OpenPurgeWindowAsync(TContext context, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    /// <summary>Runs inside the purge's transaction, after the delete: undoes what opening the window left behind.</summary>
    protected virtual Task ClosePurgeWindowAsync(TContext context, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    private async Task<int> _PurgeAsync(
        TContext context,
        DateTime cutoff,
        int limit,
        CancellationToken cancellationToken
    )
    {
        var connection = context.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;

        if (openedHere)
        {
            await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }

        var windowOpened = false;
        var windowClosed = false;

        try
        {
            await using var transaction = await context
                .Database.BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            windowOpened = true;
            await OpenPurgeWindowAsync(context, cancellationToken).ConfigureAwait(false);

            var deleted = await context
                .Set<AuditLogEntry>()
                .Where(entry => entry.CreatedAt < cutoff)
                .OrderBy(entry => entry.CreatedAt)
                .ThenBy(entry => entry.Id)
                .Take(limit)
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);

            await ClosePurgeWindowAsync(context, cancellationToken).ConfigureAwait(false);
            windowClosed = true;

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return deleted;
        }
        finally
        {
            // Runs after transaction disposal so an aborted SQL Server transaction (XACT_STATE() = -1) rolls back
            // before clearing session-scoped purge state on the same open connection.
            if (windowOpened && !windowClosed && connection.State == ConnectionState.Open)
            {
                try
                {
                    await ClosePurgeWindowAsync(context, CancellationToken.None).ConfigureAwait(false);
                }
#pragma warning disable CA1031, ERP022 // Best-effort cleanup of session-scoped purge window on fault path; never mask primary failure.
                catch (Exception)
                {
                    // Cleanup fault is suppressed so the primary delete or cancellation failure propagates intact.
                }
#pragma warning restore CA1031, ERP022
            }

            if (openedHere)
            {
                await context.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }
}
