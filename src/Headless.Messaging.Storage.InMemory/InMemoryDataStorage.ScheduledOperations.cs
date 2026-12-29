// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Primitives;

namespace Headless.Messaging.Storage.InMemory;

internal sealed partial class InMemoryDataStorage
{
    private sealed class InMemoryScheduledDeliveryOperationsApi(InMemoryDataStorage storage)
        : IScheduledDeliveryOperationsApi
    {
        public ValueTask<IndexPage<ScheduledDeliveryView>> QueryAsync(
            ScheduledDeliveryQuery query,
            OperatorAuthorizationContext authorization,
            CancellationToken cancellationToken = default
        ) => storage._QueryScheduledAsync(query, authorization, cancellationToken);

        public ValueTask<MessageCount> CountAsync(
            ScheduledDeliveryQuery query,
            OperatorAuthorizationContext authorization,
            int cap = MessageCount.DefaultCap,
            CancellationToken cancellationToken = default
        ) => storage._CountScheduledAsync(query, authorization, cap, cancellationToken);

        public ValueTask<ScheduledDeliveryOperationResult> RevokeAsync(
            ScheduledDeliveryOperationRequest request,
            CancellationToken cancellationToken = default
        ) => storage._MutateScheduledAsync(MessagingOperationType.Revoke, request, cancellationToken);

        public ValueTask<ScheduledDeliveryOperationResult> DispatchNowAsync(
            ScheduledDeliveryOperationRequest request,
            CancellationToken cancellationToken = default
        ) => storage._MutateScheduledAsync(MessagingOperationType.DispatchNow, request, cancellationToken);
    }

    public IScheduledDeliveryOperationsApi GetScheduledDeliveryOperationsApi() =>
        new InMemoryScheduledDeliveryOperationsApi(this);

    private ValueTask<IndexPage<ScheduledDeliveryView>> _QueryScheduledAsync(
        ScheduledDeliveryQuery query,
        OperatorAuthorizationContext authorization,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        authorization.ValidateRead();
        query.Validate();

        var page = Math.Max(query.CurrentPage, 0);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);
        var offset = (int)Math.Min((long)page * pageSize, int.MaxValue);

        if (query.Lane is { } queryLane)
        {
            _ = MessageLaneCompatibility.ToPersistedValue(queryLane);
        }

