// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>
/// Timed-descendant gating rules, extracted from the executor's <c>_ShouldRunChild</c> mapping so the
/// claim gate, the release/skip reconcile, and the in-process executor all decide "does the parent's terminal
/// state satisfy this child's <see cref="RunCondition"/>?" the same way. Relational providers cannot call these
/// inside a translated query — they re-express the identical predicate in LINQ/SQL — but the in-memory provider,
/// the manager, and unit tests share this single source of truth.
/// </summary>
internal static class ChainRunConditionRules
{
    /// <summary>
    /// The skip-reason detail written when a timed descendant's parent reached a terminal state that did not satisfy
    /// the child's <see cref="RunCondition"/>. Shared by the executor's skip write, the in-memory provider, and the EF
    /// provider so a non-matching timed child reads identically however it was skipped.
    /// </summary>
    internal const string RunConditionMismatchReason = "Rule RunCondition did not match!";

    /// <summary>
    /// The skip-reason detail written when a child gated by <see cref="RunCondition.OnDecision"/> was skipped because
    /// its parent decider did not select its declared decision path (or did not succeed).
    /// </summary>
    internal const string DecisionPathNotSelectedReason = "Decision path was not selected.";

    /// <summary>Why a job or workflow root that never started was skipped.</summary>
    internal const string MaxLatenessExceededReason = "Maximum lateness elapsed before the first attempt.";

    /// <summary>
    /// The cascade skip-reason detail written on descendants of a rejected decision path.
    /// </summary>
    internal const string DecisionDescendantSkippedReason =
        "Ancestor job was skipped because its decision path was not selected.";

    /// <summary>
    /// The cascade skip-reason detail written on descendants of a job whose parent's run condition did not match.
    /// </summary>
    internal const string AncestorSkippedReason =
        "Ancestor job was skipped after its parent's run condition did not match.";

    /// <summary>
    /// The skip-reason detail written when the bounded sweep finishes an interrupted skip cascade whose parent was
    /// already <see cref="JobStatus.Skipped"/>.
    /// </summary>
    internal const string InterruptedCascadeSkippedReason = "Ancestor job was skipped.";

    /// <summary>
    /// The skip-reason detail written on the untaken branch (and its descendants) of a workflow wait that settled via
    /// signal consumption or timeout.
    /// </summary>
    internal const string WaitBranchNotTakenReason = "Wait settled on the opposite branch.";

    /// <summary>
    /// The skip-reason detail written when a child's parent was cancelled and did not satisfy its run condition.
    /// </summary>
    internal const string ParentCancelledSkipReason = "Parent cancellation did not satisfy the job run condition.";

    /// <summary>
    /// The cascade skip-reason detail written on descendants skipped after parent cancellation.
    /// </summary>
    internal const string ParentCancelledCascadeSkipReason = "Ancestor job was skipped after parent cancellation.";

    /// <summary>
    /// The skip-reason detail written on descendants skipped because an ancestor was cancelled.
    /// </summary>
    internal const string CancelledAncestorSkippedReason = "Ancestor job was cancelled.";

    /// <summary>
    /// Returns <see langword="true"/> when a skip reason represents a non-retryable pruning cause (rejected decision
    /// path, settled wait's untaken branch, or cancelled ancestor) that must close signal keys on skipped waits.
    /// Returns <see langword="false"/> for parent-failure run-condition skips, which keep signal keys <c>Reserved</c>
    /// so the workflow stays retryable.
    /// </summary>
    internal static bool IsClosingSkipReason(string? reason) =>
        string.Equals(reason, DecisionPathNotSelectedReason, StringComparison.Ordinal)
        || string.Equals(reason, DecisionDescendantSkippedReason, StringComparison.Ordinal)
        || string.Equals(reason, WaitBranchNotTakenReason, StringComparison.Ordinal)
        || string.Equals(reason, ParentCancelledSkipReason, StringComparison.Ordinal)
        || string.Equals(reason, ParentCancelledCascadeSkipReason, StringComparison.Ordinal)
        || string.Equals(reason, CancelledAncestorSkippedReason, StringComparison.Ordinal);

    /// <summary>
    /// The terminal states a running/succeeded/failed/cancelled/skipped job can settle into; a
    /// non-terminal parent is never a gate target.
    /// </summary>
    public static bool IsTerminal(JobStatus status) =>
        status
            is JobStatus.Succeeded
                or JobStatus.DueDone
                or JobStatus.Failed
                or JobStatus.Cancelled
                or JobStatus.Skipped;

    /// <summary>
    /// Whether a row in <paramref name="status"/> may take its claim's start. A claimed root or timed row is
    /// <see cref="JobStatus.Queued"/>. A non-timed chain child is claimed with its root and stays
    /// <see cref="JobStatus.Idle"/> under the root's lease, so its start comes from <see cref="JobStatus.Idle"/>. A row
    /// already <see cref="JobStatus.InProgress"/> never matches, so a duplicate start of the same claim cannot restart
    /// it. The claim's generation fence, checked beside this, keeps out a row the claim no longer holds.
    /// </summary>
    public static bool CanStart(JobStatus status, Guid? parentId) =>
        status == JobStatus.Queued || (status == JobStatus.Idle && parentId is not null);

