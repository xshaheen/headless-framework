// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// In-memory <see cref="IJobStateObserver"/> that records committed job status transitions and provides
/// race-free awaitable waits for tests.
/// </summary>
/// <remarks>
/// Register with <see cref="SetupJobs.AddJobStateObserver"/> on a test host rather than in production,
/// because recorded transitions are retained in memory until <see cref="Clear"/> is called.
/// </remarks>
[PublicAPI]
public sealed class JobStateObserver : IJobStateObserver
{
    /// <summary>Default timeout for <c>WaitFor*</c> methods when no explicit timeout is provided.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly List<JobStateTransition> _transitions = [];
    private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets a snapshot of all recorded transitions, oldest first.</summary>
    public IReadOnlyList<JobStateTransition> Transitions
    {
        get
        {
            lock (_gate)
            {
                return [.. _transitions];
            }
        }
    }

    /// <inheritdoc />
    public void OnStateChanged(JobStateTransition transition)
    {
        Argument.IsNotNull(transition);

        TaskCompletionSource toComplete;
        lock (_gate)
        {
            _transitions.Add(transition);
            toComplete = _signal;
            _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        toComplete.TrySetResult();
    }

    /// <summary>Clears all recorded transitions.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _transitions.Clear();
        }
    }

    /// <summary>
    /// Waits until <paramref name="jobId"/> has recorded a transition to <paramref name="status"/>,
    /// returning immediately if a matching transition was already observed.
    /// </summary>
    public Task<JobStateTransition> WaitForStatusAsync(
        Guid jobId,
        JobStatus status,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _WaitCoreAsync(
            transition => transition.JobId == jobId && transition.Status == status,
            $"job '{jobId}' to reach status '{status}'",
            jobId,
            timeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until <paramref name="jobId"/> has recorded a terminal status transition
    /// (<see cref="JobStatus.Succeeded"/>, <see cref="JobStatus.DueDone"/>, <see cref="JobStatus.Failed"/>,
    /// <see cref="JobStatus.Cancelled"/>, or <see cref="JobStatus.Skipped"/>),
    /// returning immediately if one was already observed.
    /// </summary>
    public Task<JobStateTransition> WaitForTerminalAsync(
        Guid jobId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _WaitCoreAsync(
            transition => transition.JobId == jobId && transition.IsTerminal,
            $"job '{jobId}' to reach a terminal status",
            jobId,
            timeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until a transition matching <paramref name="predicate"/> is recorded,
    /// returning immediately if a matching transition was already observed.
    /// </summary>
    public Task<JobStateTransition> WaitForAsync(
        Func<JobStateTransition, bool> predicate,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(predicate);

        return _WaitCoreAsync(predicate, "a matching job state transition", jobId: null, timeout, cancellationToken);
    }

    private async Task<JobStateTransition> _WaitCoreAsync(
        Func<JobStateTransition, bool> predicate,
        string description,
        Guid? jobId,
        TimeSpan? timeout,
        CancellationToken cancellationToken
    )
    {
        var effectiveTimeout = timeout ?? DefaultTimeout;
        Argument.IsPositive(effectiveTimeout);
        cancellationToken.ThrowIfCancellationRequested();

        // Bound the wait on real wall time (TimeProvider.System) so a frozen FakeTimeProvider cannot hang a failing
        // test assertion indefinitely.
        using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var scanIndex = 0;

        while (true)
        {
            Task waitTask;
            lock (_gate)
            {
                // If Clear() shrank the list while we were waiting, restart the scan from 0.
                if (scanIndex > _transitions.Count)
                {
                    scanIndex = 0;
                }

                for (; scanIndex < _transitions.Count; scanIndex++)
                {
                    var candidate = _transitions[scanIndex];
                    if (predicate(candidate))
                    {
                        return candidate;
                    }
                }

                waitTask = _signal.Task;
            }

            try
            {
                await waitTask.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
                when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(_BuildTimeoutMessage(description, jobId, effectiveTimeout), ex);
            }
        }
    }

    private string _BuildTimeoutMessage(string description, Guid? jobId, TimeSpan timeout)
    {
        string observedSummary;
        lock (_gate)
        {
            if (jobId is { } id)
            {
                var forJob = _transitions.Where(t => t.JobId == id).Select(t => t.Status.ToString()).ToArray();
                observedSummary =
                    forJob.Length == 0
                        ? $"No transitions were observed for job '{id}' ({_transitions.Count} total transitions recorded)."
                        : $"Observed statuses for job '{id}': [{string.Join(" -> ", forJob)}].";
            }
            else
            {
                observedSummary = $"{_transitions.Count} transition(s) recorded so far.";
            }
        }

        return $"Timed out after {timeout} waiting for {description}. {observedSummary}";
    }
}
