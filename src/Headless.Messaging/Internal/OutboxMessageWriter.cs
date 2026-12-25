// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Messaging.Transactions;
using Headless.Messaging.Transport;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Internal;

internal sealed class OutboxMessageWriter(
    IDataStorage storage,
    IDispatcher dispatcher,
    IMessageSerializer serializer,
    TimeProvider timeProvider,
    MessagingTelemetry? telemetry = null,
    IMessageWorkObserver? workObserver = null,
    ILogger<OutboxMessageWriter>? logger = null,
    IMessageClaimCheck? claimCheck = null,
    IOptions<MessagingOptions>? options = null
)
{
    private readonly MessagingTelemetry _telemetry = telemetry ?? MessagingTelemetry.Default;
    private readonly RetryPolicyOptions? _retryPolicy = options?.Value.RetryPolicy;

    internal Task<Guid> WriteAsync(
        PreparedPublishMessage publishRequest,
        DeliveryDecision decision,
        CancellationToken cancellationToken
    )
    {
        return WriteAsync(publishRequest, decision, batch: null, transportName: null, cancellationToken);
    }

    /// <summary>
    /// Writes the row of one publish. With a <paramref name="batch" />, an enlisted row the storage can batch is held
    /// for the batch's flush instead of stored now; any other row first flushes the rows the batch holds, so rows are
    /// always written in publish order.
    /// </summary>
    internal async Task<Guid> WriteAsync(
        PreparedPublishMessage publishRequest,
        DeliveryDecision decision,
        OutboxStoreBatch? batch,
        string? transportName,
        CancellationToken cancellationToken
    )
    {
        DeliveryMetadata.Stamp(publishRequest.Message.Headers, decision);
        MessagingTraceHandle traceHandle = default;
        try
        {
            traceHandle = _TracingBefore(publishRequest.Message, publishRequest.Lane);

            // Serialized once: the stored row embeds the transport body, and the send that follows reuses it.
            var serialized = await serializer
                .SerializeToTransportMessageAsync(publishRequest.Message, cancellationToken)
                .ConfigureAwait(false);

            // Claimed before the row is written, so the stored row, the send, and every replay carry only the
            // reference. A rolled-back unit leaves the stored body behind for the claim check's age-based cleanup.
            var (origin, transport) = await ClaimCheckEnvelope
                .ClaimAsync(
                    claimCheck,
                    publishRequest.ClaimCheckThreshold,
                    publishRequest.Message,
                    publishRequest.MessageName,
                    publishRequest.Lane,
                    decision.PublishAt,
                    serialized,
                    cancellationToken
                )
                .ConfigureAwait(false);
            var envelope = new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = origin,
                Content = serializer.Serialize(origin, transport.Body),
                Lane = publishRequest.Lane,
                TransportName = transportName,
                FirstAttemptLease = _RequestFirstAttemptLease(decision),
            };

            // Use the unit of work/transaction captured in the caller's frame — never re-read Current here. If the
            // captured transaction has since completed, StoreMessageAsync fails loudly rather than silently dropping
            // to the non-atomic immediate path.
            if (decision.Path is DeliveryPath.DurableEnlisted)
            {
                var unitOfWork = decision.Coordination.UnitOfWork
                    ?? throw new InvalidOperationException("Coordinated delivery is missing its unit of work.");

                // Obtained before the store on purpose: this is the first registration on the caller's handle, so
                // a handle that can no longer carry work — a completed nested view, a terminal unit — is refused
                // here, before any storage effect. The buffer registers its drain only when the first row is
                // added below, after the store, because a non-relational store enlists its own promotion callback
                // inside StoreCoordinatedMessageAsync and callbacks drain in registration order.
                var buffer = unitOfWork.GetOrAdd(dispatcher, static (_, committedDispatcher) =>
                    new MessageOutboxBuffer(committedDispatcher)
                );

                if (batch is not null)
                {
                    if (
                        decision.Coordination is { Transaction: { } transaction, Outbox: null }
                        && storage is IBatchPublishedMessageStore batchStore
                    )
                    {
                        if (batch.PendingTransaction is { } pending && !ReferenceEquals(pending, transaction))
                        {
                            await batch.FlushAsync(cancellationToken).ConfigureAwait(false);
                        }

                        // The row and its identifier exist now, so the receipt is the one a store would return; the
                        // span stays open until the flush writes the row.
                        var held = batchStore.CreatePublishedMessage(envelope, decision.PublishAt);
                        batch.Hold(
                            this,
                            new PendingRow(
                                publishRequest.MessageName,
                                held,
                                envelope.Origin,
                                publishRequest.Lane,
                                transport,
                                traceHandle,
                                transaction,
                                unitOfWork,
                                buffer
                            )
                        );

                        return held.StorageId;
                    }

                    await batch.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                var mediumMessage = await _StoreCoordinatedMessageAsync(
                        publishRequest.MessageName,
                        envelope,
                        decision,
                        unitOfWork,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                _TracingAfter(traceHandle, publishRequest.Message, publishRequest.Lane);

                _AttachPreparedTransport(mediumMessage, envelope.Origin, transport);
                IMessageWorkObserver.Notify(
                    workObserver,
                    logger,
                    MessageType.Publish,
                    mediumMessage.StorageId,
                    unitOfWork
                );
                buffer.Add(unitOfWork, mediumMessage);

                return mediumMessage.StorageId;
            }

            // No active unit of work (or no relational transaction on it): commit the durable row first.
            // Dispatch after this boundary is acceleration with a bounded wait; retry/delayed pickup owns recovery.
            var immediateMessage = await _StoreMessageAsync(
                    storage,
                    publishRequest.MessageName,
                    envelope,
                    decision,
                    transaction: null,
                    cancellationToken
                )
                .ConfigureAwait(false);

            _TracingAfter(traceHandle, publishRequest.Message, publishRequest.Lane);

            _AttachPreparedTransport(immediateMessage, envelope.Origin, transport);
            IMessageWorkObserver.Notify(workObserver, logger, MessageType.Publish, immediateMessage.StorageId);

            if (decision.PublishAt is not null)
            {
                // The row is unclaimed Delayed work, so a refusal needs no hand-back: the delayed processor claims it.
                _ = (dispatcher as ICommittedDelayedMessageDispatcher)?.HandOffCommittedDelayedMessage(
                    immediateMessage
                );
            }
            else if (dispatcher is ICommittedMessageDispatcher committed)
            {
                // Not linked to the caller's token: the row is stored, so cancelling now must not fail the publish.
                await committed
                    .EnqueueCommittedMessageAsync(immediateMessage, committed.StartCommittedCapacityWait())
                    .ConfigureAwait(false);
            }

            return immediateMessage.StorageId;
        }
        catch (OperationCanceledException)
        {
            // Benign cancellation (caller/shutdown) is not a persist failure: stop (export) the span without
            // an error status, matching the publish/subscriber-invoke emission sites. Rethrow unchanged.
            traceHandle.Activity?.Dispose();
            throw;
        }
        catch (Exception e)
        {
            _TracingError(traceHandle, e);

            throw;
        }
    }

    /// <summary>
    /// The lease the row's insert takes for the send that follows it, or <see langword="null"/> for a row that waits for
    /// its publish time. The insert also reserves the first attempt, so a host that dies before the send spends it; a
    /// policy with a single attempt per dispatch has none to spare, and its row takes its lease when the send starts.
    /// </summary>
    private FirstAttemptLease? _RequestFirstAttemptLease(DeliveryDecision decision)
    {
        return decision.PublishAt is null && _retryPolicy?.HasMoreInlineAttempts(0) == true
            ? FirstAttemptLease.Request(_retryPolicy, timeProvider)
            : null;
    }

    /// <summary>
    /// Writes the rows a batch held, in order, then does for each what a single enlisted store does after its write:
    /// closes its span and hands the row to the unit's post-commit dispatch.
    /// </summary>
    internal async Task FlushAsync(IReadOnlyList<PendingRow> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return;
        }

        try
        {
            var batchStore = (IBatchPublishedMessageStore)storage;
            await batchStore
                .StorePublishedMessagesAsync(
                    [.. rows.Select(static row => (row.MessageName, row.Message))],
                    rows[0].Transaction,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            foreach (var row in rows)
            {
                row.Trace.Activity?.Dispose();
            }

            throw;
        }
        catch (Exception e)
        {
            foreach (var row in rows)
            {
                _TracingError(row.Trace, e);
            }

            throw;
        }

        foreach (var row in rows)
        {
            _TracingAfter(row.Trace, row.Origin, row.Lane);
            _AttachPreparedTransport(row.Message, row.Origin, row.Transport);
            IMessageWorkObserver.Notify(
                workObserver,
                logger,
                MessageType.Publish,
                row.Message.StorageId,
                row.UnitOfWork
            );
            row.Buffer.Add(row.UnitOfWork, row.Message);
        }
    }

    /// <summary>An enlisted row a batch holds until its flush, with what the write needs once it lands.</summary>
    internal sealed record PendingRow(
        string MessageName,
        MediumMessage Message,
        Message Origin,
        MessageLane Lane,
        TransportMessage Transport,
        MessagingTraceHandle Trace,
        System.Data.Common.DbTransaction Transaction,
        IUnitOfWork UnitOfWork,
        MessageOutboxBuffer Buffer
    );

    // A storage keeps the origin it was given, so the transport serialized for that origin can ride along to the send.
    private static void _AttachPreparedTransport(MediumMessage stored, Message origin, TransportMessage transport)
    {
        if (ReferenceEquals(stored.Origin, origin))
        {
            stored.PreparedTransport = (origin, transport);
        }
    }

    private ValueTask<MediumMessage> _StoreCoordinatedMessageAsync(
        string messageName,
        MediumMessage envelope,
        DeliveryDecision decision,
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken
    )
    {
        if (decision.Coordination.Transaction is { } transaction)
        {
            return decision.Coordination.Outbox is { } outbox
                ? _StoreInOutboxAsync(outbox, messageName, envelope, decision, transaction, cancellationToken)
                : _StoreMessageAsync(storage, messageName, envelope, decision, transaction, cancellationToken);
        }

        // A compatible unit without a relational handle is only valid for a storage that captures rows on the
        // unit itself; anything else must fail here rather than fall through to a standalone durable write
        // that would survive the caller's rollback.
        if (storage is not ICoordinatedMessageStore coordinatedStore)
        {
            throw new InvalidOperationException(
                $"Coordinated delivery is missing its relational transaction and '{storage.GetType().Name}' cannot capture rows on the unit of work."
            );
        }

        return coordinatedStore.StoreCoordinatedMessageAsync(
            messageName,
            envelope,
            decision.PublishAt,
            unitOfWork,
            cancellationToken
        );
    }

    // The unit's transaction belongs to an additional outbox's database: the row is written there, and the stamp
    // routes the relay's later state changes of this row back to the same database.
    // An outbox whose database was unreachable at startup may not be initialized yet. The open transaction proves
    // the database is reachable now, so initialize it here rather than fail the write on a missing table.
    private static async ValueTask<MediumMessage> _StoreInOutboxAsync(
        MessagingOutbox outbox,
        string messageName,
        MediumMessage envelope,
        DeliveryDecision decision,
        System.Data.Common.DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        await outbox.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var message = await _StoreMessageAsync(
                outbox.Storage,
                messageName,
                envelope,
                decision,
                transaction,
                cancellationToken
            )
            .ConfigureAwait(false);
        message.OutboxStorage = outbox.Storage;

        return message;
    }

    private static ValueTask<MediumMessage> _StoreMessageAsync(
        IDataStorage target,
        string messageName,
        MediumMessage envelope,
        DeliveryDecision decision,
        System.Data.Common.DbTransaction? transaction,
        CancellationToken cancellationToken
    )
    {
        return decision.PublishAt is { } publishAt
            ? target.StoreScheduledMessageAsync(messageName, envelope, publishAt, transaction, cancellationToken)
            : target.StoreMessageAsync(messageName, envelope, transaction, cancellationToken);
    }

    #region Tracing

    private MessagingTraceHandle _TracingBefore(Message message, MessageLane lane)
    {
        if (!_telemetry.IsEnabled)
        {
            return default;
        }

        var now = _NowUnixTimeMilliseconds();
        var activity = _telemetry.PersistStart(message, message.Name, lane, now);

        return new MessagingTraceHandle(activity, now);
    }

    private void _TracingAfter(MessagingTraceHandle traceHandle, Message message, MessageLane lane)
    {
        if (!traceHandle.IsRecording)
        {
            return;
        }

        var now = _NowUnixTimeMilliseconds();
        _telemetry.PersistStop(
            traceHandle.Activity,
            message.Name,
            traceHandle.StartTimestampMs!.Value,
            now,
            lane,
            DeliveryMetadata.Read(message.Headers)
        );
    }

    private void _TracingError(MessagingTraceHandle traceHandle, Exception ex)
    {
        if (!traceHandle.IsRecording)
        {
            return;
        }

        MessagingTelemetry.PersistError(traceHandle.Activity, ex, _telemetry.Masker);
    }

    private long _NowUnixTimeMilliseconds()
    {
        return timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
    }

    #endregion
}
