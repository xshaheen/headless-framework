// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Fencing;
using Headless.Sql;

#pragma warning disable MA0048 // A topic file: the slot reservation and the claim parts it plans.
namespace Headless.Jobs.Internal;

/// <summary>One statement of a claim: the functions it may take, and how many rows.</summary>
/// <param name="Filter">A leading <c>AND</c> clause that narrows the claim to this part, or an empty string.</param>
/// <param name="Bind">Binds what <paramref name="Filter" /> names.</param>
/// <param name="BatchSize">The most rows the part claims.</param>
/// <param name="Matches">Whether a candidate of a function belongs to this part.</param>
internal sealed record JobsClaimPart(
    string Filter,
    Action<JobsCommand>? Bind,
    int BatchSize,
    Func<string, bool> Matches
);

/// <summary>
/// Enforces cluster-wide concurrency limits on a claim. A claim of a limited function takes that function's lock, counts
/// the live runs under it, and takes no more than the free slots, so two nodes never both count the same free slot.
/// </summary>
internal static class JobsClaimCluster
{
    private const string _FunctionColumnParameter = "JobsClusterFunctions";

    private static readonly string _Running =
        $"{JobsEnumText<JobStatus>.Literal(JobStatus.Queued)}, {JobsEnumText<JobStatus>.Literal(JobStatus.InProgress)}";

    private static readonly string _Active = ((short)RowLeaseState.Active).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Splits a claim of <paramref name="batchSize" /> rows into the statements that keep every limit, locking the
    /// slots of each limited function the claim may take until the transaction ends.
    /// </summary>
    /// <param name="session">The claim's transaction.</param>
    /// <param name="limits">The configured limits.</param>
    /// <param name="runFilter">The functions this node runs.</param>
    /// <param name="functionColumn">The claimed table's quoted function column.</param>
    /// <param name="candidateFunctions">
    /// The functions of a direct claim's candidates, or <see langword="null" /> for a claim that searches the table.
    /// </param>
    /// <param name="batchSize">The most rows one part claims.</param>
    /// <param name="cancellationToken">The token to observe.</param>
    public static async Task<JobsClaimPart[]> PlanAsync(
        JobsSession session,
        JobsClusterConcurrency limits,
        JobsRunFilter runFilter,
        string functionColumn,
        IEnumerable<string>? candidateFunctions,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        var unsplit = new JobsClaimPart(string.Empty, Bind: null, batchSize, static _ => true);

        if (!limits.HasLimits)
        {
            return [unsplit];
        }

        string[] limited;
        var includeUnlimited = true;

        if (candidateFunctions is null)
        {
            limited = [.. limits.LimitedFunctions.Where(runFilter.Allows)];
        }
        else
        {
            var candidates = candidateFunctions.Distinct(StringComparer.Ordinal).ToArray();
            limited = [.. candidates.Where(limits.IsLimited).Order(StringComparer.Ordinal)];
            includeUnlimited = limited.Length != candidates.Length;
        }

        if (limited.Length == 0)
        {
            return [unsplit];
        }

        var free = await ReserveAsync(session, limits, limited, cancellationToken).ConfigureAwait(false);
        var parts = new List<JobsClaimPart>(limited.Length + 1);
        var dialect = session.Dialect;

        if (includeUnlimited)
        {
            var limitedSet = limited.ToHashSet(StringComparer.Ordinal);
            parts.Add(
                new JobsClaimPart(
                    $" AND NOT ({dialect.InList(functionColumn, "JobsClusterLimited", SqlColumnType.LookupText(JobsColumnLengths.Name, limited))})",
                    command => command.Texts("JobsClusterLimited", limited, JobsColumnLengths.Name),
                    batchSize,
                    function => !limitedSet.Contains(function)
                )
            );
        }

        foreach (var function in limited)
        {
            if (free[function] is var slots and > 0)
            {
                string[] only = [function];
                parts.Add(
                    new JobsClaimPart(
                        $" AND {dialect.InList(functionColumn, "JobsClusterFunction", SqlColumnType.LookupText(JobsColumnLengths.Name, only))}",
                        command => command.Texts("JobsClusterFunction", only, JobsColumnLengths.Name),
                        Math.Min(batchSize, slots),
                        candidate => string.Equals(candidate, only[0], StringComparison.Ordinal)
                    )
                );
            }
        }

        return [.. parts];
    }

    /// <summary>
    /// Locks the slots of <paramref name="functions" />, given in ordinal order, and returns how many of each are free.
    /// </summary>
    public static async Task<Dictionary<string, int>> ReserveAsync(
        JobsSession session,
        JobsClusterConcurrency limits,
        string[] functions,
        CancellationToken cancellationToken
    )
    {
        if (functions.Length == 0)
        {
            return [with(StringComparer.Ordinal)];
        }

        await JobsKeyLock.AcquireClusterSlotsAsync(session, functions, cancellationToken).ConfigureAwait(false);

        // The count waits for a row another transaction has locked: a claim that missed a live run would pass the limit.
        var live = await _CountLiveAsync(session, functions, skipLocked: false, cancellationToken)
            .ConfigureAwait(false);

        return limits.FreeSlots(functions, live);
    }

    /// <summary>
    /// The limited functions with no free slot, counted without waiting. It only steers a peek; the claim still enforces
    /// each limit.
    /// </summary>
    public static async Task<string[]> SaturatedAsync(
        JobsSession session,
        JobsClusterConcurrency limits,
        CancellationToken cancellationToken
    )
    {
        if (!limits.HasLimits)
        {
            return [];
        }

        var functions = limits.LimitedFunctions;
        var live = await _CountLiveAsync(session, functions, skipLocked: true, cancellationToken).ConfigureAwait(false);

        return [.. limits.FreeSlots(functions, live).Where(static x => x.Value == 0).Select(static x => x.Key)];
    }

    private static async Task<Dictionary<string, int>> _CountLiveAsync(
        JobsSession session,
        string[] functions,
        bool skipLocked,
        CancellationToken cancellationToken
    )
    {
        var tables = session.Tables;
        var live = new Dictionary<string, int>(StringComparer.Ordinal);

        (IJobsLeasedTable Table, string Sql, string Function)[] leased =
        [
            (tables.TimeJobs, tables.TimeJobs.Sql, tables.TimeJobs.Function),
            (tables.CronJobOccurrences, tables.CronJobOccurrences.Sql, tables.CronJobOccurrences.Function),
        ];

        foreach (var (table, sql, functionColumn) in leased)
        {
            await using var command = session.Command(
                $"""
                SELECT {functionColumn}, CAST(COUNT(*) AS bigint)
                FROM {(skipLocked ? JobsSqlHints.PeekSource(tables, session.Dialect, sql) : sql)}
                WHERE {session.Dialect.InList(
                    functionColumn,
                    _FunctionColumnParameter,
                    SqlColumnType.LookupText(JobsColumnLengths.Name, functions)
                )}
                  AND {table.Status} IN ({_Running})
                  AND {table.LeaseState} = {_Active} AND {table.LeaseExpiresAt} > {SqlDialectTokens.Now}
                GROUP BY {functionColumn}
                """
            );
            var counts = await command
                .Texts(_FunctionColumnParameter, functions, JobsColumnLengths.Name)
                .ReadAsync(static reader => (reader.GetString(0), reader.GetInt64(1)), cancellationToken)
                .ConfigureAwait(false);

            foreach (var (function, count) in counts)
            {
                live[function] = live.GetValueOrDefault(function) + checked((int)count);
            }
        }

        return live;
    }
}
