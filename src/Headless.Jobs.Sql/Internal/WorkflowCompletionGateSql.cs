// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>
/// Keeps a workflow's hidden completion row out of a claim while any other member of the workflow is unfinished. Stays
/// in lockstep with the in-memory provider's completion gate.
/// </summary>
internal static class WorkflowCompletionGateSql
{
    /// <summary>Returns a leading <c>AND (...)</c> clause for a claim candidate <c>WHERE</c>.</summary>
    /// <param name="tables">The job store's tables.</param>
    /// <param name="memberTableHint">A table hint for the member lookup, or an empty string.</param>
    public static string Build(JobsRelationalTables tables, string memberTableHint)
    {
        var table = tables.TimeJobs;

        // The member columns are renamed so the unqualified outer references can only bind to the candidate row.
        return $"""
            AND ({table.Function} <> '{JobContract.WorkflowCompletionFunction}'
                 OR ({table.WorkflowId} IS NOT NULL
                     AND NOT EXISTS (SELECT 1 FROM (SELECT {table.Id} AS wf_member_id, {table.WorkflowId} AS wf_member_workflow_id, {table.Status} AS wf_member_status FROM {table.Sql} {memberTableHint} WHERE {table.WorkflowId} IS NOT NULL) AS wf_member
                                     WHERE wf_member.wf_member_workflow_id = {table.WorkflowId}
                                       AND wf_member.wf_member_id <> {table.Id}
                                       AND wf_member.wf_member_status NOT IN ({JobsTerminalStatuses.All}))))
            """;
    }
}
