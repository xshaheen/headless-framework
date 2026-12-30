// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.Jobs.JobsThreadPool;

/// <summary>
/// Elastic work-stealing task scheduler.
/// </summary>
internal sealed class JobsTaskScheduler : IAsyncDisposable
{
    private readonly int _maxConcurrency;
    private readonly TimeSpan _idleWorkerTimeout;
    private readonly int _maxCapacityPerWorker;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<JobsTaskScheduler> _logger;
    private readonly Func<int, CancellationToken, Task>? _workerStartGate;

    // A retry back-off rides out a fault, so it waits real time rather than the registered clock. Only a test passes
    // another one.
    private readonly TimeProvider _faultBackoffClock;
    private readonly SemaphoreSlim _longRunningSlots;

    // Worker-fault restart backoff: start at 100ms, double per consecutive fault up to a 30s ceiling, and stop
    // auto-restarting a slot after this many back-to-back faults so a deterministically-faulting slot cannot spin
    // (log -> restart -> log) forever while liveness stays green.
    private static readonly TimeSpan _WorkerFaultRestartDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan _MaxWorkerFaultRestartDelay = TimeSpan.FromSeconds(30);
    private const int _MaxConsecutiveWorkerFaults = 5;
    private static readonly TimeSpan _ShutdownBound = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _MaxTimerInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    // Worker queues for work stealing
    private readonly WorkerQueue[] _workerQueues;
    private readonly Lock _workerSlotsLock = new();
    private readonly Task?[] _workerTasks;

    // Idle workers that decided to retire but have not left their slot yet, guarded by _workerSlotsLock. Counting them
    // keeps two workers that time out together from both seeing the other and retiring the pool down to zero.
    private int _retiringWorkers;

    // Per-slot consecutive-fault counter; slot-partitioned (one worker task per index at a time) but written via
    // Interlocked so the reset on the restarting task always observes the prior task's increment.
    private readonly int[] _workerFaultCounts;

    // Global state
    private volatile int _totalQueuedTasks;
    private volatile int _activeTasks;
    private volatile int _activeWorkers;
    private volatile int _queuedHighPriority;
    private volatile int _queuedNormalPriority;
    private volatile int _queuedLowPriority;
    private readonly int _maxPendingLongRunningAdmissions;

    // The backlog size that ends a refusal: one waiting job per slot. Every slot still has its next job, so no refused
    // job loses a start by waiting for this point, and one claim pass can then fill several places instead of one.
    private readonly int _longRunningRoomThreshold;

    // 1 while a job refused at the backlog cap still waits for room.
    private int _longRunningRefused;
    private volatile int _outstandingLongRunningOperations;
    private volatile int _pendingLongRunningAdmissions;
    private volatile int _longRunningSlotsDisposed;
    private volatile bool _disposed;
    private volatile bool _disposalCompleted;
    private volatile bool _isFrozen;
    private volatile int _nextQueueIndex;
    private int _activeDrainWaiters;

    // The run the pool is in. A stop drains and cancels it, and the next start replaces it, under _parkLock.
    private volatile JobsPoolLifetime _lifetime = new();
    private readonly SoftSchedulerNotifyDebounce _notifyDebounce;

    // Idle workers park on this counting signal instead of polling. Enqueues release it only while a worker is
    // registered as idle, so the count stays bounded by the number of wake-ups that can matter. Never disposed for the
    // same reason as a lifetime's source: a worker still awaiting it after a bounded dispose must be cancelled, not
    // faulted.
#pragma warning disable CA2213 // Disposing the signal would fault a worker that outlives the bounded shutdown wait; cancellation alone ends every waiter.
    private readonly SemaphoreSlim _workSignal = new(0);
#pragma warning restore CA2213
    private int _idleWaiters;

    // Items whose function gate was full when a worker dequeued them. They stay counted in _totalQueuedTasks so drains
    // and shutdown treat them exactly like queued work, but no worker slot is held while they wait for a permit.
    private readonly Lock _parkLock = new();
    private readonly Dictionary<SemaphoreSlim, LinkedList<WorkItem>> _parked = [];
    private readonly Dictionary<(SemaphoreSlim Gate, JobType Type, Guid Id), LinkedListNode<WorkItem>> _parkedClaims =
    [];
    private volatile int _parkedCount;

    // The claims that wait for a long-running slot, by job. Guarded by _parkLock.
    private readonly Dictionary<(JobType Type, Guid Id), LongRunningAdmission> _waitingLongRunningClaims = [];

    /// <summary>
    /// Gets the pool's current run. Work that must obey the stop of the run it was queued under keeps this instance.
    /// </summary>
    internal JobsPoolLifetime Lifetime => _lifetime;

    internal CancellationToken ExecutionCancellationToken => _lifetime.Token;

    /// <summary>
    /// Runs once when the long-running backlog has room again after it refused one or more jobs. The refused rows are
    /// already handed back by then. It must not throw or block: it runs on the lane that starts the next job.
    /// </summary>
    internal Action? OnLongRunningRoom { get; set; }

    internal int ActiveDrainWaiters => Volatile.Read(ref _activeDrainWaiters);

    public JobsTaskScheduler(
        int maxConcurrency,
        TimeProvider timeProvider,
        int? maxLongRunningConcurrency = null,
        TimeSpan? idleWorkerTimeout = null,
        SoftSchedulerNotifyDebounce? notifyDebounce = null,
        ILogger<JobsTaskScheduler>? logger = null,
        Func<int, CancellationToken, Task>? workerStartGate = null,
        TimeProvider? faultBackoffClock = null
    )
    {
        _maxConcurrency = Argument.IsPositive(maxConcurrency);
        var resolvedIdleWorkerTimeout = idleWorkerTimeout ?? TimeSpan.FromSeconds(60);
        Argument.IsPositive(resolvedIdleWorkerTimeout, nameof(idleWorkerTimeout));
        Argument.IsLessThanOrEqualTo(
            resolvedIdleWorkerTimeout,
            _MaxTimerInterval,
            $"Idle worker timeout must be greater than zero and at most {_MaxTimerInterval}.",
            nameof(idleWorkerTimeout)
        );
        _idleWorkerTimeout = resolvedIdleWorkerTimeout;
        _maxCapacityPerWorker = 1024; // Fixed optimal capacity
        _notifyDebounce = notifyDebounce ?? new SoftSchedulerNotifyDebounce(_ => { });
        _timeProvider = Argument.IsNotNull(timeProvider);
        _logger = logger ?? NullLogger<JobsTaskScheduler>.Instance;
        _workerStartGate = workerStartGate;
        _faultBackoffClock = faultBackoffClock ?? TimeProvider.System;
        var longRunningSlotCount = Argument.IsPositive(maxLongRunningConcurrency ?? Math.Min(maxConcurrency, 4));
        _longRunningSlots = new SemaphoreSlim(longRunningSlotCount);
        _maxPendingLongRunningAdmissions = longRunningSlotCount * 2;
        _longRunningRoomThreshold = longRunningSlotCount;

        // Initialize all worker queues upfront for simplicity
        _workerQueues = new WorkerQueue[maxConcurrency];
        _workerTasks = new Task?[maxConcurrency];
        _workerFaultCounts = new int[maxConcurrency];
        for (var i = 0; i < maxConcurrency; i++)
        {
            _workerQueues[i] = new WorkerQueue();
        }

        // Start at least one worker immediately to handle incoming tasks
        _TryStartWorker();
    }

