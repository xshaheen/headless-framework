// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Fencing;
using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>The SQL predicates that decide whether a claim may take a job row.</summary>
/// <remarks>
/// Status values are inlined rather than bound: the claimable indexes are filtered on them, and a planner cannot match
/// a filtered index against a parameter.
/// </remarks>
internal static class AcquirePredicateSql
{
    private static readonly string _Idle = JobsEnumText<JobStatus>.Literal(JobStatus.Idle);

    private static readonly string _Queued = JobsEnumText<JobStatus>.Literal(JobStatus.Queued);

    private static readonly string _Active = ((short)RowLeaseState.Active).ToString(CultureInfo.InvariantCulture);

    /// <summary>No live attempt holds the row, judged by the database clock.</summary>
    public static string NotLive(IJobsLeasedTable table)
    {
        return $"NOT ({table.LeaseState} = {_Active} AND {table.LeaseExpiresAt} > {SqlDialectTokens.Now})";
    }

    public static string Build(IJobsLeasedTable table, string holderParameter)
    {
        return $"(({table.Status} = {_Idle} OR {table.Status} = {_Queued}) "
            + $"AND ({NotLive(table)} OR {_HeldByOwner(table, holderParameter)}))";
    }

    public static string Fallback(IJobsLeasedTable table, string holderParameter, bool reclaimOwn)
    {
        var notLive = NotLive(table);
        var fence = reclaimOwn ? $"({notLive} OR {_HeldByOwner(table, holderParameter)})" : notLive;

        return $"(({table.Status} = {_Idle} OR ({table.Status} = {_Queued} AND {notLive})) AND {fence})";
    }

    public static string NotIncompatibleBackedOff(string column)
    {
        return $"({column} IS NULL OR {column} <= {SqlDialectTokens.Now})";
    }

    public static string NotWorkflowOrGroupCancelRequested(JobsRelationalTables tables)
    {
        var table = tables.TimeJobs;

        return $"NOT ({table.CancelRequested} = {tables.True} "
            + $"AND ({table.WorkflowId} IS NOT NULL OR {table.JoinId} IS NOT NULL OR {table.JoinPolicy} IS NOT NULL))";
    }

    /// <summary>
    /// The lease deadline of an undo job with an attempt timeout: the earlier of <paramref name="baseDeadline" /> and
    /// the database clock plus that timeout. Every other row keeps <paramref name="baseDeadline" />.
    /// </summary>
    public static string ClampedUndoDeadline(JobsRelationalTables tables, string baseDeadline)
    {
        var table = tables.TimeJobs;
        var step = table.CompensationForStepId;
        var ticks = table.CompensationAttemptTimeoutTicks;
        var guard = $"{step} IS NOT NULL AND {ticks} IS NOT NULL AND {ticks} > 0";

        switch (tables.Engine)
        {
            case JobsSqlEngine.PostgreSql:
                var interval = $"({ticks} / 10.0) * INTERVAL '1 microsecond'";

                return $"CASE WHEN {guard} THEN LEAST({baseDeadline}, ({SqlDialectTokens.Now} + {interval})) ELSE {baseDeadline} END";

            case JobsSqlEngine.SqlServer:
                // DATEADD takes a 32-bit count, so the ticks split into days, milliseconds, and nanoseconds.
                var cutoff =
                    $"DATEADD(nanosecond, CAST(({ticks} % 10000) * 100 AS int), "
                    + $"DATEADD(millisecond, CAST(({ticks} % 864000000000) / 10000 AS int), "
                    + $"DATEADD(day, CAST({ticks} / 864000000000 AS int), {SqlDialectTokens.Now})))";

                return $"CASE WHEN {guard} AND {cutoff} < {baseDeadline} THEN {cutoff} ELSE {baseDeadline} END";

            default:
                var sqliteCutoff =
                    $"(strftime('%Y-%m-%d %H:%M:%f', 'now', printf('+%f seconds', {ticks} / 10000000.0)) || '000+00:00')";

                return $"CASE WHEN {guard} THEN MIN({baseDeadline}, {sqliteCutoff}) ELSE {baseDeadline} END";
        }
    }

    private static string _HeldByOwner(IJobsLeasedTable table, string holderParameter)
    {
        return $"({table.LeaseState} = {_Active} AND {table.LeaseHolder} = {holderParameter})";
    }
}
