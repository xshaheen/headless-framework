// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs.Internal;

namespace Headless.Jobs.Testing.Internal;

/// <summary>
/// Tracks active job executions (by job ID, including children launched alongside or recursively from a root),
/// armed in-process retry timers, and armed lease-renewal timers so <see cref="JobWorkflowTestHarness"/> can settle
/// and advance simulated time deterministically without wall-clock sleeps or polling.
/// </summary>
internal sealed class HarnessLifecycleHook : IJobsExecutionLifecycleHook
{
    private readonly Lock _gate = new();
    private readonly HashSet<Guid> _pendingRootStarts = [];
    private readonly Dictionary<Guid, int> _executingJobIds = [];
    private readonly Dictionary<Guid, TimeSpan> _pendingRetryDelays = [];
    private readonly Dictionary<Guid, DateTimeOffset> _parkedRetryWakeAt = [];
    private readonly Dictionary<Guid, TimeSpan> _pendingRenewalDelays = [];
    private readonly Dictionary<Guid, DateTimeOffset> _armedRenewalWakeAt = [];
    private readonly List<Task> _activeTasks = [];
    private readonly List<CrashScript> _crashScripts = [];
    private Action<JobContext>? _crashCallback;
    private HarnessStubRegistry? _stubRegistry;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void AttachCrashCallback(Action<JobContext> crashCallback)
    {
        lock (_gate)
        {
            _crashCallback = crashCallback;
        }
    }

    internal void AttachStubRegistry(HarnessStubRegistry stubRegistry)
    {
        lock (_gate)
        {
            _stubRegistry = stubRegistry;
        }
    }

    public Func<JobContext, CancellationToken, ValueTask>? TryResolveHandlerOverride(JobContext context)
    {
        HarnessStubRegistry? registry;
        lock (_gate)
        {
            registry = _stubRegistry;
        }

        return registry is not null && registry.TryResolve(context, out var stub) ? stub : null;
    }

    internal void AddCrashScript(
        HarnessCrashPoint point,
        Guid? jobId,
        string? label,
        string? functionName,
        int onAttempt
    )
    {
        lock (_gate)
        {
            _crashScripts.Add(new CrashScript(point, jobId, label, functionName, onAttempt));
        }
    }

    internal void ClearCrashScripts()
    {
        lock (_gate)
        {
            _crashScripts.Clear();
        }
    }

    public void OnBeforeStaticCompensationArm(JobContext context) =>
        _TriggerMatchingCrash(HarnessCrashPoint.BeforeArming, context);

    public void OnAfterStaticCompensationArm(JobContext context) =>
        _TriggerMatchingCrash(HarnessCrashPoint.AfterArming, context);

    internal void CheckCrashAfterEffect(JobContext context) =>
        _TriggerMatchingCrash(HarnessCrashPoint.AfterEffect, context);

    private void _TriggerMatchingCrash(HarnessCrashPoint point, JobContext context)
    {
        Action<JobContext>? trigger = null;

        lock (_gate)
        {
            for (var i = 0; i < _crashScripts.Count; i++)
            {
                var script = _crashScripts[i];
                if (script.Point != point || script.OnAttempt != context.RetryCount)
                {
                    continue;
                }

                var matched =
                    (script.JobId is { } id && id == context.Id)
                    || (
                        script.Label is { } lbl
                        && !context.IsCompensationJob
                        && string.Equals(lbl, context.StepName, StringComparison.Ordinal)
                    )
                    || (
                        script.FunctionName is { } fn
                        && string.Equals(fn, context.FunctionName, StringComparison.Ordinal)
                    );

                if (matched)
                {
                    _crashScripts.RemoveAt(i);
                    trigger = _crashCallback;
                    break;
                }
            }
        }

        trigger?.Invoke(context);
    }

    internal enum HarnessCrashPoint
    {
        BeforeArming,
        AfterArming,
        AfterEffect,
    }

    private sealed record CrashScript(
        HarnessCrashPoint Point,
        Guid? JobId,
        string? Label,
        string? FunctionName,
        int OnAttempt
    );

