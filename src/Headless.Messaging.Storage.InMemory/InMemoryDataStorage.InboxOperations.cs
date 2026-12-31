// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Primitives;

namespace Headless.Messaging.Storage.InMemory;

internal sealed partial class InMemoryDataStorage
{
    private sealed class InMemoryInboxOperationsApi(InMemoryDataStorage storage) : IInboxOperationsApi
    {
        public ValueTask<IndexPage<InboxGenerationView>> QueryAsync(
            InboxGenerationQuery query,
            OperatorAuthorizationContext authorization,
            CancellationToken cancellationToken = default
        ) => storage._QueryInboxAsync(query, authorization, cancellationToken);

        public ValueTask<MessageCount> CountAsync(
            InboxGenerationQuery query,
            OperatorAuthorizationContext authorization,
            int cap = MessageCount.DefaultCap,
            CancellationToken cancellationToken = default
        ) => storage._CountInboxAsync(query, authorization, cap, cancellationToken);

        public ValueTask<MessageCount> CountOperationScopeAsync(
            MessageOperationScope scope,
            int cap = MessageCount.DefaultCap,
            CancellationToken cancellationToken = default
        ) => storage._CountOperationScopeAsync(scope, cap, cancellationToken);

        public ValueTask<MessageOperationChunk> ReadOperationScopeAsync(
            MessageOperationScope scope,
            Guid? afterId,
            int chunkSize,
            CancellationToken cancellationToken = default
        ) => storage._ReadOperationScopeAsync(scope, afterId, chunkSize, cancellationToken);

        public ValueTask<MessagingOperationReceiptPage> QueryReceiptsAsync(
            MessagingOperationReceiptQuery query,
            OperatorAuthorizationContext authorization,
            CancellationToken cancellationToken = default
        ) => storage._QueryReceiptsAsync(query, authorization, cancellationToken);

        public ValueTask<IndexPage<ParkedKeyView>> QueryParkedKeysAsync(
            ParkedKeyQuery query,
            OperatorAuthorizationContext authorization,
            CancellationToken cancellationToken = default
        ) => storage._QueryParkedKeysAsync(query, authorization, cancellationToken);

        public ValueTask<InboxOperationResult> DiscardAsync(
            InboxOperationRequest request,
            CancellationToken cancellationToken = default
        ) => storage._MutateInboxAsync(MessagingOperationType.Discard, request, cancellationToken);

        public ValueTask<InboxOperationResult> HoldAsync(
            InboxOperationRequest request,
            CancellationToken cancellationToken = default
        ) => storage._MutateInboxAsync(MessagingOperationType.Hold, request, cancellationToken);

        public ValueTask<InboxOperationResult> ReleaseHoldAsync(
            InboxOperationRequest request,
            CancellationToken cancellationToken = default
        ) => storage._MutateInboxAsync(MessagingOperationType.ReleaseHold, request, cancellationToken);

        public ValueTask<InboxOperationResult> ForceReprocessAsync(
            InboxOperationRequest request,
            CancellationToken cancellationToken = default
        ) => storage._MutateInboxAsync(MessagingOperationType.ForceReprocess, request, cancellationToken);

        public ValueTask<InboxOperationResult> PurgeAsync(
            InboxOperationRequest request,
            CancellationToken cancellationToken = default
        ) => storage._MutateInboxAsync(MessagingOperationType.Purge, request, cancellationToken);
    }

    private sealed record InMemoryInboxAudit(
        Guid AuditId,
        Guid OperationId,
        MessagingOperationTargetKind TargetKind,
        Guid? IncarnationId,
        MessagingOperationType OperationType,
        string Actor,
        string? Reason,
        InboxOperationOutcome Outcome,
        DateTimeOffset CreatedAt
    );

    private sealed record InMemoryOperationReceipt(
        Guid OperationId,
        MessagingOperationTargetKind TargetKind,
        MessagingOperationType OperationType,
        InboxOperationOutcome Outcome,
        string Actor,
        string? Reason,
        DateTimeOffset CreatedAt,
        Guid? GenerationIncarnationId = null,
        StatusName? ExpectedStatus = null,
        DateTimeOffset? ExpectedDueAt = null,
        Guid? StorageId = null,
        string? MessageName = null,
        string? MessageId = null,
        string? Lane = null,
        Guid? ChildStorageId = null,
        long? ChildGeneration = null,
        Guid? ChildIncarnationId = null,
        string? OutboxName = null
    );

    public IInboxOperationsApi GetInboxOperationsApi() => new InMemoryInboxOperationsApi(this);

