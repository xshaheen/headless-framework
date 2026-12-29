// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>
/// Keeps a timed descendant out of a fallback claim until its parent reached the terminal state its run condition asks
/// for. Stays in lockstep with the in-memory provider's parent gate.
/// </summary>
internal static class TimedChildGateSql
{
    /// <summary>Returns a leading <c>AND (...)</c> clause for a claim candidate <c>WHERE</c>.</summary>
    /// <remarks>
    /// Each gated condition reads the candidate's own parent through a correlated <c>EXISTS</c>, so a candidate costs
    /// one primary-key lookup however long the finished history grows. An uncorrelated <c>IN</c> list lets PostgreSQL
    /// hash every terminal row on each claim. The parent's columns are renamed, so the unqualified outer references
    /// can only bind to the candidate row.
    /// </remarks>
    /// <param name="tables">The job store's tables.</param>
    /// <param name="parentTableHint">
    /// A table hint for the parent lookup, or an empty string. SQL Server pins the lookup to the primary key, because a
    /// scan waits for the rows another node's claim still holds.
    /// </param>
    public static string Build(JobsRelationalTables tables, string parentTableHint)
    {
        var table = tables.TimeJobs;
        var runCondition = table.RunCondition;
        var onSuccess = JobsEnumText<RunCondition>.Literal(RunCondition.OnSuccess);
        var onFailure = JobsEnumText<RunCondition>.Literal(RunCondition.OnFailure);
        var onCancelled = JobsEnumText<RunCondition>.Literal(RunCondition.OnCancelled);
        var onFailureOrCancelled = JobsEnumText<RunCondition>.Literal(RunCondition.OnFailureOrCancelled);
        var onAny = JobsEnumText<RunCondition>.Literal(RunCondition.OnAnyCompletedStatus);
        var onDecision = JobsEnumText<RunCondition>.Literal(RunCondition.OnDecision);
        var failed = JobsEnumText<JobStatus>.Literal(JobStatus.Failed);
        var cancelled = JobsEnumText<JobStatus>.Literal(JobStatus.Cancelled);
        var succeeded = JobsTerminalStatuses.Succeeded;

        var onDecisionParent =
            $"{table.DecisionPath} IS NOT NULL AND EXISTS (SELECT 1 FROM (SELECT {table.Id} AS gate_id, {table.Status} AS gate_status, {table.SelectedDecisionPath} AS gate_selected_decision_path FROM {table.Sql} {parentTableHint}) AS gate_parent WHERE gate_parent.gate_id = {table.ParentId} AND gate_parent.gate_status IN ({succeeded}) AND gate_parent.gate_selected_decision_path IS NOT NULL AND gate_parent.gate_selected_decision_path = {table.DecisionPath})";

        // A null run condition is ungated, and needs its own arm because `NULL NOT IN (...)` is unknown.
        return $"""
            AND ({table.ParentId} IS NULL
                 OR {runCondition} IS NULL
                 OR {runCondition} NOT IN ({onSuccess}, {onFailure}, {onCancelled}, {onFailureOrCancelled}, {onAny}, {onDecision})
                 OR ({runCondition} = {onSuccess} AND {parentExists(succeeded)})
                 OR ({runCondition} = {onFailure} AND {parentExists(failed)})
                 OR ({runCondition} = {onCancelled} AND {parentExists(cancelled)})
                 OR ({runCondition} = {onFailureOrCancelled} AND {parentExists($"{failed}, {cancelled}")})
                 OR ({runCondition} = {onAny} AND {parentExists($"{succeeded}, {failed}, {cancelled}")})
                 OR ({runCondition} = {onDecision} AND {onDecisionParent}))
            """;

        string parentExists(string statuses)
        {
            return $"EXISTS (SELECT 1 FROM (SELECT {table.Id} AS gate_id, {table.Status} AS gate_status FROM {table.Sql} {parentTableHint}) AS gate_parent WHERE gate_parent.gate_id = {table.ParentId} AND gate_parent.gate_status IN ({statuses}))";
        }
    }
}
