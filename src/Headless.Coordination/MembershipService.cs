// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Headless.Coordination;

/// <summary>
/// The process's coordination membership: registers the node, renews it on each accepted beat, and fences it once the
/// renewal deadline passes without one.
/// </summary>
/// <param name="timeProvider">
/// The registered app clock: stamps the liveness reads the dead-owner bridges reuse, whose age they judge on the same
/// clock as their own reconcile cadence.
/// </param>
/// <param name="realTimeProvider">
/// Real elapsed time (<see cref="CoordinationRealTimeClock"/>): the fence anchors, the budget left on them, and the
/// fence timer, because the store judges this node dead on its own clock however a test moves the app clock.
/// </param>
/// <param name="dutyRegistry">The duties whose ages each heartbeat publishes; none when absent.</param>
internal sealed class MembershipService(
    IMembershipStore store,
    INodeIdProvider nodeIdProvider,
    CoordinationOptions options,
    MembershipEventSource eventSource,
    TimeProvider timeProvider,
    TimeProvider realTimeProvider,
    IHostApplicationLifetime? hostApplicationLifetime,
    ILogger<MembershipService> logger,
    ClusterDutyRegistry? dutyRegistry = null
) : INodeMembership, IDisposable
{
    // The shared registration runs on the service's lifetime, not on the token of whichever caller started it: one
    // caller giving up must not cancel the attempt every other caller is awaiting, nor abandon a store write that
    // already landed before the lease is published.
    private readonly CancellationTokenSource _registrationLifetime = new();

    // Ends the waits before a registration's first store call once the host begins to stop. _registrationStopped is the
    // state it signals, guarded by _lossGate so that a stop and a registration's publish have one order.
    private readonly CancellationTokenSource _registrationStop = new();
    private bool _registrationStopped;
    private readonly TaskCompletionSource _firstRegistration = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();

    // Leaf lock: held only to drop a lease and record why, or to publish a new one, never while taking another.
    private readonly Lock _lossGate = new();

    // The loss signal of the incarnation held now, or of the last one lost. A loss spends it, and the next registration
    // replaces it, so work holding a lost incarnation's token stays cancelled after the node rejoins.
    private volatile CancellationTokenSource _membershipLostSource = new();
    private bool _lostSourceSpent;

    // Completes once the callbacks of the last loss have run. Guarded by _lossGate.
    private Task _lossSignalled = Task.CompletedTask;

    // Completed while a lease is held and replaced whenever one is dropped. Guarded by _lossGate.
    private TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The anchor of the incarnation that fenced itself last, while a new one must still wait out its DeadThreshold.
    private long? _fencedAnchor;

    // The highest incarnation this process allocated, so a rejoin tells its own registrations from another process's.
    private NodeIdentity? _lastAllocated;
    private readonly Lock _timerGate = new();
    private Task<NodeIdentity>? _registration;
    private ITimer? _fenceTimer;
    private bool _disposed;
    private volatile bool _fenceEnabled;

    // Set by a loss that this process never recovers from; a loss under MembershipLostBehavior.Rejoin leaves it unset.
    private int _membershipLost;

    // The identity and its fence anchor change together, so they live in one immutable lease behind a volatile
    // reference: a reader never sees an identity paired with another incarnation's anchor, and every transition
    // (renew, fail-stop, leave) is a compare-and-swap against the exact lease it observed.
    private volatile MembershipLease? _lease;

    // The latest snapshot any caller read (the heartbeat reads one every beat), kept so the dead-owner bridges can
    // reconcile from it instead of each repeating the same store read.
    private volatile LivenessRead? _lastLivenessRead;

    // The latest accepted heartbeat on the registered app clock, paired with the incarnation it refreshed, so the duty
    // election can advance this host's own beat stamp even when a non-heartbeat reader refreshes _lastLivenessRead.
    private volatile AcceptedBeat? _lastAcceptedBeat;

    public string ClusterName => options.ClusterName;

    public NodeIdentity? Identity => _lease is { } lease && !_IsPastFence(lease) ? lease.Identity : null;

    public CancellationToken LocalMembershipLostToken => _membershipLostSource.Token;

    /// <summary>Whether this process ever held a registration, even one it has lost since.</summary>
    internal bool HasRegistered => _firstRegistration.Task.IsCompleted;

    private bool CanRejoin => options.MembershipLostBehavior == MembershipLostBehavior.Rejoin;

    /// <summary>
    /// The fence window measured from an anchor: the node stops acting as a member this long after its registration
    /// write or its last accepted beat started, which is <see cref="CoordinationOptions.SelfFenceMargin"/> before any
    /// peer can classify it dead.
    /// </summary>
    internal TimeSpan FenceBudget => options.DeadThreshold - SelfFenceMargin.Resolve(options);

    /// <summary>
    /// Runs inside <see cref="RegisterAsync"/> between its lost-membership check and its lease read. That gap is the
    /// only place a loss can land and still let a new registration start: a loss needs a held lease, and a
    /// registration starts only once the lease is gone. A test sets it to make that race happen on every run.
    /// </summary>
    internal Action? RegisterLossCheckedHookForTest { get; set; }

    public async ValueTask<NodeIdentity> RegisterAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            MembershipLease? expired = null;
            Task<NodeIdentity>? registration = null;

            lock (_gate)
            {
                // Without Rejoin, a process whose membership was lost must restart: its workers were told to stop for good,
                // and registering again would hand them an identity while LocalMembershipLostToken stays cancelled.
                if (Volatile.Read(ref _membershipLost) != 0)
                {
                    throw _MembershipLostException();
                }

                RegisterLossCheckedHookForTest?.Invoke();

                if (_lease is { } current && _IsPastFence(current))
                {
                    expired = current;
                }
                else
                {
                    // Single flight: the Jobs startup gate and the heartbeat service can both ask to register, and two
                    // concurrent allocations would leave this process holding an incarnation the store already superseded.
                    // A failed attempt, or a lease given up by LeaveAsync, lets the next caller register afresh.
                    if (
                        _registration is null or { IsFaulted: true } or { IsCanceled: true }
                        || (_registration.IsCompletedSuccessfully && _lease is null)
                    )
                    {
                        _registration = _RegisterCoreAsync(_registrationLifetime.Token);
                    }

                    registration = _registration;
                }
            }

            if (expired is not null)
            {
                await _FailStopLeaseAsync(expired).ConfigureAwait(false);

                continue;
            }

            return await registration!.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask<NodeIdentity> WaitForRegistrationAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            MembershipLease? expired = null;
            Task? held = null;
            lock (_lossGate)
            {
                if (_lease is { } lease)
                {
                    if (!_IsPastFence(lease))
                    {
                        return lease.Identity;
                    }

                    expired = lease;
                }
                else
                {
                    held = _membershipLost != 0 ? throw _MembershipLostException() : _held.Task;
                }
            }

            if (expired is not null)
            {
                await _FailStopLeaseAsync(expired).ConfigureAwait(false);

                continue;
            }

            await held!.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Registers a new incarnation after a loss, or returns <see langword="null"/> while another process holds this
    /// node id. Two processes configured with one node id would otherwise supersede each other forever.
    /// </summary>
    internal async ValueTask<NodeIdentity?> TryRejoinAsync(CancellationToken cancellationToken)
    {
        // Waited out before the check, so the check is as fresh as it can be when the registration supersedes.
        await _WaitOutFencedIncarnationAsync(cancellationToken).ConfigureAwait(false);

        NodeIdentity? lastAllocated;
        lock (_lossGate)
        {
            lastAllocated = _lastAllocated;
        }

        if (lastAllocated is { } own)
        {
            var snapshot = await store.ReadLivenessAsync(cancellationToken).ConfigureAwait(false);

            foreach (var node in snapshot)
            {
                if (
                    node.State != NodeLivenessState.Dead
                    && node.Identity.NodeId == own.NodeId
                    && node.Identity.Incarnation > own.Incarnation
                )
                {
                    return null;
                }
            }
        }

        return await RegisterAsync(cancellationToken).ConfigureAwait(false);
    }

    // A new incarnation supersedes the old one at once, and peers then reclaim its work. The fence stopped this node
    // SelfFenceMargin early so that cancelled work can finish stopping before that, so registering any sooner than
    // DeadThreshold would take the margin back.
    private async Task _WaitOutFencedIncarnationAsync(CancellationToken cancellationToken)
    {
        long? fencedAnchor;
        lock (_lossGate)
        {
            fencedAnchor = _fencedAnchor;
        }

        if (fencedAnchor is not { } anchor)
        {
            return;
        }

        var remaining = options.DeadThreshold - realTimeProvider.GetElapsedTime(anchor);

        if (remaining > TimeSpan.Zero)
        {
            await realTimeProvider.Delay(remaining, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<NodeIdentity> _RegisterCoreAsync(CancellationToken cancellationToken)
    {
        Task lossSignalled;
        lock (_lossGate)
        {
            lossSignalled = _lossSignalled;
        }

        using (
            var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _registrationStop.Token)
        )
        {
            // The lost incarnation's work is told to stop before a new incarnation exists. A callback that threw is
            // already logged where the loss was signalled.
            await lossSignalled.WaitAsync(waitCts.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await _WaitOutFencedIncarnationAsync(waitCts.Token).ConfigureAwait(false);
            waitCts.Token.ThrowIfCancellationRequested();
        }

        var nodeId = await nodeIdProvider.GetNodeIdAsync(cancellationToken).ConfigureAwait(false);
        var incarnation = await store.AllocateIncarnationAsync(nodeId, cancellationToken).ConfigureAwait(false);
        var identity = new NodeIdentity(nodeId, incarnation);

        lock (_lossGate)
        {
            _lastAllocated = identity;
        }

        var descriptor = new NodeDescriptor
        {
            Identity = identity,
            HostName = Environment.MachineName,
            Endpoints = options.Endpoints,
            Role = options.Role,
            Metadata = options.Metadata,
        };

        // Anchor before the write: the store stamps the initial LastBeat mid-call, so measuring from here keeps the
        // local fence no later than any peer's view of that LastBeat.
        var anchor = realTimeProvider.GetTimestamp();

        // UpsertDescriptorAsync durably establishes both the cold descriptor and the initial guarded liveness row, so
        // registration writes once. The heartbeat loop owns every subsequent beat.
        if (!await store.UpsertDescriptorAsync(descriptor, cancellationToken).ConfigureAwait(false))
        {
            throw new MembershipRegistrationRejectedException(identity);
        }

        var outcome = _TryPublishLease(identity, anchor, out var lease);
        if (outcome != PublishOutcome.Published || lease is null)
        {
            // The store calls above are not cancelled by a stop or a racing loss: one that already landed would
            // leave an incarnation alive in the store that nothing beats or removes.
            await _LeaveStoppedRegistrationAsync(identity, cancellationToken).ConfigureAwait(false);

            throw outcome == PublishOutcome.MembershipLost
                ? _MembershipLostException()
                : new OperationCanceledException("The host is stopping, so the node does not register.");
        }

        _ArmFence(lease);

        return identity;
    }

    // Makes a registration the store accepted visible, or reports why it was rejected so the caller can leave it.
    private PublishOutcome _TryPublishLease(NodeIdentity identity, long anchor, out MembershipLease? lease)
    {
        lock (_lossGate)
        {
            if (_registrationStopped)
            {
                lease = null;
                return PublishOutcome.RegistrationStopped;
            }

            // RegisterAsync can start this registration after a fail-stop dropped the previous lease but before the
            // loss was visible to it. Publishing then would hand out an identity after LocalMembershipLostToken fired.
            if (_membershipLost != 0)
            {
                lease = null;
                return PublishOutcome.MembershipLost;
            }

            if (_lostSourceSpent)
            {
                // The spent source is not disposed: its CancelAsync can still be running callbacks.
                _membershipLostSource = new CancellationTokenSource();
                _lostSourceSpent = false;
            }

            _fencedAnchor = null;
            lease = new MembershipLease(identity, anchor, _membershipLostSource);
            _lease = lease;
            _held.TrySetResult();

            // Inside the lock, so no loss of this lease is ever seen before HasRegistered is true.
            _firstRegistration.TrySetResult();

            return PublishOutcome.Published;
        }
    }

    private async Task _LeaveStoppedRegistrationAsync(NodeIdentity identity, CancellationToken cancellationToken)
    {
        try
        {
            await store.LeaveAsync(identity, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Peers see the incarnation as alive until DeadThreshold; it holds no work.
            logger.LeaveOnShutdownFailed(ex);
        }
    }

    public async ValueTask<bool> HeartbeatAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_lease is not { } lease)
        {
            return false;
        }

        if (_IsPastFence(lease))
        {
            await _FailStopLeaseAsync(lease).ConfigureAwait(false);

            return false;
        }

        // Capture BEFORE issuing the beat: the store stamps LastBeat mid-call and peers classify Dead from
        // LastBeat + DeadThreshold, so anchoring the next fence to the call's return would grant this node overhang
        // equal to the beat's completion latency.
        var started = realTimeProvider.GetTimestamp();
        var request = dutyRegistry is null
            ? new MembershipHeartbeatRequest { Identity = lease.Identity }
            : new MembershipHeartbeatRequest { Identity = lease.Identity, DutyAges = dutyRegistry.GetAges() };

        var accepted = await store.HeartbeatAsync(request, cancellationToken).ConfigureAwait(false);

        if (!accepted)
        {
            // The store already treats this incarnation as gone, so a rejoin has no DeadThreshold to wait out.
            if (_TryLoseLease(lease, fencedAnchor: null, out var signalled))
            {
                await _CompleteLossAsync(lease, signalled).ConfigureAwait(false);
            }

            return false;
        }

        // Crossing the deadline is terminal even when a slow beat lands afterwards: Identity already read null to
        // stamp sites, and a node that flapped back would be stamping again after it told callers it stopped.
        if (_IsPastFence(lease))
        {
            await _FailStopLeaseAsync(lease).ConfigureAwait(false);

            return false;
        }

        // Renew only the lease this beat started from; a fail-stop, leave, or loss that landed while the beat was in
        // flight must not be undone by its late success.
        var renewed = lease with { AnchorTimestamp = started };

        if (!_TryReplaceLease(lease, renewed))
        {
            return false;
        }

        // Capture AFTER the beat returned: elapsed time from here never overestimates how long ago the store stamped
        // this host's LastBeat, so peer progress ages anchored to it never trigger a premature takeover.
        _lastAcceptedBeat = new AcceptedBeat(renewed.Identity, timeProvider.GetTimestamp());

        _ArmFence(renewed);

        return true;
    }

    public async ValueTask LeaveAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Leave on the held lease, not Identity: a node past its fence deadline whose timer has not fired yet reads a
        // null Identity, but still owes peers the explicit departure so they react to NodeLeft instead of waiting out
        // DeadThreshold. The store's leave is a guarded no-op for an incarnation it already superseded.
        if (_lease is not { } lease)
        {
            return;
        }

        await store.LeaveAsync(lease.Identity, cancellationToken).ConfigureAwait(false);

        // A concurrent heartbeat for the same incarnation may have replaced _lease with a renewed record while
        // store.LeaveAsync was in flight. Drop by identity so the departed incarnation is never kept locally.
        lock (_lossGate)
        {
            while (_lease is { } current && current.Identity == lease.Identity)
            {
                if (_TryDropLease(current))
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Turns the self-fence on. The heartbeat service calls this: without a beat source a host would only ever reach
    /// the deadline, so a host built with <c>DisableMembershipHeartbeat()</c> never fences itself.
    /// </summary>
    internal void EnableSelfFence()
    {
        _fenceEnabled = true;

        if (_lease is { } lease)
        {
            _ArmFence(lease);
        }
    }

    /// <summary>
    /// Ends registering for good, as the host begins to stop. A registration already writing to the store finishes, and
    /// then leaves instead of making the node a member.
    /// </summary>
    internal void StopRegistering()
    {
        lock (_lossGate)
        {
            _registrationStopped = true;
        }

        try
        {
            _registrationStop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Disposed before the stop reached it: the registration lifetime is cancelled too.
        }
    }

    /// <summary>
    /// Waits, whatever the outcome, for a registration that <see cref="StopRegistering"/> caught in flight to leave the
    /// store.
    /// </summary>
    internal async Task WaitForStoppedRegistrationAsync(CancellationToken cancellationToken)
    {
        Task? registration;
        lock (_gate)
        {
            registration = _registration;
        }

        if (registration is not null)
        {
            await ((Task)registration)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// Completes when this process has registered for the first time, through any caller, even when it has lost that
    /// membership since: the heartbeat loop owns the rejoin, so it must not wait for the next registration.
    /// </summary>
    internal Task WaitForFirstRegistrationAsync(CancellationToken cancellationToken)
    {
        return _firstRegistration.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Gets the held identity and the fence budget left on it, even past the deadline (where <see cref="Identity"/>
    /// already reads null), so the heartbeat loop can time its beats and fail-stop an expired lease.
    /// </summary>
    internal bool TryGetFence(out NodeIdentity identity, out TimeSpan remaining)
    {
        return TryGetFence(out identity, out _, out remaining);
    }

    internal bool TryGetFence(out NodeIdentity identity, out long anchorTimestamp, out TimeSpan remaining)
    {
        if (_lease is not { } lease)
        {
            identity = default;
            anchorTimestamp = 0;
            remaining = TimeSpan.Zero;

            return false;
        }

        identity = lease.Identity;
        anchorTimestamp = lease.AnchorTimestamp;
        remaining = _FenceRemaining(lease);

        return true;
    }

    internal async ValueTask FailStopAsync(NodeIdentity identity, long? expectedAnchor = null)
    {
        if (
            _lease is not { } lease
            || lease.Identity != identity
            || (expectedAnchor is { } anchor && lease.AnchorTimestamp != anchor)
            || !_IsPastFence(lease)
        )
        {
            return;
        }

        await _FailStopLeaseAsync(lease).ConfigureAwait(false);
    }

    // Fails the exact lease the caller judged expired. A renewal keeps the same identity under a new anchor, so
    // matching by identity alone would let a deadline seen on the old lease fence the renewed one.
    private async ValueTask _FailStopLeaseAsync(MembershipLease lease)
    {
        if (_TryLoseLease(lease, lease.AnchorTimestamp, out var signalled))
        {
            await _CompleteLossAsync(lease, signalled).ConfigureAwait(false);
        }
    }

    public async ValueTask<bool> IsAliveAsync(NodeIdentity identity, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Targeted single-node read instead of a full cluster snapshot + filter: a node is alive only when its
        // current-generation liveness classifies as Alive. Absent (null) and any non-Alive state map to false,
        // exactly matching the prior snapshot-based predicate.
        var state = await store.ReadNodeLivenessAsync(identity, cancellationToken).ConfigureAwait(false);

        return state is NodeLivenessState.Alive;
    }

    public async ValueTask<IReadOnlyList<NodeIdentity>> GetLiveNodesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Targeted live-node read: the store serves Alive-only current-generation identities directly (Redis
        // from the :live sorted set, relational from a filtered query) instead of materializing the full
        // snapshot and filtering it here.
        return await store.ReadLiveNodesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<NodeLivenessSnapshot>> GetLivenessSnapshotAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Stamp before the read, so the recorded age never understates how old the data can be.
        var readStartedAt = timeProvider.GetTimestamp();

        // The store SPI returns snapshots already sorted by identity; no service-side re-sort is needed.
        var snapshot = await store.ReadLivenessAsync(cancellationToken).ConfigureAwait(false);

        _RecordLivenessRead(new LivenessRead(snapshot, readStartedAt));

        return snapshot;
    }

    /// <summary>
    /// Returns the latest liveness snapshot read through this service when that read started after
    /// <paramref name="startedAfter"/> and no longer ago than <paramref name="maxAge"/> and one
    /// <see cref="CoordinationOptions.HeartbeatInterval"/>, whichever is shorter.
    /// </summary>
    /// <remarks>
    /// A healthy heartbeat refreshes it every beat, so a caller polling slower than the beat reads no store at all.
    /// A stalled or failing heartbeat lets it age out, and the caller then reads the store itself. Requiring a read
    /// newer than <paramref name="startedAfter"/> (the caller's previous decision) means a caller never decides twice
    /// from the same read: on a clock that does not move, the age check alone would let one read be reused forever.
    /// </remarks>
    /// <param name="maxAge">The caller's own bound on the read's age.</param>
    /// <param name="startedAfter">A registered-clock timestamp the read must have started strictly after.</param>
    /// <param name="snapshot">The reusable snapshot.</param>
    /// <param name="startedAt">When the returned read started, for the caller's next <paramref name="startedAfter"/>.</param>
    internal bool TryGetRecentLivenessSnapshot(
        TimeSpan maxAge,
        long startedAfter,
        [NotNullWhen(true)] out IReadOnlyList<NodeLivenessSnapshot>? snapshot,
        out long startedAt
    )
    {
        var limit = maxAge < options.HeartbeatInterval ? maxAge : options.HeartbeatInterval;

        if (
            _lastLivenessRead is { } read
            && read.StartedAt > startedAfter
            && timeProvider.GetElapsedTime(read.StartedAt) <= limit
        )
        {
            snapshot = read.Snapshot;
            startedAt = read.StartedAt;

            return true;
        }

        snapshot = null;
        startedAt = 0;

        return false;
    }

    /// <summary>
    /// Returns the latest liveness snapshot read through this service, however old, with the registered-clock timestamp
    /// taken just before that read started. The duty election judges the read's age against its own bound.
    /// </summary>
    internal bool TryGetLatestLivenessRead(
        [NotNullWhen(true)] out IReadOnlyList<NodeLivenessSnapshot>? snapshot,
        out long startedAt
    )
    {
        if (_lastLivenessRead is { } read)
        {
            snapshot = read.Snapshot;
            startedAt = read.StartedAt;

            return true;
        }

        snapshot = null;
        startedAt = 0;

        return false;
    }

    /// <summary>
    /// Returns the registered-clock timestamp recorded right after <paramref name="identity"/>'s latest accepted
    /// heartbeat completed.
    /// </summary>
    internal bool TryGetLastAcceptedBeat(NodeIdentity identity, out long completedAt)
    {
        if (_lastAcceptedBeat is { } beat && beat.Identity == identity)
        {
            completedAt = beat.CompletedAt;

            return true;
        }

        completedAt = 0;

        return false;
    }

    private void _RecordLivenessRead(LivenessRead read)
    {
        // Concurrent readers can finish out of order; keep the read that started last so an older one finishing late
        // never replaces newer data.
        var current = _lastLivenessRead;

        while (current is null || read.StartedAt >= current.StartedAt)
        {
            var observed = Interlocked.CompareExchange(ref _lastLivenessRead, read, current);

            if (ReferenceEquals(observed, current))
            {
                return;
            }

            current = observed;
        }
    }

    public IAsyncEnumerable<NodeMembershipEvent> WatchAsync(CancellationToken cancellationToken = default)
    {
        return eventSource.WatchAsync(cancellationToken);
    }

    private TimeSpan _FenceRemaining(MembershipLease lease)
    {
        return FenceBudget - realTimeProvider.GetElapsedTime(lease.AnchorTimestamp);
    }

    private bool _IsPastFence(MembershipLease lease)
    {
        return _fenceEnabled && _FenceRemaining(lease) <= TimeSpan.Zero;
    }

    // Drops the lease and records the loss in one step that a registration's publish cannot fall between, so a
    // register-if-null racing the fence (the heartbeat service's, on a host without the Jobs startup gate) never slips a
    // fresh incarnation in under the lost one's token. Only one caller wins the exchange for a lease, so each
    // incarnation's loss is signalled once. The task completes once the token's callbacks have run.
    private bool _TryLoseLease(MembershipLease lease, long? fencedAnchor, out Task signalled)
    {
        signalled = Task.CompletedTask;

        lock (_lossGate)
        {
            if (!_TryDropLease(lease))
            {
                return false;
            }

            _lostSourceSpent = true;

            if (CanRejoin)
            {
                _fencedAnchor = fencedAnchor;
            }
            else
            {
                Volatile.Write(ref _membershipLost, 1);
            }

            try
            {
                // The token reads cancelled when this returns, and its callbacks run on the thread pool, not under this
                // lock. No later registration can therefore publish while the lost incarnation's token is still live.
                signalled = lease.LostSource.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // Dispose() can race this path during shutdown; no token observers remain then.
            }

            _lossSignalled = signalled;

            return true;
        }
    }

    // Requires _lossGate, so WaitForRegistrationAsync never sees a dropped lease beside a completed wait.
    private bool _TryDropLease(MembershipLease lease)
    {
        if (!_TryReplaceLease(lease, replacement: null))
        {
            return false;
        }

        _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

        return true;
    }

    private static InvalidOperationException _MembershipLostException()
    {
        return new InvalidOperationException(
            "Local coordination membership was lost; restart the process to register a new incarnation."
        );
    }

    private bool _TryReplaceLease(MembershipLease expected, MembershipLease? replacement)
    {
        return ReferenceEquals(Interlocked.CompareExchange(ref _lease, replacement, expected), expected);
    }

    private void _ArmFence(MembershipLease lease)
    {
        if (!_fenceEnabled)
        {
            return;
        }

        var due = _FenceRemaining(lease).Max(TimeSpan.Zero);

        lock (_timerGate)
        {
            // A beat or registration still in flight when the host disposes this service must not bring back a
            // timer that would fail-stop, publish, and stop the application after shutdown.
            if (_disposed)
            {
                return;
            }

            _fenceTimer ??= realTimeProvider.CreateTimer(
                static state => ((MembershipService)state!)._OnFenceTimer(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan
            );

            _fenceTimer.Change(due, Timeout.InfiniteTimeSpan);
        }
    }

    private void _OnFenceTimer()
    {
        if (_lease is not { } lease)
        {
            return;
        }

        // A beat accepted after the timer was armed re-arms it, but a callback already queued can still run with the
        // old due time; only a lease that is actually past its deadline is failed.
        if (!_IsPastFence(lease))
        {
            _ArmFence(lease);

            return;
        }

        _ = _FailStopFromTimerAsync(lease);
    }

    private async Task _FailStopFromTimerAsync(MembershipLease lease)
    {
        try
        {
            await _FailStopLeaseAsync(lease).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A timer callback has no caller to propagate to; the loss itself already happened before any throw.
            logger.SelfFenceFailed(ex, lease.Identity);
        }
    }

    private async ValueTask _CompleteLossAsync(MembershipLease lease, Task signalled)
    {
        var identity = lease.Identity;

        try
        {
            await signalled.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // An observer's callback threw. The token is cancelled either way, and the loss must still be published and
            // acted on: letting this escape would end the heartbeat loop, which is what rejoins.
            logger.MembershipLostCallbackFailed(ex, identity);
        }

        eventSource.Publish(new LocalMembershipLost(identity));
        logger.LocalMembershipLost(identity);

        if (options.MembershipLostBehavior != MembershipLostBehavior.StopApplication)
        {
            return;
        }

        try
        {
            hostApplicationLifetime?.StopApplication();
        }
        catch (Exception ex)
        {
            logger.StopApplicationFailed(ex, identity);
        }
    }

    public void Dispose()
    {
        lock (_timerGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _fenceTimer?.Dispose();
            _fenceTimer = null;
        }

        StopRegistering();
        _registrationLifetime.Cancel();
        _registrationLifetime.Dispose();
        _registrationStop.Dispose();
        _membershipLostSource.Dispose();
    }

    private enum PublishOutcome
    {
        Published,
        RegistrationStopped,
        MembershipLost,
    }

    /// <summary>A held incarnation, its fence anchor, and the source its loss cancels.</summary>
    private sealed record MembershipLease(
        NodeIdentity Identity,
        long AnchorTimestamp,
        CancellationTokenSource LostSource
    );

    /// <summary>A liveness snapshot and the registered-clock timestamp taken just before its read started.</summary>
    private sealed record LivenessRead(IReadOnlyList<NodeLivenessSnapshot> Snapshot, long StartedAt);

    /// <summary>An accepted heartbeat incarnation and the registered-clock timestamp taken when it completed.</summary>
    private sealed record AcceptedBeat(NodeIdentity Identity, long CompletedAt);
}
