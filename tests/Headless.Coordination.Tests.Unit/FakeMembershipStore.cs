// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;

namespace Tests;

internal sealed class FakeMembershipStore : IMembershipStore
{
    private readonly Queue<IReadOnlyList<NodeLivenessSnapshot>> _snapshots = new();
    private readonly Lock _heartbeatLock = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> _heartbeatWaiters = [];
    private readonly TaskCompletionSource _leaveEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _readEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public NodeIncarnation NextIncarnation { get; set; } = new(1);

    public bool HeartbeatAccepted { get; set; } = true;

    public bool ThrowOnRegister { get; set; }

    public bool UpsertAccepted { get; set; } = true;

    public bool BlockOnAllocate { get; set; }

    public TaskCompletionSource AllocateRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The number of registration attempts that fail before allocation succeeds.</summary>
    public int FailingRegistrations { get; set; }

    public bool ThrowOnHeartbeat { get; set; }

    public bool BlockOnHeartbeat { get; set; }

    public TaskCompletionSource HeartbeatRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool ThrowOnRead { get; set; }

    public bool BlockOnRead { get; set; }

    public bool ReadInFlight { get; private set; }

    public bool LeaveObservedReadInFlight { get; private set; }

    public Task ReadEntered => _readEntered.Task;

    public TaskCompletionSource ReadRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool ThrowOnReadNodeLiveness { get; set; }

    public bool ThrowOnLeave { get; set; }

    public bool BlockOnLeave { get; set; }

    public TaskCompletionSource? LeaveRelease { get; set; }

    /// <summary>Completes when a leave reaches the store, so a test can act once the caller's leave budget is armed.</summary>
    public Task LeaveEntered => _leaveEntered.Task;

    public int AllocateIncarnationCalls { get; private set; }

    public int ReadLivenessCalls { get; private set; }

    public int ReadNodeLivenessCalls { get; private set; }

    public int ReadLiveNodesCalls { get; private set; }

    public Dictionary<NodeIdentity, NodeLivenessState?> NodeStates { get; } = [];

    public List<NodeDescriptor> Descriptors { get; } = [];

    public List<NodeIdentity> Heartbeats { get; } = [];

    public List<MembershipHeartbeatRequest> HeartbeatRequests { get; } = [];

    public List<NodeIdentity> Leaves { get; } = [];

    public async ValueTask<NodeIncarnation> AllocateIncarnationAsync(
        NodeId nodeId,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        AllocateIncarnationCalls++;

        if (ThrowOnRegister || FailingRegistrations-- > 0)
        {
            throw new InvalidOperationException("registration unavailable");
        }

        if (BlockOnAllocate)
        {
            await AllocateRelease.Task.ConfigureAwait(false);
        }

        return NextIncarnation;
    }

    public ValueTask<bool> UpsertDescriptorAsync(
        NodeDescriptor descriptor,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!UpsertAccepted)
        {
            return ValueTask.FromResult(false);
        }

        Descriptors.Add(descriptor);

        return ValueTask.FromResult(true);
    }

    public async ValueTask<bool> HeartbeatAsync(
        MembershipHeartbeatRequest heartbeat,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        _RecordHeartbeat(heartbeat);

        if (ThrowOnHeartbeat)
        {
            throw new InvalidOperationException("heartbeat unavailable");
        }

        if (BlockOnHeartbeat)
        {
            // Intentionally ignore cancellation so the heartbeat service's own deadline wrapper is exercised.
            await HeartbeatRelease.Task.ConfigureAwait(false);
        }

        return HeartbeatAccepted;
    }

    public async ValueTask LeaveAsync(NodeIdentity identity, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LeaveObservedReadInFlight = ReadInFlight;
        _leaveEntered.TrySetResult();

        if (ThrowOnLeave)
        {
            throw new InvalidOperationException("leave unavailable");
        }

        if (LeaveRelease is { } release)
        {
            await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (BlockOnLeave)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }

        Leaves.Add(identity);
    }

    public async ValueTask<IReadOnlyList<NodeLivenessSnapshot>> ReadLivenessAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReadLivenessCalls++;
        _readEntered.TrySetResult();

        if (ThrowOnRead)
        {
            throw new InvalidOperationException("store unavailable");
        }

        if (BlockOnRead)
        {
            ReadInFlight = true;
            try
            {
                await ReadRelease.Task.ConfigureAwait(false);
            }
            finally
            {
                ReadInFlight = false;
            }
        }

        // Mirror the real store SPI contract: snapshots are returned sorted by identity.
        IReadOnlyList<NodeLivenessSnapshot> snapshots =
            _snapshots.Count == 0
                ? []
                : _snapshots
                    .Dequeue()
                    .OrderBy(static snapshot => snapshot.Identity.ToString(), StringComparer.Ordinal)
                    .ToArray();

        return snapshots;
    }

    public ValueTask<NodeLivenessState?> ReadNodeLivenessAsync(
        NodeIdentity identity,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReadNodeLivenessCalls++;

        if (ThrowOnReadNodeLiveness)
        {
            throw new InvalidOperationException("store unavailable");
        }

        // Absent identities (never configured) resolve to null, matching the SPI's absent contract.
        return ValueTask.FromResult(NodeStates.GetValueOrDefault(identity));
    }

    public ValueTask<IReadOnlyList<NodeIdentity>> ReadLiveNodesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReadLiveNodesCalls++;

        if (ThrowOnRead)
        {
            throw new InvalidOperationException("store unavailable");
        }

        // Derive the Alive set from the next enqueued snapshot, ordered by identity — mirroring the real store
        // SPI, where ReadLiveNodesAsync equals filtering ReadLivenessAsync to Alive and ordering by identity.
        IReadOnlyList<NodeIdentity> live =
            _snapshots.Count == 0
                ? []
                : _snapshots
                    .Dequeue()
                    .Where(static snapshot => snapshot.State == NodeLivenessState.Alive)
                    .Select(static snapshot => snapshot.Identity)
                    .OrderBy(static identity => identity.ToString(), StringComparer.Ordinal)
                    .ToArray();

        return ValueTask.FromResult(live);
    }

    public void EnqueueSnapshot(params NodeLivenessSnapshot[] snapshots)
    {
        _snapshots.Enqueue(snapshots);
    }

    /// <summary>Completes once the store has recorded at least <paramref name="count"/> heartbeats.</summary>
    public Task WaitForHeartbeatsAsync(int count)
    {
        lock (_heartbeatLock)
        {
            if (Heartbeats.Count >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _heartbeatWaiters.Add((count, signal));

            return signal.Task;
        }
    }

    private void _RecordHeartbeat(MembershipHeartbeatRequest heartbeat)
    {
        lock (_heartbeatLock)
        {
            Heartbeats.Add(heartbeat.Identity);
            HeartbeatRequests.Add(heartbeat);

            for (var i = _heartbeatWaiters.Count - 1; i >= 0; i--)
            {
                if (Heartbeats.Count >= _heartbeatWaiters[i].Count)
                {
                    _heartbeatWaiters[i].Signal.TrySetResult();
                    _heartbeatWaiters.RemoveAt(i);
                }
            }
        }
    }
}
