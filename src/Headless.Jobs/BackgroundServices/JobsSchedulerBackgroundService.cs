// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.Internal;
using Headless.Jobs.JobsThreadPool;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs.BackgroundServices;

internal sealed class JobsSchedulerBackgroundService : BackgroundService, IJobsHostScheduler
{
    private readonly RestartThrottleManager _restartThrottle;
    private readonly IInternalJobManager _internalJobsManager;
    private readonly JobsExecutionContext _executionContext;
    private readonly JobFunctionRegistry _functionRegistry;
    private SafeCancellationTokenSource? _schedulerLoopCancellationTokenSource;

#pragma warning disable CA2213 // Justification = "Owned by the DI container as a singleton; disposed on host shutdown."
    private readonly JobsTaskScheduler _taskScheduler;
#pragma warning restore CA2213
    private readonly JobsExecutionTaskHandler _taskHandler;
    private readonly IJobFunctionConcurrencyGate _concurrencyGate;
    private readonly TimeProvider _timeProvider;
    private readonly TimeProvider _stopClock;
    private readonly IJobsOwnerIdentity _ownerIdentity;
    private readonly SchedulerOptionsBuilder _schedulerOptions;
    private readonly JobsActivationBarrier _activationBarrier;
    private readonly JobsFallbackWake? _fallbackWake;
    private readonly ILogger<JobsSchedulerBackgroundService> _logger;
    private readonly CancellationTokenRegistration _hostStoppingRegistration;
    private int _started;
    private int _manualStartConsumed;

    // Held by a start and by a stop for their whole length, so a start that arrives while a stop still drains waits for
    // it instead of being undone by the rest of that stop.
#pragma warning disable CA2213 // Disposing the gate would fault a stop still running when a racing host disposes this service; its wait handle is never read, so it holds nothing to release.
    private readonly SemaphoreSlim _startStopGate = new(1, 1);
#pragma warning restore CA2213

    // Completed when a stop has finished draining and writing its releases. Null until the first start, so a host
    // whose scheduler never started has nothing to wait for; replaced on a start after a stop, so a restarted
    // scheduler is waited on again.
    private TaskCompletionSource? _drained;

    // The part of the stop budget kept, on the stop clock, for jobs the stop cancels to write their release: the
    // coordination heartbeat's leave budget, capped at half the stop budget so a short budget still lets jobs finish.
    private static readonly TimeSpan _ReleaseWindow = TimeSpan.FromSeconds(5);

    // How far back the providers' time-job and stored-occurrence peeks reach: a row due earlier than one second before
    // the poll is left to the fallback sweep, whose claim starts exactly there.
    private static readonly TimeSpan _PeekWindow = TimeSpan.FromSeconds(1);

    // How long the loop waits before it polls again after the long-running backlog refused its jobs. A refused row stays
    // in the peek, so an immediate poll would claim it and be refused again until the row ages out. Half the window
    // keeps jobs that fall due during the wait inside the peek.
    private static readonly TimeSpan _RefusedHold = _PeekWindow / 2;

    // The sleep the loop last started, on the scheduling clock: its start timestamp and its planned length, or null
    // before the first. Measured as a duration so a poll's lateness needs no store instant, which a poll may not report
    // or may have read before its time-job peek. Kept on the instance, not in the loop, because a restart that cuts a
    // late sleep short starts a new loop whose first poll must still see that sleep. Only the loop touches them.
    private long _sleepStartedAt;
    private TimeSpan? _plannedSleep;

    // The earliest due instant a wake asked for that no poll has looked for yet, or _NothingOwed. Written by
    // RestartIfNeeded and Restart on any thread and taken by the loop just before each poll. Kept as a timestamp of the
    // scheduling clock, not as a store instant, so a later correction of the store clock estimate cannot move it.
    private long _requestedDueAt = _NothingOwed;

    // The earliest due instant the loop still owes a completed poll, in the same form. It outlives a poll that failed or
    // was cancelled, so the time those attempts took counts towards lateness. Only the loop touches it.
    private long _owedSince = _NothingOwed;

    private const long _NothingOwed = long.MaxValue;

    // Polls in a row that a restart cancelled and that ended with an error of the store's own. Only the loop touches it.
    private int _cancelledPollErrors;

