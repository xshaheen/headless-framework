// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>Keeps a join row out of a claim until every branch of its group reached a terminal status.</summary>
internal static class JoinGroupGateSql
{
    /// <summary>Returns a leading <c>AND (...)</c> clause for a claim candidate <c>WHERE</c>.</summary>
    /// <param name="tables">The job store's tables.</param>
    /// <param name="branchTableHint">A table hint for the branch lookup, or an empty string.</param>
    public static string Build(JobsRelationalTables tables, string branchTableHint)
    {
        var table = tables.TimeJobs;

        // The branch columns are renamed so the unqualified outer references can only bind to the candidate row.
        return $"""
            AND ({table.JoinPolicy} IS NULL
                 OR NOT EXISTS (SELECT 1 FROM (SELECT {table.JoinId} AS group_join_id, {table.Status} AS group_status FROM {table.Sql} {branchTableHint} WHERE {table.JoinId} IS NOT NULL) AS join_branch
                                WHERE join_branch.group_join_id = {table.Id}
                                  AND join_branch.group_status NOT IN ({JobsTerminalStatuses.All})))
            """;
    }
}
