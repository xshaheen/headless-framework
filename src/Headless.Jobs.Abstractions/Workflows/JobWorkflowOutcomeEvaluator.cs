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