    /// <summary>
    /// <see langword="true"/> for the run conditions whose timed descendant must wait for a specific parent
    /// terminal state before it may be claimed. <see cref="RunCondition.InProgress"/> and a <see langword="null"/>
    /// condition are intentionally NOT gated — they keep their pre-#311 behavior (run concurrently / run at time).
    /// </summary>
    public static bool IsParentTerminalGated(RunCondition? runCondition) =>
        runCondition
            is RunCondition.OnSuccess
                or RunCondition.OnFailure
                or RunCondition.OnCancelled
                or RunCondition.OnFailureOrCancelled
                or RunCondition.OnAnyCompletedStatus
                or RunCondition.OnDecision;

    /// <summary>
    /// Whether a parent that reached <paramref name="parentStatus"/> satisfies the child's
    /// <paramref name="runCondition"/> — the terminal arms of the executor's <c>_ShouldRunChild</c>. Only
    /// meaningful when <paramref name="parentStatus"/> is terminal.
    /// </summary>
    public static bool ParentTerminalMatches(
        RunCondition? runCondition,
        JobStatus parentStatus,
        string? parentSelectedDecisionPath = null,
        string? childDecisionPath = null
    ) =>
        runCondition switch
        {
            RunCondition.OnSuccess => parentStatus is JobStatus.Succeeded or JobStatus.DueDone,
            RunCondition.OnFailure => parentStatus is JobStatus.Failed,
            RunCondition.OnCancelled => parentStatus is JobStatus.Cancelled,
            RunCondition.OnFailureOrCancelled => parentStatus is JobStatus.Failed or JobStatus.Cancelled,
            RunCondition.OnAnyCompletedStatus => parentStatus
                is JobStatus.Succeeded
                    or JobStatus.DueDone
                    or JobStatus.Failed
                    or JobStatus.Cancelled,
            RunCondition.OnDecision => parentStatus is JobStatus.Succeeded or JobStatus.DueDone
                && parentSelectedDecisionPath is not null
                && childDecisionPath is not null
                && string.Equals(parentSelectedDecisionPath, childDecisionPath, StringComparison.Ordinal),
            _ => false,
        };

