// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Dashboard;
using Headless.Messaging.Dashboard;

namespace Tests.Forwarding;

/// <summary>A discovery provider that lists the entries a test sets.</summary>
internal sealed class StaticDiscovery : INodeDiscoveryProvider
{
    private readonly ConcurrentQueue<TaskCompletionSource> _readWaiters = new();
    private IList<Node> _nodes = [];

    public void Set(params Node[] nodes) => Volatile.Write(ref _nodes, nodes);

    /// <summary>Completes on the next <see cref="GetNodesAsync"/> call made after this call.</summary>
    public Task NextReadAsync()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _readWaiters.Enqueue(signal);

        return signal.Task;
    }

    public Task<IList<Node>> GetNodesAsync(string? ns = null, CancellationToken cancellationToken = default)
    {
        while (_readWaiters.TryDequeue(out var waiter))
        {
            waiter.TrySetResult();
        }

        return Task.FromResult(Volatile.Read(ref _nodes));
    }

    public Task<Node?> GetNodeAsync(
        string nodeName,
        string? ns = null,
        CancellationToken cancellationToken = default
    ) =>
        Task.FromResult(
            Volatile
                .Read(ref _nodes)
                .FirstOrDefault(node => string.Equals(node.Name, nodeName, StringComparison.Ordinal))
        );
}
