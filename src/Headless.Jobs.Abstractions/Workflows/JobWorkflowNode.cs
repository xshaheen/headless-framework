// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// An immutable node in a built <see cref="JobWorkflow"/>. Each node is one step of the chain: it identifies its work
/// either by its <see cref="JobType"/> (a step without arguments) or by a captured <see cref="Payload"/> and its
/// <see cref="PayloadType"/>; both resolve to the generated descriptor at enqueue. It also
/// carries the per-step options and optional execution time, plus the on-success and on-failure continuation edges.
/// </summary>
/// <remarks>
/// Exactly one identity is set: <see cref="JobType"/> is non-<see langword="null"/> for steps without arguments, and
/// <see cref="Payload"/>/<see cref="PayloadType"/> are non-<see langword="null"/> for payload steps. Nodes are
/// produced by <see cref="JobWorkflowBuilder.Build"/> and never mutate afterward.
/// </remarks>
[PublicAPI]
public sealed class JobWorkflowNode
{
    internal JobWorkflowNode(
        Type? jobType,
        object? payload,
        Type? payloadType,
        JobOptions? options,
        DateTimeOffset? executionTime,
        JobWorkflowNode? onSuccess,
        JobWorkflowNode? onFailure,
        IReadOnlyList<JobWorkflowNode>? branches = null,
        JoinPolicy? joinPolicy = null,
        string? stepName = null,
        string? resultName = null,
        string? resultVersion = null,
        IReadOnlyList<JobWorkflowDecisionPath>? decisionPaths = null,
        string? decisionPath = null,
        string? signalName = null,
        string? signalVersion = null,
        string? signalOccurrence = null,
        TimeSpan? waitTimeout = null,
        JobWorkflowStaticCompensation? staticCompensation = null
    )
    {
        JobType = jobType;
        Payload = payload;
        PayloadType = payloadType;
        Options = options;
        ExecutionTime = executionTime;
        OnSuccess = onSuccess;
        OnFailure = onFailure;
        Branches = branches ?? [];
        JoinPolicy = joinPolicy;
        StepName = stepName;
        ResultName = resultName;
        ResultVersion = resultVersion;
        DecisionPaths = decisionPaths is { Count: > 0 } ? Array.AsReadOnly([.. decisionPaths]) : [];
        DecisionPath = decisionPath;
        SignalName = signalName;
        SignalVersion = signalVersion;
        SignalOccurrence = signalOccurrence;
        WaitTimeout = waitTimeout;
        StaticCompensation = staticCompensation;
    }

    /// <summary>
    /// Optional display label for this step (from <c>Named(string)</c>, or defaulted to <see cref="ResultName"/> when
    /// <c>Named(JobStepKey&lt;T&gt;)</c> was called without an explicit label).
    /// </summary>
    public string? StepName { get; }

    /// <summary>
    /// Bound step output name when this node (or its typed fan-out) produces a durable step result, or
    /// <see langword="null"/> otherwise.
    /// </summary>
    public string? ResultName { get; }

    /// <summary>
    /// Bound step output schema version when <see cref="ResultName"/> is set, or <see langword="null"/> otherwise.
    /// </summary>
    public string? ResultVersion { get; }

    /// <summary>
    /// The <c>[Job]</c> class of a step without arguments, or <see langword="null"/> when this node is a payload step.
    /// </summary>
    public Type? JobType { get; }

    /// <summary>
    /// The captured request payload for a payload step, or <see langword="null"/> when this node carries a
    /// <see cref="JobType"/>.
    /// </summary>
    public object? Payload { get; }

    /// <summary>
    /// The compile-time type of <see cref="Payload"/> used to resolve the generated descriptor at enqueue, or
    /// <see langword="null"/> when this node carries an explicit <see cref="JobType"/>.
    /// </summary>
    public Type? PayloadType { get; }

    /// <summary>The per-step options captured verbatim, or <see langword="null"/> when none were supplied.</summary>
    public JobOptions? Options { get; }

    /// <summary>The explicit execution instant for this step, or <see langword="null"/> to run as soon as eligible.</summary>
    public DateTimeOffset? ExecutionTime { get; }

    /// <summary>The child that becomes eligible when this node reaches a success terminal state, or <see langword="null"/>.</summary>
    public JobWorkflowNode? OnSuccess { get; }

    /// <summary>The child that becomes eligible when this node reaches a failure terminal state, or <see langword="null"/>.</summary>
    public JobWorkflowNode? OnFailure { get; }

    /// <summary>
    /// The fan-out branches that run in parallel when this node succeeds, or an empty list when this node does not fan
    /// out. A fan-out node's <see cref="OnSuccess"/> is its join, which runs once every branch is done.
    /// </summary>
    public IReadOnlyList<JobWorkflowNode> Branches { get; }

    /// <summary>
    /// The join policy when this node is the join of a fan-out, or <see langword="null"/> for any other node.
    /// </summary>
    public JoinPolicy? JoinPolicy { get; }

    /// <summary>
    /// The declared decision paths when this node is a decider, or an empty list otherwise. Empty paths have a
    /// <see langword="null"/> <see cref="JobWorkflowDecisionPath.Root"/>.
    /// </summary>
    public IReadOnlyList<JobWorkflowDecisionPath> DecisionPaths { get; }

    /// <summary>
    /// The declared decision path name when this node is the root of a decision path, or <see langword="null"/>
    /// otherwise.
    /// </summary>
    public string? DecisionPath { get; }

    /// <summary><see langword="true"/> when this node is a durable workflow wait node with no handler.</summary>
    public bool IsWait => SignalName is not null;

    /// <summary>Declared signal name when this node is a wait, or <see langword="null"/> otherwise.</summary>
    public string? SignalName { get; }

    /// <summary>Declared signal schema version when this node is a wait, or <see langword="null"/> otherwise.</summary>
    public string? SignalVersion { get; }

    /// <summary>Declared signal occurrence identity when this node is a wait, or <see langword="null"/> otherwise.</summary>
    public string? SignalOccurrence { get; }

    /// <summary>Declared wait timeout when this node is a wait, or <see langword="null"/> otherwise.</summary>
    public TimeSpan? WaitTimeout { get; }

    /// <summary>
    /// Static compensation declared on this node via <c>CompensateWith</c>, or <see langword="null"/> when none was
    /// declared.
    /// </summary>
    public JobWorkflowStaticCompensation? StaticCompensation { get; }
}
