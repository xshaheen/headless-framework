// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
[PublicAPI]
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
    /// <returns>The ordinary forward outcome (<see cref="JobWorkflowStatus.Succeeded"/>, <see cref="JobWorkflowStatus.Failed"/>, or <see cref="JobWorkflowStatus.Cancelled"/>).</returns>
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

        if (members.Count == 0)
        {
            return JobWorkflowStatus.Succeeded;
        }

        var byId = new Dictionary<Guid, WorkflowMemberProjection>(members.Count);
        Dictionary<Guid, WorkflowMemberProjection>? catchByParent = null;

        for (var i = 0; i < members.Count; i++)
        {
            var member = members[i];
            byId[member.Id] = member;

            if (member.ParentId is { } parentId && member.RunCondition == RunCondition.OnFailure)
            {
                catchByParent ??= [];
                catchByParent[parentId] = member;
            }
        }

        var hasUnhandledCancellation = false;

        for (var i = 0; i < members.Count; i++)
        {
            var member = members[i];

            if (member.Status is not (JobStatus.Failed or JobStatus.Cancelled))
            {
                continue;
            }

            if (_IsBranchCoveredByJoin(member, byId))
            {
                continue;
            }

            if (member.Status == JobStatus.Failed)
            {
                if (!_IsFailureHandled(member.Id, catchByParent))
                {
                    return JobWorkflowStatus.Failed;
                }
            }
            else
            {
                hasUnhandledCancellation = true;
            }
        }

        return hasUnhandledCancellation ? JobWorkflowStatus.Cancelled : JobWorkflowStatus.Succeeded;
    }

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

    private static bool _IsBranchCoveredByJoin(
        WorkflowMemberProjection member,
        Dictionary<Guid, WorkflowMemberProjection> byId
    )
    {
        if (member.JoinId is not { } joinId)
        {
            return false;
        }

        return byId.TryGetValue(joinId, out var join) && join.Status != JobStatus.Skipped;
    }

    private static bool _IsFailureHandled(Guid memberId, Dictionary<Guid, WorkflowMemberProjection>? catchByParent)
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
}