    public ValueTask<InboxHistoryRetentionCutoffs> GetInboxHistoryRetentionCutoffsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            InboxHistoryRetentionCutoffs.Create(timeProvider.GetUtcNow(), messagingOptions.Value)
        );
    }

    public ValueTask<int> DeleteExpiredInboxAuditsAsync(
        InboxHistoryRetentionCutoffs cutoffs,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Argument.IsPositive(batchSize);
        lock (_receivedUpsertLock)
        {
            var candidates = _inboxAudit
                .Where(x =>
                    x.CreatedAt
                    <= (
                        x.OperationType == MessagingOperationType.Cleanup ? cutoffs.CleanupAudit : cutoffs.OperatorAudit
                    )
                )
                .OrderBy(x => x.CreatedAt)
                .ThenBy(x => x.AuditId)
                .Take(batchSize)
                .ToArray();
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _inboxAudit.Remove(candidate);
            }

            return ValueTask.FromResult(candidates.Length);
        }
    }

    public ValueTask<int> DeleteExpiredInboxReceiptsAsync(
        InboxHistoryRetentionCutoffs cutoffs,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Argument.IsPositive(batchSize);
        lock (_receivedUpsertLock)
        {
            var referenced = _inboxAudit.Select(x => x.OperationId).ToHashSet();
            var candidates = _inboxOperationReceipts
                .Values.Where(x =>
                    x.CreatedAt
                        <= (
                            x.OperationType == MessagingOperationType.Cleanup
                                ? cutoffs.CleanupReceipt
                                : cutoffs.OperatorReceipt
                        )
                    && !referenced.Contains(x.OperationId)
                )
                .OrderBy(x => x.CreatedAt)
                .ThenBy(x => x.OperationId)
                .Take(batchSize)
                .ToArray();
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _inboxOperationReceipts.Remove(candidate.OperationId);
            }

            return ValueTask.FromResult(candidates.Length);
        }
    }

    private ValueTask<IndexPage<InboxGenerationView>> _QueryInboxAsync(
        InboxGenerationQuery query,
        OperatorAuthorizationContext authorization,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        authorization.ValidateRead();
        var page = Math.Max(query.CurrentPage, 0);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);
        var offset = (int)Math.Min((long)page * pageSize, int.MaxValue);

        lock (_receivedUpsertLock)
        {
            var rows = _InboxRows(query);

            var materialized = rows.OrderByDescending(message => message.Added)
                .ThenBy(message => message.StorageId)
                .ToList();
            var items = materialized.Skip(offset).Take(pageSize).Select(_ToInboxGenerationView).ToList();
            return ValueTask.FromResult(new IndexPage<InboxGenerationView>(items, page, pageSize, materialized.Count));
        }
    }

    /// <summary>The retained inbox generations <paramref name="query"/> matches; the caller holds the store lock.</summary>
    private IEnumerable<MemoryMessage> _InboxRows(InboxGenerationQuery query)
    {
        IEnumerable<MemoryMessage> rows = ReceivedMessages.Values.Where(message => message.InboxGeneration is not null);
        if (query.IncarnationId is { } incarnationId)
        {
            rows = rows.Where(message => message.InboxGeneration!.IncarnationId == incarnationId);
        }

        if (!string.IsNullOrEmpty(query.MessageId))
        {
            rows = rows.Where(message =>
                string.Equals(message.InboxKey!.MessageId, query.MessageId, StringComparison.Ordinal)
            );
        }

        if (!string.IsNullOrEmpty(query.ConsumerIdentity))
        {
            rows = rows.Where(message =>
                string.Equals(message.InboxKey!.ConsumerIdentity, query.ConsumerIdentity, StringComparison.Ordinal)
            );
        }

        if (query.Lane is { } lane)
        {
            _ = MessageLaneCompatibility.ToPersistedValue(lane);
            rows = rows.Where(message => message.Lane == lane);
        }

        if (query.Status is { } status)
        {
            rows = rows.Where(message => message.StatusName == status);
        }

        if (query.IsOrphaned is { } orphaned)
        {
            rows = rows.Where(message => message.IsInboxOrphaned == orphaned);
        }

        if (query.IsHeld is { } held)
        {
            rows = rows.Where(message => message.IsHeld == held);
        }

        return rows;
    }

    private ValueTask<InboxOperationResult> _MutateInboxAsync(
        MessagingOperationType operationType,
        InboxOperationRequest request,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        request.Validate();

        lock (_receivedUpsertLock)
        {
            if (_inboxOperationReceipts.TryGetValue(request.OperationId, out var prior))
            {
                var matches =
                    prior.TargetKind == MessagingOperationTargetKind.Inbox
                    && prior.OperationType == operationType
                    && prior.GenerationIncarnationId == request.ExpectedIncarnationId
                    && prior.ExpectedStatus == request.ExpectedStatus
                    && string.Equals(prior.Actor, request.Actor, StringComparison.Ordinal)
                    && string.Equals(prior.Reason, request.StoredReason, StringComparison.Ordinal);
                if (matches)
                {
                    return ValueTask.FromResult(
                        new InboxOperationResult(
                            prior.OperationId,
                            prior.OperationType,
                            prior.Outcome,
                            request.ExpectedIncarnationId,
                            request.ExpectedStatus,
                            prior.StorageId,
                            prior.ChildStorageId,
                            prior.ChildGeneration,
                            prior.ChildIncarnationId,
                            prior.Actor,
                            prior.Reason,
                            prior.CreatedAt,
                            IsReplay: true
                        )
                    );
                }

                var conflictAt = timeProvider.GetUtcNow();
                var conflict = new InboxOperationResult(
                    request.OperationId,
                    operationType,
                    InboxOperationOutcome.OperationConflict,
                    request.ExpectedIncarnationId,
                    request.ExpectedStatus,
                    StorageId: null,
                    ChildStorageId: null,
                    ChildGeneration: null,
                    ChildIncarnationId: null,
                    request.Actor,
                    request.StoredReason,
                    conflictAt,
                    IsReplay: true
                );
                _inboxAudit.Add(
                    new InMemoryInboxAudit(
                        guidGenerator.Create(),
                        request.OperationId,
                        MessagingOperationTargetKind.Inbox,
                        request.ExpectedIncarnationId,
                        operationType,
                        request.Actor,
                        request.StoredReason,
                        InboxOperationOutcome.OperationConflict,
                        conflictAt
                    )
                );
                return ValueTask.FromResult(conflict);
            }

            var row = ReceivedMessages.Values.SingleOrDefault(message =>
                message.InboxGeneration?.IncarnationId == request.ExpectedIncarnationId
            );
            var now = timeProvider.GetUtcNow();
            InboxOperationOutcome outcome;
            Guid? childStorageId = null;
            long? childGeneration = null;
            Guid? childIncarnationId = null;

            if (row is null)
            {
                outcome = MessagingOperationEvaluator.Evaluate(operationType, request.ExpectedStatus, state: null);
            }
            else
            {
                lock (row)
                {
                    var state = new InboxOperationState(
                        row.StatusName,
                        row.NextRetryAt is not null,
                        row.IsHeld,
                        row.IsCurrentGeneration,
                        row.InboxKey!.Generation,
                        row.IsInboxOrphaned,
                        _HasLiveLease(row, now),
                        row.GuardsParkedKey
                    );
                    outcome = MessagingOperationEvaluator.Evaluate(operationType, request.ExpectedStatus, state);

                    if (outcome is InboxOperationOutcome.Applied)
                    {
                        switch (operationType)
                        {
                            case MessagingOperationType.Hold:
                                row.IsHeld = true;
                                row.HeldAt = now;
                                row.HeldBy = request.Actor;
                                row.HoldReason = request.StoredReason;
                                row.HoldOperationId = request.OperationId;
                                _StampChange(row);
                                break;
                            case MessagingOperationType.ReleaseHold:
                                row.IsHeld = false;
                                row.HeldAt = null;
                                row.HeldBy = null;
                                row.HoldReason = null;
                                row.HoldOperationId = request.OperationId;
                                _StampChange(row);
                                break;
                            case MessagingOperationType.ForceReprocess:
                                var child = _CreateForcedChild(row, request.OperationId, now);
                                row.IsCurrentGeneration = false;
                                _ReleaseKey(row, now);
                                _StampChange(row);
                                _StampChange(child);
                                ReceivedMessages[child.StorageId] = child;
                                childStorageId = child.StorageId;
                                childGeneration = child.InboxGeneration!.Number;
                                childIncarnationId = child.InboxGeneration.IncarnationId;
                                break;
                            case MessagingOperationType.Discard:
                                // The status and due time change only for an unfinished replay that lost its consumer.
                                row.StatusName = StatusName.Failed;
                                row.NextRetryAt = null;
                                row.TerminalAt ??= now;
                                _ReleaseKey(row, now);
                                _StampChange(row);
                                break;
                            case MessagingOperationType.Purge:
                                ReceivedMessages.TryRemove(row.StorageId, out _);
                                _RemoveFromIdentityIndex(row);
                                break;
                        }
                    }
                }
            }

            var receipt = new InMemoryOperationReceipt(
                request.OperationId,
                MessagingOperationTargetKind.Inbox,
                operationType,
                outcome,
                request.Actor,
                request.StoredReason,
                now,
                GenerationIncarnationId: request.ExpectedIncarnationId,
                ExpectedStatus: request.ExpectedStatus,
                ExpectedDueAt: null,
                StorageId: row?.StorageId,
                MessageName: null,
                MessageId: null,
                Lane: null,
                ChildStorageId: childStorageId,
                ChildGeneration: childGeneration,
                ChildIncarnationId: childIncarnationId
            );
            _inboxOperationReceipts.Add(request.OperationId, receipt);
            _inboxAudit.Add(
                new InMemoryInboxAudit(
                    guidGenerator.Create(),
                    request.OperationId,
                    MessagingOperationTargetKind.Inbox,
                    request.ExpectedIncarnationId,
                    operationType,
                    request.Actor,
                    request.StoredReason,
                    outcome,
                    now
                )
            );
            var result = new InboxOperationResult(
                request.OperationId,
                operationType,
                outcome,
                request.ExpectedIncarnationId,
                request.ExpectedStatus,
                row?.StorageId,
                childStorageId,
                childGeneration,
                childIncarnationId,
                request.Actor,
                request.StoredReason,
                now
            );
            if (row?.InboxKey is { } key && outcome is InboxOperationOutcome.Applied)
            {
                _metrics.RecordInbox(
                    operationType is MessagingOperationType.ForceReprocess
                        ? InboxMetricKind.Replay
                        : InboxMetricKind.Retention,
                    key.ConsumerIdentity,
                    key.Lane,
                    operationType switch
                    {
                        MessagingOperationType.Hold => InboxMetricOutcome.Held,
                        MessagingOperationType.ReleaseHold => InboxMetricOutcome.Released,
                        MessagingOperationType.ForceReprocess => InboxMetricOutcome.Replayed,
                        MessagingOperationType.Purge => InboxMetricOutcome.Purged,
                        MessagingOperationType.Discard => InboxMetricOutcome.Discarded,
                        _ => throw new ArgumentOutOfRangeException(nameof(operationType), operationType, message: null),
                    },
                    InboxGuarantee.ProcessLocal,
                    "InMemory"
                );
            }

            return ValueTask.FromResult(result);
        }
    }

    private ValueTask<IndexPage<ParkedKeyView>> _QueryParkedKeysAsync(
        ParkedKeyQuery query,
        OperatorAuthorizationContext authorization,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        authorization.ValidateRead();
        var page = Math.Max(query.CurrentPage, 0);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);
        var offset = (int)Math.Min((long)page * pageSize, int.MaxValue);

        lock (_receivedUpsertLock)
        {
            var holders = _ParkedKeyHolders()
                .Where(message =>
                    string.IsNullOrEmpty(query.ConsumerIdentity)
                    || string.Equals(message.ConsumerIdentity, query.ConsumerIdentity, StringComparison.Ordinal)
                )
                .OrderBy(message => message.TerminalAt ?? message.Added)
                .ThenBy(message => message.StorageId)
                .ToList();
            var items = holders
                .Skip(offset)
                .Take(pageSize)
                .Select(holder => new ParkedKeyView
                {
                    StorageId = holder.StorageId,
                    IncarnationId = holder.InboxGeneration!.IncarnationId,
                    Status = holder.StatusName,
                    ConsumerIdentity = holder.InboxKey!.ConsumerIdentity,
                    Lane = holder.Lane,
                    MessageName = holder.Name,
                    MessageId = holder.InboxKey.MessageId,
                    TenantId = holder.InboxKey.TenantId,
                    FailedAt = holder.TerminalAt,
                    ParkedMessages = _UnfinishedRowsOfKey(holder).LongCount(),
                })
                .ToList();

            return ValueTask.FromResult(new IndexPage<ParkedKeyView>(items, page, pageSize, holders.Count));
        }
    }

    /// <summary>The parked keys of each consumer that has any, for the backlog view.</summary>
    internal IReadOnlyList<ParkedKeyBacklog> ReadParkedKeyBacklog()
    {
        lock (_receivedUpsertLock)
        {
            return
            [
                .. _ParkedKeyHolders()
                    .GroupBy(static holder => holder.InboxKey!.ConsumerIdentity, StringComparer.Ordinal)
                    .OrderBy(static keys => keys.Key, StringComparer.Ordinal)
                    .Select(keys => new ParkedKeyBacklog
                    {
                        ConsumerIdentity = keys.Key,
                        Keys = keys.LongCount(),
                        Messages = keys.Sum(holder => _UnfinishedRowsOfKey(holder).LongCount()),
                    }),
            ];
        }
    }

    /// <summary>
    /// The row that parks each key; the caller holds the store lock. An unfinished replay counts only once it lost its
    /// consumer: until then it is about to run, and nothing needs an operator.
    /// </summary>
    private IEnumerable<MemoryMessage> _ParkedKeyHolders()
    {
        return ReceivedMessages.Values.Where(message =>
            message.InboxGeneration is not null && message.NeedsKeyResolution
        );
    }

    /// <summary>The other unfinished rows of the key <paramref name="holder"/> holds; the caller holds the store lock.</summary>
    private IEnumerable<MemoryMessage> _UnfinishedRowsOfKey(MemoryMessage holder)
    {
        return ReceivedMessages.Values.Where(message =>
            message.StorageId != holder.StorageId
            && message.SequenceKey is not null
            && string.Equals(message.SequenceKey, holder.SequenceKey, StringComparison.Ordinal)
            && string.Equals(message.ConsumerIdentity, holder.ConsumerIdentity, StringComparison.Ordinal)
            && !MessageTerminalState.IsTerminal(message.StatusName, message.NextRetryAt)
        );
    }

    /// <summary>
    /// Clears the key a row holds, starts the row's retention, and makes the rows waiting behind it due now; the caller
    /// holds the store lock. A row that holds no key is left as it is.
    /// </summary>
    private void _ReleaseKey(MemoryMessage released, DateTimeOffset now)
    {
        if (released.SequenceKey is null)
        {
            return;
        }

        // A row due within the dispatch grace may be a fresh one still queued, and falls due on its own as soon.
        var grace = now.SafeAdd(messagingOptions.Value.RetryPolicy.InitialDispatchGrace);
        foreach (var waiting in _UnfinishedRowsOfKey(released))
        {
            // Readers take only the row's lock, so the due time and its change marker must move together under it.
            lock (waiting)
            {
                if (
                    waiting.SequencePlace > released.SequencePlace
                    && waiting.NextRetryAt > grace
                    && !_HasLiveLease(waiting, now)
                )
                {
                    waiting.NextRetryAt = now;
                    _StampChange(waiting);
                }
            }
        }

        released.SequenceKey = null;
        released.EffectiveExpiresAt = now.Add(released.InboxRetention);
    }

    private MemoryMessage _CreateForcedChild(MemoryMessage parent, Guid operationId, DateTimeOffset now)
    {
        var parentKey = parent.InboxKey!;
        var generation = checked(parentKey.Generation + 1);
        var incarnationId = guidGenerator.Create();
        return new MemoryMessage
        {
            StorageId = guidGenerator.Create(),
            Origin = _CloneOrigin(parent.Origin),
            Content = parent.Content,
            Lane = parent.Lane,
            Name = parent.Name,
            ConsumerIdentity = parent.ConsumerIdentity,
            Added = now,
            NextRetryAt = now,
            StatusName = StatusName.Scheduled,
            InboxKey = parentKey with { Generation = generation },
            InboxGeneration = new InboxGeneration(generation, incarnationId),
            InboxRetention = parent.InboxRetention,
            LifecycleId = parent.LifecycleId,
            ReplayParentIncarnationId = parent.InboxGeneration!.IncarnationId,
            ReplayOperationId = operationId,
            // A replay of a row that parks its key takes over the key and the row's place in its order.
            SequenceKey = parent.SequenceKey,
            ParksKey = parent.SequenceKey is not null,
            SequencePosition = parent.SequenceKey is null ? null : parent.SequencePlace,
        };
    }

    private static InboxGenerationView _ToInboxGenerationView(MemoryMessage message)
    {
        var key = message.InboxKey!;
        return new InboxGenerationView(
            message.StorageId,
            message.InboxGeneration!.IncarnationId,
            key.Generation,
            key.TenantId,
            key.MessageId,
            key.Lane,
            key.ContractIdentity,
            key.ContractVersion,
            key.ConsumerIdentity,
            message.StatusName,
            message.IsCurrentGeneration,
            message.IsInboxOrphaned,
            message.ReplayParentIncarnationId,
            message.ReplayOperationId,
            message.TerminalAt,
            message.EffectiveExpiresAt,
            message.IsHeld,
            message.HeldAt,
            message.HeldBy,
            message.HoldReason
        );
    }
}