    public void TrackExecution(Guid rootJobId, Task executionTask)
    {
        _Mutate(() =>
        {
            _activeTasks.Add(executionTask);
            if (!_executingJobIds.ContainsKey(rootJobId))
            {
                _pendingRootStarts.Add(rootJobId);
            }
        });

        _ = executionTask.ContinueWith(
            static (completed, state) =>
            {
                var (hook, jobId) = ((HarnessLifecycleHook, Guid))state!;
                hook._OnTaskCompleted(completed, jobId);
            },
            (this, rootJobId),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    public void OnExecutionStarted(Guid jobId)
    {
        _Mutate(() =>
        {
            _pendingRootStarts.Remove(jobId);
            _executingJobIds[jobId] = _executingJobIds.GetValueOrDefault(jobId) + 1;
        });
    }

    public void OnExecutionFinished(Guid jobId)
    {
        _Mutate(() =>
        {
            _pendingRootStarts.Remove(jobId);

            if (_executingJobIds.TryGetValue(jobId, out var count))
            {
                if (count <= 1)
                {
                    _executingJobIds.Remove(jobId);
                    _pendingRetryDelays.Remove(jobId);
                    _parkedRetryWakeAt.Remove(jobId);
                }
                else
                {
                    _executingJobIds[jobId] = count - 1;
                }
            }
        });
    }

    public void OnRetryDelayStarted(Guid jobId, TimeSpan delay)
    {
        // Do not mark the job as parked yet: Polly invokes OnRetry before calling TimeProvider.CreateTimer.
        // OnTimerCreated promotes this entry once FakeTimeProvider has armed the timer.
        _Mutate(() => _pendingRetryDelays[jobId] = delay);
    }

    public void OnRetryDelayCompleted(Guid jobId)
    {
        _Mutate(() =>
        {
            _pendingRetryDelays.Remove(jobId);
            _parkedRetryWakeAt.Remove(jobId);
        });
    }

    public void OnLeaseRenewalWaiting(Guid jobId, TimeSpan delay)
    {
        _Mutate(() =>
        {
            _armedRenewalWakeAt.Remove(jobId);
            _pendingRenewalDelays[jobId] = delay;
        });
    }

    public void OnLeaseRenewalStopped(Guid jobId)
    {
        _Mutate(() =>
        {
            _pendingRenewalDelays.Remove(jobId);
            _armedRenewalWakeAt.Remove(jobId);
        });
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

            foreach (var (jobId, expectedDelay) in _pendingRenewalDelays)
            {
                if (expectedDelay == dueTime)
                {
                    _pendingRenewalDelays.Remove(jobId);
                    _armedRenewalWakeAt[jobId] = wakeAt;
                    return;
                }
            }
        });
    }

    public DateTimeOffset? GetNextTimerWakeAt(DateTimeOffset now)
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

            foreach (var wakeAt in _armedRenewalWakeAt.Values)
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
    /// Waits until every active job execution (roots and children alike) has either finished or is parked on an armed
    /// retry timer strictly in the future of <paramref name="getNow"/>, and every active lease-renewal loop has armed
    /// its next renewal timer strictly in the future of <paramref name="getNow"/>.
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
                var now = getNow();

                if (
                    _pendingRootStarts.Count == 0
                    && _pendingRetryDelays.Count == 0
                    && _pendingRenewalDelays.Count == 0
                    && (_activeTasks.Count == 0 || _executingJobIds.Count > 0)
                    && _AllExecutingJobsParkedLocked(now)
                    && _AllRenewalsFutureLocked(now)
                )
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

    private bool _AllExecutingJobsParkedLocked(DateTimeOffset now)
    {
        foreach (var jobId in _executingJobIds.Keys)
        {
            if (!_parkedRetryWakeAt.TryGetValue(jobId, out var wakeAt) || wakeAt <= now)
            {
                return false;
            }
        }

        return true;
    }

    private bool _AllRenewalsFutureLocked(DateTimeOffset now)
    {
        foreach (var wakeAt in _armedRenewalWakeAt.Values)
        {
            if (wakeAt <= now)
            {
                return false;
            }
        }

        return true;
    }

    private void _OnTaskCompleted(Task completed, Guid rootJobId)
    {
        _Mutate(() =>
        {
            _activeTasks.Remove(completed);
            _pendingRootStarts.Remove(rootJobId);
            _PruneCompletedLocked();
            if (_activeTasks.Count == 0)
            {
                _pendingRootStarts.Clear();
                _executingJobIds.Clear();
                _pendingRetryDelays.Clear();
                _parkedRetryWakeAt.Clear();
                _pendingRenewalDelays.Clear();
                _armedRenewalWakeAt.Clear();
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
