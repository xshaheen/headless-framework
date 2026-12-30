// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// The mutable authoring surface for a <see cref="JobWorkflow"/>, returned by the <see cref="JobWorkflow.Start{TRequest}(TRequest, JobOptions?)"/>
/// factories. Extend the tree through <see cref="Root"/> (and the child handles it returns), then call
/// <see cref="Build"/> once to freeze it into an immutable <see cref="JobWorkflow"/>. After <see cref="Build"/> the
/// builder and all of its node handles reject further authoring.
/// </summary>
public sealed class JobWorkflowBuilder
{
    private readonly string? _name;
    private bool _hasDeadline;
    private TimeSpan? _deadlineDuration;
    private DateTimeOffset? _deadlineAt;
    private TimeSpan? _maxLateness;
    private string? _schedulePolicyName;
    private SchedulePolicyViolationAction _schedulePolicyViolationAction;

    internal JobWorkflowBuilder(
        Type? jobType,
        object? payload,
        Type? payloadType,
        JobOptions? options,
        DateTimeOffset? scheduledAt,
        string? name = null,
        TimeSpan? deadlineDuration = null,
        DateTimeOffset? deadlineAt = null
    )
    {
        _name = name;
        _deadlineDuration = deadlineDuration;
        _deadlineAt = deadlineAt;
        _hasDeadline = deadlineDuration is not null || deadlineAt is not null;
        Root = new JobWorkflowNodeBuilder(this, jobType, payload, payloadType, options, scheduledAt);
    }

    /// <summary>The handle to the root step; attach continuations to it with <c>Then</c> / <c>Catch</c>.</summary>
    public JobWorkflowNodeBuilder Root { get; }

    internal bool IsBuilt { get; private set; }

    /// <summary>
    /// Sets a relative workflow deadline counted from the enqueue store write. Rejects non-positive durations,
    /// overflows, and duplicate deadline declarations.
    /// </summary>
    /// <param name="duration">Positive duration from the enqueue store write until the workflow expires.</param>
    /// <returns>This builder for fluent chaining.</returns>
    public JobWorkflowBuilder Deadline(TimeSpan duration)
    {
        EnsureNotBuilt();

        if (_hasDeadline)
        {
            throw new InvalidOperationException(
                "A workflow deadline has already been declared on this builder; declare at most one deadline per workflow."
            );
        }

        _deadlineDuration = JobContract.ValidateWorkflowDeadline(duration, nameof(duration));
        _hasDeadline = true;
        return this;
    }

    /// <summary>
    /// Sets an absolute workflow deadline instant (normalized to UTC). Rejects duplicate deadline declarations.
    /// </summary>
    /// <param name="deadlineAt">Absolute UTC instant at which the workflow expires.</param>
    /// <returns>This builder for fluent chaining.</returns>
    public JobWorkflowBuilder Deadline(DateTimeOffset deadlineAt)
    {
        EnsureNotBuilt();

        if (_hasDeadline)
        {
            throw new InvalidOperationException(
                "A workflow deadline has already been declared on this builder; declare at most one deadline per workflow."
            );
        }

        _deadlineAt = deadlineAt.ToUniversalTime();
        _hasDeadline = true;
        return this;
    }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public JobWorkflowBuilder Deadline(DateTime deadlineAt) =>
        throw new NotSupportedException(
            "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset."
        );

    /// <summary>
    /// Sets how long past its due time the root's first attempt may still start. A workflow whose root would start
    /// later ends <see cref="JobWorkflowStatus.Skipped"/> without running any step.
    /// </summary>
    /// <param name="maxLateness">Positive limit counted from the root's due time, judged on the store clock.</param>
    /// <returns>This builder for fluent chaining.</returns>
    /// <remarks>It applies to the root only. Declare it here or in the root's options, not both.</remarks>
    public JobWorkflowBuilder MaxLateness(TimeSpan maxLateness)
    {
        EnsureNotBuilt();

        if (_maxLateness is not null)
        {
            throw new InvalidOperationException("A maximum lateness has already been declared on this builder.");
        }

        _maxLateness = JobContract.ValidateMaxLateness(maxLateness, nameof(maxLateness));
        return this;
    }

