// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// Builds the native-SQL fragment of the fan-out join gate for the PostgreSQL and SQL Server claims: a join is a
/// candidate only once no branch of its group is still waiting or running. Mirrors the generic-EF
/// <c>WhereJoinGroupComplete</c> and the in-memory <c>_JoinGroupComplete</c>; the three must stay in lockstep.
/// </summary>
internal static class JoinGroupGateSql
{
    /// <summary>
    /// Returns a leading <c>AND (...)</c> clause for a claim candidate <c>WHERE</c>. The candidate's columns are
    /// unqualified. The branches are read through a derived table whose columns are renamed, so the unqualified id
    /// column can only bind to the candidate row. A row with no join policy passes without the lookup.
    /// </summary>
    /// <param name="mapping">The delimited time-job columns.</param>
    /// <param name="branchTableHint">
    /// A table hint for the branch lookup, or an empty string. SQL Server pins the lookup to the filtered JoinId index,
    /// because its estimate for a correlated lookup on a filtered index can choose a scan of the whole table.
    /// </param>
    public static string Build(TimeJobRelationalMapping mapping, string branchTableHint)
    {
        const string succeeded = nameof(JobStatus.Succeeded);
        const string dueDone = nameof(JobStatus.DueDone);
        const string failed = nameof(JobStatus.Failed);
        const string cancelled = nameof(JobStatus.Cancelled);
        const string skipped = nameof(JobStatus.Skipped);

        return $"""
            AND ({mapping.JoinPolicy} IS NULL
                 OR NOT EXISTS (SELECT 1 FROM (SELECT {mapping.JoinId} AS group_join_id, {mapping.Status} AS group_status FROM {mapping.Table} {branchTableHint} WHERE {mapping.JoinId} IS NOT NULL) AS join_branch
                                WHERE join_branch.group_join_id = {mapping.Id}
                                  AND join_branch.group_status NOT IN ('{succeeded}', '{dueDone}', '{failed}', '{cancelled}', '{skipped}')))
            """;
    }
}
