// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// Builds the native-SQL fragment of the workflow completion gate for the PostgreSQL and SQL Server claims: a hidden
/// workflow completion row is claimable only once no sibling member with the same <c>WorkflowId</c> is still
/// <c>Idle</c>, <c>Queued</c>, or <c>InProgress</c>. Mirrors <c>WhereWorkflowCompletionReady</c> and in-memory
/// <c>_WorkflowCompletionAllowsClaim</c>; all three must stay in lockstep.
/// </summary>
internal static class WorkflowCompletionGateSql
{
    /// <summary>
    /// Returns a leading <c>AND (...)</c> clause for a claim candidate <c>WHERE</c>. Outer candidate columns are
    /// unqualified; inner member columns are renamed in a derived table so outer references bind unambiguously on both
    /// PostgreSQL (<c>AS c</c>) and SQL Server (unaliased), excluding the completion row itself.
    /// </summary>
    public static string Build(TimeJobRelationalMapping mapping, string memberTableHint)
    {
        const string completionFunction = JobContract.WorkflowCompletionFunction;
        const string succeeded = nameof(JobStatus.Succeeded);
        const string dueDone = nameof(JobStatus.DueDone);
        const string failed = nameof(JobStatus.Failed);
        const string cancelled = nameof(JobStatus.Cancelled);
        const string skipped = nameof(JobStatus.Skipped);

        return $"""
            AND ({mapping.Function} <> '{completionFunction}'
                 OR ({mapping.WorkflowId} IS NOT NULL
                     AND NOT EXISTS (SELECT 1 FROM (SELECT {mapping.Id} AS wf_member_id, {mapping.WorkflowId} AS wf_member_workflow_id, {mapping.Status} AS wf_member_status FROM {mapping.Table} {memberTableHint} WHERE {mapping.WorkflowId} IS NOT NULL) AS wf_member
                                     WHERE wf_member.wf_member_workflow_id = {mapping.WorkflowId}
                                       AND wf_member.wf_member_id <> {mapping.Id}
                                       AND wf_member.wf_member_status NOT IN ('{succeeded}', '{dueDone}', '{failed}', '{cancelled}', '{skipped}'))))
            """;
    }
}
