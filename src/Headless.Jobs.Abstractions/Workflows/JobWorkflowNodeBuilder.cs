// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// A mutable handle to a single node while a <see cref="JobWorkflow"/> is being authored. Use <see cref="Then{TRequest}(TRequest, JobOptions?)"/>
/// / <see cref="Catch{TRequest}(TRequest, JobOptions?)"/> to attach a single on-success / on-failure continuation; each returns the new child
/// handle so the branch can be extended further. Once <see cref="JobWorkflowBuilder.Build"/> has been called the owning
/// chain is frozen and every authoring method on its handles throws.
/// </summary>
[PublicAPI]
public sealed class JobWorkflowNodeBuilder
{
    private readonly JobWorkflowBuilder _owner;

    internal JobWorkflowNodeBuilder(
        JobWorkflowBuilder owner,
        Type? jobType,
        object? payload,
        Type? payloadType,
        JobOptions? options,
        DateTimeOffset? executionTime
    )
    {
        _owner = owner;
        JobType = jobType;
        Payload = payload;
        PayloadType = payloadType;
        Options = options;
        ExecutionTime = executionTime;
    }

    /// <summary>
    /// Attaches the on-success continuation for this node using a request payload whose descriptor is resolved at
    /// enqueue.
    /// </summary>
    /// <typeparam name="TRequest">The request payload type used to resolve the generated descriptor.</typeparam>
    /// <param name="payload">The request payload to run when this node succeeds.</param>
    /// <param name="options">Optional per-step options.</param>
    /// <returns>The new child handle so the success branch can be extended.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// A success edge already exists on this node, or the owning chain has already been built.
    /// </exception>
    public JobWorkflowNodeBuilder Then<TRequest>(TRequest payload, JobOptions? options = null)
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);

        return _AddSuccess(jobType: null, payload, typeof(TRequest), options, executionTime: null);
    }

    /// <summary>Authors this step at an explicit execution instant.</summary>
    public JobWorkflowNodeBuilder Then<TRequest>(
        TRequest payload,
        DateTimeOffset executionTime,
        JobOptions? options = null
    )
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);

        return _AddSuccess(jobType: null, payload, typeof(TRequest), options, executionTime);
    }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public JobWorkflowNodeBuilder Then<TRequest>(TRequest payload, DateTime executionTime, JobOptions? options = null)
        where TRequest : notnull =>
        throw new NotSupportedException(
            "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset."
        );

    /// <summary>Attaches the on-success continuation for this node as a job that takes no arguments.</summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class to run when this node succeeds.</typeparam>
    /// <param name="options">Optional per-step options.</param>
    /// <returns>The new child handle so the success branch can be extended.</returns>
    /// <exception cref="InvalidOperationException">
    /// A success edge already exists on this node, or the owning chain has already been built.
    /// </exception>
    public JobWorkflowNodeBuilder Then<TJob>(JobOptions? options = null)
        where TJob : IJob
    {
        return _AddSuccess(typeof(TJob), payload: null, payloadType: null, options, executionTime: null);
    }

    /// <summary>Authors this step at an explicit execution instant.</summary>
    public JobWorkflowNodeBuilder Then<TJob>(DateTimeOffset executionTime, JobOptions? options = null)
        where TJob : IJob
    {
        return _AddSuccess(typeof(TJob), payload: null, payloadType: null, options, executionTime);
    }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public JobWorkflowNodeBuilder Then<TJob>(DateTime executionTime, JobOptions? options = null)
        where TJob : IJob =>
        throw new NotSupportedException(
            "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset."
        );

    /// <summary>
    /// Attaches the on-failure continuation for this node using a request payload whose descriptor is resolved at
    /// enqueue. <c>Catch</c> is pure on-failure sugar: it never consumes or rewrites this node's failure.
    /// </summary>
    /// <typeparam name="TRequest">The request payload type used to resolve the generated descriptor.</typeparam>
    /// <param name="payload">The request payload to run when this node fails.</param>
    /// <param name="options">Optional per-step options.</param>
    /// <returns>The new child handle so the failure branch can be extended.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// A failure edge already exists on this node, or the owning chain has already been built.
    /// </exception>
    public JobWorkflowNodeBuilder Catch<TRequest>(TRequest payload, JobOptions? options = null)
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);

        return _AddFailure(jobType: null, payload, typeof(TRequest), options, executionTime: null);
    }

    /// <summary>Authors this step at an explicit execution instant.</summary>
    public JobWorkflowNodeBuilder Catch<TRequest>(
        TRequest payload,
        DateTimeOffset executionTime,
        JobOptions? options = null
    )
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);

        return _AddFailure(jobType: null, payload, typeof(TRequest), options, executionTime);
    }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public JobWorkflowNodeBuilder Catch<TRequest>(TRequest payload, DateTime executionTime, JobOptions? options = null)
        where TRequest : notnull =>
        throw new NotSupportedException(
            "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset."
        );

    /// <summary>Attaches the on-failure continuation for this node as a job that takes no arguments.</summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class to run when this node fails.</typeparam>
    /// <param name="options">Optional per-step options.</param>
    /// <returns>The new child handle so the failure branch can be extended.</returns>
    /// <exception cref="InvalidOperationException">
    /// A failure edge already exists on this node, or the owning chain has already been built.
    /// </exception>
    public JobWorkflowNodeBuilder Catch<TJob>(JobOptions? options = null)
        where TJob : IJob
    {
        return _AddFailure(typeof(TJob), payload: null, payloadType: null, options, executionTime: null);
    }

    /// <summary>Authors this step at an explicit execution instant.</summary>
    public JobWorkflowNodeBuilder Catch<TJob>(DateTimeOffset executionTime, JobOptions? options = null)
        where TJob : IJob
    {
        return _AddFailure(typeof(TJob), payload: null, payloadType: null, options, executionTime);
    }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public JobWorkflowNodeBuilder Catch<TJob>(DateTime executionTime, JobOptions? options = null)
        where TJob : IJob =>
        throw new NotSupportedException(
            "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset."
        );

    /// <summary>
    /// Fans out when this node succeeds: every branch <paramref name="configure"/> adds runs in parallel, and the join
    /// that <see cref="JobWorkflowFanOutBuilder.Join{TRequest}(TRequest, JoinPolicy, JobOptions?)"/> attaches runs once
    /// every branch is done. A fan-out takes the place of <c>Then</c> on this node.
    /// </summary>
    /// <param name="configure">Adds the branches; each one is a single step.</param>
    /// <returns>The builder whose only continuation is the join.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// This node already has a success edge or a fan-out, <paramref name="configure"/> added no branch, or the owning
    /// chain has already been built.
    /// </exception>
    public JobWorkflowFanOutBuilder FanOut(Action<JobWorkflowBranchesBuilder> configure)
    {
        Argument.IsNotNull(configure);
        _owner.EnsureNotBuilt();
        _EnsureSuccessEdgeFree();

        var branches = new JobWorkflowBranchesBuilder(_owner);
        configure(branches);
        _owner.EnsureNotBuilt();
        _EnsureSuccessEdgeFree();

        if (branches.Nodes.Count == 0)
        {
            throw new InvalidOperationException("A fan-out needs at least one branch; add one with Add(...).");
        }

        Branches = branches.Nodes;

        return new JobWorkflowFanOutBuilder(this);
    }

    internal Type? JobType { get; }

    internal object? Payload { get; }

    internal Type? PayloadType { get; }

    internal JobOptions? Options { get; }

    internal DateTimeOffset? ExecutionTime { get; }

    internal JobWorkflowNodeBuilder? OnSuccessNode { get; private set; }

    internal JobWorkflowNodeBuilder? OnFailureNode { get; private set; }

    internal IReadOnlyList<JobWorkflowNodeBuilder> Branches { get; private set; } = [];

    internal JoinPolicy? JoinPolicy { get; private set; }

    internal JobWorkflowNodeBuilder AddJoin(
        Type? jobType,
        object? payload,
        Type? payloadType,
        JobOptions? options,
        JoinPolicy policy
    )
    {
        _owner.EnsureNotBuilt();

        if (OnSuccessNode is not null)
        {
            throw new InvalidOperationException("This fan-out already has a join; each fan-out allows exactly one.");
        }

        if (!Enum.IsDefined(policy))
        {
            throw new ArgumentOutOfRangeException(nameof(policy), policy, "The join policy is not a defined value.");
        }

        var join = new JobWorkflowNodeBuilder(_owner, jobType, payload, payloadType, options, executionTime: null)
        {
            JoinPolicy = policy,
        };
        OnSuccessNode = join;

        return join;
    }

    private void _EnsureSuccessEdgeFree()
    {
        if (Branches.Count != 0)
        {
            throw new InvalidOperationException(
                "This chain node already fans out; its join is the only continuation that runs on success."
            );
        }

        if (OnSuccessNode is not null)
        {
            throw new InvalidOperationException(
                "A success edge (Then) is already defined for this chain node; each node allows at most one on-success child."
            );
        }
    }

    private JobWorkflowNodeBuilder _AddSuccess(
        Type? jobType,
        object? payload,
        Type? payloadType,
        JobOptions? options,
        DateTimeOffset? executionTime
    )
    {
        _owner.EnsureNotBuilt();
        _EnsureSuccessEdgeFree();

        var child = new JobWorkflowNodeBuilder(_owner, jobType, payload, payloadType, options, executionTime);
        OnSuccessNode = child;

        return child;
    }

    private JobWorkflowNodeBuilder _AddFailure(
        Type? jobType,
        object? payload,
        Type? payloadType,
        JobOptions? options,
        DateTimeOffset? executionTime
    )
    {
        _owner.EnsureNotBuilt();

        if (OnFailureNode is not null)
        {
            throw new InvalidOperationException(
                "A failure edge (Catch) is already defined for this chain node; each node allows at most one on-failure child."
            );
        }

        var child = new JobWorkflowNodeBuilder(_owner, jobType, payload, payloadType, options, executionTime);
        OnFailureNode = child;

        return child;
    }
}
