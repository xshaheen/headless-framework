// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// Several hosts, each with its own <see cref="MembershipService"/> and duty election, over one shared in-memory store
/// whose snapshots carry what each host published in its last heartbeat. Every clock advances together, one heartbeat
/// at a time, so a test reads as a timeline.
/// </summary>
internal sealed class DutyElectionCluster : IDisposable
{
    private static readonly DateTimeOffset _Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly List<DutyElectionHost> _hosts = [];

    public DutyElectionCluster(CoordinationOptions? options = null)
    {
        Options = options ?? new CoordinationOptions();
        Store = new SharedMembershipStore(StoreClock, Options);
    }

    public CoordinationOptions Options { get; }

    public FakeTimeProvider StoreClock { get; } = new(_Start);

    public SharedMembershipStore Store { get; }

    public RecordingLoggerProvider Logs { get; } = new();

    public TimeSpan Elapsed => StoreClock.GetUtcNow() - _Start;

    public IReadOnlyList<DutyElectionHost> Hosts => _hosts;

    /// <summary>Starts a host on its own app clock and registers it with the shared store.</summary>
    /// <param name="nodeId">The host's node id.</param>
    /// <param name="heartbeatEnabled">Whether the host runs the membership heartbeat.</param>
    /// <param name="appClockOffset">How far this host's app wall clock is from the store's, to model clock skew.</param>
    /// <param name="cancellationToken">Cancels the registration.</param>
    public async Task<DutyElectionHost> AddHostAsync(
        string nodeId,
        bool heartbeatEnabled = true,
        TimeSpan appClockOffset = default,
        CancellationToken cancellationToken = default
    )
    {
        var appClock = new FakeTimeProvider(StoreClock.GetUtcNow() + appClockOffset);
        var registry = new ClusterDutyRegistry(appClock);
#pragma warning disable CA2000 // The cluster owns every host's membership service and disposes it in Dispose.
        var membership = new MembershipService(
            Store,
            new StaticNodeIdProvider(new NodeId(nodeId)),
            Options,
            new MembershipEventSource(NullLogger<MembershipEventSource>.Instance, appClock),
            appClock,
            new FakeTimeProvider(),
            hostApplicationLifetime: null,
            NullLogger<MembershipService>.Instance,
            registry
        );
#pragma warning restore CA2000

        var election = new MembershipClusterDutyElection(
            registry,
            membership,
            Options,
            appClock,
            heartbeatEnabled,
            Logs.CreateLogger<MembershipClusterDutyElection>()
        );

        var identity = await membership.RegisterAsync(cancellationToken);
        var host = new DutyElectionHost(nodeId, identity, appClock, registry, membership, election, heartbeatEnabled);
        _hosts.Add(host);

        return host;
    }

    public void Advance(TimeSpan by)
    {
        StoreClock.Advance(by);

        foreach (var host in _hosts)
        {
            host.AppClock.Advance(by);
        }
    }

    /// <summary>
    /// Runs the timeline for <paramref name="duration"/>: each heartbeat interval every beating host beats and reads
    /// the snapshot, and on each duty interval every loop asks its duty and records whose ran.
    /// </summary>
    public async Task<List<DutyRun>> RunAsync(
        IReadOnlyList<DutyLoop> loops,
        TimeSpan duration,
        CancellationToken cancellationToken
    )
    {
        List<DutyRun> runs = [];
        var end = Elapsed + duration;

        while (Elapsed < end)
        {
            Advance(Options.HeartbeatInterval);
            await BeatAllAsync(cancellationToken);

            foreach (var loop in loops)
            {
                if (Elapsed < loop.NextDueAt)
                {
                    continue;
                }

                loop.NextDueAt = Elapsed + loop.Interval;

                if (loop.Mode == DutyLoopMode.Hung || !loop.Duty.ShouldRun())
                {
                    continue;
                }

                runs.Add(new DutyRun(Elapsed, loop.Host));

                if (loop.Mode == DutyLoopMode.Healthy)
                {
                    loop.Duty.RecordProgress();
                }
            }
        }

        return runs;
    }

    public async Task BeatAllAsync(CancellationToken cancellationToken)
    {
        foreach (var host in _hosts)
        {
            await host.BeatAsync(cancellationToken);
        }
    }

    public void Dispose()
    {
        foreach (var host in _hosts)
        {
            host.Membership.Dispose();
        }
    }

    private sealed class StaticNodeIdProvider(NodeId nodeId) : INodeIdProvider
    {
        public ValueTask<NodeId> GetNodeIdAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return ValueTask.FromResult(nodeId);
        }
    }
}

internal sealed class DutyElectionHost(
    string name,
    NodeIdentity identity,
    FakeTimeProvider appClock,
    ClusterDutyRegistry registry,
    MembershipService membership,
    MembershipClusterDutyElection election,
    bool heartbeatEnabled
)
{
    public string Name => name;

    public NodeIdentity Identity => identity;

    public FakeTimeProvider AppClock => appClock;

    public ClusterDutyRegistry Registry => registry;

    public MembershipService Membership => membership;

    public MembershipClusterDutyElection Election => election;

    /// <summary>When false the host neither beats nor reads, as a host whose process stopped.</summary>
    public bool Running { get; set; } = true;

    public async Task BeatAsync(CancellationToken cancellationToken)
    {
        if (!Running)
        {
            return;
        }

        if (heartbeatEnabled)
        {
            await membership.HeartbeatAsync(cancellationToken);
        }

        await membership.GetLivenessSnapshotAsync(cancellationToken);
    }

    public override string ToString()
    {
        return name;
    }
}

