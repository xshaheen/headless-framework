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
        DateTimeOffset? executionTime,
        string? decisionPath = null,
        string? signalName = null,
        string? signalVersion = null,
        string? signalOccurrence = null,
        TimeSpan? waitTimeout = null
    )
    {
        _owner = owner;
        JobType = jobType;
        Payload = payload;
        PayloadType = payloadType;
        Options = options;
        ExecutionTime = executionTime;
        DecisionPath = decisionPath;
        SignalName = signalName;
        SignalVersion = signalVersion;
        SignalOccurrence = signalOccurrence;
        WaitTimeout = waitTimeout;
    }

    internal bool IsWait => SignalName is not null;

    internal string? SignalName { get; }

    internal string? SignalVersion { get; }

    internal string? SignalOccurrence { get; }

    internal TimeSpan? WaitTimeout { get; }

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
    /// Attaches a durable workflow wait on the on-success edge of this node. The workflow parks at the wait without
    /// holding a worker until a matching signal arrives via
    /// <see cref="IJobScheduler.SignalAsync{T}(JobSignalKey{T},string,T,CancellationToken)"/> or
    /// <paramref name="timeout"/> elapses from this node's stored terminal timestamp.
    /// </summary>
    /// <typeparam name="T">The non-null signal payload type declared by <paramref name="key"/>.</typeparam>
    /// <param name="key">The immutable signal contract shared by the workflow, sender, and downstream readers.</param>
    /// <param name="occurrence">
    /// Unique business identity for this reply, validated like a stable name and compared ordinally. Never reused.
    /// </param>
    /// <param name="timeout">Positive, finite, non-overflowing duration counted from this node's terminal stamp.</param>
    /// <returns>The new wait node handle, supporting <c>Then</c>, <c>WaitFor</c>, <c>FanOut</c>, <c>Catch</c>, and <c>Named(string)</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="occurrence"/> violates <see cref="JobContract"/> identity rules.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not positive, finite, or overflows.</exception>
    /// <exception cref="InvalidOperationException">
    /// A success edge, fan-out, or decision already exists on this node, or the owning workflow has already been built.
    /// </exception>
    public JobWorkflowNodeBuilder WaitFor<T>(JobSignalKey<T> key, string occurrence, TimeSpan timeout)
        where T : notnull
    {
        Argument.IsNotNull(key);
        var validatedOccurrence = JobContract.ValidateName(occurrence);
        var validatedTimeout = JobContract.ValidateWaitTimeout(timeout, nameof(timeout));

        return AddWaitStep(key.Name, key.Version, validatedOccurrence, validatedTimeout);
    }

    internal JobWorkflowNodeBuilder AddWaitStep(
        string signalName,
        string signalVersion,
        string signalOccurrence,
        TimeSpan waitTimeout
    )
    {
        _owner.EnsureNotBuilt();
        _EnsureSuccessEdgeFree();

        var child = new JobWorkflowNodeBuilder(
            _owner,
            jobType: null,
            payload: null,
            payloadType: null,
            options: null,
            executionTime: null,
            decisionPath: null,
            signalName: signalName,
            signalVersion: signalVersion,
            signalOccurrence: signalOccurrence,
            waitTimeout: waitTimeout
        );
        OnSuccessNode = child;
        return child;
    }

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
    /// Attaches one static compensation undo to this workflow step using a request payload resolved at enqueue.
    /// The undo starts unarmed and is armed durably immediately before this step's handler runs.
    /// </summary>
    /// <typeparam name="TRequest">The undo request payload type.</typeparam>
    /// <param name="payload">The undo request payload.</param>
    /// <param name="options">Optional compensation policy overrides, operation key, and attempt timeout.</param>
    /// <returns>This node handle for fluent chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="options"/> carries an invalid operation key.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> carries an invalid attempt timeout or retry count.</exception>
    /// <exception cref="InvalidOperationException">
    /// This node is a wait node, already has a static compensation, or the owning workflow has already been built.
    /// </exception>
    public JobWorkflowNodeBuilder CompensateWith<TRequest>(TRequest payload, JobCompensationOptions? options = null)
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);
        return _SetStaticCompensation(jobType: null, payload, typeof(TRequest), options);
    }

    /// <summary>
    /// Attaches one static compensation undo to this workflow step using a job that takes no arguments.
    /// The undo starts unarmed and is armed durably immediately before this step's handler runs.
    /// </summary>
    /// <typeparam name="TJob">The no-arg <c>[Job]</c> class to run during rollback.</typeparam>
    /// <param name="options">Optional compensation policy overrides, operation key, and attempt timeout.</param>
    /// <returns>This node handle for fluent chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="options"/> carries an invalid operation key.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> carries an invalid attempt timeout or retry count.</exception>
    /// <exception cref="InvalidOperationException">
    /// This node is a wait node, already has a static compensation, or the owning workflow has already been built.
    /// </exception>
    public JobWorkflowNodeBuilder CompensateWith<TJob>(JobCompensationOptions? options = null)
        where TJob : IJob
    {
        return _SetStaticCompensation(typeof(TJob), payload: null, payloadType: null, options);
    }

    private JobWorkflowNodeBuilder _SetStaticCompensation(
        Type? jobType,
        object? payload,
        Type? payloadType,
        JobCompensationOptions? options
    )
    {
        _owner.EnsureNotBuilt();

        if (IsWait)
        {
            throw new InvalidOperationException(
                "A wait node has no handler or side effect to undo; CompensateWith is not allowed on a wait."
            );
        }

        if (StaticCompensation is not null)
        {
            throw new InvalidOperationException(
                "This workflow node already has a static compensation; CompensateWith may be called at most once per node."
            );
        }

        _ValidateCompensationOptions(options);
        StaticCompensation = new JobWorkflowStaticCompensation(jobType, payload, payloadType, options);
        return this;
    }

    internal static void ValidateCompensationOptions(JobCompensationOptions? options) =>
        _ValidateCompensationOptions(options);

    private static void _ValidateCompensationOptions(JobCompensationOptions? options)
    {
        if (options is null)
        {
            return;
        }

        if (options.Retries is < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.Retries,
                "JobCompensationOptions.Retries must be non-negative."
            );
        }

        if (options.RetryIntervals is { } intervals)
        {
            for (var i = 0; i < intervals.Length; i++)
            {
                if (intervals[i] < 0)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(options),
                        intervals[i],
                        "JobCompensationOptions.RetryIntervals entries must be non-negative."
                    );
                }
            }
        }

        if (options.OperationKey is { } operationKey)
        {
            _ = JobContract.ValidateName(operationKey);
        }

        if (options.AttemptTimeout is { } attemptTimeout)
        {
            _ = JobContract.ValidateWaitTimeout(attemptTimeout, nameof(options));
        }
    }

    /// <summary>
    /// Assigns a display label to this step, validated against <see cref="JobContract"/> name rules. Independent of
    /// any output key bound via <see cref="Named{T}(JobStepKey{T})"/>.
    /// </summary>
    /// <param name="label">The step's display label.</param>
    /// <returns>This node handle for fluent chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="label"/> violates job contract identity rules.</exception>
    /// <exception cref="InvalidOperationException">
    /// This node already has an explicit label, or the owning workflow has already been built.
    /// </exception>
    public JobWorkflowNodeBuilder Named(string label)
    {
        _owner.EnsureNotBuilt();
        var validated = JobContract.ValidateName(label);
        if (HasExplicitLabel)
        {
            throw new InvalidOperationException(
                "This workflow node already has a label; Named(string) may be called once."
            );
        }

        StepName = validated;
        HasExplicitLabel = true;
        return this;
    }

    /// <summary>
    /// Binds this step to a typed output contract so the handler can persist a durable result via
    /// <see cref="JobContext.SetResult{T}"/>. Defaults the step's display label to <see cref="JobStepKey{T}.Name"/>
    /// when no explicit label was set via <see cref="Named(string)"/>.
    /// </summary>
    /// <typeparam name="T">The output value type.</typeparam>
    /// <param name="key">The immutable step result contract.</param>
    /// <returns>This node handle for fluent chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// This node already has a bound output key, or the owning workflow has already been built.
    /// </exception>
    public JobWorkflowNodeBuilder Named<T>(JobStepKey<T> key)
    {
        Argument.IsNotNull(key);
        _owner.EnsureNotBuilt();

        if (IsWait)
        {
            throw new InvalidOperationException(
                "A wait node has no handler or step output; Named(JobStepKey<T>) is not allowed on a wait. Use Named(string) to assign a display label."
            );
        }

        if (ResultName is not null)
        {
            throw new InvalidOperationException(
                "This workflow node already has a bound output key; Named(JobStepKey<T>) may be called once."
            );
        }

        ResultName = key.Name;
        ResultVersion = key.Version;
        StepName ??= key.Name;
        return this;
    }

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
        return _FanOutCore(configure, resultName: null, resultVersion: null);
    }

    /// <summary>
    /// Fans out when this node succeeds and binds <paramref name="key"/> as the shared typed output contract for every
    /// branch in this group. Each branch may call <see cref="JobContext.SetResult{T}"/> with <paramref name="key"/>,
    /// and the join (and its descendants) read every branch's status and output in one call via
    /// <see cref="JobContext.GetJoinBranchResultsAsync{T}"/>.
    /// </summary>
    /// <typeparam name="T">The output value type shared by every branch of this fan-out.</typeparam>
    /// <param name="key">The immutable step result contract bound to every branch.</param>
    /// <param name="configure">Adds the branches; each one is a single step.</param>
    /// <returns>The builder whose only continuation is the join.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// This node already has a success edge or a fan-out, <paramref name="configure"/> added no branch, or the owning
    /// workflow has already been built.
    /// </exception>
    public JobWorkflowFanOutBuilder FanOut<T>(JobStepKey<T> key, Action<JobWorkflowBranchesBuilder> configure)
    {
        Argument.IsNotNull(key);
        return _FanOutCore(configure, key.Name, key.Version);
    }

    private JobWorkflowFanOutBuilder _FanOutCore(
        Action<JobWorkflowBranchesBuilder> configure,
        string? resultName,
        string? resultVersion
    )
    {
        Argument.IsNotNull(configure);
        _owner.EnsureNotBuilt();
        _EnsureSuccessEdgeFree();

        var branches = new JobWorkflowBranchesBuilder(_owner, resultName, resultVersion);
        try
        {
            configure(branches);
        }
        finally
        {
            branches.Close();
        }

        _owner.EnsureNotBuilt();
        _EnsureSuccessEdgeFree();

        if (branches.Nodes.Count == 0)
        {
            throw new InvalidOperationException("A fan-out needs at least one branch; add one with Add(...).");
        }

        Branches = [.. branches.Nodes];

        return new JobWorkflowFanOutBuilder(this);
    }

    /// <summary>
    /// Turns this node into a decider step that selects one of the declared <see cref="JobDecisionPath"/> outcomes at
    /// run time via <see cref="JobContext.Decide(JobDecisionPath)"/>. A decision takes the place of <c>Then</c> or
    /// <c>FanOut</c> on this node and returns this decider node so <c>Catch</c> can still follow it.
    /// </summary>
    /// <param name="configure">Declares each allowed decision path (including empty paths).</param>
    /// <returns>This decider node handle, so <c>Catch</c> or <c>Named</c> can follow it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// This node already has a success edge, fan-out, or decision, <paramref name="configure"/> declared no path or
    /// duplicate paths, or the owning workflow has already been built.
    /// </exception>
    public JobWorkflowNodeBuilder Decide([InstantHandle] Action<JobDecisionPathsBuilder> configure)
    {
        Argument.IsNotNull(configure);
        _owner.EnsureNotBuilt();
        if (IsWait)
        {
            throw new InvalidOperationException(
                "A wait node has no handler and cannot declare a decision; attach a decider step after the wait with Then(...)."
            );
        }
        _EnsureSuccessEdgeFree();

        var paths = new JobDecisionPathsBuilder(_owner);
        try
        {
            configure(paths);
        }
        finally
        {
            paths.Close();
        }

        _owner.EnsureNotBuilt();
        _EnsureSuccessEdgeFree();

        if (paths.Entries.Count == 0)
        {
            throw new InvalidOperationException("A decision needs at least one path; declare one with Path(...).");
        }

        DecisionPaths = [.. paths.Entries];
        return this;
    }

    internal string? StepName { get; private set; }

    internal bool HasExplicitLabel { get; private set; }

    internal string? ResultName { get; private set; }

    internal string? ResultVersion { get; private set; }

    internal string? DecisionPath { get; }

    internal void BindGroupResult(string resultName, string resultVersion)
    {
        ResultName = resultName;
        ResultVersion = resultVersion;
    }

    internal Type? JobType { get; }

    internal object? Payload { get; }

    internal Type? PayloadType { get; }

    internal JobOptions? Options { get; }

    internal DateTimeOffset? ExecutionTime { get; }

    internal JobWorkflowNodeBuilder? OnSuccessNode { get; private set; }

    internal JobWorkflowNodeBuilder? OnFailureNode { get; private set; }

    internal IReadOnlyList<JobWorkflowNodeBuilder> Branches { get; private set; } = [];

    internal IReadOnlyList<(JobDecisionPath Path, JobWorkflowNodeBuilder? Root)> DecisionPaths { get; private set; } =
    [];

    internal JobWorkflowStaticCompensation? StaticCompensation { get; private set; }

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

        if (DecisionPaths.Count != 0)
        {
            throw new InvalidOperationException(
                "This workflow node already declares a decision; each node allows at most one success continuation, fan-out, or decision."
            );
        }

        if (OnSuccessNode is not null)
        {
            throw new InvalidOperationException(
                "A success edge (Then) is already defined for this chain node; each node allows at most one on-success child."
            );
        }
    }

    internal JobWorkflowNodeBuilder AddSuccessStep(
        Type? jobType,
        object? payload,
        Type? payloadType,
        JobOptions? options,
        DateTimeOffset? executionTime
    ) => _AddSuccess(jobType, payload, payloadType, options, executionTime);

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
