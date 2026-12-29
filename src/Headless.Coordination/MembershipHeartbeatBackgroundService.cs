// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Threading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Headless.Coordination;

/// <summary>
/// Registers this node, heartbeats it, publishes membership events, and on shutdown leaves once every
/// <see cref="INodeDrainParticipant"/> has drained.
/// </summary>
/// <remarks>
/// The beat loop starts in <see cref="StartingAsync"/>, before any hosted service's <c>StartAsync</c>, and waits there
/// for whichever caller registers first (the Jobs startup gate, or this service's own register-if-null in
/// <c>ExecuteAsync</c>). The self-fence is anchored at that registration, so a slow <c>StartingAsync</c> in a later
/// service cannot outlast <see cref="CoordinationOptions.DeadThreshold"/> while nothing beats.
/// <para>
/// On stop the node leaves in <see cref="StoppedAsync"/>, which the host calls only after every hosted service's
/// <c>StopAsync</c> has returned, so the drain wait never depends on registration order or on
/// <c>HostOptions.ServicesStopConcurrently</c>. A participant usually completes inside its own service's stop, and a
/// sequential stop that waited in this service's <c>StopAsync</c> would block a service registered before it from
/// ever starting its drain.
/// </para>
/// </remarks>
/// <param name="realTimeProvider">
/// Real elapsed time (<see cref="CoordinationRealTimeClock"/>), the clock the membership fence runs on: paces beats,
/// bounds each beat by the fence budget left, and times the registration back-off and the bounded leave on stop. A host
/// whose registered app clock a test freezes or advances still beats, fences, registers, and stops on time.
/// </param>
/// <param name="drainParticipants">
/// Awaited on stop, while the loop still beats, before the node leaves.
/// </param>
internal sealed class MembershipHeartbeatBackgroundService(
    MembershipService membership,
    MembershipEventSource eventSource,
    CoordinationOptions options,
    TimeProvider realTimeProvider,
    IReadOnlyList<INodeDrainParticipant> drainParticipants,
    ILogger<MembershipHeartbeatBackgroundService> logger
) : BackgroundService, IHostedLifecycleService, IMembershipHeartbeat
{
    private static readonly TimeSpan _LeaveBudget = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _loopCts = new();

    // Cancelled as soon as a stop begins, before the drain, which the beat loop outlives: a node that lost its
    // membership has nothing left to drain under a new incarnation.
    private readonly CancellationTokenSource _rejoinCts = new();
    private readonly SemaphoreSlim _cycleSemaphore = new(1, 1);
    private readonly Lock _cycleGate = new();
    private TaskCompletionSource _nextCycleTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _completedCycles;
    private Dictionary<NodeIdentity, NodeLivenessState> _previous = [];
    private Task? _loop;
    private int _loopStarted;
    private int _lifecycleStop;
    private int _disposed;

    public long CompletedCycles => Volatile.Read(ref _completedCycles);

    public Task<long> WaitForNextCycleAsync(CancellationToken cancellationToken = default)
    {
        var target = Volatile.Read(ref _completedCycles) + 1;

        return WaitForCycleAsync(target, cancellationToken);
    }

    public async Task<long> WaitForCycleAsync(long targetCycle, CancellationToken cancellationToken = default)
    {
        Argument.IsPositive(targetCycle);
        cancellationToken.ThrowIfCancellationRequested();

        while (true)
        {
            Task waitTask;
            lock (_cycleGate)
            {
                if (_completedCycles >= targetCycle)
                {
                    return _completedCycles;
                }

                waitTask = _nextCycleTcs.Task;
            }

            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<long> TriggerAsync(CancellationToken cancellationToken = default)
    {
        await RunOnceAsync(cancellationToken).ConfigureAwait(false);

        return CompletedCycles;
    }

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        _StartLoop();

        return Task.CompletedTask;
    }

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        // The host calls StoppedAsync after every StopAsync, so the leave can wait for it.
        Volatile.Write(ref _lifecycleStop, 1);

        return _StopRejoiningAsync();
    }

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        return Volatile.Read(ref _lifecycleStop) == 0 ? Task.CompletedTask : _DrainAndLeaveAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A host that never calls the lifecycle hooks (or a test driving StartAsync alone) still gets the loop.
        _StartLoop();

        // Register-if-null for hosts without the Jobs startup gate. A membership already lost in this process is not
        // registered here: the beat loop rejoins under MembershipLostBehavior.Rejoin, and nothing does otherwise.
        if (membership.Identity is null && !membership.LocalMembershipLostToken.IsCancellationRequested)
        {
            if (!await _TryRegisterWithRetryAsync(stoppingToken).ConfigureAwait(false))
            {
                return;
            }
        }

        try
        {
            await _loop!.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host stop: StopAsync cancels the loop itself.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _lifecycleStop) != 0)
        {
            // Stops ExecuteAsync only. The beat loop runs on its own token and keeps the node a member while the
            // other services stop; StoppedAsync drains and leaves.
            await base.StopAsync(cancellationToken).ConfigureAwait(false);

            return;
        }

        // A host or test that calls StopAsync without the lifecycle hooks gets the whole stop here.
        await _DrainAndLeaveAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task _StopRejoiningAsync()
    {
        membership.StopRegistering();

        return Volatile.Read(ref _disposed) == 0 ? _rejoinCts.CancelAsync() : Task.CompletedTask;
    }

    private async Task _DrainAndLeaveAsync(CancellationToken cancellationToken)
    {
        await _StopRejoiningAsync().ConfigureAwait(false);

        // Keep beating while the participants drain: a node that leaves, or stops beating until it self-fences, is
        // dead to its peers, which then reclaim the rows its in-flight work is still settling.
        await _WaitForDrainParticipantsAsync(cancellationToken).ConfigureAwait(false);

        if (Volatile.Read(ref _disposed) == 0)
        {
            await _loopCts.CancelAsync().ConfigureAwait(false);
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        // Wait for any in-flight beat or liveness read to observe _loopCts cancellation and exit before leaving the
        // store and returning to DI disposal. Bounded by its own budget so a hung store read cannot block shutdown.
        if (_loop is { } loop)
        {
            using var loopTimeoutCts = new CancellationTokenSource(_LeaveBudget, realTimeProvider);

            try
            {
                await loop.WaitAsync(loopTimeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Bounded by _LeaveBudget; proceed to the graceful leave even if a store read ignored cancellation.
            }
        }

        // Best-effort graceful leave under its own bounded budget so a store outage can't hang host shutdown. It is
        // deliberately not linked to the host token: the drain wait may already have spent that token, and
        // LeaveAsync throws at once on a cancelled token, so the leave would never reach the store and peers would
        // wait out DeadThreshold before reclaiming.
        using var timeoutCts = new CancellationTokenSource(_LeaveBudget, realTimeProvider);

        try
        {
            await membership.WaitForStoppedRegistrationAsync(timeoutCts.Token).ConfigureAwait(false);
            await membership.LeaveAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            logger.LeaveOnShutdownTimedOut();
        }
        catch (Exception ex)
        {
            logger.LeaveOnShutdownFailed(ex);
        }
    }

    private async Task _WaitForDrainParticipantsAsync(CancellationToken cancellationToken)
    {
        if (drainParticipants.Count == 0)
        {
            return;
        }

        var waits = new Task[drainParticipants.Count];
        for (var i = 0; i < drainParticipants.Count; i++)
        {
            waits[i] = _WaitForDrainParticipantAsync(drainParticipants[i], cancellationToken);
        }

        try
        {
            // WaitAsync bounds the wait even for a participant that ignores the token.
            await Task.WhenAll(waits).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.DrainWaitCutShort();
        }
    }

    private async Task _WaitForDrainParticipantAsync(
        INodeDrainParticipant participant,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await participant.WaitUntilDrainedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller reports the cut-short wait once, for every participant.
            throw;
        }
        catch (Exception ex)
        {
            // One failing participant must not stop the others from holding the node, nor stop the leave.
            logger.DrainParticipantFailed(ex, participant.GetType().FullName ?? participant.GetType().Name);
        }
    }

    public override void Dispose()
    {
        // The container disposes this instance twice: once as the singleton and once through the IHostedService
        // factory that returns the same instance.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _loopCts.Cancel();
        _loopCts.Dispose();
        _rejoinCts.Cancel();
        _rejoinCts.Dispose();
        _cycleSemaphore.Dispose();
        base.Dispose();
    }

    private void _StartLoop()
    {
        if (Interlocked.Exchange(ref _loopStarted, 1) != 0)
        {
            return;
        }

        // Only a host that beats may fence itself; this service is that beat source.
        membership.EnableSelfFence();
        _loop = _RunLoopAsync(_loopCts.Token);
    }

    private async Task _RunLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            await membership.WaitForFirstRegistrationAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Kept across rejoins and reset only by an accepted beat, so a store that takes registrations but rejects beats
        // is retried ever more slowly.
        var backoff = new ReconnectBackoff(realTimeProvider);

        do
        {
            await _BeatUntilLostAsync(backoff, stoppingToken).ConfigureAwait(false);
        } while (
            !stoppingToken.IsCancellationRequested
            && options.MembershipLostBehavior == MembershipLostBehavior.Rejoin
            && await _RejoinAsync(backoff, isFirstRegistration: false).ConfigureAwait(false)
        );
    }

    /// <summary>
    /// Registers an incarnation, retrying until the store takes it. Returns <see langword="false"/> once the host
    /// stops.
    /// </summary>
    private async Task<bool> _RejoinAsync(ReconnectBackoff backoff, bool isFirstRegistration)
    {
        CancellationToken cancellationToken;

        try
        {
            cancellationToken = _rejoinCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        while (await backoff.WaitAsync(cancellationToken).ConfigureAwait(false))
        {
            if (isFirstRegistration && membership.HasRegistered)
            {
                // Another caller registered the node during the wait, and the beat loop owns every rejoin after that.
                return true;
            }

            try
            {
                if (await membership.TryRejoinAsync(cancellationToken).ConfigureAwait(false) is { } identity)
                {
                    if (!isFirstRegistration)
                    {
                        logger.MembershipRejoined(identity);
                    }

                    return true;
                }

                logger.MembershipRejoinBlocked(backoff.Delay);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                logger.MembershipRejoinFailed(ex, backoff.Delay);
            }
        }

        return false;
    }

    private async Task _BeatUntilLostAsync(ReconnectBackoff backoff, CancellationToken stoppingToken)
    {
        // Stop issuing heartbeats once this incarnation is lost as well as on host stop.
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            membership.LocalMembershipLostToken
        );
        var loopToken = loopCts.Token;

        while (!loopToken.IsCancellationRequested)
        {
            try
            {
                if (await _RunCycleAsync(loopToken).ConfigureAwait(false))
                {
                    backoff.Reset();
                }

                await realTimeProvider.Delay(_NextBeatDelay(), loopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    // A beat interval, but never past the fence deadline: after failed beats the next attempt lands while the
    // node can still renew, and at the deadline the next tick fail-stops a lease the timer has not reached yet.
    private TimeSpan _NextBeatDelay()
    {
        if (!membership.TryGetFence(out _, out var remaining) || remaining >= options.HeartbeatInterval)
        {
            return options.HeartbeatInterval;
        }

        return remaining.Max(TimeSpan.Zero);
    }

    private async Task<bool> _TryRegisterWithRetryAsync(CancellationToken cancellationToken)
    {
        const int maxAttempts = 5;
        var delay = TimeSpan.FromMilliseconds(200);

        for (var attempt = 1; ; attempt++)
        {
            if (_IsRejoinOwnedByBeatLoop())
            {
                return true;
            }

            try
            {
                await membership.RegisterAsync(cancellationToken).ConfigureAwait(false);

                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (MembershipRegistrationRejectedException)
            {
                // A duplicate NodeId is a configuration error, not a transient store failure: retrying would only
                // race the other process for the generation again.
                throw;
            }
            catch (Exception ex)
                when (membership.LocalMembershipLostToken.IsCancellationRequested && !_IsRejoinOwnedByBeatLoop())
            {
                // The service refuses to register again in this process after a loss, so every further attempt would
                // fail the same way. The loss already enacted MembershipLostBehavior (it stops the host under
                // StopApplication), so this ends the registration without faulting the service a second time.
                logger.MembershipRegistrationRefusedAfterLoss(ex);

                return false;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                logger.MembershipRegistrationRetry(ex, attempt, maxAttempts);
                await realTimeProvider.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 5000));
            }
            catch (Exception ex) when (options.MembershipLostBehavior == MembershipLostBehavior.StopMembershipOnly)
            {
                logger.MembershipRegistrationFailed(ex, maxAttempts);

                return false;
            }
            catch (Exception ex) when (options.MembershipLostBehavior == MembershipLostBehavior.Rejoin)
            {
                // A host set to outlive a store outage also outlives one that is there when it starts.
                logger.MembershipRegistrationRetry(ex, attempt, maxAttempts);

                return await _RejoinAsync(new ReconnectBackoff(realTimeProvider), isFirstRegistration: true)
                    .ConfigureAwait(false);
            }
        }
    }

    // Another caller registered this node while the startup attempts were failing. Should that registration be lost, the
    // beat loop rejoins, with a back-off and a check that no other process holds the node id; a startup attempt has
    // neither, and could supersede that process.
    private bool _IsRejoinOwnedByBeatLoop()
    {
        return options.MembershipLostBehavior == MembershipLostBehavior.Rejoin && membership.HasRegistered;
    }

    internal Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        return _RunCycleAsync(cancellationToken);
    }

    /// <summary>Runs one cycle and returns whether the store accepted this node's beat in it.</summary>
    private async Task<bool> _RunCycleAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await _cycleSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        var completed = false;
        try
        {
            var accepted = await _RunOnceCoreAsync(cancellationToken).ConfigureAwait(false);
            completed = true;

            return accepted;
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    _cycleSemaphore.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently with a trailing cycle.
                }
            }

            if (completed)
            {
                _NotifyCycleCompleted();
            }
        }
    }

    private void _NotifyCycleCompleted()
    {
        TaskCompletionSource toComplete;
        lock (_cycleGate)
        {
            _completedCycles++;
            toComplete = _nextCycleTcs;
            _nextCycleTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        toComplete.TrySetResult();
    }

    private async Task<bool> _RunOnceCoreAsync(CancellationToken cancellationToken)
    {
        var beatAccepted = false;

        if (membership.TryGetFence(out var identity, out var anchor, out var remaining))
        {
            if (remaining <= TimeSpan.Zero)
            {
                await membership.FailStopAsync(identity, anchor).ConfigureAwait(false);
                return false;
            }

            // Bound the beat by the fence budget left: a hung store call must not outlive the instant the node stops
            // being a member.
            using var timeoutCts = new CancellationTokenSource(remaining, realTimeProvider);
            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeoutCts.Token
            );

            try
            {
                var accepted = await membership
                    .HeartbeatAsync(heartbeatCts.Token)
                    .AsTask()
                    .WaitAsync(heartbeatCts.Token)
                    .ConfigureAwait(false);
                if (!accepted)
                {
                    return false;
                }

                beatAccepted = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested)
            {
                logger.HeartbeatFailed(ex, identity, TimeSpan.Zero, membership.FenceBudget);
                await membership.FailStopAsync(identity, anchor).ConfigureAwait(false);
                return false;
            }
            catch (Exception ex)
            {
                if (membership.TryGetFence(out var currentIdentity, out var currentAnchor, out remaining))
                {
                    logger.HeartbeatFailed(ex, currentIdentity, remaining, membership.FenceBudget);

                    if (remaining <= TimeSpan.Zero)
                    {
                        await membership.FailStopAsync(currentIdentity, currentAnchor).ConfigureAwait(false);
                    }
                }
                else
                {
                    logger.HeartbeatFailed(ex, identity, TimeSpan.Zero, membership.FenceBudget);
                }

                return false;
            }
        }

        try
        {
            var snapshots = await membership.GetLivenessSnapshotAsync(cancellationToken).ConfigureAwait(false);
            _PublishDiff(snapshots);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LivenessReadFailed(ex);
        }

        return beatAccepted;
    }

    private void _PublishDiff(IReadOnlyList<NodeLivenessSnapshot> snapshots)
    {
        var current = snapshots.ToDictionary(static snapshot => snapshot.Identity, static snapshot => snapshot.State);

        foreach (var (identity, previousState) in _previous)
        {
            if (!current.ContainsKey(identity) && previousState != NodeLivenessState.Dead)
            {
                eventSource.Publish(new NodeLeft(identity));
            }
        }

        foreach (var snapshot in snapshots)
        {
            if (!_previous.TryGetValue(snapshot.Identity, out var previousState))
            {
                _PublishFirstObservation(snapshot);

                continue;
            }

            _PublishTransition(snapshot, previousState);
        }

        _previous = current;
    }

    private void _PublishFirstObservation(NodeLivenessSnapshot snapshot)
    {
        switch (snapshot.State)
        {
            case NodeLivenessState.Alive:
                eventSource.Publish(new NodeJoined(snapshot.Identity), snapshot, isFirstObservation: true);
                break;

            case NodeLivenessState.Suspected:
                eventSource.Publish(new NodeSuspected(snapshot.Identity), snapshot, isFirstObservation: true);
                break;

            case NodeLivenessState.Dead:
                eventSource.Publish(new NodeLeft(snapshot.Identity), snapshot, isFirstObservation: true);
                break;
        }
    }

    private void _PublishTransition(NodeLivenessSnapshot snapshot, NodeLivenessState previousState)
    {
        var identity = snapshot.Identity;
        var currentState = snapshot.State;

        if (previousState == currentState)
        {
            return;
        }

        if (previousState == NodeLivenessState.Suspected && currentState == NodeLivenessState.Alive)
        {
            eventSource.Publish(new NodeRecovered(identity), snapshot);

            return;
        }

        if (previousState == NodeLivenessState.Alive && currentState == NodeLivenessState.Suspected)
        {
            eventSource.Publish(new NodeSuspected(identity), snapshot);

            return;
        }

        if (currentState == NodeLivenessState.Dead)
        {
            eventSource.Publish(new NodeLeft(identity), snapshot);

            return;
        }

        if (previousState == NodeLivenessState.Dead && currentState == NodeLivenessState.Alive)
        {
            eventSource.Publish(new NodeJoined(identity), snapshot);
        }
    }
}
