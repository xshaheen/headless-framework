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
    /// Validates workflow step and decision metadata on a node before persistence. Shared across manager enqueue and
    /// persistence providers so direct provider writes enforce the exact same invariants as scheduler enqueues.
    /// </summary>
    public static void ValidateWorkflowStepMetadata(
        string function,
        string? stepName,
        string? resultName,
        string? resultVersion,
        string? selectedDecisionPath,
        string? decisionPath,
        string[]? declaredDecisionPaths,
        Func<string, Exception> createError
    )
    {
        if (stepName is not null)
        {
            JobContract.ValidateName(stepName);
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
}
