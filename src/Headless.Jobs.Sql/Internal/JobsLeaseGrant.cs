// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Runtime.InteropServices;
using Headless.Fencing;
using Headless.Sql;

#pragma warning disable MA0048 // A topic file: the grant helper and the record it returns.
namespace Headless.Jobs.Internal;

/// <summary>
/// A row a claim was granted: its key, the generation that fences its writes, when the grant expires, and how many
/// expired attempts the row's work has been taken from.
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct JobsGrantedRow(Guid Id, long Generation, DateTimeOffset ExpiresAt, int TakeoverCount);

/// <summary>
/// Grants job rows to a claim in one statement through <see cref="FencedRows.GrantScope{TKey}" />: every row the
/// statement updates takes its own next generation, and the expiry is judged and stamped by the database clock.
/// </summary>
/// <remarks>
/// The statement writes the fence the scope leaves to its consumer, "no live attempt holds the row", inline on the
/// updated row, so a racer that blocks on the winner's row lock re-checks it against the winner's committed version and
/// matches nothing.
/// </remarks>
internal static class JobsLeaseGrant
{
    // Not "Lease…": FencedRows reserves that prefix for its own parameters.
    private const string _Prefix = "JobsGrant";

    /// <summary>
    /// The most rows one grant statement checks a version token for. A token binds two parameters per row, so 500 rows
    /// stay well under SQL Server's 2100 parameters per request with the scope's and the assignments' own.
    /// </summary>
    public const int MaxVersionTokensPerStatement = 500;

    private static readonly string _Active = ((short)RowLeaseState.Active).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Grants each row of <paramref name="ids" /> that no live attempt holds and that passes
    /// <paramref name="condition" />.
    /// </summary>
    /// <param name="session">The session whose connection and transaction the statement runs on.</param>
    /// <param name="table">The rows' table, time jobs or cron occurrences.</param>
    /// <param name="ids">The rows to grant.</param>
    /// <param name="condition">Trusted SQL over the row's unqualified columns, or <see langword="null" />.</param>
    /// <param name="deadline">
    /// Trusted SQL for the expiry, such as a root's stored deadline, or <see langword="null" /> for the database clock
    /// plus <paramref name="duration" />.
    /// </param>
    /// <param name="duration">How long a grant without a <paramref name="deadline" /> lasts.</param>
    /// <param name="holder">The claim's owner.</param>
    /// <param name="reclaimOwn">
    /// Whether a row <paramref name="holder" /> already holds may be granted again. The new generation fences off the
    /// earlier attempt, so a node re-picking its own rows never runs one twice.
    /// </param>
    /// <param name="supersededBefore">
    /// Trusted SQL for a deadline, or <see langword="null" />. A row whose live lease, held by anyone, expires before it
    /// may be granted too: its grant came from an earlier claim the caller's condition already proved superseded.
    /// </param>
    /// <param name="assignments">Extra assignments written by the same statement, or <see langword="null" />.</param>
    /// <param name="bind">Binds what <paramref name="condition" /> and <paramref name="assignments" /> name.</param>
    /// <param name="cancellationToken">The token to observe.</param>
    /// <returns>The rows granted.</returns>
    public static async Task<List<JobsGrantedRow>> GrantAsync(
        JobsSession session,
        IJobsLeasedTable table,
        IReadOnlyCollection<Guid> ids,
        string? condition,
        string? deadline,
        TimeSpan duration,
        string holder,
        bool reclaimOwn,
        string? supersededBefore,
        string? assignments,
        Action<JobsCommand>? bind,
        CancellationToken cancellationToken
    )
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var tables = session.Tables;
        var dialect = session.Dialect;
        var isTimeJob = table is TimeJobsTable;
        var scope = Scope(isTimeJob ? tables.TimeJobLeases : tables.CronOccurrenceLeases);
        // The scope returns key, generation and expiry; the takeover count the grant wrote rides along so the claimed
        // entity matches the stored lease.
        string[] returning = [.. scope.Returning, table.LeaseTakeoverCount];

        if (deadline is null && isTimeJob)
        {
            deadline = AcquirePredicateSql.ClampedUndoDeadline(
                tables,
                dialect.ShiftByDuration(SqlDialectTokens.Now, $"{scope.Prefix}Duration", subtract: false)
            );
        }