    /// <summary>
    /// Validates workflow step, decision, and wait metadata on a node before persistence. Shared across manager
    /// enqueue and persistence providers so direct provider writes enforce the exact same invariants as scheduler
    /// enqueues.
    /// </summary>
    public static void ValidateWorkflowStepMetadata(
        string function,
        string? stepName,
        string? resultName,
        string? resultVersion,
        string? selectedDecisionPath,
        string? decisionPath,
        string[]? declaredDecisionPaths,
        Func<string, Exception> createError,
        string? signalName = null,
        string? signalVersion = null,
        string? signalOccurrence = null,
        long? waitTimeoutTicks = null,
        DateTimeOffset? waitArmedAt = null,
        DateTimeOffset? scheduledAt = null,
        Guid? joinId = null,
        JoinPolicy? joinPolicy = null
    )
    {
        if (stepName is not null)
        {
            JobContract.ValidateName(stepName);
        }

        var isWait = JobContract.IsWorkflowWaitFunction(function);
        var hasAnyWaitField =
            signalName is not null
            || signalVersion is not null
            || signalOccurrence is not null
            || waitTimeoutTicks is not null
            || waitArmedAt is not null;

        if (isWait)
        {
            if (signalName is null || signalVersion is null || signalOccurrence is null || waitTimeoutTicks is null)
            {
                throw createError(
                    "Workflow wait node must specify SignalName, SignalVersion, SignalOccurrence, and WaitTimeoutTicks."
                );
            }

            JobContract.ValidateName(signalName);
            JobContract.ValidateVersion(signalVersion);
            JobContract.ValidateName(signalOccurrence);
            JobContract.ValidateWaitTimeout(TimeSpan.FromTicks(waitTimeoutTicks.Value));

            if (waitArmedAt is not null)
            {
                throw createError("Workflow wait node cannot supply WaitArmedAt at enqueue.");
            }

            if (scheduledAt is not null)
            {
                throw createError("Workflow wait node cannot supply ScheduledAt at enqueue; arming sets its due time.");
            }

            if (resultName is not null || resultVersion is not null)
            {
                throw createError("Workflow wait node cannot be bound to a JobStepKey<T>.");
            }

            if (joinId is not null || joinPolicy is not null)
            {
                throw createError("Workflow wait node cannot be a fan-out branch or join.");
            }

            if (declaredDecisionPaths is not null)
            {
                throw createError("Workflow wait node cannot declare decision paths.");
            }
        }
        else if (hasAnyWaitField)
        {
            throw createError(
                $"Workflow step '{function}' cannot specify wait signal metadata unless its function is '{JobContract.WorkflowWaitFunction}'."
            );
        }

        if ((resultName is null) != (resultVersion is null))
        {
            throw createError($"Workflow step '{function}' must specify both ResultName and ResultVersion or neither.");
        }

        if (resultName is not null)
        {
            JobContract.ValidateName(resultName);
            JobContract.ValidateVersion(resultVersion!);
        }

        if (selectedDecisionPath is not null)
        {
            throw createError($"Workflow step '{function}' cannot supply SelectedDecisionPath at enqueue.");
        }

        if (decisionPath is not null)
        {
            JobContract.ValidateName(decisionPath);
        }

        if (declaredDecisionPaths is null)
        {
            return;
        }

        if (declaredDecisionPaths.Length == 0)
        {
            throw createError($"Workflow decider '{function}' must declare at least one decision path.");
        }

        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in declaredDecisionPaths)
        {
            var validated = JobContract.ValidateName(path);
            if (!seenPaths.Add(validated))
            {
                throw createError($"Workflow decider '{function}' declares duplicate decision path '{validated}'.");
            }
        }
    }

    /// <summary>
    /// Validates every workflow wait node in <paramref name="root"/> (rejecting root waits, duplicate signal keys on
    /// one ancestor chain, duplicate <c>(ScopeKey, SignalName, Occurrence)</c> within the workflow, and non-portable
    /// wait tenant IDs) and returns the waits in ordinal key order.
    /// </summary>
    public static List<TimeJobEntity> CollectAndValidateWorkflowWaits(
        TimeJobEntity root,
        IReadOnlyList<TimeJobEntity> flattened
    )
    {
        if (JobContract.IsWorkflowWaitFunction(root.Function))
        {
            throw new InvalidOperationException("Workflow root step cannot be a wait node.");
        }

        var waits = new List<TimeJobEntity>();
        var seenKeys = new HashSet<(string ScopeKey, string SignalName, string Occurrence)>();

        foreach (var node in flattened)
        {
            node.HasDirectWaitChild =
                node.Children is { Count: > 0 }
                && node.Children.Any(static child => JobContract.IsWorkflowWaitFunction(child.Function));

            if (!JobContract.IsWorkflowWaitFunction(node.Function))
            {
                continue;
            }

            if (node.TenantId is not null)
            {
                JobContract.ValidateName(node.TenantId);
                if (node.TenantId.Length > JobsTenancyOptions.TenantIdMaxLength)
                {
                    throw new InvalidOperationException(
                        $"Tenant identifier exceeds maximum length of {JobsTenancyOptions.TenantIdMaxLength}."
                    );
                }
            }

            var scopeKey = JobContract.CanonicalScopeKey(node.TenantId);
            var tuple = (scopeKey, node.SignalName!, node.SignalOccurrence!);
            if (!seenKeys.Add(tuple))
            {
                throw new InvalidOperationException(
                    $"Duplicate wait occurrence '{node.SignalOccurrence}' for signal '{node.SignalName}' in one workflow."
                );
            }

            waits.Add(node);
        }

        if (waits.Count > 1)
        {
            _EnsureNoDuplicateSignalPerAncestorChain(root, [with(StringComparer.Ordinal)]);
        }

        return waits;
    }

    private static void _EnsureNoDuplicateSignalPerAncestorChain(TimeJobEntity node, HashSet<string> ancestorSignals)
    {
        var added = false;
        if (JobContract.IsWorkflowWaitFunction(node.Function))
        {
            if (!ancestorSignals.Add(node.SignalName!))
            {
                throw new InvalidOperationException($"Duplicate signal key '{node.SignalName}' on one ancestor chain.");
            }

            added = true;
        }

        if (node.Children is { Count: > 0 })
        {
            foreach (var child in node.Children)
            {
                _EnsureNoDuplicateSignalPerAncestorChain(child, ancestorSignals);
            }
        }

        if (added)
        {
            ancestorSignals.Remove(node.SignalName!);
        }
    }

    /// <summary>
    /// Decides whether a skipped subtree whose first non-<see cref="JobStatus.Skipped"/> ancestor has
    /// <paramref name="parentStatus"/> and <paramref name="parentFunction"/> closes any signal keys inside the skipped
    /// subtree. Any skipped branch under a <see cref="JobStatus.Cancelled"/> or already-succeeded
    /// (<see cref="JobStatus.Succeeded"/>/<see cref="JobStatus.DueDone"/>) parent, or under a timed-out wait
    /// (<see cref="JobStatus.Failed"/> on <see cref="JobContract.WorkflowWaitFunction"/>), can never be reopened and
    /// closes its keys; a skipped branch under a failed non-wait parent keeps its wait keys <c>Reserved</c>.
    /// </summary>
    public static bool ShouldCloseWaitSignalForNonSkippedAncestor(JobStatus parentStatus, string? parentFunction) =>
        parentStatus switch
        {
            JobStatus.Cancelled => true,
            JobStatus.Succeeded or JobStatus.DueDone => true,
            JobStatus.Failed => JobContract.IsWorkflowWaitFunction(parentFunction),
            _ => false,
        };
}