    /// <summary>
    /// Admits the root's due time against a stored schedule policy. Later steps start when their predecessors end, so
    /// the policy does not judge them.
    /// </summary>
    /// <param name="policyName">The stored policy.</param>
    /// <param name="violationAction">What to do when the policy excludes the due time.</param>
    /// <returns>This builder for fluent chaining.</returns>
    /// <remarks>Declare it here or in the root's options, not both.</remarks>
    public JobWorkflowBuilder SchedulePolicy(
        string policyName,
        SchedulePolicyViolationAction violationAction = SchedulePolicyViolationAction.Reject
    )
    {
        EnsureNotBuilt();

        if (_schedulePolicyName is not null)
        {
            throw new InvalidOperationException("A schedule policy has already been declared on this builder.");
        }

        if (!Enum.IsDefined(violationAction))
        {
            throw new ArgumentOutOfRangeException(nameof(violationAction));
        }

        _schedulePolicyName = JobContract.ValidateName(policyName);
        _schedulePolicyViolationAction = violationAction;
        return this;
    }

    /// <summary>
    /// Validates the authored tree and freezes it into an immutable <see cref="JobWorkflow"/>. Each builder produces a
    /// single chain: after the first successful call the builder and its handles are immutable.
    /// </summary>
    /// <returns>The immutable chain consumed by the scheduler's chain enqueue path.</returns>
    /// <exception cref="InvalidOperationException">
    /// The builder has already been built, a fan-out has no join, or the longest root-to-leaf path (counting on-success
    /// and on-failure edges alike) exceeds <see cref="JobWorkflow.MaxStructuralDepth"/>.
    /// </exception>
    public JobWorkflow Build()
    {
        if (IsBuilt)
        {
            throw new InvalidOperationException(
                "This chain builder has already been built; each builder produces a single immutable JobWorkflow."
            );
        }

        _EnsureFanOutsJoined(Root);
        _EnsureValidDecisionPaths(Root);
        _EnsureMaxLatenessOnRootOnly(Root, isRoot: true);
        _EnsureSchedulePolicyOnRootOnly(Root, isRoot: true);

        if (_schedulePolicyName is not null && Root.Options?.SchedulePolicyName is not null)
        {
            throw new InvalidOperationException(
                "Declare the root's schedule policy on the workflow builder or in the root step's options, not both."
            );
        }

        if (
            _maxLateness is not null
            && Root.Options is { } root
            && (root.MaxLateness is not null || root.DisableMaxLateness)
        )
        {
            throw new InvalidOperationException(
                "Declare the root's maximum lateness on the workflow builder or in the root step's options, not both."
            );
        }
        _EnsureUniqueOutputNames(Root, [with(StringComparer.Ordinal)]);
        _EnsureValidWaits(Root, [with(StringComparer.Ordinal)], [with(SignalOccurrenceKeyComparer.Instance)]);
        var depth = _MaxDepth(Root);

        if (depth > JobWorkflow.MaxStructuralDepth)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The chain has a depth of {depth} nodes, which exceeds the maximum structural depth of {JobWorkflow.MaxStructuralDepth} nodes (on-success and on-failure edges both count toward depth)."
                )
            );
        }

        IsBuilt = true;

        return new JobWorkflow(
            _Freeze(Root),
            depth,
            _name,
            _deadlineDuration,
            _deadlineAt,
            _maxLateness,
            _schedulePolicyName,
            _schedulePolicyViolationAction
        );
    }

    internal void EnsureNotBuilt()
    {
        if (IsBuilt)
        {
            throw new InvalidOperationException(
                "The chain has already been built and is now immutable; author the whole chain before calling Build()."
            );
        }
    }

    private static int _MaxDepth(JobWorkflowNodeBuilder node)
    {
        var success = node.OnSuccessNode is null ? 0 : _MaxDepth(node.OnSuccessNode);
        var failure = node.OnFailureNode is null ? 0 : _MaxDepth(node.OnFailureNode);
        // A branch is a leaf one level below the fan-out node, like the join beside it.
        var branches = node.Branches.Count == 0 ? 0 : 1;
        var decisionDepth = 0;

        for (var i = 0; i < node.DecisionPaths.Count; i++)
        {
            if (node.DecisionPaths[i].Root is { } pathRoot)
            {
                decisionDepth = Math.Max(decisionDepth, _MaxDepth(pathRoot));
            }
        }

        return 1 + Math.Max(Math.Max(success, failure), Math.Max(branches, decisionDepth));
    }

    private static void _EnsureMaxLatenessOnRootOnly(JobWorkflowNodeBuilder node, bool isRoot)
    {
        if (!isRoot && node.Options?.MaxLateness is not null)
        {
            throw new InvalidOperationException(
                "Only the root step accepts a maximum lateness; a later step starts when its predecessor ends."
            );
        }

        if (node.OnSuccessNode is not null)
        {
            _EnsureMaxLatenessOnRootOnly(node.OnSuccessNode, isRoot: false);
        }

        if (node.OnFailureNode is not null)
        {
            _EnsureMaxLatenessOnRootOnly(node.OnFailureNode, isRoot: false);
        }

        foreach (var branch in node.Branches)
        {
            _EnsureMaxLatenessOnRootOnly(branch, isRoot: false);
        }

        for (var i = 0; i < node.DecisionPaths.Count; i++)
        {
            if (node.DecisionPaths[i].Root is { } pathRoot)
            {
                _EnsureMaxLatenessOnRootOnly(pathRoot, isRoot: false);
            }
        }
    }

    private static void _EnsureSchedulePolicyOnRootOnly(JobWorkflowNodeBuilder node, bool isRoot)
    {
        if (!isRoot && node.Options?.SchedulePolicyName is not null)
        {
            throw new InvalidOperationException(
                "Only the root step accepts a schedule policy; a later step starts when its predecessor ends."
            );
        }

        if (node.OnSuccessNode is not null)
        {
            _EnsureSchedulePolicyOnRootOnly(node.OnSuccessNode, isRoot: false);
        }

        if (node.OnFailureNode is not null)
        {
            _EnsureSchedulePolicyOnRootOnly(node.OnFailureNode, isRoot: false);
        }

        foreach (var branch in node.Branches)
        {
            _EnsureSchedulePolicyOnRootOnly(branch, isRoot: false);
        }

        for (var i = 0; i < node.DecisionPaths.Count; i++)
        {
            if (node.DecisionPaths[i].Root is { } pathRoot)
            {
                _EnsureSchedulePolicyOnRootOnly(pathRoot, isRoot: false);
            }
        }
    }

    private static void _EnsureFanOutsJoined(JobWorkflowNodeBuilder node)
    {
        if (node.Branches.Count != 0 && node.OnSuccessNode is null)
        {
            throw new InvalidOperationException(
                "A fan-out has no join; call Join(...) on the builder FanOut(...) returns before calling Build()."
            );
        }

        if (node.OnSuccessNode is not null)
        {
            _EnsureFanOutsJoined(node.OnSuccessNode);
        }

        if (node.OnFailureNode is not null)
        {
            _EnsureFanOutsJoined(node.OnFailureNode);
        }

        for (var i = 0; i < node.DecisionPaths.Count; i++)
        {
            if (node.DecisionPaths[i].Root is { } pathRoot)
            {
                _EnsureFanOutsJoined(pathRoot);
            }
        }
    }

    private static void _EnsureValidDecisionPaths(JobWorkflowNodeBuilder node)
    {
        if (node.DecisionPaths.Count != 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < node.DecisionPaths.Count; i++)
            {
                var entry = node.DecisionPaths[i];
                var validated = JobContract.ValidateName(entry.Path.Name);
                if (!seen.Add(validated))
                {
                    throw new InvalidOperationException(
                        $"Duplicate decision path '{validated}'; each path name may be declared once per decider."
                    );
                }

                if (entry.Root is { } pathRoot)
                {
                    _EnsureValidDecisionPaths(pathRoot);
                }
            }
        }

        if (node.OnSuccessNode is not null)
        {
            _EnsureValidDecisionPaths(node.OnSuccessNode);
        }

        if (node.OnFailureNode is not null)
        {
            _EnsureValidDecisionPaths(node.OnFailureNode);
        }
    }

    private static void _EnsureUniqueOutputNames(JobWorkflowNodeBuilder node, HashSet<string> usedOutputNames)
    {
        if (node.ResultName is { } outputName && !usedOutputNames.Add(outputName))
        {
            throw new InvalidOperationException(
                $"Duplicate workflow output name '{outputName}'; each output name must identify either one producer step or one fan-out group."
            );
        }

        if (node.Branches.Count > 0 && node.Branches[0].ResultName is { } groupOutputName)
        {
            if (!usedOutputNames.Add(groupOutputName))
            {
                throw new InvalidOperationException(
                    $"Duplicate workflow output name '{groupOutputName}'; each output name must identify either one producer step or one fan-out group."
                );
            }
        }

        if (node.OnSuccessNode is not null)
        {
            _EnsureUniqueOutputNames(node.OnSuccessNode, usedOutputNames);
        }

        if (node.OnFailureNode is not null)
        {
            _EnsureUniqueOutputNames(node.OnFailureNode, usedOutputNames);
        }

        for (var i = 0; i < node.DecisionPaths.Count; i++)
        {
            if (node.DecisionPaths[i].Root is { } pathRoot)
            {
                _EnsureUniqueOutputNames(pathRoot, usedOutputNames);
            }
        }
    }

    private static void _EnsureValidWaits(
        JobWorkflowNodeBuilder node,
        HashSet<string> ancestorSignalNames,
        HashSet<(string SignalName, string Occurrence)> workflowSignalKeys
    )
    {
        var addedSignal = false;
        if (node.IsWait)
        {
            if (node.ResultName is not null)
            {
                throw new InvalidOperationException(
                    "A wait node has no handler or step output; Named(JobStepKey<T>) is not allowed on a wait."
                );
            }

            if (node.DecisionPaths.Count != 0)
            {
                throw new InvalidOperationException("A wait node cannot declare decision paths.");
            }

            if (node.StaticCompensation is not null)
            {
                throw new InvalidOperationException(
                    "A wait node has no handler or side effect to undo; CompensateWith is not allowed on a wait."
                );
            }

            if (!ancestorSignalNames.Add(node.SignalName!))
            {
                throw new InvalidOperationException(
                    $"Duplicate signal key '{node.SignalName}' on one ancestor chain; each ancestor chain may hold at most one wait per signal key so GetSignalAsync resolves unambiguously."
                );
            }

            addedSignal = true;

            if (!workflowSignalKeys.Add((node.SignalName!, node.SignalOccurrence!)))
            {
                throw new InvalidOperationException(
                    $"Duplicate wait occurrence '{node.SignalOccurrence}' for signal '{node.SignalName}' in one workflow; every wait must declare a unique occurrence."
                );
            }
        }

        try
        {
            foreach (var branch in node.Branches)
            {
                if (branch.IsWait)
                {
                    throw new InvalidOperationException("A wait cannot be a fan-out branch in this version.");
                }
            }

            if (node.OnSuccessNode is not null)
            {
                _EnsureValidWaits(node.OnSuccessNode, ancestorSignalNames, workflowSignalKeys);
            }

            if (node.OnFailureNode is not null)
            {
                _EnsureValidWaits(node.OnFailureNode, ancestorSignalNames, workflowSignalKeys);
            }

            for (var i = 0; i < node.DecisionPaths.Count; i++)
            {
                if (node.DecisionPaths[i].Root is { } pathRoot)
                {
                    _EnsureValidWaits(pathRoot, ancestorSignalNames, workflowSignalKeys);
                }
            }
        }
        finally
        {
            if (addedSignal)
            {
                ancestorSignalNames.Remove(node.SignalName!);
            }
        }
    }

    private sealed class SignalOccurrenceKeyComparer : IEqualityComparer<(string SignalName, string Occurrence)>
    {
        public static readonly SignalOccurrenceKeyComparer Instance = new();

        public bool Equals((string SignalName, string Occurrence) x, (string SignalName, string Occurrence) y) =>
            string.Equals(x.SignalName, y.SignalName, StringComparison.Ordinal)
            && string.Equals(x.Occurrence, y.Occurrence, StringComparison.Ordinal);

        public int GetHashCode((string SignalName, string Occurrence) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.SignalName),
                StringComparer.Ordinal.GetHashCode(obj.Occurrence)
            );
    }

    private static JobWorkflowNode _Freeze(JobWorkflowNodeBuilder node)
    {
        var onSuccess = node.OnSuccessNode is null ? null : _Freeze(node.OnSuccessNode);
        var onFailure = node.OnFailureNode is null ? null : _Freeze(node.OnFailureNode);
        var branches = node.Branches.Count == 0 ? null : node.Branches.Select(_Freeze).ToArray();
        var decisionPaths =
            node.DecisionPaths.Count == 0
                ? null
                : node
                    .DecisionPaths.Select(static entry => new JobWorkflowDecisionPath(
                        entry.Path,
                        entry.Root is null ? null : _Freeze(entry.Root)
                    ))
                    .ToArray();

        return new JobWorkflowNode(
            node.JobType,
            node.Payload,
            node.PayloadType,
            node.Options,
            node.ScheduledAt,
            onSuccess,
            onFailure,
            branches,
            node.JoinPolicy,
            node.StepName,
            node.ResultName,
            node.ResultVersion,
            decisionPaths,
            node.DecisionPath,
            node.SignalName,
            node.SignalVersion,
            node.SignalOccurrence,
            node.WaitTimeout,
            node.StaticCompensation
        );
    }
}
