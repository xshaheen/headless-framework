// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Fencing;

namespace Headless.Jobs;

/// <summary>
/// The rule every store applies to an ordinary time-job edit (<c>UpdateAsync</c>, <c>UpdateBatchAsync</c>, the
/// dashboard). An edit is a whole-row write from a copy the caller read earlier, so it may only land on a row no node
/// has started: otherwise the stale copy would overwrite what the executing node is writing.
/// </summary>
internal static class TimeJobEditGuard
{
    /// <summary>
    /// The columns the scheduler and the executing node own. An edit never writes them from the caller's copy; the
    /// store sets the release values itself.
    /// </summary>
    internal static readonly string[] RuntimeProperties =
    [
        nameof(TimeJobEntity.Status),
        nameof(TimeJobEntity.Lease),
        nameof(TimeJobEntity.RetryCount),
        nameof(TimeJobEntity.UpdatedAt),
        nameof(TimeJobEntity.CreatedAt),
        nameof(TimeJobEntity.ExecutedAt),
        nameof(TimeJobEntity.ElapsedTime),
        nameof(TimeJobEntity.ExceptionMessage),
        nameof(TimeJobEntity.FailureFingerprint),
        nameof(TimeJobEntity.SkippedReason),
        nameof(TimeJobEntity.ProgressPercent),
        nameof(TimeJobEntity.ProgressMessage),
        nameof(TimeJobEntity.ProgressUpdatedAt),
        nameof(TimeJobEntity.CancelRequested),
        nameof(TimeJobEntity.CancelRequestedAt),
        nameof(TimeJobEntity.EligibleAt),
        nameof(TimeJobEntity.IncompatibleBackoffUntil),
        nameof(TimeJobEntity.AttemptStartedAt),
        nameof(TimeJobEntity.SelectedDecisionPath),
        nameof(TimeJobEntity.WaitArmedAt),
        nameof(TimeJobEntity.AuthoredExecutionTime),
    ];

    /// <summary>
    /// Whether a row passed to the edit may be written. An idle row with no active lease is free. A queued row is
    /// accepted because the scheduler claims the next-due job up to a day early, and rescheduling that job must keep
    /// working; the edit revokes the lease in the same write, so the claiming node's generation is refused at
    /// admission and on every later write. An idle row that carries an
    /// owner is a descendant inside a claimed tree, and anything running or finished belongs to its run.
    /// </summary>
    /// <remarks>The relational store filters with this expression; the in-memory store runs it compiled.</remarks>
    internal static Expression<Func<TTimeJob, bool>> EditableRule<TTimeJob>()
        where TTimeJob : TimeJobEntity<TTimeJob> => Rules<TTimeJob>.Editable;

    /// <inheritdoc cref="EditableRule{TTimeJob}"/>
    internal static bool IsEditable<TTimeJob>(TTimeJob row)
        where TTimeJob : TimeJobEntity<TTimeJob> => Rules<TTimeJob>.IsEditable(row);

    /// <summary>
    /// Whether an existing descendant carried in an edited root's graph may be written, given the root's owner before
    /// the edit. Reading a pre-claimed root loads its children, which the claim stamped idle under an active lease held
    /// by the root's owner; the edit revokes them with the root. A descendant owned by anyone else, or no longer idle, belongs to other
    /// work.
    /// </summary>
    /// <remarks>The relational store filters with this expression; the in-memory store runs it compiled.</remarks>
    internal static Expression<Func<TTimeJob, string?, bool>> CarriedDescendantEditableRule<TTimeJob>()
        where TTimeJob : TimeJobEntity<TTimeJob> => Rules<TTimeJob>.CarriedDescendantEditable;

    /// <inheritdoc cref="CarriedDescendantEditableRule{TTimeJob}"/>
    internal static bool IsCarriedDescendantEditable<TTimeJob>(TTimeJob row, string? rootOwnerBeforeEdit)
        where TTimeJob : TimeJobEntity<TTimeJob> =>
        Rules<TTimeJob>.IsCarriedDescendantEditable(row, rootOwnerBeforeEdit);

    /// <summary>
    /// Whether an edit would change the shape of a fan-out. A branch or a join keeps its parent and run condition and
    /// stays timed, because the join's claim finds its branches by those columns and an untimed row would run in-tree
    /// with its parent instead of waiting for the group.
    /// </summary>
    internal static bool ChangesFanOutShape<TTimeJob>(TTimeJob stored, TTimeJob edited)
        where TTimeJob : TimeJobEntity<TTimeJob> =>
        (stored.JoinId is not null || stored.JoinPolicy is not null)
        && (
            edited.ParentId != stored.ParentId
            || edited.RunCondition != stored.RunCondition
            || edited.ExecutionTime is null
        );

    internal static InvalidOperationException FanOutShapeRefused() =>
        new(
            "The job cannot be edited: it is a branch or the join of a fan-out, which keeps its parent and run "
                + "condition and stays timed."
        );