internal enum DutyLoopMode
{
    /// <summary>Asks the duty each interval and records progress after each run.</summary>
    Healthy,

    /// <summary>Asks the duty and runs it, but every run throws, so it never records progress.</summary>
    Failing,

    /// <summary>Stuck inside a run: never asks the duty again, while the host keeps beating.</summary>
    Hung,
}

internal sealed class DutyLoop(DutyElectionHost host, IClusterDuty duty, TimeSpan interval)
{
    public DutyElectionHost Host => host;

    public IClusterDuty Duty => duty;

    public TimeSpan Interval => interval;

    public DutyLoopMode Mode { get; set; } = DutyLoopMode.Healthy;

    public TimeSpan NextDueAt { get; set; }
}

internal sealed record DutyRun(TimeSpan At, DutyElectionHost Host);

/// <summary>
/// A membership store shared by every host of a <see cref="DutyElectionCluster"/>: it stamps beats on the store clock,
/// keeps each host's published duty ages at the millisecond precision the real stores keep, and classifies liveness
/// from the beat's age as the real stores do.
/// </summary>
internal sealed class SharedMembershipStore(FakeTimeProvider storeClock, CoordinationOptions options) : IMembershipStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<NodeId, long> _incarnations = [];
    private readonly Dictionary<NodeIdentity, Row> _rows = [];

    public ValueTask<NodeIncarnation> AllocateIncarnationAsync(
        NodeId nodeId,
        CancellationToken cancellationToken = default
    )
    {
        lock (_gate)
        {
            var next = _incarnations.GetValueOrDefault(nodeId) + 1;
            _incarnations[nodeId] = next;

            return ValueTask.FromResult(new NodeIncarnation(next));
        }
    }

    public ValueTask<bool> UpsertDescriptorAsync(
        NodeDescriptor descriptor,
        CancellationToken cancellationToken = default
    )
    {
        lock (_gate)
        {
            _rows[descriptor.Identity] = new Row(
                storeClock.GetUtcNow(),
                new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
            );

            return ValueTask.FromResult(true);
        }
    }

    public ValueTask<bool> HeartbeatAsync(MembershipHeartbeatRequest heartbeat, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_rows.ContainsKey(heartbeat.Identity))
            {
                return ValueTask.FromResult(false);
            }

            var ages = MembershipDutyAgesFormat.Parse(MembershipDutyAgesFormat.Serialize(heartbeat.DutyAges));
            _rows[heartbeat.Identity] = new Row(storeClock.GetUtcNow(), ages);

            return ValueTask.FromResult(true);
        }
    }

    public ValueTask LeaveAsync(NodeIdentity identity, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _rows.Remove(identity);

            return ValueTask.CompletedTask;
        }
    }

    public ValueTask<IReadOnlyList<NodeLivenessSnapshot>> ReadLivenessAsync(
        CancellationToken cancellationToken = default
    )
    {
        lock (_gate)
        {
            IReadOnlyList<NodeLivenessSnapshot> snapshot =
            [
                .. _rows
                    .OrderBy(static pair => pair.Key.ToString(), StringComparer.Ordinal)
                    .Select(pair => new NodeLivenessSnapshot(
                        pair.Key,
                        _Classify(pair.Value.LastBeat),
                        Role: null,
                        new Dictionary<string, string>(StringComparer.Ordinal),
                        pair.Value.LastBeat
                    )
                    {
                        DutyAges = pair.Value.DutyAges,
                    }),
            ];

            return ValueTask.FromResult(snapshot);
        }
    }

    public ValueTask<NodeLivenessState?> ReadNodeLivenessAsync(
        NodeIdentity identity,
        CancellationToken cancellationToken = default
    )
    {
        lock (_gate)
        {
            return ValueTask.FromResult<NodeLivenessState?>(
                _rows.TryGetValue(identity, out var row) ? _Classify(row.LastBeat) : null
            );
        }
    }

    public ValueTask<IReadOnlyList<NodeIdentity>> ReadLiveNodesAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<NodeIdentity> live =
            [
                .. _rows
                    .Where(pair => _Classify(pair.Value.LastBeat) == NodeLivenessState.Alive)
                    .Select(static pair => pair.Key),
            ];

            return ValueTask.FromResult(live);
        }
    }

    private NodeLivenessState _Classify(DateTimeOffset lastBeat)
    {
        var age = storeClock.GetUtcNow() - lastBeat;

        return age > options.DeadThreshold ? NodeLivenessState.Dead
            : age > options.SuspicionThreshold ? NodeLivenessState.Suspected
            : NodeLivenessState.Alive;
    }

    private sealed record Row(DateTimeOffset LastBeat, IReadOnlyDictionary<string, TimeSpan> DutyAges);
}
