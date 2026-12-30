// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// Evaluates the final <see cref="JobWorkflowStatus"/> of a workflow once every member row is terminal.
/// </summary>
/// <remarks>
/// Rules are applied in strict order:
/// <list type="number">
/// <item><see cref="JobWorkflowStatus.Cancelled"/> when the workflow instance has <c>CancelRequested</c> set.</item>
/// <item><see cref="JobWorkflowStatus.Failed"/> when any member ended <c>Failed</c> and was not handled.</item>
/// <item><see cref="JobWorkflowStatus.Cancelled"/> when any member ended <c>Cancelled</c> and was not handled.</item>
/// <item><see cref="JobWorkflowStatus.Succeeded"/> otherwise (<c>Skipped</c> members do not count).</item>
/// </list>
/// A <c>Failed</c> member is handled when its <see cref="RunCondition.OnFailure"/> (<c>Catch</c>) child ended
/// <c>Succeeded</c> or <c>DueDone</c>, or when that <c>Catch</c> failed and was itself handled. A fan-out branch never
/// counts on its own when its join reached any terminal status other than <c>Skipped</c>; when its join ended
/// <c>Skipped</c>, the join speaks for nothing and its branches count on their own.
/// </remarks>
public static class JobWorkflowOutcomeEvaluator
{
    /// <summary>Computes the workflow's final status from <paramref name="cancelRequested"/> and its terminal members.</summary>
    /// <param name="cancelRequested">Whether workflow cancellation was recorded on the instance row.</param>
    /// <param name="members">All non-completion member projections of the workflow.</param>
    /// <returns>The workflow's terminal status.</returns>
    public static JobWorkflowStatus Evaluate(bool cancelRequested, IReadOnlyList<WorkflowMemberProjection> members) =>
        Evaluate(cancelRequested ? JobWorkflowEndReason.Cancellation : null, members);

    /// <summary>Computes the workflow's forward outcome from <paramref name="recordedEndReason"/> and its terminal forward members.</summary>
    /// <param name="recordedEndReason">The end reason already recorded on the workflow instance, if any.</param>
    /// <param name="members">All non-completion forward member projections of the workflow.</param>
    /// <returns>The ordinary forward outcome (<see cref="JobWorkflowStatus.Succeeded"/>, <see cref="JobWorkflowStatus.Failed"/>, or <see cref="JobWorkflowStatus.Cancelled"/>), or <see cref="JobWorkflowStatus.Skipped"/> when a maximum lateness is recorded.</returns>
    public static JobWorkflowStatus Evaluate(
        JobWorkflowEndReason? recordedEndReason,
        IReadOnlyList<WorkflowMemberProjection> members
    )
    {
        Argument.IsNotNull(members);

        if (recordedEndReason == JobWorkflowEndReason.Cancellation)
        {
            return JobWorkflowStatus.Cancelled;
        }

        if (recordedEndReason == JobWorkflowEndReason.Deadline)
        {
            return JobWorkflowStatus.Failed;
        }

        if (recordedEndReason is JobWorkflowEndReason.MaxLateness or JobWorkflowEndReason.SchedulePolicy)
        {
            return JobWorkflowStatus.Skipped;
        }

        if (members.Count == 0)
        {
            return JobWorkflowStatus.Succeeded;
        }

        var nodes = new OutcomeNode[members.Count];
        for (var i = 0; i < members.Count; i++)
        {
            var m = members[i];
            nodes[i] = new OutcomeNode(m.Id, m.ParentId, m.RunCondition, m.JoinId, m.Status);
        }

        var (unhandledFailedIds, hasUnhandledCancellation) = _CollectUnhandledOutcomes(nodes);
        if (unhandledFailedIds.Count > 0)
        {
            return JobWorkflowStatus.Failed;
        }

        return hasUnhandledCancellation ? JobWorkflowStatus.Cancelled : JobWorkflowStatus.Succeeded;
    }

    /// <summary>
    /// Computes the forward workflow retry selection and refusal verdict using the exact unhandled-failure rules of
    /// <see cref="Evaluate(JobWorkflowEndReason?, IReadOnlyList{WorkflowMemberProjection})"/>.
    /// </summary>
    /// <param name="members">All non-completion forward members of the workflow.</param>
    /// <param name="signalKeyStatesByWaitId">
    /// Optional map from wait job identifier to its current <see cref="JobSignalKeyState"/>, required whenever any
    /// wait member is present in <paramref name="members"/>.
    /// </param>
    /// <returns>
    /// A <see cref="WorkflowRetryPlan"/> naming the causal frontier roots and full reset closure when eligible, or
    /// the refusal reason when ineligible.
    /// </returns>
    public static WorkflowRetryPlan PlanRetry(
        IReadOnlyList<WorkflowRetryMember> members,
        IReadOnlyDictionary<Guid, JobSignalKeyState>? signalKeyStatesByWaitId = null
    )
    {
        Argument.IsNotNull(members);

        if (members.Count == 0)
        {
            return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.EmptySelection);
        }

