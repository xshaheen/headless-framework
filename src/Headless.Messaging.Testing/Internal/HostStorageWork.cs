// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging.Internal;
using Headless.UnitOfWork;

namespace Headless.Messaging.Testing.Internal;

/// <summary>
/// The stored rows this host's pipelines took on: rows it stored, and rows its dispatcher was handed, a retry or
/// delayed pickup of another host's row included. A reset scoped to this host waits only on these.
/// </summary>
/// <remarks>
/// A row leaves the set on rollback, on a local terminal write, or when a reset no longer finds it in flight.
/// A row that leaves and comes back, such as one requeued by hand, is handed to the dispatcher again and rejoins.
/// </remarks>
internal sealed class HostStorageWork : IMessageWorkObserver, IMessageStateObserver
{
    private readonly ConcurrentDictionary<(MessageType MessageType, Guid StorageId), TrackedRow> _taken = new();

    /// <summary>Whether this host took on the row <paramref name="storageId"/> and has not seen it settle.</summary>
    public bool Holds(MessageType messageType, Guid storageId) => _taken.ContainsKey((messageType, storageId));

    public void OnWorkTaken(MessageType messageType, Guid storageId, IUnitOfWork? unitOfWork)
    {
        var key = (messageType, storageId);
        var entry = new TrackedRow(awaitingCommit: unitOfWork is not null);
        _taken[key] = entry;

        if (unitOfWork is not null)
        {
            try
            {
                unitOfWork.OnCompleted(() =>
                {
                    entry.MarkCommitFinished();
                    return ValueTask.CompletedTask;
                });
                unitOfWork.OnFailed(failure =>
                {
                    // An in-doubt commit may have stored the row. Let the next reset check the database.
                    if (failure.Reason is UnitOfWorkFailureReason.InDoubt)
                    {
                        entry.MarkCommitFinished();
                    }
                    else
                    {
                        _taken.TryRemove(KeyValuePair.Create(key, entry));
                    }

                    return ValueTask.CompletedTask;
                });
            }
            catch
            {
                _taken.TryRemove(KeyValuePair.Create(key, entry));
                throw;
            }
        }
    }

    public async Task PruneSettledAsync(
        IMonitoringApi monitoring,
        IReadOnlyList<MessageListQuery> retainedRows,
        CancellationToken cancellationToken
    )
    {
        // A transaction may not be visible to this reader yet. A fresh pickup also replaces the entry so that
        // an older snapshot cannot remove it when its probe finishes.
        var candidates = _taken.Where(static row => !row.Value.AwaitingCommit).ToDictionary();

        foreach (var query in retainedRows)
        {
            if (!candidates.Keys.Any(key => key.MessageType == query.MessageType))
            {
                continue;
            }

            MessageListPosition? after = null;
            do
            {
                var page = await monitoring
                    .ListMessagesAsync(query, after, MessageListPage.MaxPageSize, cancellationToken)
                    .ConfigureAwait(false);

                foreach (var row in page.Items)
                {
                    candidates.Remove((query.MessageType, row.StorageId));
                }

                after = page.Next;
            } while (after is not null && candidates.Keys.Any(key => key.MessageType == query.MessageType));
        }

        foreach (var entry in candidates)
        {
            _taken.TryRemove(entry);
        }
    }

    public void OnStateWritten(
        MessageType messageType,
        MediumMessage message,
        StatusName? status = null,
        bool isTerminal = false
    )
    {
        if (isTerminal)
        {
            _taken.TryRemove((messageType, message.StorageId), out _);
        }
    }

    private sealed class TrackedRow(bool awaitingCommit)
    {
        private volatile bool _awaitingCommit = awaitingCommit;

        public bool AwaitingCommit => _awaitingCommit;

        public void MarkCommitFinished() => _awaitingCommit = false;
    }
}
