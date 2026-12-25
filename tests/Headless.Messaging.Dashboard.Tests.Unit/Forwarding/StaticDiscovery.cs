// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Messaging.Dashboard;

namespace Tests.Forwarding;

/// <summary>A discovery provider that lists the entries a test sets.</summary>
internal sealed class StaticDiscovery : INodeDiscoveryProvider
{
    private Listing _listing = new([]);

    public void Set(params DashboardNode[] nodes) => Volatile.Write(ref _listing, new Listing(nodes));

    /// <summary>
    /// Completes when <see cref="GetNodesAsync"/> returns the entries set last. A read that returned them before this
    /// call counts, and a read that returned earlier entries does not.
    /// </summary>
    public Task WhenReadAsync() => Volatile.Read(ref _listing).Read.Task;

    public Task<IList<DashboardNode>> GetNodesAsync(string? ns = null, CancellationToken cancellationToken = default)
    {
        var listing = Volatile.Read(ref _listing);
        listing.Read.TrySetResult();

        return Task.FromResult(listing.Nodes);
    }

    public Task<DashboardNode?> GetNodeAsync(
        string nodeName,
        string? ns = null,
        CancellationToken cancellationToken = default
    ) =>
        Task.FromResult(
            Volatile
                .Read(ref _listing)
                .Nodes.FirstOrDefault(node => string.Equals(node.Name, nodeName, StringComparison.Ordinal))
        );

    // One object holds the entries and their signal, so a read cannot see the one without completing the other.
    private sealed class Listing(IList<DashboardNode> nodes)
    {
        public IList<DashboardNode> Nodes { get; } = nodes;

        public TaskCompletionSource Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
