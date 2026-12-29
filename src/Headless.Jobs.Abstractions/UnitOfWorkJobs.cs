// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;

namespace Headless.Jobs;

/// <summary>
/// Schedules jobs inside one unit of work, returned by <c>unit.Jobs</c>. A job scheduled through it exists only when
/// that unit commits.
/// </summary>
/// <remarks>
/// It carries exactly the scheduler operations that write inside the unit's transaction. Cancel, pause, resume,
/// requeue, and workflow repair always commit on their own, so they stay on the injected <see cref="IJobScheduler" />:
/// call them after the unit commits. One binding per unit, created on the first read of <c>unit.Jobs</c> and kept as
/// unit-local state; it owns nothing to dispose.
/// </remarks>
public sealed class UnitOfWorkJobs
{
    private const string _DateTimeMessage =
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.";

    internal UnitOfWorkJobs(IJobScheduler scheduler) => Scheduler = scheduler;

    /// <summary>The scheduler bound to the unit, which the options-callback overloads build on.</summary>
    internal IJobScheduler Scheduler { get; }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(_DateTimeMessage, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<Guid> ScheduleAsync<TArgs>(
        TArgs request,
        DateTime scheduledAt,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException(_DateTimeMessage);

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(_DateTimeMessage, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<Guid> ScheduleAsync<TArgs>(
        TArgs request,
        DateTime scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException(_DateTimeMessage);

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(_DateTimeMessage, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<JobScheduleResult> ScheduleKeyedAsync<TArgs>(
        JobKey key,
        TArgs request,
        DateTime scheduledAt,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException(_DateTimeMessage);

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(_DateTimeMessage, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<JobScheduleResult> ScheduleKeyedAsync<TArgs>(
        JobKey key,
        TArgs request,
        DateTime scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException(_DateTimeMessage);

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(_DateTimeMessage, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<JobScheduleResult> ReplaceKeyedAsync<TArgs>(
        JobKey key,
        long expectedGeneration,
        TArgs request,
        DateTime scheduledAt,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException(_DateTimeMessage);

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(_DateTimeMessage, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<JobScheduleResult> ReplaceKeyedAsync<TArgs>(
        JobKey key,
        long expectedGeneration,
        TArgs request,
        DateTime scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException(_DateTimeMessage);

    /// <inheritdoc cref="IJobScheduler.ScheduleKeyedAsync{TArgs}(JobKey, TArgs, DateTimeOffset, CancellationToken)"/>
    public Task<JobScheduleResult> ScheduleKeyedAsync<TArgs>(
        JobKey key,
        TArgs request,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    ) => Scheduler.ScheduleKeyedAsync<TArgs>(key, request, scheduledAt, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleKeyedAsync{TArgs}(JobKey, TArgs, DateTimeOffset, JobOptions, CancellationToken)"/>
    public Task<JobScheduleResult> ScheduleKeyedAsync<TArgs>(
        JobKey key,
        TArgs request,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    ) => Scheduler.ScheduleKeyedAsync<TArgs>(key, request, scheduledAt, options, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ReplaceKeyedAsync{TArgs}(JobKey, long, TArgs, DateTimeOffset, CancellationToken)"/>
    public Task<JobScheduleResult> ReplaceKeyedAsync<TArgs>(
        JobKey key,
        long expectedGeneration,
        TArgs request,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    ) => Scheduler.ReplaceKeyedAsync<TArgs>(key, expectedGeneration, request, scheduledAt, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ReplaceKeyedAsync{TArgs}(JobKey, long, TArgs, DateTimeOffset, JobOptions, CancellationToken)"/>
    public Task<JobScheduleResult> ReplaceKeyedAsync<TArgs>(
        JobKey key,
        long expectedGeneration,
        TArgs request,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    ) => Scheduler.ReplaceKeyedAsync<TArgs>(key, expectedGeneration, request, scheduledAt, options, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.CancelKeyedAsync(JobKeyScope, JobKey, long, CancellationToken)"/>
    public Task<JobScheduleResult> CancelKeyedAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        CancellationToken cancellationToken = default
    ) => Scheduler.CancelKeyedAsync(scope, key, expectedGeneration, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.EnqueueAsync{TArgs}(TArgs, CancellationToken)"/>
    public Task<Guid> EnqueueAsync<TArgs>(TArgs request, CancellationToken cancellationToken = default) =>
        Scheduler.EnqueueAsync<TArgs>(request, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.EnqueueAsync{TArgs}(TArgs, JobOptions, CancellationToken)"/>
    public Task<Guid> EnqueueAsync<TArgs>(
        TArgs request,
        JobOptions? options,
        CancellationToken cancellationToken = default
    ) => Scheduler.EnqueueAsync<TArgs>(request, options, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.EnqueueAsync(JobWorkflow, CancellationToken)"/>
    public Task<Guid> EnqueueAsync(JobWorkflow chain, CancellationToken cancellationToken = default) =>
        Scheduler.EnqueueAsync(chain, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.SignalAsync{T}(JobSignalKey{T}, string, T, CancellationToken)"/>
    public Task<JobSignalOutcome> SignalAsync<T>(
        JobSignalKey<T> key,
        string occurrence,
        T payload,
        CancellationToken cancellationToken = default
    )
        where T : notnull => Scheduler.SignalAsync<T>(key, occurrence, payload, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.SignalAsync{T}(JobSignalKey{T}, string, T, JobSignalOptions, CancellationToken)"/>
    public Task<JobSignalOutcome> SignalAsync<T>(
        JobSignalKey<T> key,
        string occurrence,
        T payload,
        JobSignalOptions? options,
        CancellationToken cancellationToken = default
    )
        where T : notnull => Scheduler.SignalAsync<T>(key, occurrence, payload, options, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleAsync{TArgs}(TArgs, DateTimeOffset, CancellationToken)"/>
    public Task<Guid> ScheduleAsync<TArgs>(
        TArgs request,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    ) => Scheduler.ScheduleAsync<TArgs>(request, scheduledAt, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleAsync{TArgs}(TArgs, DateTimeOffset, JobOptions, CancellationToken)"/>
    public Task<Guid> ScheduleAsync<TArgs>(
        TArgs request,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    ) => Scheduler.ScheduleAsync<TArgs>(request, scheduledAt, options, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleAfterAsync{TArgs}(TArgs, TimeSpan, CancellationToken)"/>
    public Task<Guid> ScheduleAfterAsync<TArgs>(
        TArgs request,
        TimeSpan delay,
        CancellationToken cancellationToken = default
    ) => Scheduler.ScheduleAfterAsync<TArgs>(request, delay, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleAfterAsync{TArgs}(TArgs, TimeSpan, JobOptions, CancellationToken)"/>
    public Task<Guid> ScheduleAfterAsync<TArgs>(
        TArgs request,
        TimeSpan delay,
        JobOptions? options,
        CancellationToken cancellationToken = default
    ) => Scheduler.ScheduleAfterAsync<TArgs>(request, delay, options, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleRecurringAsync(JobWorkflow, string, CancellationToken)"/>
    public Task<Guid> ScheduleRecurringAsync(
        JobWorkflow workflow,
        string cronExpression,
        CancellationToken cancellationToken = default
    ) => Scheduler.ScheduleRecurringAsync(workflow, cronExpression, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleRecurringAsync(JobWorkflow, string, RecurringJobOptions, CancellationToken)"/>
    public Task<Guid> ScheduleRecurringAsync(
        JobWorkflow workflow,
        string cronExpression,
        RecurringJobOptions? options,
        CancellationToken cancellationToken = default
    ) => Scheduler.ScheduleRecurringAsync(workflow, cronExpression, options, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleRecurringAsync{TArgs}(TArgs, string, CancellationToken)"/>
    public Task<Guid> ScheduleRecurringAsync<TArgs>(
        TArgs request,
        string cronExpression,
        CancellationToken cancellationToken = default
    ) => Scheduler.ScheduleRecurringAsync<TArgs>(request, cronExpression, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleRecurringAsync{TArgs}(TArgs, string, RecurringJobOptions, CancellationToken)"/>
    public Task<Guid> ScheduleRecurringAsync<TArgs>(
        TArgs request,
        string cronExpression,
        RecurringJobOptions? options,
        CancellationToken cancellationToken = default
    ) => Scheduler.ScheduleRecurringAsync<TArgs>(request, cronExpression, options, cancellationToken);

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(_DateTimeMessage, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<Guid> ScheduleAsync<TJob>(DateTime scheduledAt, CancellationToken cancellationToken = default)
        where TJob : IJob => throw new NotSupportedException(_DateTimeMessage);

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(_DateTimeMessage, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<Guid> ScheduleAsync<TJob>(
        DateTime scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob => throw new NotSupportedException(_DateTimeMessage);

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(_DateTimeMessage, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<JobScheduleResult> ScheduleKeyedAsync<TJob>(
        JobKey key,
        DateTime scheduledAt,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob => throw new NotSupportedException(_DateTimeMessage);

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(_DateTimeMessage, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<JobScheduleResult> ScheduleKeyedAsync<TJob>(
        JobKey key,
        DateTime scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob => throw new NotSupportedException(_DateTimeMessage);

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(_DateTimeMessage, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<JobScheduleResult> ReplaceKeyedAsync<TJob>(
        JobKey key,
        long expectedGeneration,
        DateTime scheduledAt,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob => throw new NotSupportedException(_DateTimeMessage);

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(_DateTimeMessage, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<JobScheduleResult> ReplaceKeyedAsync<TJob>(
        JobKey key,
        long expectedGeneration,
        DateTime scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob => throw new NotSupportedException(_DateTimeMessage);

    /// <inheritdoc cref="IJobScheduler.EnqueueAsync{TJob}(CancellationToken)"/>
    public Task<Guid> EnqueueAsync<TJob>(CancellationToken cancellationToken = default)
        where TJob : IJob => Scheduler.EnqueueAsync<TJob>(cancellationToken);

    /// <inheritdoc cref="IJobScheduler.EnqueueAsync{TJob}(JobOptions, CancellationToken)"/>
    public Task<Guid> EnqueueAsync<TJob>(JobOptions? options, CancellationToken cancellationToken = default)
        where TJob : IJob => Scheduler.EnqueueAsync<TJob>(options, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleAsync{TJob}(DateTimeOffset, CancellationToken)"/>
    public Task<Guid> ScheduleAsync<TJob>(DateTimeOffset scheduledAt, CancellationToken cancellationToken = default)
        where TJob : IJob => Scheduler.ScheduleAsync<TJob>(scheduledAt, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleAsync{TJob}(DateTimeOffset, JobOptions, CancellationToken)"/>
    public Task<Guid> ScheduleAsync<TJob>(
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob => Scheduler.ScheduleAsync<TJob>(scheduledAt, options, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleAfterAsync{TJob}(TimeSpan, CancellationToken)"/>
    public Task<Guid> ScheduleAfterAsync<TJob>(TimeSpan delay, CancellationToken cancellationToken = default)
        where TJob : IJob => Scheduler.ScheduleAfterAsync<TJob>(delay, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleAfterAsync{TJob}(TimeSpan, JobOptions, CancellationToken)"/>
    public Task<Guid> ScheduleAfterAsync<TJob>(
        TimeSpan delay,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob => Scheduler.ScheduleAfterAsync<TJob>(delay, options, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleRecurringAsync{TJob}(string, CancellationToken)"/>
    public Task<Guid> ScheduleRecurringAsync<TJob>(string cronExpression, CancellationToken cancellationToken = default)
        where TJob : IJob => Scheduler.ScheduleRecurringAsync<TJob>(cronExpression, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleRecurringAsync{TJob}(string, RecurringJobOptions, CancellationToken)"/>
    public Task<Guid> ScheduleRecurringAsync<TJob>(
        string cronExpression,
        RecurringJobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob => Scheduler.ScheduleRecurringAsync<TJob>(cronExpression, options, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleKeyedAsync{TJob}(JobKey, DateTimeOffset, CancellationToken)"/>
    public Task<JobScheduleResult> ScheduleKeyedAsync<TJob>(
        JobKey key,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob => Scheduler.ScheduleKeyedAsync<TJob>(key, scheduledAt, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ScheduleKeyedAsync{TJob}(JobKey, DateTimeOffset, JobOptions, CancellationToken)"/>
    public Task<JobScheduleResult> ScheduleKeyedAsync<TJob>(
        JobKey key,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob => Scheduler.ScheduleKeyedAsync<TJob>(key, scheduledAt, options, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ReplaceKeyedAsync{TJob}(JobKey, long, DateTimeOffset, CancellationToken)"/>
    public Task<JobScheduleResult> ReplaceKeyedAsync<TJob>(
        JobKey key,
        long expectedGeneration,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob => Scheduler.ReplaceKeyedAsync<TJob>(key, expectedGeneration, scheduledAt, cancellationToken);

    /// <inheritdoc cref="IJobScheduler.ReplaceKeyedAsync{TJob}(JobKey, long, DateTimeOffset, JobOptions, CancellationToken)"/>
    public Task<JobScheduleResult> ReplaceKeyedAsync<TJob>(
        JobKey key,
        long expectedGeneration,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob =>
        Scheduler.ReplaceKeyedAsync<TJob>(key, expectedGeneration, scheduledAt, options, cancellationToken);
}
