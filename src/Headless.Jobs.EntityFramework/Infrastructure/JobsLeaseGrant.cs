// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Runtime.InteropServices;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;
using Microsoft.EntityFrameworkCore;

#pragma warning disable MA0048 // A topic file: the grant helper and the small records it reads and returns.
namespace Headless.Jobs.Infrastructure;

/// <summary>
/// A row a claim was granted: its key, the generation that fences its writes, when the grant expires, and how many
/// expired attempts the row's work has been taken from.
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct JobsGrantedRow(Guid Id, long Generation, DateTimeOffset ExpiresAt, int TakeoverCount);

/// <summary>
/// Grants job rows to a claim in one statement through <see cref="FencedRows.GrantScope{TKey}"/>: every row the
/// statement updates takes its own next generation, and the expiry is judged and stamped by the database clock.
/// </summary>
/// <remarks>
/// The statement writes the fence the scope leaves to its consumer, "no live attempt holds the row", inline on the
/// updated row, so a racer that blocks on the winner's row lock re-checks it against the winner's committed version
/// and matches nothing.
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

    private static readonly string _ActiveLiteral = ((short)RowLeaseState.Active).ToString(
        CultureInfo.InvariantCulture
    );

    /// <summary>
    /// Grants each row of <paramref name="ids"/> that no live attempt holds and that passes
    /// <paramref name="condition"/>, writing <paramref name="set"/> in the same statement.
    /// </summary>
    /// <param name="table">The descriptor of the rows' table.</param>
    /// <param name="context">The context whose connection and transaction the statement runs on.</param>
    /// <param name="set">Extra assignments, and the parameters <paramref name="condition"/> binds through it.</param>
    /// <param name="ids">The rows to grant.</param>
    /// <param name="condition">Trusted SQL over the row's unqualified columns, or <see langword="null"/>.</param>
    /// <param name="deadline">
    /// Trusted SQL for the expiry, such as a root's stored deadline, or <see langword="null"/> for the database clock
    /// plus <paramref name="duration"/>.
    /// </param>
    /// <param name="duration">How long a grant without a <paramref name="deadline"/> lasts.</param>
    /// <param name="holder">The claim's owner.</param>
    /// <param name="reclaimOwn">
    /// Whether a row <paramref name="holder"/> already holds may be granted again. The new generation fences off the
    /// earlier attempt, so a node re-picking its own rows never runs one twice.
    /// </param>
    /// <param name="supersededBefore">
    /// Trusted SQL for a deadline, or <see langword="null"/>. A row whose live lease, held by anyone, expires before it
    /// may be granted too: its grant came from an earlier claim the caller's condition already proved superseded.
    /// </param>
    /// <param name="cancellationToken">The token to observe.</param>
    /// <returns>The rows granted.</returns>
    public static async Task<List<JobsGrantedRow>> GrantAsync<TEntity>(
        FencedRowTable<Guid> table,
        DbContext context,
        JobsRowSet set,
        IReadOnlyCollection<Guid> ids,
        string? condition,
        string? deadline,
        TimeSpan duration,
        string holder,
        bool reclaimOwn,
        string? supersededBefore,
        CancellationToken cancellationToken
    )
        where TEntity : class
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var columns = Columns<TEntity>(context);
        var scope = Scope(table);
        var inIds = set.InIds(nameof(TimeJobEntity.Id), ids);
        var extra = set.ToWrite();
        // The scope returns key, generation and expiry; the takeover count the grant wrote rides along so the claimed
        // entity matches the stored lease.
        string[] returning = [.. scope.Returning, columns.TakeoverCount];
        var effectiveDeadline = deadline;
        if (effectiveDeadline is null && typeof(TimeJobEntity).IsAssignableFrom(typeof(TEntity)))
        {
            var baseDeadline = table.Dialect.ShiftByDuration(SqlDialectTokens.Now, $"{scope.Prefix}Duration");
            effectiveDeadline = AcquirePredicateSql.ClampedUndoDeadline(
                set.Column(nameof(TimeJobEntity.CompensationForStepId)),
                set.Column(nameof(TimeJobEntity.CompensationAttemptTimeoutTicks)),
                baseDeadline,
                context.Database.ProviderName
            );
        }

        var assignments = scope.Assignments(effectiveDeadline);

        if (extra.Set is { } more)
        {
            assignments += ", " + more;
        }

        var notLive = $"NOT ({columns.State} = {_ActiveLiteral} AND {columns.ExpiresAt} > {SqlDialectTokens.Now})";
        var fence = notLive;

        if (reclaimOwn)
        {
            fence += $" OR ({columns.State} = {_ActiveLiteral} AND {columns.Holder} = @{scope.Prefix}Holder)";
        }

        if (supersededBefore is not null)
        {
            fence += $" OR {columns.ExpiresAt} < {supersededBefore}";
        }

        var where = $"{inIds} AND ({fence})" + (condition is null ? string.Empty : $" AND ({condition})");
        if (typeof(TimeJobEntity).IsAssignableFrom(typeof(TEntity)))
        {
            where +=
                " AND "
                + AcquirePredicateSql.NotWorkflowOrGroupCancelRequested(
                    set.Column(nameof(TimeJobEntity.WorkflowId)),
                    set.Column(nameof(TimeJobEntity.JoinId)),
                    set.Column(nameof(TimeJobEntity.JoinPolicy)),
                    set.Column(nameof(TimeJobEntity.CancelRequested)),
                    context.Database.ProviderName
                );
        }

        var dialect = table.Dialect;
        // SQL Server takes an index hint on a FROM source only, never on the UPDATE target itself.
        var byId = JobsSqlDialects.SqlServerSeekHint(set.KeyIndex);
        var sql = JobsSqlDialects.UsesReturning(context)
            ? $"UPDATE {columns.Table} SET {assignments} WHERE {where} RETURNING {string.Join(", ", returning)};"
            : $"UPDATE granted SET {assignments} OUTPUT {string.Join(", ", returning.Select(static c => "inserted." + c))} FROM {columns.Table} AS granted {byId} WHERE {where};";

        return await JobsLeaseStatement
            .ExecuteAsync(
                context,
                dialect,
                sql,
                command =>
                {
                    scope.Bind(command, duration, holder);
                    extra.Bind?.Invoke(command);
                },
                async (reader, ct) =>
                {
                    var granted = new List<JobsGrantedRow>(ids.Count);

                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        granted.Add(
                            new JobsGrantedRow(
                                await reader.GetFieldValueAsync<Guid>(0, ct).ConfigureAwait(false),
                                await reader.GetFieldValueAsync<long>(1, ct).ConfigureAwait(false),
                                await reader.GetFieldValueAsync<DateTimeOffset>(2, ct).ConfigureAwait(false),
                                await reader.GetFieldValueAsync<int>(3, ct).ConfigureAwait(false)
                            )
                        );
                    }

                    return granted;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The grant scope every Jobs claim renders, so a native claim statement and this helper bind the same parameter
    /// names.
    /// </summary>
    public static FencedRowGrantScope<Guid> Scope(FencedRowTable<Guid> table) => FencedRows.GrantScope(table, _Prefix);

    /// <summary>
    /// The SQL fence that a row's attempt is still current: the row at <paramref name="idParameter"/> holds
    /// <paramref name="generationParameter"/>, is active, and has not expired by the database clock.
    /// </summary>
    public static string CurrentFence(
        JobsGrantColumns columns,
        string alias,
        string idParameter,
        string generationParameter
    )
    {
        return $"EXISTS (SELECT 1 FROM {columns.Table} AS {alias} WHERE {alias}.{columns.Id} = {idParameter} AND {alias}.{columns.Generation} = {generationParameter} AND {alias}.{columns.State} = {_ActiveLiteral} AND {alias}.{columns.ExpiresAt} > {SqlDialectTokens.Now})";
    }

    /// <summary>The stored deadline of the row at <paramref name="idParameter"/>, for a grant that expires with it.</summary>
    public static string StoredDeadline(JobsGrantColumns columns, string alias, string idParameter)
    {
        return $"(SELECT {alias}.{columns.ExpiresAt} FROM {columns.Table} AS {alias} WHERE {alias}.{columns.Id} = {idParameter})";
    }

    /// <summary>
    /// The SQL fence that the updated row's own lease is active, held by <paramref name="holderParameter"/>, and not
    /// yet expired by the database clock.
    /// </summary>
    public static string HeldLive(JobsGrantColumns columns, string holderParameter)
    {
        return $"{columns.State} = {_ActiveLiteral} AND {columns.Holder} = {holderParameter} AND {columns.ExpiresAt} > {SqlDialectTokens.Now}";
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

    /// <summary>
    /// Stamps the granted lease onto a reloaded cron occurrence so the worker fences its subsequent writes on the
    /// generation this claim won rather than a competing claim's row state.
    /// </summary>
    public static void StampCronOccurrence(CronJobOccurrenceEntity occurrence, JobsGrantedRow grant, string holder)
    {
        occurrence.Lease = occurrence.Lease with
        {
            Generation = grant.Generation,
            State = RowLeaseState.Active,
            ExpiresAt = grant.ExpiresAt,
            Holder = holder,
            TakeoverCount = grant.TakeoverCount,
        };
    }

    /// <summary>Builds an inline <c>Status IN (@first, @second)</c> predicate over <paramref name="set"/>.</summary>
    public static string StatusIn(JobsRowSet set, JobStatus first, JobStatus second)
    {
        var status = set.Column(nameof(TimeJobEntity.Status));

        return $"{status} IN ({set.Parameter(nameof(TimeJobEntity.Status), first)}, {set.Parameter(nameof(TimeJobEntity.Status), second)})";
    }

    /// <summary>
    /// Builds the inline database-clock due-time predicate for a time-job grant: wait timeouts require an armed due
    /// time with zero early slack, and ordinary time jobs allow <see cref="JobsDueSlack.Seconds"/>.
    /// </summary>
    public static string InlineTimeJobDue(JobsRowSet set)
    {
        var functionColumn = set.Column(nameof(TimeJobEntity.Function));
        var scheduledAtColumn = set.Column(nameof(TimeJobEntity.ScheduledAt));
        var waitFunction = set.Parameter(nameof(TimeJobEntity.Function), JobContract.WorkflowWaitFunction);
        var waitNow = set.DatabaseNowSql(nameof(TimeJobEntity.ScheduledAt), TimeSpan.Zero);
        var slackNow = set.DatabaseNowSql(
            nameof(TimeJobEntity.ScheduledAt),
            TimeSpan.FromSeconds(JobsDueSlack.Seconds)
        );

        return $"(({functionColumn} = {waitFunction} AND {scheduledAtColumn} IS NOT NULL AND {scheduledAtColumn} <= {waitNow}) OR ({functionColumn} <> {waitFunction} AND ({scheduledAtColumn} IS NULL OR {scheduledAtColumn} <= {slackNow})))";
    }

    /// <summary>The delimited table, key, and lease columns of <typeparamref name="TEntity"/>.</summary>
    public static JobsGrantColumns Columns<TEntity>(DbContext context)
        where TEntity : class
    {
        return JobsEntityTable
            .For<TEntity>(context)
            .Map(static table =>
            {
                var lease = JobsLeaseColumns.For(table);

                return new JobsGrantColumns(
                    table.Name,
                    table.Column(nameof(TimeJobEntity.Id)),
                    lease.Generation,
                    lease.State,
                    lease.ExpiresAt,
                    lease.Holder,
                    lease.TakeoverCount
                );
            });
    }
}

/// <summary>The delimited columns a grant statement names.</summary>
internal sealed record JobsGrantColumns(
    string Table,
    string Id,
    string Generation,
    string State,
    string ExpiresAt,
    string Holder,
    string TakeoverCount
);