        var set = scope.Assignments(deadline);
        set += $", {table.ChangedAt} = {dialect.NextChangeMarker(table.ChangedAt)}";

        if (assignments is not null)
        {
            set += ", " + assignments;
        }

        var fence = AcquirePredicateSql.NotLive(table);

        if (reclaimOwn)
        {
            fence += $" OR ({table.LeaseState} = {_Active} AND {table.LeaseHolder} = @{scope.Prefix}Holder)";
        }

        if (supersededBefore is not null)
        {
            fence += $" OR {table.LeaseExpiresAt} < {supersededBefore}";
        }

        var where = $"{dialect.InList(table.Id, "JobsGrantIds", SqlColumnType.Guid)} AND ({fence})";

        if (condition is not null)
        {
            where += $" AND ({condition})";
        }

        if (isTimeJob)
        {
            where += " AND " + AcquirePredicateSql.NotWorkflowOrGroupCancelRequested(tables);
        }

        var sql = tables.IsSqlServer
            ? $"UPDATE granted SET {set} OUTPUT {string.Join(", ", returning.Select(static c => "inserted." + c))} "
                + $"FROM {table.Sql} AS granted {JobsSqlHints.Seek(tables, table.PrimaryKey)} WHERE {where};"
            : $"UPDATE {table.Sql} SET {set} WHERE {where} RETURNING {string.Join(", ", returning)};";

        await using var command = session.Command(sql);
        scope.Bind(command.DbCommand, duration, holder);
        command.Ids("JobsGrantIds", ids).Bind(bind);

        return await command
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new JobsGrantedRow(row.Guid(), row.Int64(), row.Instant(), row.Int32());
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The grant scope every Jobs claim renders, so a native claim statement and this helper bind the same parameter
    /// names.
    /// </summary>
    public static FencedRowGrantScope<Guid> Scope(FencedRowTable<Guid> table)
    {
        return FencedRows.GrantScope(table, _Prefix);
    }

    /// <summary>
    /// The SQL fence that a row's attempt is still current: the row at <paramref name="idParameter" /> holds
    /// <paramref name="generationParameter" />, is active, and has not expired by the database clock.
    /// </summary>
    public static string CurrentFence(
        IJobsLeasedTable table,
        string alias,
        string idParameter,
        string generationParameter
    )
    {
        return $"EXISTS (SELECT 1 FROM {table.Sql} AS {alias} WHERE {alias}.{table.Id} = {idParameter} AND {alias}.{table.LeaseGeneration} = {generationParameter} AND {alias}.{table.LeaseState} = {_Active} AND {alias}.{table.LeaseExpiresAt} > {SqlDialectTokens.Now})";
    }

    /// <summary>The stored deadline of the row at <paramref name="idParameter" />, for a grant that expires with it.</summary>
    public static string StoredDeadline(IJobsLeasedTable table, string alias, string idParameter)
    {
        return $"(SELECT {alias}.{table.LeaseExpiresAt} FROM {table.Sql} AS {alias} WHERE {alias}.{table.Id} = {idParameter})";
    }

    /// <summary>
    /// The SQL fence that the updated row's own lease is active, held by <paramref name="holderParameter" />, and not
    /// yet expired by the database clock.
    /// </summary>
    public static string HeldLive(IJobsLeasedTable table, string holderParameter)
    {
        return $"{table.LeaseState} = {_Active} AND {table.LeaseHolder} = {holderParameter} AND {table.LeaseExpiresAt} > {SqlDialectTokens.Now}";
    }

    /// <summary>
    /// Sets the lease each node of a claimed tree was granted, so the run fences every node's writes on its own
    /// generation. The tree was loaded after the grant, but the walk's generations are the authority.
    /// </summary>
    public static void StampClaimedTree(
        TimeJobEntity node,
        IReadOnlyDictionary<Guid, long> claimed,
        DateTimeOffset expiresAt,
        string holder
    )
    {
        if (claimed.TryGetValue(node.Id, out var generation))
        {
            node.Lease = node.Lease with
            {
                Generation = generation,
                State = RowLeaseState.Active,
                ExpiresAt = expiresAt,
                Holder = holder,
            };
        }

        foreach (var child in node.Children)
        {
            StampClaimedTree(child, claimed, expiresAt, holder);
        }
    }
}