    // A store that reports a cancelled command as its own error, bare or inside the cancellation, looks the same as one
    // that is failing, so this many in a row are taken as cancellations before the loop reports the error and backs off.
    private const int _MaxCancelledPollErrors = 3;

    // Store clock minus node clock, as observed on the last poll that reached the store. Zero until the first such
    // poll, which is exactly the assumption the loop made unconditionally before. Written by the loop, read by
    // RestartIfNeeded on arbitrary caller threads, so it moves through Interlocked/Volatile rather than a plain field.
    private long _storeClockOffsetTicks;

    // Stop-clock timestamp of the host's stop start, or zero until ApplicationStopping fires. The host stops hosted
    // services one after another, so services registered after Jobs stop first and spend part of the host's shutdown
    // timeout before StopAsync runs here; counting the budget from the host's stop keeps the release window inside the
    // host's deadline.
    private long _hostStopStartedAt;

    public bool IsRunning => _started == 1;

    /// <summary>
    /// This node's best estimate of the store's clock: the node clock shifted by the offset observed on the last poll.
    /// Both clocks advance at the same rate between polls, so the estimate stays as good as that observation.
    /// </summary>
    private DateTimeOffset _StoreUtcNow()
    {
        return _timeProvider.GetUtcNow().AddTicks(Interlocked.Read(ref _storeClockOffsetTicks));
    }

    public JobsSchedulerBackgroundService(
        JobsExecutionContext executionContext,
        JobFunctionRegistry functionRegistry,
        JobsExecutionTaskHandler taskHandler,
        JobsTaskScheduler taskScheduler,
        IInternalJobManager internalJobsManager,
        IJobFunctionConcurrencyGate concurrencyGate,
        TimeProvider timeProvider,
        IJobsOwnerIdentity ownerIdentity,
        SchedulerOptionsBuilder schedulerOptions,
        JobsActivationBarrier activationBarrier,
        ILogger<JobsSchedulerBackgroundService> logger,
        IHostApplicationLifetime? hostLifetime = null,
        JobsFallbackWake? fallbackWake = null,
        [FromKeyedServices(JobsKeys.StopClock)] TimeProvider? stopClock = null
    )
    {
        _executionContext = Argument.IsNotNull(executionContext);
        _functionRegistry = Argument.IsNotNull(functionRegistry);
        _taskHandler = Argument.IsNotNull(taskHandler);
        _taskScheduler = Argument.IsNotNull(taskScheduler);
        _internalJobsManager = Argument.IsNotNull(internalJobsManager);
        _concurrencyGate = Argument.IsNotNull(concurrencyGate);
        _timeProvider = Argument.IsNotNull(timeProvider);
        _stopClock = stopClock ?? TimeProvider.System;
        _ownerIdentity = Argument.IsNotNull(ownerIdentity);
        _schedulerOptions = Argument.IsNotNull(schedulerOptions);
        _activationBarrier = Argument.IsNotNull(activationBarrier);
        _fallbackWake = fallbackWake;
        _logger = Argument.IsNotNull(logger);
        _restartThrottle = new RestartThrottleManager(
            () => Volatile.Read(ref _schedulerLoopCancellationTokenSource)?.Cancel(),
            timeProvider
        );
        _taskScheduler.OnLongRunningRoom = _WakeForRefusedWork;

        // Registered here rather than in StartAsync so a scheduler that never started, or one started manually after
        // the host started, still measures from the host's stop.
        _hostStoppingRegistration = hostLifetime?.ApplicationStopping.Register(
            static state =>
            {
                var service = (JobsSchedulerBackgroundService)state!;
                Interlocked.CompareExchange(ref service._hostStopStartedAt, service._stopClock.GetTimestamp(), 0);
            },
            this
        )
            ?? default;
    }