        var nodes = new OutcomeNode[members.Count];
        var byId = new Dictionary<Guid, WorkflowRetryMember>(members.Count);
        var outgoing = new Dictionary<Guid, List<Guid>>(members.Count);
        Dictionary<Guid, List<WorkflowRetryMember>>? branchesByJoin = null;

        for (var i = 0; i < members.Count; i++)
        {
            var member = members[i];
            nodes[i] = new OutcomeNode(member.Id, member.ParentId, member.RunCondition, member.JoinId, member.Status);
            byId[member.Id] = member;

            if (member.ParentId is { } parentId)
            {
                _AddEdge(outgoing, parentId, member.Id);
            }

            if (member.JoinId is { } joinId)
            {
                _AddEdge(outgoing, member.Id, joinId);
                branchesByJoin ??= [];
                if (!branchesByJoin.TryGetValue(joinId, out var branchList))
                {
                    branchList = [];
                    branchesByJoin[joinId] = branchList;
                }

                branchList.Add(member);
            }
        }

        var (unhandledFailedIds, _) = _CollectUnhandledOutcomes(nodes);
        if (unhandledFailedIds.Count == 0)
        {
            return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.EmptySelection);
        }

        var candidateRoots = new HashSet<Guid>(unhandledFailedIds.Count);
        for (var i = 0; i < unhandledFailedIds.Count; i++)
        {
            var failedId = unhandledFailedIds[i];
            var failedMember = byId[failedId];

            if (
                failedMember.JoinPolicy is not null
                && string.Equals(
                    failedMember.FailureFingerprint,
                    JobFailureFingerprints.JoinBranchesNotSucceeded,
                    StringComparison.Ordinal
                )
            )
            {
                if (branchesByJoin is null || !branchesByJoin.TryGetValue(failedId, out var branches))
                {
                    return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.EmptySelection);
                }

                var expandedAny = false;
                for (var b = 0; b < branches.Count; b++)
                {
                    var branch = branches[b];
                    if (!JobRequeueRules.IsSuccess(branch.Status))
                    {
                        candidateRoots.Add(branch.Id);
                        expandedAny = true;
                    }
                }

                if (!expandedAny)
                {
                    return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.EmptySelection);
                }
            }
            else
            {
                candidateRoots.Add(failedId);
            }
        }

        if (candidateRoots.Count == 0)
        {
            return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.EmptySelection);
        }

        // Compute every strict descendant reachable from candidateRoots through both edge kinds (parent-to-child and
        // branch-to-join). In a DAG, a candidate root is dominated iff it appears in strictDescendants.
        var strictDescendants = new HashSet<Guid>();
        var queue = new Queue<Guid>();

        foreach (var rootId in candidateRoots)
        {
            if (outgoing.TryGetValue(rootId, out var neighbors))
            {
                for (var i = 0; i < neighbors.Count; i++)
                {
                    var nextId = neighbors[i];
                    if (byId.ContainsKey(nextId) && strictDescendants.Add(nextId))
                    {
                        queue.Enqueue(nextId);
                    }
                }
            }
        }

        while (queue.Count > 0)
        {
            var currentId = queue.Dequeue();
            if (!outgoing.TryGetValue(currentId, out var neighbors))
            {
                continue;
            }

            for (var i = 0; i < neighbors.Count; i++)
            {
                var nextId = neighbors[i];
                if (byId.ContainsKey(nextId) && strictDescendants.Add(nextId))
                {
                    queue.Enqueue(nextId);
                }
            }
        }

        var frontierRootSet = new HashSet<Guid>(candidateRoots.Count);
        foreach (var rootId in candidateRoots)
        {
            if (!strictDescendants.Contains(rootId))
            {
                frontierRootSet.Add(rootId);
            }
        }

        if (frontierRootSet.Count == 0)
        {
            return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.EmptySelection);
        }

        var selectedSet = new HashSet<Guid>(frontierRootSet.Count + strictDescendants.Count);
        foreach (var id in frontierRootSet)
        {
            selectedSet.Add(id);
        }

        foreach (var id in strictDescendants)
        {
            selectedSet.Add(id);
        }

        var frontierRootIds = new List<Guid>(frontierRootSet);
        frontierRootIds.Sort();

        var selectedIds = new List<Guid>(selectedSet);
        selectedIds.Sort();

        for (var i = 0; i < selectedIds.Count; i++)
        {
            var id = selectedIds[i];
            var member = byId[id];

            if (!Internal.ChainRunConditionRules.IsTerminal(member.Status))
            {
                return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.NonTerminalMember);
            }

            if (JobRequeueRules.IsSuccess(member.Status))
            {
                return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.IncludesSuccess);
            }

            if (member.Status == JobStatus.Cancelled)
            {
                return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.IncludesCancellation);
            }

            if (member.Status == JobStatus.Skipped)
            {
                if (frontierRootSet.Contains(id) || !IsRunConditionSkipReason(member.SkippedReason))
                {
                    return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.IncludesNonRunConditionSkip);
                }
            }

            if (JobContract.IsWorkflowWaitFunction(member.Function))
            {
                if (
                    member.WaitArmedAt is not null
                    || signalKeyStatesByWaitId is null
                    || !signalKeyStatesByWaitId.TryGetValue(id, out var keyState)
                    || keyState != JobSignalKeyState.Reserved
                )
                {
                    return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.IncludesTouchedWait);
                }
            }
        }

        return new WorkflowRetryPlan
        {
            RefusalReason = WorkflowRetryRefusalReason.None,
            FrontierRootIds = frontierRootIds,
            SelectedIds = selectedIds,
        };
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="skippedReason"/> identifies a skip caused by a workflow
    /// run-condition or decision-path mismatch under an ancestor (including crash-interrupted skip cascade recovery),
    /// as opposed to a manual/node-death skip, cancellation skip, or untaken wait branch skip.
    /// </summary>
    internal static bool IsRunConditionSkipReason(string? skippedReason) =>
        string.Equals(
            skippedReason,
            Internal.ChainRunConditionRules.RunConditionMismatchReason,
            StringComparison.Ordinal
        )
        || string.Equals(skippedReason, Internal.ChainRunConditionRules.AncestorSkippedReason, StringComparison.Ordinal)
        || string.Equals(
            skippedReason,
            Internal.ChainRunConditionRules.DecisionPathNotSelectedReason,
            StringComparison.Ordinal
        )
        || string.Equals(
            skippedReason,
            Internal.ChainRunConditionRules.DecisionDescendantSkippedReason,
            StringComparison.Ordinal
        )
        || string.Equals(
            skippedReason,
            Internal.ChainRunConditionRules.InterruptedCascadeSkippedReason,
            StringComparison.Ordinal
        );

    /// <summary>
    /// Resolves both the forward outcome and its authoritative <see cref="JobWorkflowEndReason"/> once all forward
    /// members are terminal, applying the deadline precedence rule: an earlier recorded
    /// <see cref="JobWorkflowEndReason.Cancellation"/> wins; otherwise a recorded
    /// <see cref="JobWorkflowEndReason.Deadline"/> or any forward terminal stamp at or after
    /// <paramref name="deadlineAt"/> produces <see cref="JobWorkflowStatus.Failed"/> with
    /// <see cref="JobWorkflowEndReason.Deadline"/>; work that finished strictly before <paramref name="deadlineAt"/>
    /// keeps its ordinary outcome even if completion runs late.
    /// </summary>
    public static (JobWorkflowStatus Status, JobWorkflowEndReason? EndReason) EvaluateOutcome(
        JobWorkflowEndReason? recordedEndReason,
        DateTimeOffset? deadlineAt,
        IReadOnlyList<WorkflowMemberProjection> members
    )
    {
        Argument.IsNotNull(members);

        if (recordedEndReason == JobWorkflowEndReason.Cancellation)
        {
            return (JobWorkflowStatus.Cancelled, JobWorkflowEndReason.Cancellation);
        }

        if (recordedEndReason == JobWorkflowEndReason.Deadline)
        {
            return (JobWorkflowStatus.Failed, JobWorkflowEndReason.Deadline);
        }

        if (recordedEndReason is JobWorkflowEndReason.MaxLateness or JobWorkflowEndReason.SchedulePolicy)
        {
            return (JobWorkflowStatus.Skipped, recordedEndReason);
        }

        if (deadlineAt is { } deadline)
        {
            for (var i = 0; i < members.Count; i++)
            {
                var member = members[i];

                // Untaken Catch, Decision, and Wait branches that the framework pruned as Skipped after a predecessor
                // finished do not represent executed forward work; late cleanup of a dead branch must not turn an
                // already-succeeded workflow into a deadline failure.
                if (member.Status == JobStatus.Skipped && IsPrunedBranchSkipReason(member.SkippedReason))
                {
                    continue;
                }

                if (member.ExecutedAt is { } executedAt && executedAt >= deadline)
                {
                    return (JobWorkflowStatus.Failed, JobWorkflowEndReason.Deadline);
                }
            }
        }

        var outcome = Evaluate(recordedEndReason, members);
        var reason = outcome switch
        {
            JobWorkflowStatus.Succeeded => (JobWorkflowEndReason?)null,
            JobWorkflowStatus.Cancelled => recordedEndReason ?? JobWorkflowEndReason.Cancellation,
            JobWorkflowStatus.Failed => recordedEndReason ?? JobWorkflowEndReason.Failure,
            _ => recordedEndReason,
        };

        return (outcome, reason);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="skippedReason"/> identifies an untaken workflow branch
    /// pruned by run-condition, decision, wait, or ancestor-skip rules rather than executed or reclaim-skipped work.
    /// </summary>
    internal static bool IsPrunedBranchSkipReason(string? skippedReason) =>
        string.Equals(
            skippedReason,
            Internal.ChainRunConditionRules.RunConditionMismatchReason,
            StringComparison.Ordinal
        )
        || string.Equals(
            skippedReason,
            Internal.ChainRunConditionRules.DecisionPathNotSelectedReason,
            StringComparison.Ordinal
        )
        || string.Equals(skippedReason, Internal.ChainRunConditionRules.AncestorSkippedReason, StringComparison.Ordinal)
        || string.Equals(
            skippedReason,
            Internal.ChainRunConditionRules.DecisionDescendantSkippedReason,
            StringComparison.Ordinal
        )
        || string.Equals(
            skippedReason,
            Internal.ChainRunConditionRules.WaitBranchNotTakenReason,
            StringComparison.Ordinal
        )
        || string.Equals(
            skippedReason,
            Internal.ChainRunConditionRules.InterruptedCascadeSkippedReason,
            StringComparison.Ordinal
        )
        || string.Equals(
            skippedReason,
            Internal.ChainRunConditionRules.ParentCancelledSkipReason,
            StringComparison.Ordinal
        )
        || string.Equals(
            skippedReason,
            Internal.ChainRunConditionRules.ParentCancelledCascadeSkipReason,
            StringComparison.Ordinal
        )
        || string.Equals(
            skippedReason,
            Internal.ChainRunConditionRules.CancelledAncestorSkippedReason,
            StringComparison.Ordinal
        );

    /// <summary>
    /// Identifies every <see cref="JobStatus.Idle"/> forward member whose parent has already reached a terminal state
    /// that mismatches its run condition or decision path (or whose ancestor is already unreachable/pruned).
    /// Returns <see langword="null"/> when any non-terminal forward member is still reachable or active.
    /// </summary>
    internal static List<(Guid Id, string SkipReason)>? FindAllUnreachableIdleForwardMembers<TMember>(
        IReadOnlyList<TMember> forwardMembers,
        Func<TMember, Guid> getId,
        Func<TMember, Guid?> getParentId,
        Func<TMember, RunCondition?> getRunCondition,
        Func<TMember, string?> getDecisionPath,
        Func<TMember, string?> getSelectedDecisionPath,
        Func<TMember, JobStatus> getStatus
    )
    {
        var byId = new Dictionary<Guid, TMember>(forwardMembers.Count);
        var nonTerminalCount = 0;

        for (var i = 0; i < forwardMembers.Count; i++)
        {
            var m = forwardMembers[i];
            byId[getId(m)] = m;
            if (!Internal.ChainRunConditionRules.IsTerminal(getStatus(m)))
            {
                nonTerminalCount++;
            }
        }

        if (nonTerminalCount == 0)
        {
            return null;
        }

        // Fixed-point propagation: mark Idle members whose parent is terminal with a mismatched condition/path, or
        // whose parent is itself already Skipped or marked unreachable.
        var unreachableReasons = new Dictionary<Guid, string>(nonTerminalCount);
        var progressed = true;

        while (progressed)
        {
            progressed = false;

            for (var i = 0; i < forwardMembers.Count; i++)
            {
                var m = forwardMembers[i];
                var id = getId(m);
                if (getStatus(m) != JobStatus.Idle || unreachableReasons.ContainsKey(id))
                {
                    continue;
                }

                if (getParentId(m) is not { } parentId || !byId.TryGetValue(parentId, out var parent))
                {
                    continue;
                }

                if (unreachableReasons.TryGetValue(parentId, out var parentSkipReason))
                {
                    var cascadeReason = string.Equals(
                        parentSkipReason,
                        Internal.ChainRunConditionRules.DecisionPathNotSelectedReason,
                        StringComparison.Ordinal
                    )
                        ? Internal.ChainRunConditionRules.DecisionDescendantSkippedReason
                        : Internal.ChainRunConditionRules.AncestorSkippedReason;
                    unreachableReasons[id] = cascadeReason;
                    progressed = true;
                    continue;
                }

                var parentStatus = getStatus(parent);
                if (!Internal.ChainRunConditionRules.IsTerminal(parentStatus))
                {
                    continue;
                }

                if (parentStatus == JobStatus.Skipped)
                {
                    unreachableReasons[id] = Internal.ChainRunConditionRules.AncestorSkippedReason;
                    progressed = true;
                    continue;
                }

                var runCondition = getRunCondition(m);
                if (
                    Internal.ChainRunConditionRules.IsParentTerminalGated(runCondition)
                    && !Internal.ChainRunConditionRules.ParentTerminalMatches(
                        runCondition,
                        parentStatus,
                        getSelectedDecisionPath(parent),
                        getDecisionPath(m)
                    )
                )
                {
                    unreachableReasons[id] =
                        runCondition == RunCondition.OnDecision
                            ? Internal.ChainRunConditionRules.DecisionPathNotSelectedReason
                            : Internal.ChainRunConditionRules.RunConditionMismatchReason;
                    progressed = true;
                }
            }
        }

        if (unreachableReasons.Count != nonTerminalCount)
        {
            return null;
        }

        var result = new List<(Guid Id, string SkipReason)>(unreachableReasons.Count);
        foreach (var (id, reason) in unreachableReasons)
        {
            result.Add((id, reason));
        }

        result.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return result;
    }

    private static (List<Guid> UnhandledFailedIds, bool HasUnhandledCancellation) _CollectUnhandledOutcomes(
        OutcomeNode[] nodes
    )
    {
        var byId = new Dictionary<Guid, OutcomeNode>(nodes.Length);
        Dictionary<Guid, OutcomeNode>? catchByParent = null;

        for (var i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            byId[node.Id] = node;

            if (node.ParentId is { } parentId && node.RunCondition == RunCondition.OnFailure)
            {
                catchByParent ??= [];
                catchByParent[parentId] = node;
            }
        }

        List<Guid>? unhandledFailedIds = null;
        var hasUnhandledCancellation = false;

        for (var i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];

            if (node.Status is not (JobStatus.Failed or JobStatus.Cancelled))
            {
                continue;
            }

            if (_IsBranchCoveredByJoin(node, byId))
            {
                continue;
            }

            if (node.Status == JobStatus.Failed)
            {
                if (!_IsFailureHandled(node.Id, catchByParent))
                {
                    unhandledFailedIds ??= [];
                    unhandledFailedIds.Add(node.Id);
                }
            }
            else
            {
                hasUnhandledCancellation = true;
            }
        }

        return (unhandledFailedIds ?? [], hasUnhandledCancellation);
    }

    private static void _AddEdge(Dictionary<Guid, List<Guid>> outgoing, Guid fromId, Guid toId)
    {
        if (!outgoing.TryGetValue(fromId, out var list))
        {
            list = [];
            outgoing[fromId] = list;
        }

        list.Add(toId);
    }

    private static bool _IsBranchCoveredByJoin(OutcomeNode member, Dictionary<Guid, OutcomeNode> byId)
    {
        if (member.JoinId is not { } joinId)
        {
            return false;
        }

        return byId.TryGetValue(joinId, out var join) && join.Status != JobStatus.Skipped;
    }

    private static bool _IsFailureHandled(Guid memberId, Dictionary<Guid, OutcomeNode>? catchByParent)
    {
        if (catchByParent is null)
        {
            return false;
        }

        HashSet<Guid>? visited = null;
        var currentId = memberId;

        while (catchByParent.TryGetValue(currentId, out var catchChild))
        {
            if (JobRequeueRules.IsSuccess(catchChild.Status))
            {
                return true;
            }

            if (catchChild.Status != JobStatus.Failed)
            {
                return false;
            }

            visited ??= [memberId];
            if (!visited.Add(catchChild.Id))
            {
                return false;
            }

            currentId = catchChild.Id;
        }

        return false;
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct OutcomeNode(
        Guid Id,
        Guid? ParentId,
        RunCondition? RunCondition,
        Guid? JoinId,
        JobStatus Status
    );
}
