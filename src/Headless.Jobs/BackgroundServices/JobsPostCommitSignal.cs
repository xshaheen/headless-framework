// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.BackgroundServices;

/// <summary>
/// One unit of post-commit work handed from a coordinated job write to <see cref="JobsPostCommitSignalService" />:
/// immediate dispatch acquisition, scheduler restart, and dashboard notification for rows that are already durable.
/// </summary>
/// <remarks>
/// A signal is best-effort acceleration, never the correctness path: the committed row is what the scheduler's poll
/// sweep recovers, so a dropped, abandoned, or faulted signal only delays pickup until the next sweep. Concrete kinds
/// (time jobs committed, cron jobs committed, schedule changed) are owned by the manager that produces them.
/// </remarks>
/// <param name="JobScope">The job identity the worker logs a failure against (an id, or a batch description).</param>
internal abstract record JobsPostCommitSignal(string JobScope)
{
    /// <summary>
    /// The rows this signal brings to a store pass it can share with the signals queued right behind it, or 0 when it
    /// always runs on its own.
    /// </summary>
    public virtual int SharedRows => 0;

    /// <summary>
    /// The jobs a shared store pass already started, or <see langword="null" /> when no pass did any work this signal
    /// can rely on. A pass that was cut short leaves the jobs it had started by then; <see cref="RunAsync" /> does what
    /// is left.
    /// </summary>
    public IReadOnlySet<Guid>? StartedTogether { get; set; }

    /// <summary>
    /// Does the store work of <paramref name="signals" /> (this one first, all of its type) in one pass. It replaces no
    /// signal: each one still runs afterwards, and does its own store work for every job the pass did not start, so a
    /// pass that fails or stops halfway costs its signals nothing but the time.
    /// </summary>
    /// <param name="signals">The signals the pass covers.</param>
    /// <param name="now">The clock as read by the worker when it picked the signals up.</param>
    /// <param name="started">
    /// Called for each job as soon as it is started, because the worker can stop waiting before the pass ends. The
    /// first call comes only after every other piece of store work the pass does for its signals is done.
    /// </param>
    /// <param name="cancellationToken">
    /// Fires when the pass runs out of time or the host's shutdown budget is exhausted. A job the pass claimed and can
    /// no longer start is handed back.
    /// </param>
    public virtual Task RunSharedPassAsync(
        IReadOnlyList<JobsPostCommitSignal> signals,
        DateTimeOffset now,
        Action<Guid> started,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException($"{GetType().Name} always runs on its own.");
    }

    /// <summary>Runs the side effects for this signal.</summary>
    /// <param name="now">
    /// The clock as read by the worker when it picked the signal up. A commit can land long after the enqueue, so
    /// a due-time decision made from the enqueue-time clock would push a job that is due by now into the poll-sweep
    /// path.
    /// </param>
    /// <param name="cancellationToken">
    /// Fires when the worker's per-signal deadline elapses or the host's shutdown budget is exhausted.
    /// </param>
    public abstract Task RunAsync(DateTimeOffset now, CancellationToken cancellationToken);
}