    public override async Task StartAsync(CancellationToken ct)
    {
        // Throws for a token that is already cancelled, before anything reports a loop that would never run.
        await _startStopGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            // A stop whose deadline passed returns before its loop has ended. A second loop would share the execution
            // context with that one, so it ends first.
            if (_started == 0 && ExecuteTask is { IsCompleted: false })
            {
                await base.StopAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }

            if (Interlocked.Read(ref _hostStopStartedAt) != 0)
            {
                // The host stops this service once, and that stop may already be over, so nothing would end a loop
                // started now.
                throw new OperationCanceledException("The host is stopping, so the jobs scheduler does not start.");
            }

            _ArmDrainSignal();

            // JobsStartMode.Manual is consumed exactly once, on the host's first start of this service: freeze the pool
            // and return without running the loop, so nothing dispatches until an explicit IJobsHostScheduler.StartAsync.
            // The mode is read from THIS service's own configuration rather than pushed in beforehand by
            // JobsInitializationHostedService — a pushed flag only works when the initializer starts first, which
            // HostOptions.ServicesStartConcurrently does not guarantee. Leaving the pool frozen also idles the fallback
            // loop, which gates on pool state, so manual mode suppresses re-dispatch in every startup order.
            if (
                _schedulerOptions.StartMode == JobsStartMode.Manual
                && Interlocked.CompareExchange(ref _manualStartConsumed, 1, 0) == 0
            )
            {
                _taskScheduler.Freeze();

                return;
            }

            _taskScheduler.Resume();

            if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
            {
                // Not the caller's token: BackgroundService links its loop to the token it is started with for as long
                // as the loop runs, and a dashboard request's token is cancelled when the request ends.
                await base.StartAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _startStopGate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // One pass per incarnation: a node that rejoins after losing its membership schedules again under the new one.
        while (await _RunUntilMembershipLostAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                if (!await _ownerIdentity.WaitForMembershipAsync(stoppingToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger.LogJobsSchedulerStoppedOnShutdown();

                return;
            }

            _logger.LogJobsSchedulerResumedOnRejoin(_ownerIdentity.DisplayOwner);
        }
    }

    /// <summary>Runs the loop under the current incarnation; returns whether its loss is what ended it.</summary>
    private async Task<bool> _RunUntilMembershipLostAsync(CancellationToken stoppingToken)
    {
        // Fail-stop: on local membership loss the owner identity's token fires, so the loop exits cleanly
        // instead of spinning on a refused stamp. On the in-memory path this token is None and never fires.
        // Read once: after a rejoin the property returns the next incarnation's token.
        var membershipLostToken = _ownerIdentity.MembershipLostToken;
        using var membershipLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            membershipLostToken
        );
        var loopToken = membershipLinkedCts.Token;

        // Activation gate: no dispatch selection before JobsActivationWarmup has drained one stable fingerprint
        // snapshot. The drain runs after the host start, so awaiting the barrier — rather than assuming anything about
        // hosted-service start order — is what keeps the gate intact in every startup order.
        Exception? activationFailure;
        try
        {
            activationFailure = await _activationBarrier.WaitAsync(loopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Same diagnostic the loop below emits: under StopMembershipOnly the process keeps running with no
            // scheduler, and losing membership while still parked here must not be the one silent path.
            return _LogLoopStopReason(membershipLostToken, stoppingToken);
        }

        if (activationFailure is not null)
        {
            // The initializer rejected the configuration and the failure aborts host startup; this loop stays closed
            // rather than selecting under an unverified schedule interpretation.
            _logger.LogJobsSchedulerStoppedOnActivationFailure(activationFailure);

            return false;
        }

        while (!loopToken.IsCancellationRequested)
        {
            // The restart timer reads this field from another thread; publish and retire it atomically.
#pragma warning disable CA2000 // False positive: ownership moves to the field, which the finally below exchanges out and disposes.
            var iterationSource = SafeCancellationTokenSource.CreateLinked(loopToken);
#pragma warning restore CA2000
            Volatile.Write(ref _schedulerLoopCancellationTokenSource, iterationSource);

            try
            {
                await _RunJobsSchedulerAsync(loopToken, iterationSource.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
                when (iterationSource.Token.IsCancellationRequested
                    && !loopToken.IsCancellationRequested
                    && _IsCancelledPoll(ex)
                )
            {
                if (_CountsAsPollError(ex))
                {
                    _cancelledPollErrors++;
                }

                // Any exception type, because a store can report the poll this restart cancelled as its own error: SQL
                // Server throws a SqlException for a command cancelled in flight. The error arm's longer delay would
                // let the row the restart was for age out of the peek.
                _OweWakeForHeldClaims();

                // This is a restart request - release this wake's claims and continue loop. Not on the loop token,
                // as on the exit arm below: a cancellation thrown from inside this catch skips that arm and faults
                // ExecuteAsync, which stops the whole host on a membership loss.
                if (_executionContext.Functions.Length != 0)
                {
                    await _TryReleaseClaimsAsync().ConfigureAwait(false);
                }

                // Small delay to allow resources to be released. It ends early without throwing when the loop token
                // fires, for the same reason, and the loop condition then exits.
                await _timeProvider
                    .Delay(TimeSpan.FromMilliseconds(100), loopToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            catch (Exception ex) when (loopToken.IsCancellationRequested && JobsStoreCancellation.Explains(ex))
            {
                // Host shutdown or local membership loss - release this wake's claims and exit. Same explicit-ids
                // rule as the restart path; rows whose admissions are already parked in the pool are recovered by
                // the lease-lapse sweep rather than released out from under a possibly-running admission.
                if (_executionContext.Functions.Length != 0)
                {
                    await _TryReleaseClaimsAsync().ConfigureAwait(false);
                }

                break;
            }
            catch (Exception ex)
            {
                _OweWakeForHeldClaims();
                await _ReleaseAllResourcesAsync(ex).ConfigureAwait(false);
                // Continue running - don't exit the scheduler loop on exceptions. The delay keeps a persistent error
                // from spinning, and ends early without throwing when the loop token fires: a store outage that keeps
                // the loop here is also what makes the node miss heartbeats and lose membership.
                await _timeProvider
                    .Delay(TimeSpan.FromSeconds(1), loopToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally
            {
                _executionContext.ClearFunctions();
                Interlocked.Exchange(ref _schedulerLoopCancellationTokenSource, value: null)?.Dispose();
            }
        }

        // Every exit reaches here: the cancellation arm breaks out, and the restart and error delays end on the loop
        // condition.
        return _LogLoopStopReason(membershipLostToken, stoppingToken);
    }

    // Under StopMembershipOnly the process keeps running without a scheduler, so the cause must be visible in logs.
    // Shared by the loop's exit and the activation wait so the two can never drift into one of them exiting silently.
    // Returns whether the loss, and not a host stop, ended the loop.
    private bool _LogLoopStopReason(CancellationToken membershipLostToken, CancellationToken stoppingToken)
    {
        if (membershipLostToken.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            _logger.LogJobsSchedulerStoppedOnMembershipLoss();

            return true;
        }

        _logger.LogJobsSchedulerStoppedOnShutdown();

        return false;
    }

    private async Task _RunJobsSchedulerAsync(CancellationToken stoppingToken, CancellationToken cancellationToken)
    {
        while (!stoppingToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Shutdown drain (StopAsync freezes the pool, then waits for running tasks while this loop is still
            // alive) or manual-start freeze: the pool accepts no admissions, so claiming or queuing would only
            // throw into the fault path once per second for the whole drain window. Mirror the
            // fallback service's guard instead: release this wake's parked claims explicitly and idle until the
            // loop token fires or the pool resumes. A released row's former owner fails the ownership predicate
            // on the Queued→InProgress transition, so a racing admission drops it rather than double-running.
            if (_taskScheduler.IsFrozen || _taskScheduler.IsDisposed)
            {
                var parked = _executionContext.Functions;
                if (parked.Length != 0)
                {
                    await _internalJobsManager
                        .ReleaseAcquiredResources(parked, cancellationToken)
                        .ConfigureAwait(false);
                    _executionContext.ClearFunctions();
                }

                await _timeProvider.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (_executionContext.Functions.Length != 0)
            {
                var ordered = _executionContext.Functions.OrderBy(x => x.CachedPriority.DispatchRank()).ToArray();
                var queued = 0;
                var frozenMidDispatch = false;
                var refused = false;
                var queuedOrdinary = false;

                try
                {
                    for (; queued < ordered.Length; queued++)
                    {
                        var function = ordered[queued];
                        var semaphore = _concurrencyGate.GetSemaphoreOrNull(
                            function.FunctionName,
                            function.CachedMaxConcurrency
                        );
                        // LongRunning admissions detach past QueueAsync's return; a restart ends this wake and cancels
                        // and disposes cancellationToken, so binding to it would end the wait while the row stays
                        // claimed, with nothing to start it, until its lease lapses.
                        var capacityToken =
                            function.CachedPriority == JobPriority.LongRunning ? stoppingToken : cancellationToken;

                        try
                        {
                            var accepted = await _taskScheduler
                                .QueueAsync(
                                    JobsAdmissionWorkItem.Create(
                                        _taskScheduler,
                                        _internalJobsManager,
                                        _taskHandler,
                                        _logger,
                                        function,
                                        isDue: false
                                    ),
                                    function.CachedPriority,
                                    capacityCancellationToken: capacityToken,
                                    executionCancellationToken: stoppingToken,
                                    concurrencyGate: semaphore,
                                    notAdmitted: () => _ReleaseUnadmittedClaimAsync(function),
                                    claim: function
                                )
                                .ConfigureAwait(false);
                            refused |= !accepted;
                            queuedOrdinary |= function.CachedPriority != JobPriority.LongRunning;
                        }
                        catch (InvalidOperationException) when (_taskScheduler.IsFrozen || _taskScheduler.IsDisposed)
                        {
                            // Freeze raced the pre-check; keep only the remaining unqueued tail in the context so the
                            // guard above releases them on the next pass without touching already-queued claims.
                            frozenMidDispatch = true;
                            break;
                        }
                    }
                }
                finally
                {
                    if (queued == ordered.Length)
                    {
                        _executionContext.ClearFunctions();
                    }
                    else if (queued > 0)
                    {
                        _executionContext.SetFunctions(ordered.AsSpan(queued), _functionRegistry);
                    }
                }

                if (frozenMidDispatch)
                {
                    continue;
                }

                // Ordinary jobs may have more due work behind them, so only a round without any waits here. A restart
                // ends the wait, and room in the backlog requests one.
                if (refused && !queuedOrdinary)
                {
                    await _timeProvider.Delay(_RefusedHold, cancellationToken).ConfigureAwait(false);
                }
            }

            // Taken before the poll, so a request that arrives while it runs is left for the next one. The first poll follows no sleep, so its lateness counts from now.
            _owedSince = Math.Min(_owedSince, Interlocked.Exchange(ref _requestedDueAt, _NothingOwed));

            if (_plannedSleep is null)
            {
                _plannedSleep = TimeSpan.Zero;
                _sleepStartedAt = _timeProvider.GetTimestamp();
            }

            // Read before the poll, so a slow poll makes the store clock estimate run ahead instead of behind. Ahead
            // costs a spare poll or fallback pass; behind would make due work look like future work.
            var pollStartedAt = _timeProvider.GetUtcNow();
            var (wake, functions) = await _internalJobsManager.GetNextJobs(cancellationToken).ConfigureAwait(false);

            _executionContext.SetFunctions(functions, _functionRegistry);

            // THE one place a node clock meets a store clock (see JobsWakeSchedule). Every due instant in this
            // subsystem is a store instant; this offset is what lets a restart request expressed in that domain be
            // compared against a wake this node is sleeping towards. It is refreshed on every poll that reached the
            // store, and left alone otherwise so a read that observed nothing cannot silently reset a real skew to
            // zero.
            if (wake.StoreNow is { } observedStoreNow)
            {
                Interlocked.Exchange(ref _storeClockOffsetTicks, (observedStoreNow - pollStartedAt).Ticks);
            }

            // A poll that returns more than the peek window after the end of the sleep this loop planned (a late
            // timer, a starved thread pool, a dispatch that waited for a worker, a slow poll) may have missed what that
            // sleep was for: those rows are now older than the peek reaches, and only the fallback sweep claims them.
            // Start its pass now rather than leave them waiting up to a whole fallback period. The same goes for work a
            // restart was asked for: its wake can arrive late, or its poll can fail or be cancelled first.
            if (
                (
                    _plannedSleep is { } plannedSleep
                    && _timeProvider.GetElapsedTime(_sleepStartedAt) - plannedSleep >= _PeekWindow
                ) || (_owedSince != _NothingOwed && _timeProvider.GetElapsedTime(_owedSince) >= _PeekWindow)
            )
            {
                _fallbackWake?.Request();
            }

            _owedSince = _NothingOwed;
            _cancelledPollErrors = 0;

            var timeRemaining = wake.Remaining;

            TimeSpan sleepDuration;
            if (timeRemaining == Timeout.InfiniteTimeSpan || timeRemaining > TimeSpan.FromDays(1))
            {
                sleepDuration = TimeSpan.FromDays(1);
                _executionContext.SetNextPlannedOccurrence(dt: null);
            }
            else
            {
                sleepDuration = timeRemaining <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : timeRemaining;

                // Recorded in the STORE's domain, not this node's: RestartIfNeeded compares incoming due instants —
                // which are store instants — against it. Adding a store-derived duration to this node's clock instead
                // would shift the planned wake by the node's skew, and a job enqueued for a time before that wake
                // would look later than it and fail to interrupt the sleep.
                _executionContext.SetNextPlannedOccurrence(_StoreUtcNow().Add(sleepDuration));
            }

            // A job that arrived while the poll ran may have been missed by it, and RestartIfNeeded could only compare it
            // with the wake planned before that poll. Read after the new wake is published: a request recorded later than
            // this read sees the new wake and interrupts the sleep itself.
            Interlocked.MemoryBarrier();
            var requestedDueAt = Interlocked.Read(ref _requestedDueAt);
            if (requestedDueAt != _NothingOwed)
            {
                var untilRequested = -_timeProvider.GetElapsedTime(requestedDueAt);
                if (untilRequested < sleepDuration)
                {
                    sleepDuration = untilRequested <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : untilRequested;
                    _executionContext.SetNextPlannedOccurrence(_StoreUtcNow().Add(sleepDuration));
                }
            }

            _executionContext.NotifyCoreAction?.Invoke(
                _executionContext.GetNextPlannedOccurrence(),
                CoreNotifyActionType.NotifyNextOccurence
            );

            _plannedSleep = sleepDuration;
            _sleepStartedAt = _timeProvider.GetTimestamp();
            await _timeProvider.Delay(sleepDuration, cancellationToken).ConfigureAwait(false);
        }

        // If cancellation arrived after Delay completed normally (e.g. a debounced restart fired while the
        // continuation waited for a thread-pool turn), the while condition exits without throwing. Re-throw so
        // ExecuteAsync's cancellation handler releases any claimed functions still parked in _executionContext
        // instead of dropping them in finally with an active Queued lease.
        cancellationToken.ThrowIfCancellationRequested();
        stoppingToken.ThrowIfCancellationRequested();
    }

    private async Task _ReleaseUnadmittedClaimAsync(JobExecutionState claim)
    {
        try
        {
            await _internalJobsManager.ReleaseAcquiredResources([claim], CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogJobsSchedulerReleaseFailed(exception, 1);
        }
    }

    private bool _IsCancelledPoll(Exception exception)
    {
        return !_CountsAsPollError(exception) || _cancelledPollErrors < _MaxCancelledPollErrors;
    }

    private static bool _CountsAsPollError(Exception exception)
    {
        return exception is not OperationCanceledException canceled
            || JobsStoreCancellation.MayHideStoreFault(canceled);
    }

    // Claims the loop still holds are released with the due time they already had, so the wake is owed from the oldest.
    private void _OweWakeForHeldClaims()
    {
        foreach (var function in _executionContext.Functions)
        {
            _owedSince = Math.Min(_owedSince, _ToTimestamp(function.ScheduledAt));
        }
    }

    private void _RecordRequestedDue(long dueAt)
    {
        var current = Interlocked.Read(ref _requestedDueAt);
        while (dueAt < current)
        {
            var seen = Interlocked.CompareExchange(ref _requestedDueAt, dueAt, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    // The scheduling clock's timestamp at which the store clock reads dueAt. A day either way is as far as the loop
    // ever sleeps or needs to know, and the clamp keeps a far due time from overflowing the timestamp.
    private long _ToTimestamp(DateTimeOffset dueAt)
    {
        var untilDue = Math.Clamp((dueAt - _StoreUtcNow()).TotalSeconds, -86_400, 86_400);

        return _timeProvider.GetTimestamp() + (long)(untilDue * _timeProvider.TimestampFrequency);
    }

    private async Task _ReleaseAllResourcesAsync(Exception ex)
    {
        if (ex != null && _executionContext.NotifyCoreAction != null)
        {
            _executionContext.NotifyCoreAction(ex.ToString(), CoreNotifyActionType.NotifyHostExceptionMessage);
        }

        // Release only when this poll's execution context actually holds claims. The manager already hands back rows
        // that a failed poll claimed partway before throwing, because those rows never reach an execution context.
        if (_executionContext.Functions.Length != 0)
        {
            await _TryReleaseClaimsAsync().ConfigureAwait(false);
        }
    }

    // Runs from the loop's exception handlers, where a throw would fault ExecuteAsync and stop the host: the store that
    // failed the poll, or cost the node its membership, fails this write too. The claims then lapse to the fallback
    // sweep or are reclaimed with the lost incarnation.
    private async Task _TryReleaseClaimsAsync()
    {
        try
        {
            await _internalJobsManager
                .ReleaseAcquiredResources(_executionContext.Functions, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogJobsSchedulerReleaseFailed(exception, _executionContext.Functions.Length);
        }
    }

    public void RestartIfNeeded(DateTimeOffset? dueAtStore)
    {
        if (!dueAtStore.HasValue)
        {
            return;
        }

        _RecordRequestedDue(_ToTimestamp(dueAtStore.Value));

        // Every value in this comparison is a STORE instant: the incoming due time, the planned wake the loop
        // recorded, and this node's estimate of store now. Comparing a store-domain due time against a node-domain
        // wake is what let a skewed node sleep past work that was brought forward (#818) — the conversion happens
        // here, once, and never at a call site.
        var storeNow = _StoreUtcNow();
        var nextPlannedOccurrence = _executionContext.GetNextPlannedOccurrence();

        // Restart if:
        // 1. No tasks are currently planned, OR
        // 2. The new task should execute at least 500ms earlier than the currently planned task, OR
        // 3. The new task is already due/overdue (due time <= store now)
        // A later task never cancels a poll that is running, or steady enqueues could keep a slow poll from ever
        // finishing. The loop reads the recorded due time when that poll returns instead.
        if (nextPlannedOccurrence == null)
        {
            _restartThrottle.RequestRestart();
            return;
        }

        var newTime = dueAtStore.Value;
        var threshold = TimeSpan.FromMilliseconds(500);
        var diff = nextPlannedOccurrence.Value - newTime;

        if (newTime <= storeNow || diff > threshold)
        {
            _restartThrottle.RequestRestart();
        }
    }

    public void Restart()
    {
        _RecordRequestedDue(_timeProvider.GetTimestamp());
        _restartThrottle.RequestRestart();
    }

    // Refused rows can be on either side of the peek window: this poll finds the recent ones, and the fallback pass finds
    // the older ones. Dating the request one window back makes the loop request that pass after the poll returns, so a
    // row that ages out between the two is still found.
    private void _WakeForRefusedWork()
    {
        _RecordRequestedDue(
            _timeProvider.GetTimestamp() - (long)(_PeekWindow.TotalSeconds * _timeProvider.TimestampFrequency)
        );

        try
        {
            _restartThrottle.RequestRestart();
        }
        catch (ObjectDisposedException)
        {
            // The host is being disposed while the pool still finishes work; there is no loop left to wake.
        }
    }

    /// <summary>
    /// Completes when the last started scheduler has stopped, that is once <see cref="StopAsync"/> has drained running
    /// jobs and written their releases, or at once when the scheduler never started.
    /// </summary>
    internal Task WaitUntilDrainedAsync(CancellationToken cancellationToken)
    {
        var drained = Volatile.Read(ref _drained);

        return drained is null ? Task.CompletedTask : drained.Task.WaitAsync(cancellationToken);
    }

    private void _ArmDrainSignal()
    {
        var current = Volatile.Read(ref _drained);
        if (current?.Task.IsCompleted == false)
        {
            return;
        }

        Interlocked.CompareExchange(
            ref _drained,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            current
        );
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Read before the wait, so a stop that gives up waiting cannot reach the run of a later start.
        var lifetime = _taskScheduler.Lifetime;

        if (!await _TryEnterStartStopGateAsync(cancellationToken).ConfigureAwait(false))
        {
            // The deadline passed while another stop still lets jobs finish. Ending their run ends that wait, so the
            // other stop cancels every job now, while they can still write their release.
            await lifetime.CancelAsync().ConfigureAwait(false);

            return;
        }

        try
        {
            await _StopCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Read(ref _drained)?.TrySetResult();
            _startStopGate.Release();
        }
    }

    // Returns false once the token is cancelled first: a stop never fails on its own deadline.
    private async Task<bool> _TryEnterStartStopGateAsync(CancellationToken cancellationToken)
    {
        if (await _startStopGate.WaitAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false))
        {
            return true;
        }

        try
        {
            await _startStopGate.WaitAsync(cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task _StopCoreAsync(CancellationToken cancellationToken)
    {
        // The stop budget is real elapsed time, whatever clock the app schedules on, so it lines up with the host's own
        // shutdown deadline (JobsKeys.StopClock). It counts from the host's stop start; a stop outside one (a manual
        // stop, or a host without a lifetime) counts from here.
        var hostStopStartedAt = Interlocked.Read(ref _hostStopStartedAt);
        var stopStarted = hostStopStartedAt != 0 ? hostStopStartedAt : _stopClock.GetTimestamp();

        // Draining first: an item still queued in the pool hands its row back instead of starting a job, so the waits
        // below cover only jobs that were already running.
        _taskScheduler.BeginDrain();
        Interlocked.Exchange(ref _started, 0);

        var budget = _schedulerOptions.ShutdownTimeout;
        var halfBudget = budget / 2;
        var releaseWindow = halfBudget < _ReleaseWindow ? halfBudget : _ReleaseWindow;

        // In-flight jobs get the budget, less the release window, to finish and write their own outcome, so a routine
        // deploy is not node death. A run that is already cancelled has no such window left.
        var finishWindow = budget - releaseWindow - _stopClock.GetElapsedTime(stopStarted);
        using (
            var finishCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _taskScheduler.ExecutionCancellationToken
            )
        )
        {
            await _WaitForRunningTasksAsync(finishWindow, finishCts.Token).ConfigureAwait(false);
        }

        // Immediate and fallback dispatch do not flow through this service's ExecuteAsync, so they cannot use its
        // stopping token. Cancel the task scheduler's execution lifetime they run on, then let base.StopAsync cancel
        // the scheduler-loop token used by polled work.
        await _taskScheduler.CancelExecutionsAsync().ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        // Every cancelled job now settles its row by its node-death policy, without charging a retry. Returning
        // before those writes land would let the host dispose the store under them, so spend the rest of the budget
        // waiting for them; a job that ignores cancellation past it falls to reclaim like a crash.
        var remaining = budget - _stopClock.GetElapsedTime(stopStarted);
        await _WaitForRunningTasksAsync(remaining, cancellationToken).ConfigureAwait(false);
    }

    private async Task _WaitForRunningTasksAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var effectiveTimeout = timeout > JobContract.MaxExecutionTimeout ? JobContract.MaxExecutionTimeout : timeout;
        using var timeoutCts = new CancellationTokenSource(effectiveTimeout, _stopClock);
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            await _taskScheduler.WaitForRunningTasksAsync(cancellationToken: waitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (waitCts.IsCancellationRequested)
        {
            // This phase of the stop budget ran out, or the caller's own deadline arrived first.
        }
    }

    public override void Dispose()
    {
        _taskScheduler.OnLongRunningRoom = null;
        _hostStoppingRegistration.Dispose();
        _restartThrottle.Dispose();
        Interlocked.Exchange(ref _schedulerLoopCancellationTokenSource, value: null)?.Dispose();
        base.Dispose();
    }
}

internal static partial class JobsSchedulerBackgroundServiceLog
{
    [LoggerMessage(
        EventId = 3220,
        Level = LogLevel.Warning,
        Message = "Jobs scheduler loop stopped because local coordination membership was lost; "
            + "no jobs will be claimed or dispatched by this node until it rejoins or the host restarts."
    )]
    internal static partial void LogJobsSchedulerStoppedOnMembershipLoss(this ILogger logger);

    [LoggerMessage(
        EventId = 3221,
        Level = LogLevel.Information,
        Message = "Jobs scheduler loop stopped for host shutdown."
    )]
    internal static partial void LogJobsSchedulerStoppedOnShutdown(this ILogger logger);

    [LoggerMessage(
        EventId = 3222,
        Level = LogLevel.Warning,
        Message = "Jobs scheduler loop stopped because startup activation failed; no jobs will be claimed or "
            + "dispatched by this node. Host startup fails with the underlying error."
    )]
    internal static partial void LogJobsSchedulerStoppedOnActivationFailure(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 3225,
        Level = LogLevel.Information,
        Message = "Jobs scheduler loop resumed because the node rejoined coordination membership as {Owner}."
    )]
    internal static partial void LogJobsSchedulerResumedOnRejoin(this ILogger logger, string owner);

    [LoggerMessage(
        EventId = 3227,
        Level = LogLevel.Warning,
        Message = "Jobs scheduler could not release {Count} claimed jobs; they are recovered once their leases lapse."
    )]
    internal static partial void LogJobsSchedulerReleaseFailed(this ILogger logger, Exception exception, int count);
}
