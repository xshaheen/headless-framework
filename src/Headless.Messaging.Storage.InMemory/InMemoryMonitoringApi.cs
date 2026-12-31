// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Primitives;

namespace Headless.Messaging.Storage.InMemory;

internal sealed class InMemoryMonitoringApi(InMemoryDataStorage storage, TimeProvider timeProvider)
    : IMonitoringApi,
        IStorageIdMonitoringApi
{
    public ValueTask<MediumMessage?> GetPublishedMessageAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (storage.PublishedMessages.TryGetValue(id, out var message))
        {
            lock (message)
            {
                if (_IsRecognizedLane(message.Lane))
                {
                    return ValueTask.FromResult<MediumMessage?>(InMemoryDataStorage.ToMonitoringSnapshot(message));
                }
            }
        }

        return ValueTask.FromResult<MediumMessage?>(null);
    }

    public ValueTask<IReadOnlyList<MediumMessage>> GetPublishedMessagesAsync(
        IReadOnlyList<Guid> storageIds,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new List<MediumMessage>(storageIds.Count);

        foreach (var id in storageIds)
        {
            if (storage.PublishedMessages.TryGetValue(id, out var message))
            {
                lock (message)
                {
                    if (_IsRecognizedLane(message.Lane))
                    {
                        result.Add(InMemoryDataStorage.ToMonitoringSnapshot(message));
                    }
                }
            }
        }

        return ValueTask.FromResult<IReadOnlyList<MediumMessage>>(result);
    }

    public ValueTask<MediumMessage?> GetReceivedMessageAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (storage.ReceivedMessages.TryGetValue(id, out var message))
        {
            lock (message)
            {
                if (_IsRecognizedLane(message.Lane))
                {
                    return ValueTask.FromResult<MediumMessage?>(InMemoryDataStorage.ToMonitoringSnapshot(message));
                }
            }
        }

        return ValueTask.FromResult<MediumMessage?>(null);
    }

    public ValueTask<IReadOnlyList<MediumMessage>> GetReceivedMessagesAsync(
        IReadOnlyList<Guid> storageIds,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new List<MediumMessage>(storageIds.Count);

        foreach (var id in storageIds)
        {
            if (storage.ReceivedMessages.TryGetValue(id, out var message))
            {
                lock (message)
                {
                    if (_IsRecognizedLane(message.Lane))
                    {
                        result.Add(InMemoryDataStorage.ToMonitoringSnapshot(message));
                    }
                }
            }
        }

        return ValueTask.FromResult<IReadOnlyList<MediumMessage>>(result);
    }

    public ValueTask<IReadOnlyList<StoredMessageView>> GetMessageViewsAsync(
        MessageType type,
        IReadOnlyList<Guid> storageIds,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var received = type == MessageType.Subscribe;
        var source = received ? storage.ReceivedMessages : storage.PublishedMessages;
        var result = new List<StoredMessageView>(storageIds.Count);

        foreach (var id in storageIds)
        {
            if (source.TryGetValue(id, out var message))
            {
                lock (message)
                {
                    if (_IsRecognizedLane(message.Lane))
                    {
                        result.Add(
                            new StoredMessageView(
                                _ToMessageView(message, received),
                                message.StatusName == StatusName.Failed ? message.ExceptionInfo : null
                            )
                        );
                    }
                }
            }
        }

        return ValueTask.FromResult<IReadOnlyList<StoredMessageView>>(result);
    }

    public ValueTask<StatisticsView> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var publishedSucceeded = 0;
        var publishedFailed = 0;
        var publishedDelayed = 0;
        var publishedPendingRetry = 0;

        // Single pass over each value collection — the original implementation enumerated the
        // dictionary up to 4× per side; this collapses it to 1×.
        foreach (var msg in storage.PublishedMessages.Values)
        {
            lock (msg)
            {
                if (!_IsRecognizedLane(msg.Lane))
                {
                    continue;
                }

                switch (msg.StatusName)
                {
                    case StatusName.Succeeded:
                        publishedSucceeded++;
                        break;
                    case StatusName.Failed:
                        publishedFailed++;
                        break;
                    case StatusName.Delayed:
                        publishedDelayed++;
                        break;
                }

                if (msg.NextRetryAt is not null)
                {
                    publishedPendingRetry++;
                }
            }
        }

        var receivedSucceeded = 0;
        var receivedFailed = 0;
        var receivedPendingRetry = 0;

        foreach (var msg in storage.ReceivedMessages.Values)
        {
            lock (msg)
            {
                if (!_IsRecognizedLane(msg.Lane))
                {
                    continue;
                }

                switch (msg.StatusName)
                {
                    case StatusName.Succeeded:
                        receivedSucceeded++;
                        break;
                    case StatusName.Failed:
                        receivedFailed++;
                        break;
                }

                if (msg.NextRetryAt is not null)
                {
                    receivedPendingRetry++;
                }
            }
        }

        var stats = new StatisticsView
        {
            PublishedSucceeded = publishedSucceeded,
            ReceivedSucceeded = receivedSucceeded,
            PublishedFailed = publishedFailed,
            ReceivedFailed = receivedFailed,
            PublishedDelayed = publishedDelayed,
            PublishedPendingRetry = publishedPendingRetry,
            ReceivedPendingRetry = receivedPendingRetry,
        };

        return ValueTask.FromResult(stats);
    }

    public ValueTask<BacklogView> GetBacklogAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var now = timeProvider.GetUtcNow();
        var (publishedPending, oldestPublished) = _Backlog(storage.PublishedMessages.Values, now);
        var (receivedPending, oldestReceived) = _Backlog(storage.ReceivedMessages.Values, now);

        return ValueTask.FromResult(
            new BacklogView
            {
                PublishedPending = publishedPending,
                ReceivedPending = receivedPending,
                OldestPublishedPendingAge = _AgeSince(oldestPublished, now),
                OldestReceivedPendingAge = _AgeSince(oldestReceived, now),
                ParkedKeys = storage.ReadParkedKeyBacklog(),
            }
        );
    }

    private static (long Pending, DateTimeOffset? Oldest) _Backlog(
        IEnumerable<MemoryMessage> messages,
        DateTimeOffset now
    )
    {
        long pending = 0;
        DateTimeOffset? oldest = null;

        foreach (var message in messages)
        {
            DateTimeOffset? since;
            lock (message)
            {
                if (!_IsRecognizedLane(message.Lane))
                {
                    continue;
                }

                since = MessageBacklogState.PendingSince(
                    message.StatusName,
                    message.Added,
                    message.ExpiresAt,
                    message.NextRetryAt,
                    now
                );
            }

            if (since is not { } pendingSince)
            {
                continue;
            }

            pending++;
            if (oldest is null || pendingSince < oldest)
            {
                oldest = pendingSince;
            }
        }

        return (pending, oldest);
    }

    private static TimeSpan? _AgeSince(DateTimeOffset? since, DateTimeOffset now)
    {
        return since is { } value ? TimeSpan.FromTicks(Math.Max(0, (now - value).Ticks)) : null;
    }

    public ValueTask<IReadOnlyDictionary<DateTimeOffset, int>> GetHourlyFailedJobsAsync(
        MessageType type,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _GetHourlyTimelineStats(type, StatusName.Failed);
    }

    public ValueTask<IReadOnlyDictionary<DateTimeOffset, int>> GetHourlySucceededJobsAsync(
        MessageType type,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _GetHourlyTimelineStats(type, StatusName.Succeeded);
    }

    public ValueTask<IndexPage<MessageView>> GetMessagesAsync(
        MessageQuery query,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsPositive(query.PageSize, "The query page size must be positive.", nameof(query));
        cancellationToken.ThrowIfCancellationRequested();

        // CurrentPage is zero-based (it is returned as IndexPage.Index). Clamping keeps a negative
        // index from throwing out of Skip.
        var currentPage = Math.Max(query.CurrentPage, 0);
        var offset = (int)Math.Min((long)currentPage * query.PageSize, int.MaxValue);

        if (query.Lane is { } queryLane)
        {
            _ = MessageLaneCompatibility.ToPersistedValue(queryLane);
        }

        var received = query.MessageType != MessageType.Publish;
        var source = received ? storage.ReceivedMessages.Values : storage.PublishedMessages.Values;
        var filtered = new List<MessageView>();

        foreach (var x in source)
        {
            lock (x)
            {
                if (!_IsRecognizedLane(x.Lane))
                {
                    continue;
                }

                if (query.StatusName is not null && x.StatusName != query.StatusName)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(query.Name) && !x.Name.Equals(query.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                // Identities compare ordinally, matching the binary collation the SQL providers store them under.
                if (
                    received
                    && !string.IsNullOrEmpty(query.ConsumerIdentity)
                    && !string.Equals(x.ConsumerIdentity, query.ConsumerIdentity, StringComparison.Ordinal)
                )
                {
                    continue;
                }

                if (
                    !string.IsNullOrEmpty(query.Content)
                    && !x.Content.Contains(query.Content, StringComparison.OrdinalIgnoreCase)
                )
                {
                    continue;
                }

                if (query.Lane is { } lane && x.Lane != lane)
                {
                    continue;
                }

                var delivery = DeliveryMetadata.ReadStoredHeaders(x.Origin.Headers);
                filtered.Add(
                    new MessageView
                    {
                        Added = x.Added,
                        ConsumerIdentity = received ? x.ConsumerIdentity : null,
                        StorageId = x.StorageId,
                        MessageId = x.Origin.Id,
                        Content = x.Content,
                        Lane = x.Lane,
                        RequestedDeliveryMode = delivery.RequestedDeliveryMode,
                        ResolvedDeliveryMode = delivery.ResolvedDeliveryMode,
                        IsEnlisted = delivery.IsEnlisted,
                        ExpiresAt = x.ExpiresAt,
                        Name = x.Name,
                        Retries = x.Retries,
                        StatusName = x.StatusName,
                        NextRetryAt = x.NextRetryAt,
                        LockedUntil = x.Lease.State == RowLeaseState.Active ? x.Lease.ExpiresAt : null,
                    }
                );
            }
        }

        var pageItems = filtered.OrderByDescending(static x => x.Added).Skip(offset).Take(query.PageSize).ToList();

        return ValueTask.FromResult(new IndexPage<MessageView>(pageItems, currentPage, query.PageSize, filtered.Count));
    }

    public ValueTask<MessageListPage> ListMessagesAsync(
        MessageListQuery query,
        MessageListPosition? after,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsInclusiveBetween(pageSize, 1, MessageListPage.MaxPageSize);
        cancellationToken.ThrowIfCancellationRequested();

        var received = query.MessageType == MessageType.Subscribe;
        var byName = query.SortBy == MessageListSortKey.Name;
        var sign = query.Descending ? -1 : 1;

        // Compares a row's (key, id) to the position's in ascending order; the direction's sign turns it around.
        int compare(MemoryMessage message, MessageListPosition position)
        {
            var key = byName
                ? string.CompareOrdinal(message.Name, position.Name)
                : message.Added.CompareTo(position.Added);

            return key != 0 ? key : message.StorageId.CompareTo(position.Id);
        }

        InMemoryMessageFilter.Validate(query);
        var source = received ? storage.ReceivedMessages.Values : storage.PublishedMessages.Values;
        var matched = new List<MessageView>();

        foreach (var message in source)
        {
            lock (message)
            {
                if (
                    InMemoryMessageFilter.Matches(message, query)
                    && (after is not { } position || sign * compare(message, position) > 0)
                )
                {
                    matched.Add(_ToMessageView(message, received));
                }
            }
        }

        var ordered = byName
            ? (
                query.Descending
                    ? matched.OrderByDescending(static message => message.Name, StringComparer.Ordinal)
                    : matched.OrderBy(static message => message.Name, StringComparer.Ordinal)
            )
            : (
                query.Descending
                    ? matched.OrderByDescending(static message => message.Added)
                    : matched.OrderBy(static message => message.Added)
            );
        var rows = (
            query.Descending
                ? ordered.ThenByDescending(static message => message.StorageId)
                : ordered.ThenBy(static message => message.StorageId)
        )
            .Take(pageSize + 1)
            .ToList();

        var page = rows.Count > pageSize ? rows.GetRange(0, pageSize) : rows;
        return ValueTask.FromResult(
            new MessageListPage { Items = page, Next = rows.Count > pageSize ? MessageListPosition.Of(page[^1]) : null }
        );
    }

    private static MessageView _ToMessageView(MemoryMessage message, bool received) =>
        new()
        {
            StorageId = message.StorageId,
            MessageId = message.Origin.Id,
            Name = message.Name,
            ConsumerIdentity = received ? message.ConsumerIdentity : null,
            Lane = message.Lane,
            Retries = message.Retries,
            Added = message.Added,
            ExpiresAt = message.ExpiresAt,
            StatusName = message.StatusName,
            NextRetryAt = message.NextRetryAt,
            LockedUntil = message.Lease.State == RowLeaseState.Active ? message.Lease.ExpiresAt : null,
            ChangedAt = message.ChangedAt,
            FailureFingerprint = message.FailureFingerprint,
            TransportName = received ? null : message.TransportName,
            TenantId = received ? message.InboxKey?.TenantId : null,
            IsHeld = received && message.IsHeld,
            HoldsParkedKey = received && message.NeedsKeyResolution,
            IncarnationId = message.InboxGeneration?.IncarnationId,
        };

    public ValueTask<MessageTraceResult> GetCorrelatedMessagesAsync(
        MessageTraceQuery query,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNullOrEmpty(query.CorrelationId);
        Argument.IsInclusiveBetween(query.Limit, 1, int.MaxValue - 1);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<MessageTraceRow> read(IEnumerable<MemoryMessage> source, bool received)
        {
            var matched = new List<MessageTraceRow>();
            foreach (var message in source)
            {
                lock (message)
                {
                    // The relational read keeps only the two recognized lanes (IntentType IN (0, 1)); a row on another
                    // lane surfaces through GetUnknownLaneMessagesAsync alone.
                    if (
                        InMemoryMessageFilter.IsRecognizedLane(message.Lane)
                        && string.Equals(
                            StoredCorrelation.CorrelationId(message.Origin.Headers),
                            query.CorrelationId,
                            StringComparison.Ordinal
                        )
                    )
                    {
                        matched.Add(
                            new MessageTraceRow
                            {
                                StorageId = message.StorageId,
                                MessageId = message.Origin.Id,
                                Name = message.Name,
                                CausationId = StoredCorrelation.CausationId(message.Origin.Headers),
                                Added = message.Added,
                                Status = message.StatusName,
                                DueAt = MessageTraceRows.DueAt(
                                    received,
                                    message.StatusName,
                                    message.ExpiresAt,
                                    message.NextRetryAt
                                ),
                            }
                        );
                    }
                }
            }

            return
            [
                .. matched
                    .OrderBy(static message => message.Added)
                    .ThenBy(static message => message.StorageId)
                    .Take(query.Limit + 1),
            ];
        }

        return ValueTask.FromResult(
            new MessageTraceResult
            {
                Published = read(storage.PublishedMessages.Values, received: false),
                Received = read(storage.ReceivedMessages.Values, received: true),
            }
        );
    }

    public ValueTask<MessageCount> CountMessagesAsync(
        MessageListQuery query,
        int cap = MessageCount.DefaultCap,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsPositive(cap);
        cancellationToken.ThrowIfCancellationRequested();

        InMemoryMessageFilter.Validate(query);
        var source =
            query.MessageType == MessageType.Subscribe
                ? storage.ReceivedMessages.Values
                : storage.PublishedMessages.Values;
        var limit = MessageCount.ProbeLimit(cap);
        var count = 0;

        foreach (var message in source)
        {
            bool matches;
            lock (message)
            {
                matches = InMemoryMessageFilter.Matches(message, query);
            }

            if (matches && ++count >= limit)
            {
                break;
            }
        }

        return ValueTask.FromResult(MessageCount.Of(count, cap));
    }

    public ValueTask<IReadOnlyList<MessageFailureGroup>> GetFailureGroupsAsync(
        MessageType messageType,
        string? consumerIdentity = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var received = messageType == MessageType.Subscribe;
        var source = received ? storage.ReceivedMessages.Values : storage.PublishedMessages.Values;
        var entries = new List<(string? Fingerprint, string? Consumer, DateTimeOffset ChangedAt)>();

        foreach (var message in source)
        {
            lock (message)
            {
                if (
                    InMemoryMessageFilter.IsRecognizedLane(message.Lane)
                    && message.StatusName == StatusName.Failed
                    && message.NextRetryAt is null
                    && (!received || message.IsCurrentGeneration)
                    && (
                        !received
                        || consumerIdentity is null
                        || string.Equals(message.ConsumerIdentity, consumerIdentity, StringComparison.Ordinal)
                    )
                )
                {
                    entries.Add(
                        (message.FailureFingerprint, received ? message.ConsumerIdentity : null, message.ChangedAt)
                    );
                }
            }
        }

        var groups = entries
            .GroupBy(static entry => (entry.Fingerprint, entry.Consumer))
            .Select(group => new MessageFailureGroup
            {
                MessageType = messageType,
                FailureFingerprint = group.Key.Fingerprint,
                ConsumerIdentity = group.Key.Consumer,
                Count = group.Count(),
                LastFailedAt = group.Max(static entry => entry.ChangedAt),
            });

        return ValueTask.FromResult(MessageFailureGroupOrder.Sort(groups));
    }

    public ValueTask<IndexPage<UnknownLaneMessageView>> GetUnknownLaneMessagesAsync(
        UnknownLaneMessageQuery query,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var currentPage = Math.Max(query.CurrentPage, 1);
        var pageSize = query.PageSize <= 0 ? 50 : Math.Min(query.PageSize, 200);
        var source = query.MessageType switch
        {
            MessageType.Publish => storage.PublishedMessages.Values,
            MessageType.Subscribe => storage.ReceivedMessages.Values,
            _ => throw new ArgumentOutOfRangeException(
                nameof(query),
                query.MessageType,
                "Unknown-lane diagnostics require Publish or Subscribe."
            ),
        };
        var unknown = new List<UnknownLaneMessageView>();
        foreach (var message in source)
        {
            lock (message)
            {
                if (message.Lane is not (MessageLane.Bus or MessageLane.Queue))
                {
                    unknown.Add(
                        new UnknownLaneMessageView
                        {
                            StorageId = message.StorageId,
                            MessageType = query.MessageType,
                            RawLane = (short)message.Lane,
                            Name = message.Name,
                            StatusName = message.StatusName,
                            Added = message.Added,
                            NextRetryAt = message.NextRetryAt,
                            LockedUntil = message.Lease.State == RowLeaseState.Active ? message.Lease.ExpiresAt : null,
                        }
                    );
                }
            }
        }

        var ordered = unknown.OrderBy(static m => m.Added).ThenBy(static m => m.StorageId).ToList();
        var offset = (long)(currentPage - 1) * pageSize;
        var items = offset >= ordered.Count ? [] : ordered.Skip((int)offset).Take(pageSize).ToList();

        return ValueTask.FromResult(
            new IndexPage<UnknownLaneMessageView>(items, currentPage - 1, pageSize, ordered.Count)
        );
    }

    public ValueTask<long> GetPublishedFailedCountAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<long>(_CountByStatus(storage.PublishedMessages.Values, StatusName.Failed));
    }

    public ValueTask<long> GetPublishedSucceededCountAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<long>(_CountByStatus(storage.PublishedMessages.Values, StatusName.Succeeded));
    }

    public ValueTask<long> GetReceivedFailedCountAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<long>(_CountByStatus(storage.ReceivedMessages.Values, StatusName.Failed));
    }

    public ValueTask<long> GetReceivedSucceededCountAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<long>(_CountByStatus(storage.ReceivedMessages.Values, StatusName.Succeeded));
    }

    private static long _CountByStatus(IEnumerable<MemoryMessage> messages, StatusName status)
    {
        long count = 0;
        foreach (var message in messages)
        {
            lock (message)
            {
                if (_IsRecognizedLane(message.Lane) && message.StatusName == status)
                {
                    count++;
                }
            }
        }

        return count;
    }

    private ValueTask<IReadOnlyDictionary<DateTimeOffset, int>> _GetHourlyTimelineStats(
        MessageType type,
        StatusName statusName
    )
    {
        // Buckets cover the current UTC hour and the 23 preceding hours, keyed by hour start
        // (newest first, matching the SQL-backed monitoring implementations).
        var currentHour = timeProvider.GetUtcNow().TruncateToHours();
        var oldestHour = currentHour.AddHours(-23);

        var result = new Dictionary<DateTimeOffset, int>(capacity: 24);

        for (var i = 0; i < 24; i++)
        {
            result[currentHour.AddHours(-i)] = 0;
        }

        var messages = type == MessageType.Publish ? storage.PublishedMessages.Values : storage.ReceivedMessages.Values;

        foreach (var message in messages)
        {
            DateTimeOffset added;
            lock (message)
            {
                if (!_IsRecognizedLane(message.Lane) || message.StatusName != statusName)
                {
                    continue;
                }

                added = message.Added;
            }

            var bucket = added.ToUniversalTime().TruncateToHours();

            if (bucket >= oldestHour && bucket <= currentHour)
            {
                result[bucket]++;
            }
        }

        return ValueTask.FromResult<IReadOnlyDictionary<DateTimeOffset, int>>(result);
    }

    private static bool _IsRecognizedLane(MessageLane lane)
    {
        return lane is MessageLane.Bus or MessageLane.Queue;
    }
}
