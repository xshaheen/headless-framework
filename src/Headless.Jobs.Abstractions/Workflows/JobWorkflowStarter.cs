// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// Fluent entry returned by <see cref="JobWorkflow.Named(string)"/> that carries the workflow's validated display
/// name into any <c>Start</c> overload without conflicting with payload, option, or execution-time parameters.
/// </summary>
[PublicAPI]
public sealed class JobWorkflowStarter
{
    private readonly string _name;
    private readonly TimeSpan? _deadlineDuration;
    private readonly DateTimeOffset? _deadlineAt;

    internal JobWorkflowStarter(string name, TimeSpan? deadlineDuration = null, DateTimeOffset? deadlineAt = null)
    {
        _name = name;
        _deadlineDuration = deadlineDuration;
        _deadlineAt = deadlineAt;
    }

    /// <summary>
    /// Sets a relative workflow deadline counted from the enqueue store write. Rejects non-positive durations,
    /// overflows, and duplicate deadline declarations.
    /// </summary>
    /// <param name="duration">Positive duration from the enqueue store write until the workflow expires.</param>
    /// <returns>A starter carrying the workflow name and relative deadline into <c>Start(...)</c>.</returns>
    public JobWorkflowStarter Deadline(TimeSpan duration)
    {
        if (_deadlineDuration is not null || _deadlineAt is not null)
        {
            throw new InvalidOperationException(
                "A workflow deadline has already been declared on this builder; declare at most one deadline per workflow."
            );
        }

        return new JobWorkflowStarter(
            _name,
            deadlineDuration: JobContract.ValidateWorkflowDeadline(duration, nameof(duration))
        );
    }

    /// <summary>
    /// Sets an absolute workflow deadline instant (normalized to UTC). Rejects duplicate deadline declarations.
    /// </summary>
    /// <param name="deadlineAt">Absolute UTC instant at which the workflow expires.</param>
    /// <returns>A starter carrying the workflow name and absolute deadline into <c>Start(...)</c>.</returns>
    public JobWorkflowStarter Deadline(DateTimeOffset deadlineAt)
    {
        if (_deadlineDuration is not null || _deadlineAt is not null)
        {
            throw new InvalidOperationException(
                "A workflow deadline has already been declared on this builder; declare at most one deadline per workflow."
            );
        }

        return new JobWorkflowStarter(_name, deadlineAt: deadlineAt.ToUniversalTime());
    }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public JobWorkflowStarter Deadline(DateTime deadlineAt) =>
        throw new NotSupportedException(
            "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset."
        );

    /// <summary>Starts a named workflow whose root is a payload step; its descriptor is resolved at enqueue from the payload type.</summary>
    /// <typeparam name="TRequest">The request payload type used to resolve the generated descriptor.</typeparam>
    /// <param name="payload">The request payload for the root step.</param>
    /// <param name="options">Optional per-step options.</param>
    /// <returns>A mutable builder positioned at the root; extend it and call <see cref="JobWorkflowBuilder.Build"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is <see langword="null"/>.</exception>
    public JobWorkflowBuilder Start<TRequest>(TRequest payload, JobOptions? options = null)
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);

        return new JobWorkflowBuilder(
            jobType: null,
            payload,
            payloadType: typeof(TRequest),
            options,
            executionTime: null,
            name: _name,
            deadlineDuration: _deadlineDuration,
            deadlineAt: _deadlineAt
        );
    }

    /// <summary>Starts a named workflow whose root runs at an explicit execution instant.</summary>
    public JobWorkflowBuilder Start<TRequest>(
        TRequest payload,
        DateTimeOffset executionTime,
        JobOptions? options = null
    )
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);

        return new JobWorkflowBuilder(
            jobType: null,
            payload,
            payloadType: typeof(TRequest),
            options,
            executionTime,
            name: _name,
            deadlineDuration: _deadlineDuration,
            deadlineAt: _deadlineAt
        );
    }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public JobWorkflowBuilder Start<TRequest>(TRequest payload, DateTime executionTime, JobOptions? options = null)
        where TRequest : notnull =>
        throw new NotSupportedException(
            "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset."
        );

    /// <summary>Starts a named workflow whose root runs a job that takes no arguments.</summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class of the root step.</typeparam>
    /// <param name="options">Optional per-step options.</param>
    /// <returns>A mutable builder positioned at the root; extend it and call <see cref="JobWorkflowBuilder.Build"/>.</returns>
    public JobWorkflowBuilder Start<TJob>(JobOptions? options = null)
        where TJob : IJob
    {
        return new JobWorkflowBuilder(
            typeof(TJob),
            payload: null,
            payloadType: null,
            options,
            executionTime: null,
            name: _name,
            deadlineDuration: _deadlineDuration,
            deadlineAt: _deadlineAt
        );
    }

    /// <summary>Starts a named workflow whose no-argument root runs at an explicit execution instant.</summary>
    public JobWorkflowBuilder Start<TJob>(DateTimeOffset executionTime, JobOptions? options = null)
        where TJob : IJob
    {
        return new JobWorkflowBuilder(
            typeof(TJob),
            payload: null,
            payloadType: null,
            options,
            executionTime,
            name: _name,
            deadlineDuration: _deadlineDuration,
            deadlineAt: _deadlineAt
        );
    }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public JobWorkflowBuilder Start<TJob>(DateTime executionTime, JobOptions? options = null)
        where TJob : IJob =>
        throw new NotSupportedException(
            "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset."
        );
}
