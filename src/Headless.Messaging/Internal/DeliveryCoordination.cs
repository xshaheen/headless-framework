// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.Messaging.Persistence;
using Headless.UnitOfWork;

namespace Headless.Messaging.Internal;

internal enum DeliveryCoordinationStatus
{
    None = 0,
    Compatible = 1,
    Incompatible = 2,
}

internal enum DeliveryCoordinationMismatch
{
    None = 0,
    MissingRelationalCapability = 1,
    StorageProvider = 2,
    Database = 3,

    /// <summary>The relational resource's transaction has already committed or rolled back, so nothing can join it.</summary>
    TransactionCompleted = 4,
}

internal enum InboxCommitProbe
{
    Indeterminate = 0,
    Committed = 1,
}

internal interface ITransactionalInboxStorage
{
    ValueTask<bool> CompleteReceivedInboxAsync(
        MediumMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken
    );

    ValueTask<InboxCommitProbe> ProbeReceivedInboxCommitAsync(
        MediumMessage message,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Writes many received inbox rows <see cref="StatusName.Succeeded" /> inside <paramref name="transaction" />, each
    /// fenced on its own lease, inbox attempt, and retry counters, rows locked in storage-id order.
    /// </summary>
    /// <returns>
    /// One result per message, in the order given. A batch commits only when every row applied: the caller rolls the
    /// transaction back when any row was refused, because another host may run that row again.
    /// </returns>
    ValueTask<IReadOnlyList<ReceivedRowResult>> CompleteReceivedInboxesAsync(
        IReadOnlyList<MediumMessage> messages,
        DbTransaction transaction,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Reads, in one statement outside any transaction, whether the transaction that settled a batch committed.
    /// </summary>
    /// <returns>
    /// <see cref="InboxCommitProbe.Committed" /> once any completed row reads Succeeded at its fenced generation, or any
    /// witnessed row still carries its settle witness; otherwise, or when the read fails,
    /// <see cref="InboxCommitProbe.Indeterminate" />.
    /// </returns>
    ValueTask<InboxCommitProbe> ProbeReceivedInboxBatchCommitAsync(
        ReceivedInboxBatchProbe batch,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Writes the retry or failed state of many received rows inside <paramref name="transaction"/>, each fenced on its
    /// own lease and retry counters: <see cref="IDataStorage.ChangeReceiveRetryStatesAsync"/>.
    /// </summary>
    ValueTask<IReadOnlyList<ReceivedRowResult>> ChangeReceiveRetryStatesAsync(
        IReadOnlyList<ReceiveRetryStateChange> changes,
        DbTransaction? transaction,
        CancellationToken cancellationToken
    );
}

/// <summary>The rows a batch's inbox transaction settled, as the commit probe looks for them.</summary>
internal sealed record ReceivedInboxBatchProbe
{
    /// <summary>Gets the inbox attempt fences of the rows the transaction completed.</summary>
    public required IReadOnlyList<InboxAttemptFence> Completed { get; init; }

    /// <summary>
    /// Gets the fences of the rows the transaction failed with a settle witness, each carrying the witness as its
    /// <see cref="InboxAttemptFence.AttemptId" />, as the failure write left it on the message.
    /// </summary>
    public required IReadOnlyList<InboxAttemptFence> Witnessed { get; init; }
}

internal interface IInboxTransactionRunner
{
    /// <summary>
    /// Runs <paramref name="handler" /> inside one inbox transaction, handing it the unit of work enlisted in that
    /// transaction so the consumer's context and the callback publish can join it.
    /// </summary>
    Task ExecuteAsync(
        MediumMessage message,
        Func<IUnitOfWork, CancellationToken, Task> handler,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Runs <paramref name="handler" /> inside an inbox transaction as <see cref="ExecuteAsync" /> does, up to the row
    /// write, then rolls everything back and settles nothing. The caller runs the handler again in a new scope, so the
    /// unit's failure callbacks receive <see cref="UnitOfWorkFailureReason.Rehearsed" />.
    /// </summary>
    /// <param name="storageId">The row, or the first row of a batch, the faults and logs name.</param>
    /// <param name="handler">The handler; a fault it throws is the attempt's outcome, as in <see cref="ExecuteAsync" />.</param>
    /// <param name="cancellationToken">The attempt's token.</param>
    /// <exception cref="InboxAttemptNotStartedException">The attempt failed before the handler ran.</exception>
    Task RehearseAsync(
        Guid storageId,
        Func<IUnitOfWork, CancellationToken, Task> handler,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Runs one attempt of a batch inside one inbox transaction. <paramref name="handler" /> runs the batch and returns
    /// how each row settles: the rows it completed and the failure state of the rows it failed. Every row's write joins
    /// the transaction, so the handler's writes and every row's outcome commit or roll back together.
    /// </summary>
    /// <remarks>
    /// A row the store refuses, completed or failed, rolls the whole attempt back with
    /// <see cref="StaleInboxAttemptException" />: another host may run that row again, and a partial commit would keep the
    /// handler's writes for it. A transaction whose rows were all failed still commits the handler's writes; each failed
    /// row then records a settle witness, so a commit whose reply is lost can still be told apart from a rollback.
    /// After a rollback each row's lease and inbox attempt are as they were before the attempt wrote them.
    /// </remarks>
    /// <exception cref="InboxAttemptNotStartedException">The attempt failed before the handler ran.</exception>
    /// <exception cref="StaleInboxAttemptException">The store refused a row's write; nothing committed.</exception>
    /// <exception cref="UncommittedInboxCommitException">The commit failed and was rolled back.</exception>
    /// <exception cref="IndeterminateInboxCommitException">Whether the commit landed is unknown.</exception>
    Task ExecuteBatchAsync(
        IReadOnlyList<MediumMessage> messages,
        Func<IUnitOfWork, CancellationToken, Task<InboxBatchSettlement>> handler,
        CancellationToken cancellationToken
    );
}

/// <summary>How the rows of one batch attempt settle inside its inbox transaction.</summary>
/// <param name="Completed">The rows the handler consumed, written <see cref="StatusName.Succeeded" />.</param>
/// <param name="Failed">The state of each row the handler failed; any settle witness is the runner's to add.</param>
internal sealed record InboxBatchSettlement(
    IReadOnlyList<MediumMessage> Completed,
    IReadOnlyList<ReceiveRetryStateChange> Failed
);

/// <summary>
/// A transactional inbox attempt failed before its handler ran: opening the connection, beginning the transaction,
/// enlisting the unit of work, or the delivery-coordination check. The handler did not run, so the failure does not
/// spend the consumer's retry budget.
/// </summary>
internal sealed class InboxAttemptNotStartedException(Guid storageId, Exception innerException)
    : InvalidOperationException(
        $"Inbox attempt '{storageId}' failed before its handler ran: {innerException.Message}",
        innerException
    )
{
    /// <summary>The fault that stopped the attempt; the same instance as <see cref="Exception.InnerException" />.</summary>
    public Exception Fault { get; } = innerException;
}

internal sealed class StaleInboxAttemptException(Guid storageId)
    : InvalidOperationException($"Inbox attempt '{storageId}' lost its generation fence before completion.");

internal sealed class UncommittedInboxCommitException(Guid storageId, Exception commitException)
    : InvalidOperationException(
        $"The coordinated commit for inbox attempt '{storageId}' was rolled back; persisted lease recovery must reserve the next attempt.",
        commitException
    );

internal sealed class IndeterminateInboxCommitException(
    Guid storageId,
    Exception commitException,
    Exception probeException
)
    : InvalidOperationException(
        $"The coordinated commit outcome for inbox attempt '{storageId}' is indeterminate; persisted recovery must resolve it before handler re-entry.",
        new AggregateException(commitException, probeException)
    );

internal readonly record struct DeliveryCoordination
{
    private DeliveryCoordination(
        DeliveryCoordinationStatus status,
        DeliveryCoordinationMismatch mismatch,
        IUnitOfWork? unitOfWork,
        DbTransaction? transaction,
        MessagingOutbox? outbox = null
    )
    {
        Status = status;
        Mismatch = mismatch;
        UnitOfWork = unitOfWork;
        Transaction = transaction;
        Outbox = outbox;
    }

    internal static DeliveryCoordination None => default;

    internal DeliveryCoordinationStatus Status { get; }

    internal DeliveryCoordinationMismatch Mismatch { get; }

    internal IUnitOfWork? UnitOfWork { get; }

    /// <summary>
    /// The live relational transaction the durable row must join, or <see langword="null" /> for a non-relational
    /// scope whose storage captures rows on the unit of work itself (see <see cref="ICoordinatedMessageStore" />).
    /// </summary>
    internal DbTransaction? Transaction { get; }

    /// <summary>
    /// The additional outbox whose database the unit's transaction belongs to, or <see langword="null" /> when the row
    /// goes to the primary storage.
    /// </summary>
    internal MessagingOutbox? Outbox { get; }

    /// <summary>Routes a compatible coordination to the additional outbox that resolved it.</summary>
    internal DeliveryCoordination WithOutbox(MessagingOutbox outbox)
    {
        Argument.IsNotNull(outbox);

        if (Status is not DeliveryCoordinationStatus.Compatible)
        {
            throw new InvalidOperationException("Only a compatible coordination can be routed to an outbox storage.");
        }

        return new DeliveryCoordination(Status, Mismatch, UnitOfWork, Transaction, outbox);
    }

    internal static DeliveryCoordination Compatible(IUnitOfWork unitOfWork, DbTransaction? transaction)
    {
        return new DeliveryCoordination(
            DeliveryCoordinationStatus.Compatible,
            DeliveryCoordinationMismatch.None,
            Argument.IsNotNull(unitOfWork),
            transaction
        );
    }

    internal static DeliveryCoordination Incompatible(DeliveryCoordinationMismatch mismatch)
    {
        if (mismatch is DeliveryCoordinationMismatch.None || !Enum.IsDefined(mismatch))
        {
            throw new ArgumentOutOfRangeException(nameof(mismatch), mismatch, "A defined mismatch reason is required.");
        }

        return new DeliveryCoordination(
            DeliveryCoordinationStatus.Incompatible,
            mismatch,
            unitOfWork: null,
            transaction: null
        );
    }
}