        lock (_receivedUpsertLock)
        {
            var now = timeProvider.GetUtcNow();
            var idSet = query.StorageIds is { Count: > 0 } ids ? ids as HashSet<Guid> ?? [.. ids] : null;
            var materialized = new List<ScheduledDeliveryView>();

            foreach (var message in PublishedMessages.Values)
            {
                lock (message)
                {
                    if (!_MatchesScheduledQuery(message, query, idSet))
                    {
                        continue;
                    }

                    materialized.Add(
                        new ScheduledDeliveryView(
                            message.StorageId,
                            _ReadMessageId(message) ?? string.Empty,
                            message.Name,
                            message.Lane,
                            message.ExpiresAt ?? DateTimeOffset.MinValue,
                            "Pending",
                            _HasLiveLease(message, now),
                            message.Lease.State == RowLeaseState.Active ? message.Lease.Holder : null,
                            message.Lease.State == RowLeaseState.Active ? message.Lease.ExpiresAt : null,
                            message.InlineAttempts
                        )
                    );
                }
            }

            var items = materialized
                .OrderBy(static view => view.ExpectedDueAt)
                .ThenBy(static view => view.StorageId)
                .Skip(offset)
                .Take(pageSize)
                .ToList();

            return ValueTask.FromResult(
                new IndexPage<ScheduledDeliveryView>(items, page, pageSize, materialized.Count)
            );
        }
    }

    /// <summary>Whether <paramref name="message"/> matches <paramref name="query"/>; the caller holds <c>lock (message)</c>.</summary>
    private static bool _MatchesScheduledQuery(
        MemoryMessage message,
        ScheduledDeliveryQuery query,
        HashSet<Guid>? idSet
    )
    {
        if (
            message.StatusName is not (StatusName.Delayed or StatusName.Queued)
            || message.InlineAttempts != 0
            || message.Retries != 0
            || message.NextRetryAt is not null
            || message.ExpiresAt is null
            || message.Lane is not (MessageLane.Bus or MessageLane.Queue)
        )
        {
            return false;
        }

        if (
            !string.IsNullOrWhiteSpace(query.MessageName)
            && !string.Equals(message.Name, query.MessageName, StringComparison.Ordinal)
        )
        {
            return false;
        }

        if (query.Lane is { } lane)
        {
            _ = MessageLaneCompatibility.ToPersistedValue(lane);
            if (message.Lane != lane)
            {
                return false;
            }
        }

        if (query.DueFrom is { } dueFrom && message.ExpiresAt < dueFrom)
        {
            return false;
        }

        if (query.DueTo is { } dueTo && message.ExpiresAt > dueTo)
        {
            return false;
        }

        if (idSet is not null && !idSet.Contains(message.StorageId))
        {
            return false;
        }

        return true;
    }

    private ValueTask<MessageCount> _CountScheduledAsync(
        ScheduledDeliveryQuery query,
        OperatorAuthorizationContext authorization,
        int cap,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        authorization.ValidateRead();
        query.Validate();
        Argument.IsPositive(cap);

        if (query.Lane is { } lane)
        {
            _ = MessageLaneCompatibility.ToPersistedValue(lane);
        }

        lock (_receivedUpsertLock)
        {
            var idSet = query.StorageIds is { Count: > 0 } ids ? ids as HashSet<Guid> ?? [.. ids] : null;
            var limit = MessageCount.ProbeLimit(cap);
            var count = 0;

            foreach (var message in PublishedMessages.Values)
            {
                bool matches;
                lock (message)
                {
                    matches = _MatchesScheduledQuery(message, query, idSet);
                }

                if (matches && ++count >= limit)
                {
                    break;
                }
            }

            return ValueTask.FromResult(MessageCount.Of(count, cap));
        }
    }

    private ValueTask<ScheduledDeliveryOperationResult> _MutateScheduledAsync(
        MessagingOperationType operationType,
        ScheduledDeliveryOperationRequest request,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        request.Validate();

        lock (_receivedUpsertLock)
        {
            var attempt = new InMemoryOperationReceipt(
                request.OperationId,
                MessagingOperationTargetKind.ScheduledDelivery,
                operationType,
                default,
                request.Actor,
                request.StoredReason,
                default,
                ExpectedDueAt: request.ExpectedDueAt,
                StorageId: request.StorageId
            );
            if (_inboxOperationReceipts.TryGetValue(request.OperationId, out var prior))
            {
                return ValueTask.FromResult(
                    _ToScheduledResult(_ReplayOrConflictRowOperation(prior, attempt), request, isReplay: true)
                );
            }

            var now = timeProvider.GetUtcNow();
            ScheduledDeliveryOperationState? state = null;
            InboxOperationOutcome? outcome = null;
            string? messageName = null;
            string? messageId = null;
            MessageLane? messageLane = null;

            if (PublishedMessages.TryGetValue(request.StorageId, out var candidate))
            {
                lock (candidate)
                {
                    if (
                        PublishedMessages.TryGetValue(request.StorageId, out var current)
                        && ReferenceEquals(current, candidate)
                    )
                    {
                        messageName = current.Name;
                        messageId = _ReadMessageId(current);
                        messageLane = current.Lane;
                        var hasLiveLease = _HasLiveLease(current, now);
                        state = new ScheduledDeliveryOperationState(
                            current.StatusName,
                            current.InlineAttempts,
                            current.Retries,
                            current.NextRetryAt,
                            hasLiveLease,
                            MessagingKeys.StoredVersion,
                            current.ExpiresAt
                        );
                        outcome = MessagingOperationEvaluator.Evaluate(operationType, request.ExpectedDueAt, state);
                        if (outcome == InboxOperationOutcome.Applied)
                        {
                            if (operationType == MessagingOperationType.Revoke)
                            {
                                PublishedMessages.TryRemove(
                                    new KeyValuePair<Guid, MemoryMessage>(request.StorageId, current)
                                );
                            }
                            else if (operationType == MessagingOperationType.DispatchNow)
                            {
                                current.StatusName = StatusName.Delayed;
                                current.ExpiresAt = now;
                                current.Lease = RowLeaseRules.Revoke(current.Lease).Next;
                                _StampChange(current);
                            }
                        }
                    }
                }
            }

            var finalOutcome = outcome
                ?? MessagingOperationEvaluator.Evaluate(operationType, request.ExpectedDueAt, state);

            var receipt = attempt with
            {
                Outcome = finalOutcome,
                CreatedAt = now,
                MessageName = messageName,
                MessageId = messageId,
                Lane = messageLane?.ToString(),
            };
            _RecordRowOperation(receipt);

            if (finalOutcome == InboxOperationOutcome.Applied && messageLane is { } appliedLane)
            {
                _metrics.RecordScheduledOperation(operationType, appliedLane, finalOutcome, "InMemory");
            }

            return ValueTask.FromResult(_ToScheduledResult(receipt, request, isReplay: false));
        }
    }

    private static ScheduledDeliveryOperationResult _ToScheduledResult(
        InMemoryOperationReceipt receipt,
        ScheduledDeliveryOperationRequest request,
        bool isReplay
    ) =>
        new(
            receipt.OperationId,
            receipt.OperationType,
            receipt.Outcome,
            request.StorageId,
            request.ExpectedDueAt,
            receipt.MessageName,
            receipt.MessageId,
            receipt.Lane is { } lane ? Enum.Parse<MessageLane>(lane) : null,
            receipt.Actor,
            receipt.Reason,
            receipt.CreatedAt,
            isReplay
        );

    /// <summary>
    /// The row's message id header: <see langword="null"/> when the row carries none, and <see cref="string.Empty"/>
    /// when the header holds no value.
    /// </summary>
    private static string? _ReadMessageId(MemoryMessage message) =>
        message.Origin?.Headers.TryGetValue(Headers.MessageId, out var messageId) == true
            ? messageId ?? string.Empty
            : null;
}
