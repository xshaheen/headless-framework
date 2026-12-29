// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>
/// Keeps a forward workflow member out of a claim once its workflow's deadline has passed. Undo jobs and the hidden
/// completion row are exempt. Stays in lockstep with the in-memory provider's deadline gate.
/// </summary>
/// <remarks>
/// SQL Server reads the deadline, which never changes after the workflow committed, without locks: an update holding
/// time-job locks must not then wait for a workflow row, or it inverts the store's lock order.
/// </remarks>
internal static class WorkflowDeadlineGateSql
{
    /// <summary>Returns a leading <c>AND (...)</c> clause for a claim candidate <c>WHERE</c>.</summary>
    /// <param name="tables">The job store's tables.</param>
    /// <param name="rowAlias">The candidate row's alias, or <see langword="null" /> for unqualified columns.</param>
    /// <param name="nowExpression">The instant to judge by, when it is not the statement's own database clock.</param>
    public static string Build(JobsRelationalTables tables, string? rowAlias = null, string? nowExpression = null)
    {
        var table = tables.TimeJobs;
        var workflows = tables.WorkflowInstances;
        var prefix = rowAlias is null ? string.Empty : rowAlias + ".";
        var tableHint = tables.IsSqlServer ? "WITH (NOLOCK)" : string.Empty;

        return $"""
            AND ({prefix}{table.WorkflowId} IS NULL
                 OR {prefix}{table.CompensationForStepId} IS NOT NULL
                 OR {prefix}{table.Function} = '{JobContract.WorkflowCompletionFunction}'
                 OR NOT EXISTS (
                     SELECT 1
                     FROM {workflows.Sql} AS wf_dl {tableHint}
                     WHERE wf_dl.{workflows.Id} = {prefix}{table.WorkflowId}
                       AND wf_dl.{workflows.DeadlineAt} IS NOT NULL
                       AND wf_dl.{workflows.DeadlineAt} <= {nowExpression ?? SqlDialectTokens.Now}
                 ))
            """;
    }
}
