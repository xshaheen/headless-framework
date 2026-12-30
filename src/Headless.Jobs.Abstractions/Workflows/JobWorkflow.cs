// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// An immutable, typed authoring model for a static conditional continuation tree. A chain is a tree of steps where each
/// step attaches at most one on-success continuation (<c>Then</c>, or a <c>FanOut</c> with its <c>Join</c>) and at most
/// one on-failure child (<c>Catch</c>); the scheduler resolves every step's generated descriptor and persists the whole
/// tree atomically at enqueue.
/// </summary>
/// <remarks>
/// Author a chain with the <see cref="Start{TRequest}(TRequest, JobOptions?)"/> factories, extend it
/// through the returned <see cref="JobWorkflowBuilder"/>, then call <see cref="JobWorkflowBuilder.Build"/> to obtain an
/// immutable instance. A step that takes arguments is identified by its payload type, and a step without arguments
/// by its <c>[Job]</c> class; both resolve to the generated descriptor at enqueue.
/// A fan-out's branches are single steps and its join waits for all of them. Steps may declare static compensations
/// via <c>CompensateWith</c> or register dynamic compensations during execution via
/// <see cref="JobContext.RegisterCompensationAsync{TRequest}(TRequest, CancellationToken)"/>. Keyed scheduling/control,
/// dynamic fan-out, mutable definitions, process state, and stream coordinates are not supported by this model.
/// </remarks>
public sealed class JobWorkflow
{
    /// <summary>
    /// The maximum number of nodes allowed on any single root-to-leaf path (on-success and on-failure edges both
    /// count). Enforced by <see cref="JobWorkflowBuilder.Build"/> as a hard structural guard; it is well above the default
    /// configured chain-depth limit and doubles as the ceiling that limit may be configured to.
    /// </summary>
    public const int MaxStructuralDepth = 64;

    internal JobWorkflow(
        JobWorkflowNode root,
        int depth,
        string? name = null,
        TimeSpan? deadlineDuration = null,
        DateTimeOffset? deadlineAt = null,
        TimeSpan? maxLateness = null,
        string? schedulePolicyName = null,
        SchedulePolicyViolationAction schedulePolicyViolationAction = SchedulePolicyViolationAction.Reject
    )
    {
        Root = root;
        MaxLateness = maxLateness;
        SchedulePolicyName = schedulePolicyName;
        SchedulePolicyViolationAction = schedulePolicyViolationAction;
        Depth = depth;
        Name = name;
        DeadlineDuration = deadlineDuration;
        DeadlineAt = deadlineAt;
    }

    /// <summary>The immutable root step of the chain.</summary>
    public JobWorkflowNode Root { get; }

    /// <summary>
    /// Optional explicit workflow name set via <see cref="Named(string)"/>. When <see langword="null"/>,
    /// the persisted workflow instance uses the root step's function name.
    /// </summary>
    public string? Name { get; }

    /// <summary>
    /// Optional relative deadline duration declared via <see cref="JobWorkflowBuilder.Deadline(TimeSpan)"/>, counted
    /// from the enqueue store write. Mutually exclusive with <see cref="DeadlineAt"/>.
    /// </summary>
    public TimeSpan? DeadlineDuration { get; }

    /// <summary>
    /// Optional absolute UTC deadline instant declared via <see cref="JobWorkflowBuilder.Deadline(DateTimeOffset)"/>.
    /// Mutually exclusive with <see cref="DeadlineDuration"/>.
    /// </summary>
    public DateTimeOffset? DeadlineAt { get; }

    /// <summary>
    /// Optional limit on how late the root's first attempt may start, declared via
    /// <see cref="JobWorkflowBuilder.MaxLateness(TimeSpan)"/>. A workflow whose root misses it is skipped.
    /// </summary>
    public TimeSpan? MaxLateness { get; }

    /// <summary>
    /// The schedule policy that admits the root's due time, declared via
    /// <see cref="JobWorkflowBuilder.SchedulePolicy"/>.
    /// </summary>
    public string? SchedulePolicyName { get; }

    /// <summary>What happens when <see cref="SchedulePolicyName"/> excludes the root's due time.</summary>
    public SchedulePolicyViolationAction SchedulePolicyViolationAction { get; }

    /// <summary>
    /// The number of nodes on the longest root-to-leaf path (on-success and on-failure edges both count). Computed once
    /// when <see cref="JobWorkflowBuilder.Build"/> freezes the tree; the scheduler reads it instead of re-walking the tree.
    /// </summary>
    public int Depth { get; }

    /// <summary>
    /// Begins a named workflow. Chain any <see cref="JobWorkflowStarter.Start{TRequest}(TRequest, JobOptions?)"/>
    /// overload to attach the root step; validated against <see cref="JobContract"/> name rules immediately.
    /// </summary>
    /// <param name="name">The workflow's explicit display name, persisted on the workflow instance.</param>
    /// <returns>A starter carrying <paramref name="name"/> into <c>Start(...)</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> violates job contract identity rules.</exception>
    public static JobWorkflowStarter Named(string name) => new(JobContract.ValidateName(name));

    /// <summary>Starts a chain whose root is a payload step; its descriptor is resolved at enqueue from the payload type.</summary>
    /// <typeparam name="TRequest">The request payload type used to resolve the generated descriptor.</typeparam>
    /// <param name="payload">The request payload for the root step.</param>
    /// <param name="options">Optional per-step options.</param>
    /// <returns>A mutable builder positioned at the root; extend it and call <see cref="JobWorkflowBuilder.Build"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is <see langword="null"/>.</exception>
    public static JobWorkflowBuilder Start<TRequest>(TRequest payload, JobOptions? options = null)
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);

        return new JobWorkflowBuilder(
            jobType: null,
            payload,
            payloadType: typeof(TRequest),
            options,
            scheduledAt: null
        );
    }

    /// <summary>Authors this step at an explicit scheduled instant.</summary>
    public static JobWorkflowBuilder Start<TRequest>(
        TRequest payload,
        DateTimeOffset scheduledAt,
        JobOptions? options = null
    )
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);

        return new JobWorkflowBuilder(jobType: null, payload, payloadType: typeof(TRequest), options, scheduledAt);
    }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static JobWorkflowBuilder Start<TRequest>(TRequest payload, DateTime scheduledAt, JobOptions? options = null)
        where TRequest : notnull =>
        throw new NotSupportedException(
            "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset."
        );

    /// <summary>Starts a chain whose root runs a job that takes no arguments.</summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class of the root step.</typeparam>
    /// <param name="options">Optional per-step options.</param>
    /// <returns>A mutable builder positioned at the root; extend it and call <see cref="JobWorkflowBuilder.Build"/>.</returns>
    public static JobWorkflowBuilder Start<TJob>(JobOptions? options = null)
        where TJob : IJob
    {
        return new JobWorkflowBuilder(typeof(TJob), payload: null, payloadType: null, options, scheduledAt: null);
    }

    /// <summary>Authors this step at an explicit scheduled instant.</summary>
    public static JobWorkflowBuilder Start<TJob>(DateTimeOffset scheduledAt, JobOptions? options = null)
        where TJob : IJob
    {
        return new JobWorkflowBuilder(typeof(TJob), payload: null, payloadType: null, options, scheduledAt);
    }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static JobWorkflowBuilder Start<TJob>(DateTime scheduledAt, JobOptions? options = null)
        where TJob : IJob =>
        throw new NotSupportedException(
            "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset."
        );
}
