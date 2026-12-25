// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Headless.Coordination;
using Headless.Testing;

namespace Tests;

/// <summary>
/// The single controllable <see cref="INodeMembership"/> double for messaging harness tests. It exposes a
/// settable local <see cref="Identity"/> (which stamps the owner column when a row is leased), a settable
/// liveness snapshot, and an injectable <see cref="NodeLeft"/> event source — so storage-provider conformance
/// tests can stamp an owner and drive <c>DeadOwnerRecoveryBridge</c> end-to-end conformance tests can plant
/// <c>Dead</c>/<c>Suspected</c>/<c>Alive</c> states and push membership events the watch and reconcile loops
/// react to. A test can seed a row owned by one identity and then reclaim it as another.
/// </summary>
[PublicAPI]
public sealed class ControlledNodeMembership : INodeMembership
{
    private readonly Lock _gate = new();

    private readonly Channel<NodeMembershipEvent> _events = Channel.CreateUnbounded<NodeMembershipEvent>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false }
    );

    private IReadOnlyList<NodeLivenessSnapshot> _snapshot = [];
    private int _snapshotReads;
    private int _handledEvents;

    public NodeIdentity? Identity { get; private set; }

    /// <summary>The cluster owner tags are qualified with; settable so a test can model two clusters on one store.</summary>
    public string ClusterName { get; set; } = CoordinationOptions.DefaultClusterName;

    public CancellationToken LocalMembershipLostToken => CancellationToken.None;

    /// <summary>How many times the liveness snapshot was read, which a reconcile loop does once per pass.</summary>
    public int SnapshotReads => Volatile.Read(ref _snapshotReads);

    /// <summary>Waits until the liveness snapshot was read <paramref name="count"/> times in total.</summary>
    public Task WaitForSnapshotReadsAsync(int count, CancellationToken cancellationToken)
    {
        return Eventually.UntilAsync(() => SnapshotReads >= count, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Waits until watchers finished handling <paramref name="count"/> events in total. A watcher asks for the next
    /// event only once it handled the one before.
    /// </summary>
    public Task WaitForHandledEventsAsync(int count, CancellationToken cancellationToken)
    {
        return Eventually.UntilAsync(
            () => Volatile.Read(ref _handledEvents) >= count,
            cancellationToken: cancellationToken
        );
    }

    /// <summary>Sets the local identity used to stamp <c>Owner</c> when leasing a row.</summary>
    public NodeIdentity SetIdentity(string nodeId, long incarnation = 1)
    {
        var identity = new NodeIdentity(new NodeId(nodeId), new NodeIncarnation(incarnation));
        Identity = identity;
        return identity;
    }

    /// <summary>The owner tag a row leased under <paramref name="identity"/> carries in this membership's cluster.</summary>
    public string OwnerTag(NodeIdentity identity)
    {
        return NodeOwnerTag.Format(ClusterName, identity);
    }

    /// <summary>Replaces the authoritative liveness snapshot the reconcile loop reads.</summary>
    public void SetSnapshot(params NodeLivenessSnapshot[] snapshot)
    {
        lock (_gate)
        {
            _snapshot = snapshot;
        }
    }

    /// <summary>Builds a snapshot entry for <paramref name="identity"/> in the given <paramref name="state"/>.</summary>
    public static NodeLivenessSnapshot Snapshot(NodeIdentity identity, NodeLivenessState state)
    {
        return new(
            identity,
            state,
            Role: null,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal),
            LastHeartbeatAt: DateTimeOffset.UnixEpoch
        );
    }

    /// <summary>Pushes a <see cref="NodeLeft"/> event onto the watch stream (best-effort acceleration path).</summary>
    public void EmitNodeLeft(NodeIdentity identity)
    {
        _events.Writer.TryWrite(new NodeLeft(identity));
    }

    /// <summary>Pushes any membership event onto the watch stream.</summary>
    public void Emit(NodeMembershipEvent membershipEvent)
    {
        _events.Writer.TryWrite(membershipEvent);
    }

    public ValueTask<NodeIdentity> RegisterAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Identity ?? SetIdentity("local-node"));
    }

    /// <summary>Behaves as <see cref="RegisterAsync"/>: this double is always a member.</summary>
    public ValueTask<NodeIdentity> WaitForRegistrationAsync(CancellationToken cancellationToken = default)
    {
        return RegisterAsync(cancellationToken);
    }

    public ValueTask<bool> HeartbeatAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Identity is not null);
    }

    public ValueTask LeaveAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> IsAliveAsync(NodeIdentity identity, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var alive = _snapshot.Any(node => node.Identity == identity && node.State == NodeLivenessState.Alive);
            return ValueTask.FromResult(alive);
        }
    }

    public ValueTask<IReadOnlyList<NodeIdentity>> GetLiveNodesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            IReadOnlyList<NodeIdentity> live =
            [
                .. _snapshot.Where(node => node.State == NodeLivenessState.Alive).Select(node => node.Identity),
            ];
            return ValueTask.FromResult(live);
        }
    }

    public ValueTask<IReadOnlyList<NodeLivenessSnapshot>> GetLivenessSnapshotAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _snapshotReads);

        lock (_gate)
        {
            return ValueTask.FromResult(_snapshot);
        }
    }

    public async IAsyncEnumerable<NodeMembershipEvent> WatchAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        // ReadAllAsync throws OperationCanceledException on cancellation, which the bridge's watch loop treats
        // as the expected host-stop signal.
        await foreach (var membershipEvent in _events.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return membershipEvent;
            Interlocked.Increment(ref _handledEvents);
        }
    }
}
