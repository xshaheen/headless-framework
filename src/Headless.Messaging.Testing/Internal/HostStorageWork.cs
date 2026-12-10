// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging.Internal;

namespace Headless.Messaging.Testing.Internal;

/// <summary>
/// The stored rows this host's pipelines took on: rows it stored, and rows its dispatcher was handed, a retry or
/// delayed pickup of another host's row included. A reset scoped to this host waits only on these.
/// </summary>
/// <remarks>
/// A row leaves the set once a terminal state write for it commits, so the set stays as small as the work still open.
/// A row that leaves and comes back, such as one requeued by hand, is handed to the dispatcher again and rejoins.
/// </remarks>
internal sealed class HostStorageWork : IMessageWorkObserver, IMessageStateObserver
{
    private readonly ConcurrentDictionary<(MessageType MessageType, Guid StorageId), byte> _taken = new();

    /// <summary>Whether this host took on the row <paramref name="storageId"/> and has not seen it settle.</summary>
    public bool Holds(MessageType messageType, Guid storageId) => _taken.ContainsKey((messageType, storageId));

    public void OnWorkTaken(MessageType messageType, Guid storageId) => _taken.TryAdd((messageType, storageId), 0);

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
}
