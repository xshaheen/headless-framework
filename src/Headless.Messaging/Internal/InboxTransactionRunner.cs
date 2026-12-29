// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Runtime.ExceptionServices;
using Headless.Fencing;
using Headless.Messaging.Persistence;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Internal;

/// <summary>
/// The transactional inbox protocol shared by every relational storage: begin, enlist, run the handler, complete the
/// inbox row fenced on the attempt, commit, and resolve an ambiguous commit by probing the row. Providers supply only
/// how an attempt's transaction begins and, optionally, an ambient-transaction guard and a retry wrapper that may
/// replay an attempt that failed before the handler ran.
/// </summary>
internal abstract class InboxTransactionRunner(
    IDeliveryCoordinationResolver coordinationResolver,
    ITransactionalInboxStorage storage,
    ILogger logger
) : IInboxTransactionRunner
{
    public async Task ExecuteAsync(
        MediumMessage message,
        Func<IUnitOfWork, CancellationToken, Task> handler,
        CancellationToken cancellationToken
    )
    {
        EnsureNoAmbientTransaction();

        RowSnapshot? written = null;
        var attemptError = await _ExecuteMarkingPreEntryFaultsAsync(
                message.StorageId,
                ct =>
                    _RunAttemptAsync(
                        message.StorageId,
                        handler,
                        async transaction =>
                        {
                            written = new RowSnapshot(message, message.Lease, message.InboxAttemptFence);
                            var completed = await storage
                                .CompleteReceivedInboxAsync(message, transaction, CancellationToken.None)
                                .ConfigureAwait(false);
                            if (!completed)
                            {
                                throw new StaleInboxAttemptException(message.StorageId);
                            }

                            return () => storage.ProbeReceivedInboxCommitAsync(message, CancellationToken.None);
                        },
                        ct
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (attemptError is not null)
        {
            // The write rolled back, or may have: the message goes back to the lease and inbox attempt it held before
            // it, so a failure transition or release is fenced on what the store still holds.
            if (written is { } snapshot)
            {
                snapshot.Message.Lease = snapshot.Lease;
                snapshot.Message.InboxAttemptFence = snapshot.Fence;
            }

            attemptError.Throw();
        }
    }

    public async Task RehearseAsync(
        Guid storageId,
        Func<IUnitOfWork, CancellationToken, Task> handler,
        CancellationToken cancellationToken
    )
    {
        EnsureNoAmbientTransaction();

        var attemptError = await _ExecuteMarkingPreEntryFaultsAsync(
                storageId,
                ct => _RunAttemptAsync(storageId, handler, settle: null, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        attemptError?.Throw();
    }

    public async Task ExecuteBatchAsync(
        IReadOnlyList<MediumMessage> messages,
        Func<IUnitOfWork, CancellationToken, Task<InboxBatchSettlement>> handler,
        CancellationToken cancellationToken
    )
    {
        EnsureNoAmbientTransaction();

        var storageId = messages[0].StorageId;
        InboxBatchSettlement? settlement = null;
        RowSnapshot[]? written = null;
        var attemptError = await _ExecuteMarkingPreEntryFaultsAsync(
                storageId,
                ct =>
                    _RunAttemptAsync(
                        storageId,
                        async (unitOfWork, token) =>
                            settlement = await handler(unitOfWork, token).ConfigureAwait(false),
                        transaction => _SettleBatchAsync(settlement!, transaction, snapshot => written = snapshot),
                        ct
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (attemptError is not null)
        {
            // The writes rolled back, or may have: each row's message goes back to the lease and inbox attempt it held
            // before them, so a release of the surviving rows is fenced on what the store still holds.
            if (written is not null)
            {
                foreach (var row in written)
                {
                    row.Message.Lease = row.Lease;
                    row.Message.InboxAttemptFence = row.Fence;
                }
            }

            attemptError.Throw();
        }
    }

    /// <summary>
    /// Writes every row of a batch inside the attempt's transaction, completed rows first, and returns the probe that
    /// tells a lost commit reply from a rollback.
    /// </summary>
    private async Task<Func<ValueTask<InboxCommitProbe>>> _SettleBatchAsync(
        InboxBatchSettlement settlement,
        DbTransaction transaction,
        Action<RowSnapshot[]> recordWritten
    )
    {
        recordWritten([
            .. settlement.Completed.Select(static message => new RowSnapshot(
                message,
                message.Lease,
                message.InboxAttemptFence
            )),
            .. settlement.Failed.Select(static change => new RowSnapshot(
                change.Message,
                change.Message.Lease,
                change.Message.InboxAttemptFence
            )),
        ]);

        if (settlement.Completed.Count > 0)
        {
            var completed = await storage
                .CompleteReceivedInboxesAsync(settlement.Completed, transaction, CancellationToken.None)
                .ConfigureAwait(false);
            _ThrowIfAnyRefused(completed);
        }

        // With no completed row, nothing else the commit writes is visible outside it: a failure that keeps the lease
        // for an immediate retry leaves the counters and status as the reservation set them. Each failed row then
        // records a witness of its own, which the probe reads.
        var witnessed = settlement.Completed.Count == 0;
        IReadOnlyList<ReceiveRetryStateChange> failed = witnessed
            ? [.. settlement.Failed.Select(static change => change with { SettleWitness = Guid.NewGuid() })]
            : settlement.Failed;
        if (failed.Count > 0)
        {
            var results = await storage
                .ChangeReceiveRetryStatesAsync(failed, transaction, CancellationToken.None)
                .ConfigureAwait(false);
            _ThrowIfAnyRefused(results);
        }

        var probe = new ReceivedInboxBatchProbe
        {
            Completed =
            [
                .. settlement.Completed.Select(static message => message.InboxAttemptFence).OfType<InboxAttemptFence>(),
            ],
            Witnessed = witnessed
                ? [.. failed.Select(static change => change.Message.InboxAttemptFence).OfType<InboxAttemptFence>()]
                : [],
        };

        return () => storage.ProbeReceivedInboxBatchCommitAsync(probe, CancellationToken.None);
    }

    // A refused row may run again on another host, so the handler's writes must not commit beside the other rows.
    private static void _ThrowIfAnyRefused(IReadOnlyList<ReceivedRowResult> results)
    {
        foreach (var result in results)
        {
            if (!result.IsApplied)
            {
                throw new StaleInboxAttemptException(result.StorageId);
            }
        }
    }

    private async Task<ExceptionDispatchInfo?> _ExecuteMarkingPreEntryFaultsAsync(
        Guid storageId,
        Func<CancellationToken, Task<ExceptionDispatchInfo?>> attempt,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await ExecuteWithPreEntryRetryAsync(attempt, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Only a fault before the handler ran escapes the attempt (every later one is its result), so the handler
            // never ran. Marked here, outside the provider's retry wrapper, so an execution strategy still sees the
            // raw fault and can classify it as transient. A cancelled attempt stays a cancellation: the executor
            // writes nothing for a stopping dispatch.
            throw new InboxAttemptNotStartedException(storageId, exception);
        }
    }

    /// <summary>Begins the attempt's transaction and enlists an observed-mode unit of work over it.</summary>
    protected abstract ValueTask<InboxAttemptTransaction> BeginAttemptAsync(CancellationToken cancellationToken);

    /// <summary>Runs the handler inside the attempt's open transaction, once per attempt.</summary>
    protected virtual Task InvokeHandlerAsync(
        Func<IUnitOfWork, CancellationToken, Task> handler,
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken
    )
    {
        return handler(unitOfWork, cancellationToken);
    }

    /// <summary>Throws when the attempt would nest inside a transaction its resources already carry.</summary>
    protected virtual void EnsureNoAmbientTransaction() { }

    /// <summary>
    /// Runs <paramref name="attempt" />, optionally replaying it on a transient fault. Only a fault before the handler
    /// ran can reach the wrapper as an exception; every later fault comes back as the attempt's result, so a replay
    /// never re-enters the handler inside the reserved attempt.
    /// </summary>
    protected virtual Task<ExceptionDispatchInfo?> ExecuteWithPreEntryRetryAsync(
        Func<CancellationToken, Task<ExceptionDispatchInfo?>> attempt,
        CancellationToken cancellationToken
    )
    {
        return attempt(cancellationToken);
    }

    /// <summary>
    /// One attempt: begin, enlist, run the handler, write the rows inside the transaction, commit, and settle an
    /// ambiguous commit with the probe the row writes return. A unit marked rollback-only faults the attempt instead.
    /// Without <paramref name="settle" /> the attempt is a rehearsal: it stops before the row writes and rolls back.
    /// </summary>
    private async Task<ExceptionDispatchInfo?> _RunAttemptAsync(
        Guid storageId,
        Func<IUnitOfWork, CancellationToken, Task> handler,
        Func<DbTransaction, Task<Func<ValueTask<InboxCommitProbe>>>>? settle,
        CancellationToken cancellationToken
    )
    {
        var handlerEntered = false;
        try
        {
            await using var attempt = await BeginAttemptAsync(cancellationToken).ConfigureAwait(false);
            var unitOfWork = attempt.UnitOfWork;
            var finalized = false;

            try
            {
                var coordination = coordinationResolver.Resolve(unitOfWork);
                if (coordination.Status is not DeliveryCoordinationStatus.Compatible)
                {
                    throw new InvalidOperationException(
                        $"The inbox transaction is incompatible with messaging storage: {coordination.Mismatch}."
                    );
                }

                if (settle is null && unitOfWork is UnitOfWorkHandle rehearsed)
                {
                    rehearsed.IsRehearsal = true;
                }

                handlerEntered = true;
                await InvokeHandlerAsync(handler, unitOfWork, cancellationToken).ConfigureAwait(false);

                // The runner commits the transaction itself, so it checks the mark that a failed joined block (a
                // command the consumer called) left on the unit. It checks before the flush: the block's entities are
                // still tracked, and a constraint they break would turn a business answer into a fault that is retried.
                // Nothing is written for the rows yet, so the failure transition finds them as the reservation left
                // them.
                _ThrowIfRollbackOnly(unitOfWork);

                // Once the handler returned, its work must commit: shutdown cancels the consume token when it starts,
                // so a commit bound to it would roll back a finished handler and the next host would run it again. The
                // completion stays fenced on the attempt's lease, so a lost lease still refuses it, and the
                // non-transactional tier's success write is uncancellable for the same reason.
                try
                {
                    await attempt.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception flushException) when (unitOfWork.RollbackOnlyError is not null)
                {
                    logger.InboxFlushFaultedAfterRollbackOnly(flushException, storageId);
                }

                // The flush raises domain events, and a handler can run a command that fails too.
                _ThrowIfRollbackOnly(unitOfWork);

                if (settle is null)
                {
                    await _RollBackRehearsalAsync(attempt).ConfigureAwait(false);
                    finalized = true;
                    return null;
                }

                var probe = await settle(attempt.Transaction).ConfigureAwait(false);

                try
                {
                    await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception commitException)
                {
                    if (await probe().ConfigureAwait(false) is InboxCommitProbe.Committed)
                    {
                        finalized = true;
                        await _CompleteAfterDurableCommitAsync(unitOfWork, storageId).ConfigureAwait(false);
                        return null;
                    }

                    try
                    {
                        await attempt.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                        await unitOfWork.RollbackAsync().ConfigureAwait(false);
                        finalized = true;
                    }
                    catch (Exception rollbackException)
                    {
                        finalized = true;
                        if (await probe().ConfigureAwait(false) is InboxCommitProbe.Committed)
                        {
                            await _CompleteAfterDurableCommitAsync(unitOfWork, storageId).ConfigureAwait(false);
                            return null;
                        }

                        return ExceptionDispatchInfo.Capture(
                            new IndeterminateInboxCommitException(storageId, commitException, rollbackException)
                        );
                    }

                    return ExceptionDispatchInfo.Capture(
                        new UncommittedInboxCommitException(storageId, commitException)
                    );
                }

                finalized = true;
                // Outside the commit's catch: a drain fault here is not a commit fault and must not be probed and
                // "completed" a second time.
                await _CompleteAfterDurableCommitAsync(unitOfWork, storageId).ConfigureAwait(false);
                return null;
            }
            catch when (!finalized)
            {
                await _RollBackPreCommitFaultAsync(attempt, storageId).ConfigureAwait(false);
                throw;
            }
        }
        catch (Exception exception) when (handlerEntered)
        {
            // Persisted inbox recovery owns every retry after entry, including failures raised while disposing the
            // unit of work or transaction.
            return ExceptionDispatchInfo.Capture(exception);
        }
    }

    // Roll back the database transaction before draining unit-of-work failure callbacks so OnFailed observes
    // UnitOfWorkFailureReason.RolledBack with row locks released and uncommitted writes gone.
    private async Task _RollBackPreCommitFaultAsync(InboxAttemptTransaction attempt, Guid storageId)
    {
        try
        {
            await attempt.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception rollbackException)
        {
            logger.InboxPreCommitRollbackFaulted(rollbackException, storageId);
        }

        try
        {
            await attempt.UnitOfWork.RollbackAsync().ConfigureAwait(false);
        }
        catch (Exception unitRollbackException)
        {
            logger.InboxPreCommitRollbackFaulted(unitRollbackException, storageId);
        }
    }

    // The transaction first, as for a failed commit: a failure callback must find the rows and locks gone.
    private static async Task _RollBackRehearsalAsync(InboxAttemptTransaction attempt)
    {
        await attempt.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

        if (attempt.UnitOfWork is UnitOfWorkHandle handle)
        {
            await handle.RollBackRehearsalAsync().ConfigureAwait(false);
        }
        else
        {
            await attempt.UnitOfWork.RollbackAsync().ConfigureAwait(false);
        }
    }

    // The row is durable once the commit (or its probe) says so; the unit's drain only accelerates the dispatch of
    // the enlisted callbacks. A drain fault must not turn a committed attempt into a retry that re-invokes the
    // consumer, so it is logged and the attempt reports success — the same policy as the unit-of-work runners; the
    // relay recovers any enlisted rows.
    private async Task _CompleteAfterDurableCommitAsync(IUnitOfWork unitOfWork, Guid storageId)
    {
        try
        {
            await unitOfWork.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (unitOfWork.State == UnitOfWorkState.Completed)
        {
            logger.InboxPostCommitDrainFaulted(ex, storageId);
        }
    }

    private static void _ThrowIfRollbackOnly(IUnitOfWork unitOfWork)
    {
        if (unitOfWork.RollbackOnlyError is { } joinedError)
        {
            throw new UnitOfWorkRollbackOnlyException(joinedError);
        }
    }

    /// <summary>A row's lease and inbox attempt as they were before the attempt's in-transaction write.</summary>
    private sealed record RowSnapshot(MediumMessage Message, RowLeaseSnapshot Lease, InboxAttemptFence? Fence);
}
