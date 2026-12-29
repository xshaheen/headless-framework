// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Fencing;
using Headless.Sql;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// Builds the native-SQL claim predicates the PostgreSQL and SQL Server claims apply to the rows they select. They
/// mirror the generic-EF <c>WhereCanAcquireUsingDatabaseClock</c> and <c>WhereCanFallbackClaimUsingDatabaseClock</c>;
/// the two must stay in lockstep. Every clause reads the lease over unqualified columns and
/// <see cref="SqlDialectTokens.Now"/>, which the dialect replaces with the statement's database clock.
/// </summary>
internal static class AcquirePredicateSql
{
    private static readonly string _ActiveLiteral = ((short)RowLeaseState.Active).ToString(
        CultureInfo.InvariantCulture
    );

    // The status values are inlined, not bound: the filtered claim index covers Status IN ('Idle', 'Queued'), and SQL
    // Server never matches a filtered index to a parameterized predicate (nor does a PostgreSQL generic plan), so a
    // bound status would leave every claim scanning the full status index. Enum names are constants, not input.
    private const string _IdleLiteral = "'" + nameof(JobStatus.Idle) + "'";
    private const string _QueuedLiteral = "'" + nameof(JobStatus.Queued) + "'";

    /// <summary>
    /// Returns a parenthesized clause that holds when the row is Idle or Queued and either has no live lease or is
    /// held by <c>@owner</c>, whatever its node-death policy: such a row never started, and the claim's new
    /// generation fences off the earlier attempt. The command must bind <c>@owner</c>.
    /// </summary>
    public static string Build(string status, JobsLeaseColumns lease)
    {
        return $"(({status} = {_IdleLiteral} OR {status} = {_QueuedLiteral}) AND ({NotLive(lease)} OR {_HeldByOwner(lease)}))";
    }

    /// <summary>
    /// Returns a parenthesized clause for the fallback sweep: Idle, or Queued with no live lease. An Idle row with a
    /// live lease is taken only when <paramref name="reclaimOwn"/> allows and <c>@owner</c> holds it, as the
    /// generic grant's fence decides. The command must bind <c>@owner</c> when <paramref name="reclaimOwn"/> is set.
    /// </summary>
    public static string Fallback(string status, JobsLeaseColumns lease, bool reclaimOwn)
    {
        var fence = reclaimOwn ? $"({NotLive(lease)} OR {_HeldByOwner(lease)})" : NotLive(lease);

        return $"(({status} = {_IdleLiteral} OR ({status} = {_QueuedLiteral} AND {NotLive(lease)})) AND {fence})";
    }

    /// <summary>A clause that holds when no attempt holds the row live by the statement clock.</summary>
    public static string NotLive(JobsLeaseColumns lease)
    {
        return $"NOT ({lease.State} = {_ActiveLiteral} AND {lease.ExpiresAt} > {SqlDialectTokens.Now})";
    }

    /// <summary>
    /// A clause that holds when a workflow member is not currently in an incompatibility backoff window on the
    /// database clock. Standalone jobs and non-backed-off rows have a null <paramref name="incompatibleBackoffUntil"/>.
    /// </summary>
    public static string NotIncompatibleBackedOff(string incompatibleBackoffUntil)
    {
        return $"({incompatibleBackoffUntil} IS NULL OR {incompatibleBackoffUntil} <= {SqlDialectTokens.Now})";
    }

    /// <summary>
    /// A clause that prevents any claim or fallback re-claim from taking a workflow or fan-out group member whose
    /// durable cancellation was already requested, so an expired queued lease cannot reopen the cancellation grace
    /// window or re-run a cancelled group branch.
    /// </summary>
    public static string NotWorkflowOrGroupCancelRequested(
        string workflowId,
        string joinId,
        string joinPolicy,
        string cancelRequested,
        string? providerName
    )
    {
        var trueLiteral = string.Equals(providerName, JobsSqlDialects.PostgreSql, StringComparison.Ordinal)
            ? "TRUE"
            : "1";
        return $"NOT ({cancelRequested} = {trueLiteral} AND ({workflowId} IS NOT NULL OR {joinId} IS NOT NULL OR {joinPolicy} IS NOT NULL))";
    }

    /// <summary>
    /// Returns a lease-expiry SQL expression that caps an undo job's claimed lease at
    /// <c>NOW + CompensationAttemptTimeoutTicks</c> so even a hung worker that never renews is reclaimed at the
    /// configured attempt timeout.
    /// </summary>
    public static string ClampedUndoDeadline(
        string compensationForStepIdColumn,
        string compensationAttemptTimeoutTicksColumn,
        string baseDeadlineSql,
        string? providerName
    )
    {
        if (string.Equals(providerName, JobsSqlDialects.PostgreSql, StringComparison.Ordinal))
        {
            var undoCutoff =
                $"({SqlDialectTokens.Now} + ({compensationAttemptTimeoutTicksColumn} / 10.0) * INTERVAL '1 microsecond')";
            return $"CASE WHEN {compensationForStepIdColumn} IS NOT NULL AND {compensationAttemptTimeoutTicksColumn} IS NOT NULL AND {compensationAttemptTimeoutTicksColumn} > 0 THEN LEAST({baseDeadlineSql}, {undoCutoff}) ELSE {baseDeadlineSql} END";
        }

        if (string.Equals(providerName, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal))
        {
            var undoCutoff =
                $"DATEADD(nanosecond, CAST(({compensationAttemptTimeoutTicksColumn} % 10000) * 100 AS int), "
                + $"DATEADD(millisecond, CAST(({compensationAttemptTimeoutTicksColumn} % 864000000000) / 10000 AS int), "
                + $"DATEADD(day, CAST({compensationAttemptTimeoutTicksColumn} / 864000000000 AS int), {SqlDialectTokens.Now})))";
            return $"CASE WHEN {compensationForStepIdColumn} IS NOT NULL AND {compensationAttemptTimeoutTicksColumn} IS NOT NULL AND {compensationAttemptTimeoutTicksColumn} > 0 AND {undoCutoff} < {baseDeadlineSql} THEN {undoCutoff} ELSE {baseDeadlineSql} END";
        }

        if (string.Equals(providerName, JobsSqlDialects.Sqlite, StringComparison.Ordinal))
        {
            var undoCutoff =
                $"(strftime('%Y-%m-%d %H:%M:%f', 'now', printf('+%f seconds', {compensationAttemptTimeoutTicksColumn} / 10000000.0)) || '000+00:00')";
            return $"CASE WHEN {compensationForStepIdColumn} IS NOT NULL AND {compensationAttemptTimeoutTicksColumn} IS NOT NULL AND {compensationAttemptTimeoutTicksColumn} > 0 THEN MIN({baseDeadlineSql}, {undoCutoff}) ELSE {baseDeadlineSql} END";
        }

        return baseDeadlineSql;
    }

    private static string _HeldByOwner(JobsLeaseColumns lease)
    {
        return $"({lease.State} = {_ActiveLiteral} AND {lease.Holder} = @owner)";
    }
}