    /// <summary>
    /// Queues work to be executed by the scheduler.
    /// High-priority work is dequeued before normal and low-priority work on the shared worker pool.
    /// <see cref="JobPriority.LongRunning"/> work returns as soon as the admission is registered: the bounded
    /// dedicated-thread permit is awaited on a detached lane so a saturated long-running pool never blocks the
    /// caller's dispatch loop. The detached backlog is capped at two parked admissions per slot; beyond the cap
    /// the admission is rejected outright. A rejected or dropped (cancellation/shutdown) admission never runs. While
    /// a graceful stop drains, an admission whose wait is cancelled still runs its work, which hands the claimed row
    /// back.
    /// </summary>
    public Task QueueAsync(
        Func<CancellationToken, Task> work,
        JobPriority priority,
        CancellationToken cancellationToken = default
    )
    {
        return QueueAsync(work, priority, cancellationToken, cancellationToken);
    }

    /// <returns>
    /// <see langword="false"/> when the long-running backlog was full and refused the work; otherwise <see langword="true"/>.
    /// </returns>
    internal async Task<bool> QueueAsync(
        Func<CancellationToken, Task> work,
        JobPriority priority,
        CancellationToken capacityCancellationToken,
        CancellationToken? executionCancellationToken = null,
        SemaphoreSlim? concurrencyGate = null,
        Func<Task>? notAdmitted = null,
        JobExecutionState? claim = null
    )
    {
        // executionCancellationToken null runs the work on the token of the run it is queued under, so a stop and a new
        // start in between cannot leave it with the token of a run that already ended.
        //
        // notAdmitted runs when this call returns normally but the work will never run: a long-running admission
        // rejected at the backlog cap, or one dropped while parked. A caller whose claim lapses to nobody (an
        // immediate run's InProgress row, which a lapsed lease settles as a node death) hands the claim back there.
        // When this method throws, the work was not accepted and the caller still owns the item.
        Argument.IsNotNull(work);

        Ensure.NotDisposed(_disposed, this);

        if (_isFrozen)
        {
            throw new InvalidOperationException("Scheduler is frozen");
        }

        capacityCancellationToken.ThrowIfCancellationRequested();

        // Read after the frozen check, so accepted work never belongs to the run before the current one, and before the
        // waits below, so a stop that arrives during them still holds for this work.
        var lifetime = _lifetime;
        var workToken = executionCancellationToken ?? lifetime.Token;

        // Handle long-running tasks specially
        if (priority == JobPriority.LongRunning)
        {
            // Long-running work never occupies a shared worker slot, so waiting for the gate inside the work item
            // blocks nothing but its own dedicated slot.
            work = _WithGate(work, concurrencyGate, lifetime);

            var longRunningWork = new LongRunningWork(
                work,
                notAdmitted,
                claim is { ClaimGeneration: { } claimGeneration } ? (claim.Type, claim.JobId, claimGeneration) : null,
                lifetime,
                capacityCancellationToken,
                workToken
            );

            if (!_TryParkLongRunning(longRunningWork, out var admission))
            {
                _logger.LongRunningAdmissionRejected(_pendingLongRunningAdmissions, _maxPendingLongRunningAdmissions);
                await _ReportNotAdmittedAsync(notAdmitted).ConfigureAwait(false);

                // Recorded only after the row is handed back, or the wake could look for it too early and miss it. The
                // backlog may have drained during the hand-back, so check for room here too.
                Interlocked.Exchange(ref _longRunningRefused, 1);
                _SignalLongRunningRoom();

                return false;
            }

            if (admission is null)
            {
                // The job already waits in the backlog, and its newer claim now holds that place.
                return true;
            }

            // Admission is decoupled from the caller: a saturated long-running pool must not head-of-line-block a
            // sequential dispatch batch that still has ordinary-priority work to queue. A dropped admission
            // (caller cancellation or shutdown while parked, outside a drain) never runs; notAdmitted reports it.
            // Suppress ExecutionContext flow here so drain hand-backs, drop callbacks, and drop logs run on a clean
            // context rather than inheriting the queueing caller's Activity, log scopes, or ambient tenant.
            _ = _StartWithoutFlow(() => _AdmitAndStartLongRunningAsync(admission));

            return true;
        }

        // Round-robin distribution across worker queues
        var queueIndex = _GetNextQueueIndex();
        var targetQueue = _workerQueues[queueIndex];

        // Wait for capacity if needed
        await _WaitForCapacityAsync(targetQueue, capacityCancellationToken).ConfigureAwait(false);
        capacityCancellationToken.ThrowIfCancellationRequested();

        // Publish counters before the item. A worker may briefly observe a positive count before the queue item is
        // visible, but it can never dequeue an item and decrement counters that have not been incremented yet.
        var workItem = new WorkItem(
            work,
            lifetime,
            workToken,
            concurrencyGate,
            priority,
            claim: claim is { ClaimGeneration: { } generation } ? (claim.Type, claim.JobId, generation) : null
        );
        _IncrementQueuedPriority(priority);
        var newTotal = Interlocked.Increment(ref _totalQueuedTasks);
        targetQueue.Enqueue(workItem, priority);

        // Ensure we have workers to process the work
        // Check both queue count and total to avoid race conditions
        if (newTotal > 0 || !targetQueue.IsEmpty)
        {
            _EnsureWorkerAvailable();
        }

        _SignalWork();

        return true;
    }