    /// <summary>
    /// The error for a write that would attach a row to a stored fan-out branch or join, or add a row to a stored
    /// fan-out group. A group is written whole at enqueue, and its join waits only for the branches written then.
    /// </summary>
    internal static InvalidOperationException FanOutAttachRefused() =>
        new(
            "A job cannot be added under a fan-out branch or join, or to a fan-out group, after the group was enqueued."
        );

    /// <summary>The error for a delete that would remove part of a fan-out group without its fan-out node.</summary>
    internal static InvalidOperationException FanOutPartialDeleteRefused() =>
        new(
            "A fan-out branch or join cannot be deleted on its own; delete the job that fans out, which removes the "
                + "whole group."
        );

    internal static InvalidOperationException WorkflowMemberEditRefused() =>
        new("The job cannot be edited: workflow members are immutable once enqueued.");

    internal static InvalidOperationException WorkflowAttachRefused() =>
        new("A job cannot be attached to a workflow member after the workflow was enqueued.");

    internal static InvalidOperationException WorkflowMemberDeleteRefused() =>
        new(
            "A workflow member cannot be deleted on its own; delete the workflow through its root job after it finishes."
        );

    internal static InvalidOperationException WorkflowRunningDeleteRefused() =>
        new(
            "A workflow that is running, compensating, or awaiting compensation repair cannot be deleted; cancel, finish rollback, or resolve it first."
        );

    internal static InvalidOperationException CompensationJobMutationRefused() =>
        new(
            "A workflow compensation undo job cannot be cancelled, edited, requeued, or deleted individually; use the workflow repair commands instead."
        );

    internal static InvalidOperationException WorkflowCompletionRowRefused() =>
        new("Internal workflow completion rows cannot be edited, cancelled, requeued, or deleted directly.");

    internal static InvalidOperationException WorkflowIdCallerSuppliedRefused() =>
        new("Callers cannot supply WorkflowId on ordinary job writes; enqueue a JobWorkflow through IJobScheduler.");

    internal static InvalidOperationException WorkflowMetadataCallerSuppliedRefused() =>
        new(
            "Callers cannot supply StepName, ResultName, ResultVersion, DecisionPath, DeclaredDecisionPaths, SelectedDecisionPath, SignalName, SignalVersion, SignalOccurrence, WaitTimeoutTicks, WaitArmedAt, or RunCondition.OnDecision on ordinary job writes; enqueue a JobWorkflow through IJobScheduler."
        );

    internal static bool HasCallerSuppliedWorkflowMetadata<TTimeJob>(TTimeJob job)
        where TTimeJob : TimeJobEntity<TTimeJob> =>
        job.AuthoredExecutionTime is not null
        || job.StepName is not null
        || job.ResultName is not null
        || job.ResultVersion is not null
        || job.DecisionPath is not null
        || job.DeclaredDecisionPaths is not null
        || job.SignalName is not null
        || job.SignalVersion is not null
        || job.SignalOccurrence is not null
        || job.WaitTimeoutTicks is not null
        || job.HasDirectWaitChild
        || job.HasStaticCompensation
        || job.CompensationForStepId is not null
        || job.CompensationOrdinal is not null
        || job.CompensationRound is not null
        || job.CompensationAttemptTimeoutTicks is not null
        || job.RunCondition == RunCondition.OnDecision
        || JobContract.IsWorkflowWaitFunction(job.Function);

    internal static bool HasCallerSuppliedWorkflowMetadataOnCreate<TTimeJob>(TTimeJob job)
        where TTimeJob : TimeJobEntity<TTimeJob> =>
        HasCallerSuppliedWorkflowMetadata(job) || job.SelectedDecisionPath is not null || job.WaitArmedAt is not null;

    internal static InvalidOperationException Refused() =>
        new(
            "The job cannot be edited: only a job that is idle and unclaimed, or queued and not yet started, can be "
                + "edited. The job, or a descendant in its graph, is running, finished, or part of a claimed chain; "
                + "a failed job goes back to the queue through IJobScheduler.RequeueAsync."
        );

    private static class Rules<TTimeJob>
        where TTimeJob : TimeJobEntity<TTimeJob>
    {
        // String equality in the tree is ordinal when compiled and the column comparison when translated.
        public static readonly Expression<Func<TTimeJob, bool>> Editable = row =>
            row.WorkflowId == null
            && (
                (row.Status == JobStatus.Idle && row.Lease.State != RowLeaseState.Active)
                || row.Status == JobStatus.Queued
            );

        public static readonly Expression<Func<TTimeJob, string?, bool>> CarriedDescendantEditable = (
            row,
            rootOwnerBeforeEdit
        ) =>
            row.WorkflowId == null
            && row.Status == JobStatus.Idle
            && (row.Lease.State != RowLeaseState.Active || row.Lease.Holder == rootOwnerBeforeEdit);

        public static readonly Func<TTimeJob, bool> IsEditable = Editable.Compile();

        public static readonly Func<TTimeJob, string?, bool> IsCarriedDescendantEditable =
            CarriedDescendantEditable.Compile();
    }
}
