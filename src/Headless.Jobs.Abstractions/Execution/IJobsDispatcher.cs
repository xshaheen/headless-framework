// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Internal contract for submitting leased <c>Queued</c> job contexts to the worker that admits and executes them.
/// </summary>
internal interface IJobsDispatcher
{
    /// <summary>
    /// <see langword="true"/> when background services are registered and the dispatcher is active.
    /// <see langword="false"/> in queue-only mode (<c>DisableBackgroundServices</c> was called), in
    /// which case <see cref="DispatchAsync"/> is a no-op.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Submits the acquired job contexts to the Jobs thread pool for concurrent execution.
    /// </summary>
    /// <param name="contexts">The acquired job contexts to dispatch.</param>
    /// <param name="admitted">
    /// Called for each context, in order, as soon as the pool took it, so a caller that stops waiting still knows what
    /// was started; <see langword="null" /> when the caller has no use for it.
    /// </param>
    /// <param name="cancellationToken">
    /// Bounds only the wait for pool capacity. A context the pool does not admit, because this token fired, the pool is
    /// frozen, or a long-running admission was refused or dropped, is handed back uncharged and due instead of running.
    /// </param>
    /// <remarks>
    /// Every context is either taken by the pool or handed back when the returned task ends, also when it faults.
    /// </remarks>
    Task DispatchAsync(
        JobExecutionState[] contexts,
        Action<JobExecutionState>? admitted,
        CancellationToken cancellationToken = default
    );
}