    // Called after every change that can free backlog places, and after a refusal is recorded. Each side writes its own
    // field before it reads the other's, so at least one of them sees both. A frozen pool accepts no work, so the
    // refusal stays recorded until the pool runs again.
    private void _SignalLongRunningRoom()
    {
        if (
            _isFrozen
            || _pendingLongRunningAdmissions > _longRunningRoomThreshold
            || Interlocked.Exchange(ref _longRunningRefused, 0) == 0
        )
        {
            return;
        }

        OnLongRunningRoom?.Invoke();
    }

    private static Func<CancellationToken, Task> _WithGate(
        Func<CancellationToken, Task> work,
        SemaphoreSlim? gate,
        JobsPoolLifetime lifetime
    )
    {
        if (gate is null)
        {
            return work;
        }

        return async ct =>
        {
            // While draining, the work only hands its row back and starts no job, so it needs no permit. A wait the stop
            // cancels must still run the work: dropping it would leave the claimed row running for a charged reclaim.
            if (lifetime.IsDraining)
            {
                await work(ct).ConfigureAwait(false);
                return;
            }

            try
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsDraining)
            {
                await work(ct).ConfigureAwait(false);
                return;
            }

            try
            {
                await work(ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        };
    }

    private void _SignalWork()
    {
        // The idle worker registers itself before its last look at the queues, and the enqueuer publishes the item
        // before reading the registration, so at least one side always sees the other.
        if (Volatile.Read(ref _idleWaiters) > 0)
        {
            _workSignal.Release();
        }
    }

    // Returns true when the item may run immediately — either holding the gate's permit, or without its gate once the
    // run it was queued under drains (such work only hands its row back and needs no permit). Otherwise the item is
    // parked and the permit is handed to it by _ReleaseGate. Acquire-or-park, release-or-hand-off, and drain share one
    // lock so a release or drain can never slip between a failed acquire and the park, and parked items keep their
    // arrival order.
    private bool _TryAcquireGateOrPark(WorkItem workItem, out WorkItem executableItem)
    {
        var gate = workItem.Gate!;

        lock (_parkLock)
        {
            if (workItem.Lifetime.IsDraining)
            {
                executableItem = workItem.WithoutGate();
                return true;
            }

            if (gate.Wait(0))
            {
                executableItem = workItem;
                return true;
            }

            if (!_parked.TryGetValue(gate, out var queue))
            {
                queue = new LinkedList<WorkItem>();
                _parked[gate] = queue;
            }

            if (workItem.Claim is { } claim)
            {
                var key = (gate, claim.Type, claim.Id);
                if (_parkedClaims.TryGetValue(key, out var parked))
                {
                    // A fallback claim can supersede a parked generation. Retain that row's FIFO position while
                    // dropping the extra wrapper and its otherwise doomed admission write.
                    if (parked.Value.Claim is { } previous && claim.Generation > previous.Generation)
                    {
                        parked.Value = workItem;
                    }

                    Interlocked.Decrement(ref _totalQueuedTasks);
                    executableItem = default;
                    return false;
                }

                _parkedClaims.Add(key, queue.AddLast(workItem));
            }
            else
            {
                queue.AddLast(workItem);
            }

            _parkedCount++;
        }

        executableItem = default;
        return false;
    }

    private void _ReleaseGate(SemaphoreSlim gate)
    {
        WorkItem next;

        lock (_parkLock)
        {
            if (!_parked.TryGetValue(gate, out var queue) || queue.First is not { } first)
            {
                gate.Release();
                return;
            }

            next = first.Value;
            queue.RemoveFirst();
            if (next.Claim is { } claim)
            {
                _parkedClaims.Remove((gate, claim.Type, claim.Id));
            }

            if (queue.Count == 0)
            {
                _parked.Remove(gate);
            }

            _parkedCount--;
        }

        // The permit travels with the item, so the re-queue ignores freeze and the capacity bound: the item was
        // admitted before either applied and a drain is waiting for it.
        var handedOff = next.WithPermit();
        _IncrementQueuedPriority(handedOff.Priority);
        _workerQueues[_GetNextQueueIndex()].Enqueue(handedOff, handedOff.Priority);
        _EnsureWorkerAvailable();
        _SignalWork();
    }

    private int _GetNextQueueIndex()
    {
        // Simple round-robin without complex CAS loop. Mask the sign bit rather than Math.Abs: when the counter
        // wraps to int.MinValue after 2^31 enqueues, Math.Abs(int.MinValue) throws OverflowException (it cannot
        // represent -int.MinValue). Masking keeps the round-robin distribution and never throws.
        var index = Interlocked.Increment(ref _nextQueueIndex);
        return (index & int.MaxValue) % _maxConcurrency;
    }

    private async ValueTask _WaitForCapacityAsync(WorkerQueue queue, CancellationToken cancellationToken)
    {
        var waitCount = 0;
        while (queue.Count >= _maxCapacityPerWorker && !cancellationToken.IsCancellationRequested)
        {
            if (++waitCount > 100) // After 1 second, check if we're stuck
            {
                // Force start a worker if we're waiting too long
                _EnsureWorkerAvailable();
                waitCount = 0;
            }

            // A back-off while the pool drains its queue, not a schedule: it waits real time so a registered clock
            // that never advances cannot stall admission.
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private void _EnsureWorkerAvailable()
    {
        // Always try to maintain at least one worker
        if (_activeWorkers == 0)
        {
            _TryStartWorker();
            return;
        }

        // If there is queued work and we still have capacity, start another worker
        var totalQueued = _totalQueuedTasks;
        var activeWorkers = _activeWorkers;

        if (totalQueued > 0 && activeWorkers < _maxConcurrency)
        {
            _TryStartWorker();
        }
    }

    private void _TryStartWorker()
    {
        int activeWorkers;

        lock (_workerSlotsLock)
        {
            if (!_lifetime.TakesWork || _disposed || _activeWorkers >= _maxConcurrency)
            {
                return;
            }

            var workerId = -1;
            for (var i = 0; i < _workerTasks.Length; i++)
            {
                if (_workerTasks[i] is not null)
                {
                    continue;
                }

                workerId = i;
                break;
            }

            if (workerId < 0)
            {
                return;
            }

            activeWorkers = Interlocked.Increment(ref _activeWorkers);

            // A worker outlives the call that spawns it and runs every job it later dequeues. Started from an
            // enqueue (an HTTP request on the immediate-dispatch path), it would otherwise run all of them under
            // that caller's Activity, log scopes, culture, and ambient tenant.
            // ReSharper disable once MethodSupportsCancellation
            _workerTasks[workerId] = _StartWithoutFlow(() => Task.Run(() => _WorkerLoopAsync(workerId)));
        }

        _notifyDebounce.NotifySafely(activeWorkers);
    }

    private static Task _StartWithoutFlow(Func<Task> start)
    {
        // SuppressFlow throws when the caller already suppressed flow; the start then captures nothing anyway.
        if (ExecutionContext.IsFlowSuppressed())
        {
            return start();
        }

        using (ExecutionContext.SuppressFlow())
        {
            return start();
        }
    }

    private async Task _WorkerLoopAsync(int workerId)
    {
        var permanentlyDegraded = false;
        var retired = false;
        var lifetime = _lifetime;

        try
        {
            if (_workerStartGate is not null)
            {
                var gateToken =
                    lifetime.IsDraining && lifetime.IsCancelled && !_disposed ? CancellationToken.None : lifetime.Token;
                await _workerStartGate(workerId, gateToken).ConfigureAwait(false);
            }

            retired = await _WorkerLoopCoreAsync(workerId).ConfigureAwait(false);

            // A clean exit (idle-timeout retirement) clears the consecutive-fault streak so a recovered slot gets a
            // full backoff budget next time it faults.
            Interlocked.Exchange(ref _workerFaultCounts[workerId], 0);
        }
        catch (OperationCanceledException) when (lifetime.IsCancelled || _disposed)
        {
            // Shutdown cancelled an in-flight await inside the loop (e.g. the idle backoff delay).
            Interlocked.Exchange(ref _workerFaultCounts[workerId], 0);
        }
        // A scheduler fault must retire this slot without becoming unobserved.
        catch (Exception ex)
        {
            var consecutiveFaults = Interlocked.Increment(ref _workerFaultCounts[workerId]);
            _logger.WorkerLoopFaulted(ex, workerId);

            if (consecutiveFaults >= _MaxConsecutiveWorkerFaults)
            {
                // Stop auto-restarting a slot that keeps faulting back-to-back: a deterministic scheduler-internal
                // fault would otherwise spin (log -> backoff -> restart) forever while liveness stays green. New work
                // arriving later can still revive the slot through _EnsureWorkerAvailable.
                permanentlyDegraded = true;
                _logger.WorkerSlotPermanentlyDegraded(workerId, consecutiveFaults);
            }
            else
            {
                // The pool may have been started again since this worker began, and the back-off belongs to that run.
                lifetime = _lifetime;

                try
                {
                    await Task.Delay(_GetWorkerFaultRestartDelay(consecutiveFaults), _faultBackoffClock, lifetime.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (lifetime.IsCancelled || _disposed)
                {
                    // Shutdown cancels the restart backoff; the finally block retires the slot without restarting.
                }
            }
        }
        finally
        {
            int activeWorkers;
            bool restartWorker;

            lock (_workerSlotsLock)
            {
                _workerTasks[workerId] = null;
                activeWorkers = Interlocked.Decrement(ref _activeWorkers);
                if (retired)
                {
                    _retiringWorkers--;
                }

                restartWorker = !permanentlyDegraded && _totalQueuedTasks > 0 && _lifetime.TakesWork && !_disposed;
            }

            _notifyDebounce.NotifySafely(activeWorkers);

            if (restartWorker)
            {
                _EnsureWorkerAvailable();
            }
        }
    }

    private static TimeSpan _GetWorkerFaultRestartDelay(int consecutiveFaults)
    {
        // Exponential backoff from the base delay, doubling per consecutive fault, capped at the ceiling.
        // consecutiveFaults is >= 1 here, so the first fault waits exactly the base delay.
        var exponent = Math.Min(consecutiveFaults - 1, 30);
        var delayMs = _WorkerFaultRestartDelay.TotalMilliseconds * Math.Pow(2, exponent);
        var cappedMs = Math.Min(delayMs, _MaxWorkerFaultRestartDelay.TotalMilliseconds);

        return TimeSpan.FromMilliseconds(cappedMs);
    }

    // Returns true when the worker retired idle, holding a retirement reservation the caller releases.
    private async Task<bool> _WorkerLoopCoreAsync(int workerId)
    {
        var lastWorkTimestamp = _timeProvider.GetTimestamp();
        var localQueue = _workerQueues[workerId];
        var consecutiveStealFailures = 0;

        while (!_disposed)
        {
            // Read once a pass: a pool that was started again goes on under its new run with the workers it still has.
            var lifetime = _lifetime;
            if (!lifetime.TakesWork)
            {
                return false;
            }

            var foundWork = false;

            // Check each priority lane across the pool before falling through to a lower lane. A local low-priority
            // item must not jump ahead of high-priority work queued on another worker.
            if (_TryDequeueWork(workerId, localQueue, out var workItem))
            {
                foundWork = true;
                consecutiveStealFailures = 0;
            }
            else
            {
                consecutiveStealFailures++;
            }

            if (foundWork)
            {
                lastWorkTimestamp = _timeProvider.GetTimestamp();

                if (
                    workItem.Gate is not null
                    && !workItem.HoldsPermit
                    && !_TryAcquireGateOrPark(workItem, out workItem)
                )
                {
                    // Parked behind a full gate: the slot stays free for other functions' work.
                    continue;
                }

                await _ExecuteWorkAsync(workItem).ConfigureAwait(false);
            }
            else
            {
                if (lifetime.IsCancelled)
                {
                    return false;
                }

                // No work found - check if we should exit
                if (_timeProvider.GetElapsedTime(lastWorkTimestamp) > _idleWorkerTimeout)
                {
                    // Check ALL queues for any remaining work before exiting
                    var anyWorkRemaining = false;
                    for (var i = 0; i < _maxConcurrency; i++)
                    {
                        if (!_workerQueues[i].IsEmpty)
                        {
                            anyWorkRemaining = true;
                            break;
                        }
                    }

                    // Only exit if there's really no work and we have minimum workers
                    if (!anyWorkRemaining && _totalQueuedTasks == 0 && _TryReserveRetirement())
                    {
                        return true;
                    }

                    // Reset timer if we need to stay
                    lastWorkTimestamp = _timeProvider.GetTimestamp();
                }

                if (consecutiveStealFailures > 3)
                {
                    await _WaitForWorkAsync(lastWorkTimestamp, lifetime.Token).ConfigureAwait(false);
                }
                else
                {
                    await Task.Yield();
                }
            }
        }

        return false;
    }

    // The pool keeps at least one worker: a worker may retire only while another stays that is not retiring too.
    private bool _TryReserveRetirement()
    {
        lock (_workerSlotsLock)
        {
            if (_activeWorkers - _retiringWorkers <= 1)
            {
                return false;
            }

            _retiringWorkers++;
            return true;
        }
    }

    // Parks the idle worker until an enqueue signals it or the idle timeout is due, so an idle host does not wake.
    // The timeout still matters: it is how a spare worker notices it may retire, and the last worker re-evaluates
    // on the same cadence.
    private async Task _WaitForWorkAsync(long lastWorkTimestamp, CancellationToken lifetimeToken)
    {
        Interlocked.Increment(ref _idleWaiters);

        try
        {
            if (_queuedHighPriority + _queuedNormalPriority + _queuedLowPriority > 0)
            {
                // An item was published after the dequeue attempt but before this worker registered as idle.
                await Task.Yield();
                return;
            }

            var remaining = _idleWorkerTimeout - _timeProvider.GetElapsedTime(lastWorkTimestamp);
            var maxWait = TimeSpan.FromDays(1);
            var minWait = TimeSpan.FromMilliseconds(1);
            var timeout =
                remaining <= TimeSpan.Zero ? minWait
                : remaining >= maxWait ? maxWait
                : remaining + minWait;
            if (timeout > maxWait)
            {
                timeout = maxWait;
            }

            using var timeoutCts = new CancellationTokenSource(timeout, _timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, lifetimeToken);

            try
            {
                await _workSignal.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The idle timeout elapsed or the run ended; the loop reads which, and takes what is still queued
                // first.
            }
        }
        finally
        {
            Interlocked.Decrement(ref _idleWaiters);
        }
    }

    private bool _TryDequeueWork(int workerId, WorkerQueue localQueue, out WorkItem workItem)
    {
        foreach (var priority in WorkerQueue.OrderedPriorities)
        {
            if (_GetQueuedPriorityCount(priority) == 0)
            {
                continue;
            }

            if (localQueue.TryDequeue(priority, out workItem))
            {
                _DecrementQueuedPriority(priority);
                return true;
            }

            var startIndex = (workerId + 1) % _maxConcurrency;
            for (var i = 0; i < _maxConcurrency - 1; i++)
            {
                var victimIndex = (startIndex + i) % _maxConcurrency;
                if (victimIndex == workerId)
                {
                    continue;
                }

                if (_workerQueues[victimIndex].TryDequeue(priority, out workItem))
                {
                    _DecrementQueuedPriority(priority);
                    return true;
                }
            }
        }

        workItem = default;
        return false;
    }

    private async Task _ExecuteWorkAsync(WorkItem workItem)
    {
        // Move the item from queued to active without exposing a false-idle gap to drains.
        Interlocked.Increment(ref _activeTasks);
        Interlocked.Decrement(ref _totalQueuedTasks);

        try
        {
            // Once its run drains, an item still runs after its token is cancelled: every Jobs work item checks the
            // drain before it starts a job and hands its row back instead. Skipping it would leave the row claimed
            // until its lease lapses.
            if (
                workItem.Lifetime.IsDraining
                || (!workItem.UserToken.IsCancellationRequested && !workItem.Lifetime.IsCancelled)
            )
            {
                var task = workItem.Work(workItem.UserToken);

                if (task == null)
                {
                    return;
                }

                await task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected - task was cancelled
        }
        // The worker thread keeps running even if a task fails.
        catch (Exception exception)
        {
            // Swallowed to keep the worker alive, but NEVER silently: everything after the admission's claim
            // check is unprotected user-visible machinery (terminal-status writes, skip stamps, child recursion)
            // — a vanished failure here means a job re-runs after lease lapse with zero log lines connecting the
            // two runs.
            _logger.WorkItemFaulted(exception);
        }
        finally
        {
            Interlocked.Decrement(ref _activeTasks);

            if (workItem.Gate is not null)
            {
                _ReleaseGate(workItem.Gate);
            }
        }
    }

    // Returns false when the backlog is full. A null admission means the job already waits: the newer of its two claims
    // keeps the place, and the older one could not start anyway, because the store checks the claim's generation.
    private bool _TryParkLongRunning(LongRunningWork work, out LongRunningAdmission? admission)
    {
        admission = null;

        lock (_parkLock)
        {
            if (
                work.Claim is { } claim
                && _waitingLongRunningClaims.TryGetValue((claim.Type, claim.Id), out var waiting)
                // The place of a claim from a stopped run is going away: its wait ends to hand the row back.
                && ReferenceEquals(waiting.Work.Lifetime, work.Lifetime)
            )
            {
                // Refusing the newer claim at a full backlog would hand the row back while the waiting copy no longer
                // owns it, so nothing would start the job until the backlog has room again.
                if (waiting.Work.Claim is { } previous && claim.Generation > previous.Generation)
                {
                    waiting.Work = work;
                }

                return true;
            }

            // Bound the detached admission backlog at two parked jobs per slot. Beyond the cap the admission is
            // rejected outright and the caller decides what happens to its claim through notAdmitted.
            if (Interlocked.Increment(ref _pendingLongRunningAdmissions) > _maxPendingLongRunningAdmissions)
            {
                Interlocked.Decrement(ref _pendingLongRunningAdmissions);

                return false;
            }

            admission = new LongRunningAdmission { Work = work };

            if (work.Claim is { } parked)
            {
                _waitingLongRunningClaims[(parked.Type, parked.Id)] = admission;
            }

            // Reserve the outstanding-operation count synchronously so a disposal that starts after QueueAsync
            // returns cannot dispose the slot semaphore before the detached admission observes it.
            Interlocked.Increment(ref _outstandingLongRunningOperations);

            return true;
        }
    }

    // Ends the wait of an admission and returns the claim that holds its place now. Returns null when the wait must go
    // on: the caller that cancelled it belongs to a claim that a newer one has replaced.
    private LongRunningWork? _TryEndLongRunningWait(
        LongRunningAdmission admission,
        LongRunningWork waitedFor,
        bool dropped
    )
    {
        lock (_parkLock)
        {
            if (dropped && !ReferenceEquals(admission.Work, waitedFor) && !waitedFor.Lifetime.IsCancelled)
            {
                return null;
            }

            if (
                admission.Work.Claim is { } claim
                && _waitingLongRunningClaims.TryGetValue((claim.Type, claim.Id), out var holder)
                && ReferenceEquals(holder, admission)
            )
            {
                _waitingLongRunningClaims.Remove((claim.Type, claim.Id));
            }

            return admission.Work;
        }
    }

    private async Task _AdmitAndStartLongRunningAsync(LongRunningAdmission admission)
    {
        var drained = false;
        var yielded = false;
        bool dropped;
        LongRunningWork? admittedWork;

        do
        {
            // Read without the lock: _TryEndLongRunningWait notices a replacement that this read missed.
            var waitedFor = admission.Work;
            dropped = false;

#pragma warning disable ERP022 // A detached admission has no caller to observe faults; dropping it lets the reclaim sweep recover the job.
            try
            {
                using var admissionCts = CancellationTokenSource.CreateLinkedTokenSource(
                    waitedFor.CapacityCancellationToken,
                    waitedFor.Lifetime.Token
                );
                var waitTask = _longRunningSlots.WaitAsync(admissionCts.Token);
                if (!waitTask.IsCompleted)
                {
                    yielded = true;
                }

                await waitTask.ConfigureAwait(false);
                // Counted active before the backlog slot is freed, so a drain never sees a gap between the two.
                Interlocked.Increment(ref _activeTasks);
            }
            catch when (waitedFor.Lifetime.IsDraining)
            {
                // The stop cancelled the wait, but the work still has a claimed row to hand back.
                drained = true;
                Interlocked.Increment(ref _activeTasks);
            }
            catch
            {
                dropped = true;
            }
#pragma warning restore ERP022

            admittedWork = _TryEndLongRunningWait(admission, waitedFor, dropped);
        } while (admittedWork is null);

        // If WaitAsync completed synchronously (e.g. a concurrent drain, cancellation, or slot release raced
        // between admission and WaitAsync), we are still on the queueing caller's thread inside SuppressFlow.
        // Force a yield onto the thread pool while flow is suppressed so drop logs, drain hand-backs, and
        // notAdmitted callbacks never observe the caller's ExecutionContext, AsyncLocal, or Activity.Current.
        if (!yielded)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }

        // The slot can come to a claim whose caller has given up: the wait may have watched the caller of the claim
        // that this one replaced. During a drain the work runs anyway, because it only hands its row back.
        if (
            !dropped
            && !drained
            && !admittedWork.Lifetime.IsDraining
            && admittedWork.CapacityCancellationToken.IsCancellationRequested
        )
        {
            dropped = true;
            Interlocked.Decrement(ref _activeTasks);
            _longRunningSlots.Release();
        }

        var (work, notAdmitted, _, lifetime, _, executionCancellationToken) = admittedWork;

        if (dropped)
        {
            Interlocked.Decrement(ref _outstandingLongRunningOperations);
            _logger.LongRunningAdmissionDropped(_pendingLongRunningAdmissions, _maxPendingLongRunningAdmissions);
            _TryDisposeLongRunningSlots();
        }

        // The waiter has resolved either way; free its backlog slot (running work is bounded by the slot semaphore,
        // not the admission backlog).
        Interlocked.Decrement(ref _pendingLongRunningAdmissions);
        _SignalLongRunningRoom();

        if (drained)
        {
            await _HandBackDrainedLongRunningWorkAsync(work, executionCancellationToken).ConfigureAwait(false);
            return;
        }

        if (dropped)
        {
            await _ReportNotAdmittedAsync(notAdmitted).ConfigureAwait(false);
            return;
        }

        try
        {
            // Start the dedicated thread on a clean context so the job does not inherit the queueing caller's
            // Activity, log scopes, or ambient tenant; the job's tenant comes from its persisted TenantId.
            _ = _StartWithoutFlow(() =>
                Task
                    .Factory.StartNew(
                        () => _ExecuteLongRunningWorkAsync(work, lifetime, executionCancellationToken),
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default
                    )
                    .Unwrap()
            );
        }
#pragma warning disable ERP022 // A detached start has no caller to observe faults; the catch releases the slot and counters instead.
        catch
        {
            Interlocked.Decrement(ref _activeTasks);
            _longRunningSlots.Release();
            Interlocked.Decrement(ref _outstandingLongRunningOperations);
            _TryDisposeLongRunningSlots();
        }
#pragma warning restore ERP022
    }

    /// <summary>One claim's work for the long-running lane, with the tokens of the caller that queued it.</summary>
    private sealed record LongRunningWork(
        Func<CancellationToken, Task> Run,
        Func<Task>? NotAdmitted,
        (JobType Type, Guid Id, long Generation)? Claim,
        JobsPoolLifetime Lifetime,
        CancellationToken CapacityCancellationToken,
        CancellationToken ExecutionCancellationToken
    );

    /// <summary>A place in the long-running backlog. A newer claim of the same job replaces its work.</summary>
    private sealed class LongRunningAdmission
    {
        public required LongRunningWork Work { get; set; }
    }

    // A hand-back fault is logged, never thrown: the detached lane has no caller to surface it to, and a throw from
    // the cap path would tell the caller the work was not accepted when it was.
    private async Task _ReportNotAdmittedAsync(Func<Task>? notAdmitted)
    {
        if (notAdmitted is null)
        {
            return;
        }

        try
        {
            await notAdmitted().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.WorkItemFaulted(exception);
        }
    }

    // Runs work whose slot wait the stop cancelled. It holds no slot and needs none: a draining work item starts no job
    // and only hands its claimed row back, which is brief enough to run on the admission's own continuation.
    private async Task _HandBackDrainedLongRunningWorkAsync(
        Func<CancellationToken, Task> work,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await work(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected - task was cancelled
        }
        catch (Exception exception)
        {
            _logger.WorkItemFaulted(exception);
        }
        finally
        {
            Interlocked.Decrement(ref _outstandingLongRunningOperations);
            Interlocked.Decrement(ref _activeTasks);
            _TryDisposeLongRunningSlots();
        }
    }

    private async Task _ExecuteLongRunningWorkAsync(
        Func<CancellationToken, Task> work,
        JobsPoolLifetime lifetime,
        CancellationToken cancellationToken
    )
    {
        try
        {
            if (lifetime.IsDraining || (!cancellationToken.IsCancellationRequested && !lifetime.IsCancelled))
            {
                await work(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected - task was cancelled
        }
        // The scheduler keeps running even if task execution throws.
        catch (Exception exception)
        {
            // Swallowed to keep the dedicated thread alive, but never silently (see _ExecuteWorkAsync).
            _logger.WorkItemFaulted(exception);
        }
        finally
        {
            _longRunningSlots.Release();
            Interlocked.Decrement(ref _outstandingLongRunningOperations);
            Interlocked.Decrement(ref _activeTasks);
            _TryDisposeLongRunningSlots();
        }
    }

    /// <summary>
    /// Freezes the scheduler - prevents new tasks from being queued.
    /// </summary>
    public void Freeze()
    {
        _isFrozen = true;
    }

    /// <summary>
    /// Resumes the scheduler - allows new tasks to be queued again. After a stop the pool gets a new run, so work
    /// queued from now on runs; work still queued from the stopped run goes on handing its row back.
    /// </summary>
    public void Resume()
    {
        JobsPoolLifetime? ended = null;

        lock (_parkLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_lifetime.IsDraining || _lifetime.IsCancelled)
            {
                ended = _lifetime;
                _lifetime = new JobsPoolLifetime();
            }

            _isFrozen = false;
        }

        // A stop has cancelled its run by the time it returns. Cancelling here too covers a stop that failed before it
        // got there: an idle worker parked on that run would otherwise miss the end of the new one.
        ended?.Cancel();

        // The backlog may have emptied while the pool was frozen, and then no later admission would signal it.
        _SignalLongRunningRoom();
    }

    /// <summary>
    /// Starts a graceful drain: the scheduler accepts no new work, and work already queued must not start a job.
    /// Each work item reads <see cref="IsDraining"/> before it starts one and hands its row back uncharged instead,
    /// so the drain waits only for jobs that were already running.
    /// </summary>
    public void BeginDrain()
    {
        List<WorkItem>? drained = null;

        lock (_parkLock)
        {
            _lifetime.BeginDrain();
            _isFrozen = true;

            if (_parked.Count > 0)
            {
                drained = [.. _parked.Values.SelectMany(static queue => queue)];

                _parked.Clear();
                _parkedClaims.Clear();
                _parkedCount = 0;
            }
        }

        if (drained is null)
        {
            return;
        }

        foreach (var item in drained)
        {
            // The item belongs to the drained run, so a worker takes it without a permit even when the pool has been
            // started again by then. _totalQueuedTasks already counts parked items.
            _IncrementQueuedPriority(item.Priority);
            _workerQueues[_GetNextQueueIndex()].Enqueue(item, item.Priority);
            _EnsureWorkerAvailable();
            _SignalWork();
        }
    }

    /// <summary>
    /// Gets whether the scheduler is currently frozen.
    /// </summary>
    public bool IsFrozen => _isFrozen;

    /// <summary>
    /// Gets whether a graceful stop is draining the scheduler; queued work must not start a job while it is.
    /// </summary>
    public bool IsDraining => _lifetime.IsDraining;

    /// <summary>
    /// Gets the current number of active logical workers.
    /// </summary>
    public int ActiveWorkers => _activeWorkers;

    /// <summary>
    /// Gets the current total number of queued tasks.
    /// </summary>
    public int TotalQueuedTasks => _totalQueuedTasks;

    /// <summary>
    /// Gets the number of queued tasks waiting for their function's concurrency permit. They are included in
    /// <see cref="TotalQueuedTasks"/>.
    /// </summary>
    public int ParkedTasks => _parkedCount;

    /// <summary>
    /// Gets the current number of active task executions.
    /// </summary>
    public int ActiveTasks => _activeTasks;

    /// <summary>
    /// Gets whether the scheduler has been disposed.
    /// </summary>
    public bool IsDisposed => _disposed;

    /// <summary>
    /// Gets diagnostic information about the scheduler state.
    /// </summary>
    public string GetDiagnostics()
    {
        var builder = new StringBuilder();
        builder.Append("=== Jobs Work-Stealing Scheduler ===\n");
        builder.Append(
            CultureInfo.InvariantCulture,
            $"Status: {(_isFrozen ? "FROZEN" : (_disposed ? "DISPOSED" : "ACTIVE"))}\n"
        );
        builder.Append(CultureInfo.InvariantCulture, $"Workers: {_activeWorkers}/{_maxConcurrency}\n");
        builder.Append(CultureInfo.InvariantCulture, $"Active Tasks: {_activeTasks}\n");
        builder.Append(CultureInfo.InvariantCulture, $"Total Queued (counter): {_totalQueuedTasks}\n");
        builder.Append(CultureInfo.InvariantCulture, $"Parked behind function gates: {_parkedCount}\n\n");
        builder.Append("Queue Distribution:\n");

        var totalInQueues = 0;
        for (var i = 0; i < _maxConcurrency; i++)
        {
            var count = _workerQueues[i].Count;
            totalInQueues += count;
            if (count > 0)
            {
                builder.Append(CultureInfo.InvariantCulture, $"  Queue[{i}]: {count} tasks\n");
            }
        }

        if (totalInQueues == 0)
        {
            builder.Append("  All queues empty\n");
        }
        else
        {
            builder.Append(CultureInfo.InvariantCulture, $"  Total in queues: {totalInQueues}\n");
        }

        // Discrepancy check
        if (totalInQueues + _parkedCount != _totalQueuedTasks)
        {
            builder.Append(
                CultureInfo.InvariantCulture,
                $"\n⚠️ DISCREPANCY: Counter shows {_totalQueuedTasks} but queues have {totalInQueues} tasks!\n"
            );
        }

        return builder.ToString();
    }

    /// <summary>
    /// Waits for all currently running tasks to complete.
    /// </summary>
    public async Task<bool> WaitForRunningTasksAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        // The drain bound and its poll wait for running work, so both run on the system clock, matching the host
        // stop budget that calls this; a registered clock that never advances must not stall a shutdown.
        var started = TimeProvider.System.GetTimestamp();

        Interlocked.Increment(ref _activeDrainWaiters);
        try
        {
            // A long-running admission still waiting for a slot holds a claimed row it must hand back while draining.
            while (_totalQueuedTasks > 0 || _activeTasks > 0 || _pendingLongRunningAdmissions > 0)
            {
                if (_disposalCompleted)
                {
                    return false;
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (timeout.HasValue && TimeProvider.System.GetElapsedTime(started) > timeout.Value)
                {
                    return false; // Timeout
                }

                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, cancellationToken)
                    .ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            Interlocked.Decrement(ref _activeDrainWaiters);
        }
    }

    internal Task CancelExecutionsAsync()
    {
        return _lifetime.CancelAsync();
    }

    public async ValueTask DisposeAsync()
    {
        JobsPoolLifetime lifetime;

        lock (_parkLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isFrozen = true; // Prevent new tasks
            lifetime = _lifetime;
        }

        await lifetime.CancelAsync().ConfigureAwait(false);
        // The disposal bound waits for workers to stop, so it runs on the system clock like the drain above.
        var shutdownStarted = TimeProvider.System.GetTimestamp();

        Task[] workerTasks;
        lock (_workerSlotsLock)
        {
            workerTasks = new Task[_workerTasks.Length];
            var count = 0;

            foreach (var workerTask in _workerTasks)
            {
                if (workerTask is not null)
                {
                    workerTasks[count++] = workerTask;
                }
            }

            if (count != workerTasks.Length)
            {
                Array.Resize(ref workerTasks, count);
            }
        }

        try
        {
            var remaining = _ShutdownBound - TimeProvider.System.GetElapsedTime(shutdownStarted);
            if (remaining > TimeSpan.Zero)
            {
                await Task.WhenAll(workerTasks)
                    .WaitAsync(remaining, TimeProvider.System, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (TimeoutException)
        {
            // Preserve bounded shutdown when user work ignores cancellation.
        }

        while (
            (_activeTasks > 0 || _pendingLongRunningAdmissions > 0)
            && TimeProvider.System.GetElapsedTime(shutdownStarted) < _ShutdownBound
        )
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, CancellationToken.None)
                .ConfigureAwait(false);
        }

        _disposalCompleted = true;
        _notifyDebounce.Dispose();
        _TryDisposeLongRunningSlots();
        // The lifetime stays readable and cancelled by design: StopAsync and ExecutionCancellationToken readers can
        // still be running after DisposeAsync returns (a raced host dispose loses exactly that way).
    }

    private void _TryDisposeLongRunningSlots()
    {
        if (!_disposed || _outstandingLongRunningOperations != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _longRunningSlotsDisposed, 1) == 0)
        {
            _longRunningSlots.Dispose();
        }
    }

    private int _GetQueuedPriorityCount(JobPriority priority)
    {
        return priority switch
        {
            JobPriority.High => _queuedHighPriority,
            JobPriority.Low => _queuedLowPriority,
            _ => _queuedNormalPriority,
        };
    }

    private void _IncrementQueuedPriority(JobPriority priority)
    {
        if (priority == JobPriority.High)
        {
            Interlocked.Increment(ref _queuedHighPriority);
        }
        else if (priority == JobPriority.Low)
        {
            Interlocked.Increment(ref _queuedLowPriority);
        }
        else
        {
            Interlocked.Increment(ref _queuedNormalPriority);
        }
    }

    private void _DecrementQueuedPriority(JobPriority priority)
    {
        if (priority == JobPriority.High)
        {
            Interlocked.Decrement(ref _queuedHighPriority);
        }
        else if (priority == JobPriority.Low)
        {
            Interlocked.Decrement(ref _queuedLowPriority);
        }
        else
        {
            Interlocked.Decrement(ref _queuedNormalPriority);
        }
    }

    private sealed class WorkerQueue
    {
        public static readonly JobPriority[] OrderedPriorities =
        [
            JobPriority.High,
            JobPriority.Normal,
            JobPriority.Low,
        ];

        private readonly ConcurrentQueue<WorkItem> _high = new();
        private readonly ConcurrentQueue<WorkItem> _normal = new();
        private readonly ConcurrentQueue<WorkItem> _low = new();
        private int _count;

        public int Count => _count;

        public bool IsEmpty => _count == 0;

        public void Enqueue(WorkItem workItem, JobPriority priority)
        {
            Interlocked.Increment(ref _count);
            _GetQueue(priority).Enqueue(workItem);
        }

        public bool TryDequeue(JobPriority priority, out WorkItem workItem)
        {
            if (!_GetQueue(priority).TryDequeue(out workItem))
            {
                return false;
            }

            Interlocked.Decrement(ref _count);
            return true;
        }

        private ConcurrentQueue<WorkItem> _GetQueue(JobPriority priority)
        {
            return priority switch
            {
                JobPriority.High => _high,
                JobPriority.Low => _low,
                _ => _normal,
            };
        }
    }
}

internal static partial class JobsTaskSchedulerLog
{
    [LoggerMessage(
        EventId = 3300,
        EventName = "JobsWorkerLoopFaulted",
        Level = LogLevel.Error,
        Message = "Jobs worker slot {WorkerId} faulted outside user work; restart is rate-limited."
    )]
    internal static partial void WorkerLoopFaulted(this ILogger logger, Exception exception, int workerId);

    [LoggerMessage(
        EventId = 3304,
        EventName = "JobsWorkItemFaulted",
        Level = LogLevel.Error,
        Message = "A jobs work item faulted past the execution handler's own error handling; the worker continues. "
            + "If this was a terminal-status write the job may re-run after its lease lapses."
    )]
    internal static partial void WorkItemFaulted(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 3301,
        EventName = "JobsWorkerSlotPermanentlyDegraded",
        Level = LogLevel.Critical,
        Message = "Jobs worker slot {WorkerId} degraded after {ConsecutiveFaults} consecutive faults; auto-restart stopped until new work arrives."
    )]
    internal static partial void WorkerSlotPermanentlyDegraded(
        this ILogger logger,
        int workerId,
        int consecutiveFaults
    );

    [LoggerMessage(
        EventId = 3302,
        EventName = "JobsLongRunningAdmissionRejected",
        Level = LogLevel.Debug,
        Message = "Long-running admission rejected at backlog cap ({PendingAdmissions}/{MaxPendingAdmissions} parked); an immediate run's claim is handed back, and a scheduler claim is re-dispatched by the reclaim sweep when its pickup lease lapses."
    )]
    internal static partial void LongRunningAdmissionRejected(
        this ILogger logger,
        int pendingAdmissions,
        int maxPendingAdmissions
    );

    [LoggerMessage(
        EventId = 3303,
        EventName = "JobsLongRunningAdmissionDropped",
        Level = LogLevel.Debug,
        Message = "Parked long-running admission dropped by cancellation or shutdown ({PendingAdmissions}/{MaxPendingAdmissions} parked); an immediate run's claim is handed back, and a scheduler claim is recovered by the reclaim sweep when its pickup lease lapses."
    )]
    internal static partial void LongRunningAdmissionDropped(
        this ILogger logger,
        int pendingAdmissions,
        int maxPendingAdmissions
    );
}
