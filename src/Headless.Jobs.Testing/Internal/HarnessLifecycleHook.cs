// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs.Internal;

namespace Headless.Jobs.Testing.Internal;

/// <summary>
/// Tracks in-flight execution tasks and armed in-process retry timers so
/// <see cref="JobWorkflowTestHarness.RunUntilIdleAsync"/> can settle deterministically without wall-clock sleeps,
/// polling, or racing Polly's timer registration.
/// </summary>
internal sealed class HarnessLifecycleHook : IJobsExecutionLifecycleHook
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, TimeSpan> _pendingRetryDelays = [];
    private readonly Dictionary<Guid, DateTimeOffset> _parkedRetryWakeAt = [];
    private readonly List<Task> _activeTasks = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void TrackExecution(Task executionTask)
    {
        lock (_gate)
        {
            _activeTasks.Add(executionTask);
        }

        _ = executionTask.ContinueWith(
            static (completed, state) => ((HarnessLifecycleHook)state!)._OnTaskCompleted(completed),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    public void OnRetryDelayStarted(Guid jobId, TimeSpan delay)
    {
        // Do not mark the job as parked yet: Polly invokes OnRetry before calling TimeProvider.CreateTimer.
        // OnTimerCreated promotes this entry once FakeTimeProvider has armed the timer.
        _Mutate(() => _pendingRetryDelays[jobId] = delay);
    }

    public void OnTimerCreated(TimeSpan dueTime, DateTimeOffset wakeAt)
    {
        _Mutate(() =>
        {
            foreach (var (jobId, expectedDelay) in _pendingRetryDelays)
            {
                if (expectedDelay == dueTime)
                {
                    _pendingRetryDelays.Remove(jobId);
                    _parkedRetryWakeAt[jobId] = wakeAt;
                    return;
                }
            }
        });
    }

    public void OnRetryDelayCompleted(Guid jobId)
    {
        _Mutate(() =>
        {
            _pendingRetryDelays.Remove(jobId);
            _parkedRetryWakeAt.Remove(jobId);
        });
    }

    public DateTimeOffset? GetNextParkedRetryWakeAt(DateTimeOffset now)
    {
        lock (_gate)
        {
            _PruneCompletedLocked();
            DateTimeOffset? earliest = null;
            foreach (var wakeAt in _parkedRetryWakeAt.Values)
            {
                if (wakeAt > now && (earliest is null || wakeAt < earliest.Value))
                {
                    earliest = wakeAt;
                }
            }

            return earliest;
        }
    }

    /// <summary>
    /// Waits until every tracked execution task has either completed or is parked on an armed retry timer whose wake
    /// instant lies strictly in the future of <paramref name="getNow"/>.
    /// </summary>
    public async Task WaitForActiveProgressToSettleAsync(
        Func<DateTimeOffset> getNow,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                _PruneCompletedLocked();
                if (_activeTasks.Count == 0)
                {
                    return;
                }

                var now = getNow();
                var futureParkedCount = 0;
                foreach (var wakeAt in _parkedRetryWakeAt.Values)
                {
                    if (wakeAt > now)
                    {
                        futureParkedCount++;
                    }
                }

                // Every active root task that has not completed is parked waiting for a future clock advance, and no
                // retry is still in the window between OnRetry and CreateTimer.
                if (_pendingRetryDelays.Count == 0 && _activeTasks.Count <= futureParkedCount)
                {
                    return;
                }

                signal = _changed.Task;
            }

            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task[] SnapshotActiveTasks()
    {
        lock (_gate)
        {
            _PruneCompletedLocked();
            return [.. _activeTasks];
        }
    }

    private void _OnTaskCompleted(Task completed)
    {
        _Mutate(() =>
        {
            _activeTasks.Remove(completed);
            _PruneCompletedLocked();
            if (_activeTasks.Count == 0)
            {
                _pendingRetryDelays.Clear();
                _parkedRetryWakeAt.Clear();
            }
        });
    }

    private void _PruneCompletedLocked()
    {
        for (var i = _activeTasks.Count - 1; i >= 0; i--)
        {
            if (_activeTasks[i].IsCompleted)
            {
                _activeTasks.RemoveAt(i);
            }
        }
    }

    private void _Mutate(Action mutation)
    {
        TaskCompletionSource toComplete;
        lock (_gate)
        {
            mutation();
            toComplete = _changed;
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        toComplete.TrySetResult();
    }
}
