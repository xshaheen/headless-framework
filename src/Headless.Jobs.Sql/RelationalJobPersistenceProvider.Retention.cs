// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>
/// Bounded deletion of finished runs past their retention window. Candidates are read one status at a time, because an
/// equality on the status lets the status and finish-time index return them oldest first and stop at the batch; one
/// query over all statuses would sort the whole expired history for every batch.
/// </summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    public async Task<FinishedJobPurgeResult> PurgeFinishedJobsAsync(
        FinishedJobPurgeRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var storeNow = await _runner
            .ReadAsync("jobs.purge-clock", (session, ct) => _StoreNowAsync(session, ct).AsTask(), cancellationToken)
            .ConfigureAwait(false);
        var rules = new FinishedJobRetentionRules(request, storeNow);
        var timeJobs = 0;
        var chains = 0;
        var scannedRoots = 0;
        var occurrences = 0;
        var passStarted = timeProvider.GetTimestamp();

        // The pass stops on its scan or time budget only after it did some work, so a slow store still makes progress.
        bool outOfTime(bool hasWorkDone) =>
            hasWorkDone
            && timeProvider.GetElapsedTime(passStarted) >= JobValueLimits.DefaultFinishedJobPurgePassTimeBudget;

        foreach (var (status, cutoff) in rules.TimeJobCutoffs)
        {
            if (chains >= rules.MaxPerPass || scannedRoots >= rules.MaxScannedRoots || outOfTime(scannedRoots > 0))
            {
                break;
            }

            var alreadyScanned = scannedRoots;
            var (purgedRows, purgedChains, scanned) = await _PurgeFinishedChainsAsync(
                    status,
                    cutoff,
                    rules,
                    rules.MaxPerPass - chains,
                    rules.MaxScannedRoots - alreadyScanned,
                    inPass => outOfTime(alreadyScanned + inPass > 0),
                    cancellationToken
                )
                .ConfigureAwait(false);
            timeJobs += purgedRows;
            chains += purgedChains;
            scannedRoots += scanned;
        }

        foreach (var (status, cutoff) in rules.OccurrenceCutoffs)
        {
            if (occurrences >= rules.MaxPerPass || outOfTime(scannedRoots > 0 || occurrences > 0))
            {
                break;
            }

            var alreadyPurged = occurrences;
            occurrences += await _PurgeFinishedOccurrencesAsync(
                    status,
                    cutoff,
                    rules.MaxBatchSize,
                    rules.MaxPerPass - alreadyPurged,
                    inPass => outOfTime(scannedRoots > 0 || alreadyPurged + inPass > 0),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return new FinishedJobPurgeResult { PurgedTimeJobs = timeJobs, PurgedCronJobOccurrences = occurrences };
    }

    // Pages past chains it cannot delete yet, so a long run of them at the old end never hides the expired ones behind.
    // The whole pass keeps one position, so it reads that run once however many batches it deletes, and caps both the
    // roots it scans and its duration, so a blocked history cannot hold back the work behind the purge.
    private async Task<(int Rows, int Chains, int Scanned)> _PurgeFinishedChainsAsync(
        JobStatus status,
        DateTimeOffset cutoff,
        FinishedJobRetentionRules rules,
        int maxChains,
        int maxScannedRoots,
        Func<int, bool> outOfTime,
        CancellationToken cancellationToken
    )
    {
        var rows = 0;
        var chains = 0;
        var scanned = 0;
        FinishedRoot? after = null;

        while (chains < maxChains && scanned < maxScannedRoots && !outOfTime(scanned))
        {
            var pageSize = Math.Min(rules.MaxBatchSize, maxScannedRoots - scanned);
            var roots = await _ReadExpiredRootsAsync(status, cutoff, after, pageSize, cancellationToken)
                .ConfigureAwait(false);

            if (roots.Count == 0)
            {
                break;
            }

            scanned += roots.Count;
            Guid[] rootIds = [.. roots.Select(static root => root.Id)];
            var remaining = maxChains - chains;
            var (purgedRows, purgedChains) = await _DeleteTreeWithConflictRetryAsync(
                    "jobs.purge-chains",
                    (session, ct) => _DeleteFinishedChainsAsync(session, rootIds, remaining, rules, ct),
                    cancellationToken
                )
                .ConfigureAwait(false);
            rows += purgedRows;
            chains += purgedChains;

            if (roots.Count < pageSize)
            {
                break;
            }

            after = roots[^1];
        }

        return (rows, chains, scanned);
    }

    // Leaves the children to the chain walk: SQL Server cannot estimate a check for them here, and falls back to
    // scanning and sorting the whole table for every page. A requeue may hold a job, and this read does not wait for it.
    private Task<List<FinishedRoot>> _ReadExpiredRootsAsync(
        JobStatus status,
        DateTimeOffset cutoff,
        FinishedRoot? after,
        int pageSize,
        CancellationToken cancellationToken
    )
    {
        return _runner.ReadAsync(
            "jobs.purge-roots",
            async (session, ct) =>
            {
                var table = Tables.TimeJobs;
                // The plain lower bound lets the database seek to the page; the OR alone would reread every earlier one.
                var keyset = after is null
                    ? string.Empty
                    : $"AND {table.ExecutedAt} >= @afterTime "
                        + $"AND ({table.ExecutedAt} > @afterTime OR {table.Id} > @afterId) ";

                await using var command = session.Command(
                    $"SELECT {table.Id}, {table.ExecutedAt} FROM {table.Sql} {JobsSqlHints.SkipLocked(Tables)} "
                        + $"WHERE {table.Status} = @status AND {table.ExecutedAt} IS NOT NULL "
                        + $"AND {table.ParentId} IS NULL AND {table.WorkflowId} IS NULL "
                        + $"AND {table.BusinessKey} IS NULL AND {table.ExecutedAt} <= @cutoff {keyset}"
                        + $"ORDER BY {table.ExecutedAt}, {table.Id} {Dialect.Limit("limit")}"
                );
                command.Enum("status", status).Instant("cutoff", cutoff).Int32("limit", pageSize);

                if (after is not null)
                {
                    command.Instant("afterTime", after.ExecutedAt).Guid("afterId", after.Id);
                }

                return await command
                    .ReadAsync(
                        static reader =>
                        {
                            var row = new JobsRowReader(reader);

                            return new FinishedRoot(row.Guid(), row.Instant());
                        },
                        ct
                    )
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    // A chain can only lose its eligibility by gaining a child, because a requeue refuses every chain member. The parent
    // foreign key catches that child: the delete of its parent fails, and the retry walks the chain again. A job without
    // children can be requeued, so the delete repeats the status and finish-time checks.
    private async Task<(int Rows, int Chains)> _DeleteFinishedChainsAsync(
        JobsSession session,
        Guid[] rootIds,
        int maxChains,
        FinishedJobRetentionRules rules,
        CancellationToken cancellationToken
    )
    {
        var levels = await _ReadExpiredChainLevelsAsync(session, rootIds, maxChains, rules, cancellationToken)
            .ConfigureAwait(false);

        if (levels[0].Length == 0)
        {
            return (0, 0);
        }

        if (OnTreeDeleteBeforeFirstDelete is { } beforeFirstDelete)
        {
            await beforeFirstDelete().ConfigureAwait(false);
        }

        var rows = 0;
        var chains = 0;

        for (var level = levels.Count - 1; level >= 0; level--)
        {
            var deletedInLevel = 0;

            foreach (var ids in levels[level].Chunk(_IdChunkSize))
            {
                deletedInLevel += await _DeleteFinishedTimeJobsAsync(session, ids, rules, cancellationToken)
                    .ConfigureAwait(false);
            }

            rows += deletedInLevel;
            // The last level deleted is the roots, one for each chain.
            chains = deletedInLevel;
        }

        return (rows, chains);
    }

    // The ids of the first wholly expired chains, up to the limit, one array per depth. A chain with a member that must
    // stay is left out of all of them.
    private async Task<List<Guid[]>> _ReadExpiredChainLevelsAsync(
        JobsSession session,
        Guid[] rootIds,
        int maxChains,
        FinishedJobRetentionRules rules,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var rootOf = rootIds.ToDictionary(static id => id);
        var blockedRoots = new HashSet<Guid>();
        var levels = new List<Guid[]> { rootIds };

        for (var frontier = rootIds; frontier.Length > 0; )
        {
            List<Guid> next = [];

            foreach (var parentIds in frontier.Chunk(_IdChunkSize))
            {
                // Pinned to the parent index, so the walk waits for no job outside these chains. It does not skip a
                // locked child: a chain that lost one here would look finished. No separate "parent is not null" test,
                // which SQL Server would satisfy the forced seek with and then read every child in the table.
                await using var command = session.Command(
                    $"SELECT {table.Id}, {table.ParentId}, {table.Status}, {table.ExecutedAt}, {table.WorkflowId}, "
                        + $"{table.BusinessKey} FROM {table.Sql} {JobsSqlHints.Seek(Tables, table.ParentIdIndex)} "
                        + $"WHERE {Dialect.InList(table.ParentId, "parents", SqlColumnType.Guid)}"
                );
                command.Ids("parents", parentIds);

                var children = await command
                    .ReadAsync(
                        static reader =>
                        {
                            var row = new JobsRowReader(reader);
                            var id = row.Guid();
                            var parentId = row.Guid();
                            var status = row.Enum<JobStatus>();
                            var executedAt = row.NullableInstant();
                            var workflowId = row.NullableGuid();
                            var businessKey = row.NullableString();

                            return (
                                Id: id,
                                ParentId: parentId,
                                Status: status,
                                ExecutedAt: executedAt,
                                IsRetained: workflowId is not null || businessKey is not null
                            );
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                foreach (var (childId, parentId, status, executedAt, isRetained) in children)
                {
                    var rootId = rootOf[parentId];

                    if (isRetained || !rules.IsTimeJobExpired(status, executedAt))
                    {
                        blockedRoots.Add(rootId);
                    }

                    // Also ends the walk of a corrupted parent cycle.
                    if (rootOf.TryAdd(childId, rootId))
                    {
                        next.Add(childId);
                    }
                }
            }

            frontier = [.. next.Where(id => !blockedRoots.Contains(rootOf[id]))];

            if (frontier.Length > 0)
            {
                levels.Add(frontier);
            }
        }

        var selectedRoots = rootIds.Where(id => !blockedRoots.Contains(id)).Take(maxChains).ToHashSet();

        return [.. levels.Select(ids => ids.Where(id => selectedRoots.Contains(rootOf[id])).ToArray())];
    }

    private async Task<int> _DeleteFinishedTimeJobsAsync(
        JobsSession session,
        Guid[] ids,
        FinishedJobRetentionRules rules,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var inIds = Dialect.InList(table.Id, "ids", SqlColumnType.Guid);
        var deleted = 0;

        foreach (var (status, cutoff) in rules.TimeJobCutoffs)
        {
            if (deleted == ids.Length)
            {
                break;
            }

            await using var command = session.Command(
                $"{JobsSqlHints.DeleteBySeek(Tables, table.Sql, table.PrimaryKey)} WHERE {inIds} "
                    + $"AND {table.Status} = @status AND {table.ExecutedAt} <= @cutoff"
            );
            command.Ids("ids", ids).Enum("status", status).Instant("cutoff", cutoff);
            deleted += await command.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        // Stored values carry no foreign key to their owner, so a row that stayed must also keep its own.
        var kept =
            deleted == ids.Length
                ? []
                : await _ReadIdsAsync(session, inIds, command => command.Ids("ids", ids), cancellationToken)
                    .ConfigureAwait(false);

        await _DeleteOwnerValuesAsync(
                session,
                JobValueOwnerKind.TimeJob,
                kept.Length == 0 ? ids : [.. ids.Except(kept)],
                cancellationToken
            )
            .ConfigureAwait(false);

        return deleted;
    }

    private async Task<int> _PurgeFinishedOccurrencesAsync(
        JobStatus status,
        DateTimeOffset cutoff,
        int maxBatchSize,
        int maxOccurrences,
        Func<int, bool> outOfTime,
        CancellationToken cancellationToken
    )
    {
        var purged = 0;

        while (purged < maxOccurrences && !outOfTime(purged))
        {
            var batchSize = Math.Min(maxBatchSize, maxOccurrences - purged);
            var deleted = await _runner
                .TransactionAsync(
                    "jobs.purge-occurrences",
                    (session, ct) => _DeleteFinishedOccurrencesAsync(session, status, cutoff, batchSize, ct),
                    cancellationToken
                )
                .ConfigureAwait(false);
            purged += deleted;

            // A short batch means nothing is left, or that requeues took some of it; the next pass reads the rest.
            if (deleted < batchSize)
            {
                break;
            }
        }

        return purged;
    }

    // An occurrence is kept until its definition has reconciled past it and a later one has started, so recovery never
    // materializes the same instant twice.
    private async Task<int> _DeleteFinishedOccurrencesAsync(
        JobsSession session,
        JobStatus status,
        DateTimeOffset cutoff,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        var definitions = Tables.CronJobs;
        var skipLocked = JobsSqlHints.SkipLocked(Tables);

        // A requeue may hold the occurrence, and an edit or delete its definition. This read waits for neither: a row it
        // cannot see only keeps an occurrence until the next pass.
        await using var select = session.Command(
            $"SELECT occurrence.{table.Id} FROM {table.Sql} AS occurrence {skipLocked} "
                + $"INNER JOIN {definitions.Sql} AS definition {skipLocked} "
                + $"ON definition.{definitions.Id} = occurrence.{table.CronJobId} "
                + $"WHERE occurrence.{table.Status} = @status AND occurrence.{table.ExecutedAt} IS NOT NULL "
                + $"AND occurrence.{table.ExecutedAt} <= @cutoff "
                + $"AND occurrence.{table.ScheduledAt} <= definition.{definitions.ReconciledThrough} "
                + $"AND EXISTS (SELECT 1 FROM {table.Sql} AS later {skipLocked} "
                + $"WHERE later.{table.CronJobId} = occurrence.{table.CronJobId} "
                + $"AND later.{table.ScheduledAt} > occurrence.{table.ScheduledAt} "
                + $"AND later.{table.Status} NOT IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})) "
                + $"ORDER BY occurrence.{table.ExecutedAt}, occurrence.{table.Id} {Dialect.Limit("limit")}"
        );
        select.Enum("status", status).Instant("cutoff", cutoff).Int32("limit", batchSize);

        var candidates = await select
            .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
            .ConfigureAwait(false);

        var inIds = Dialect.InList(table.Id, "ids", SqlColumnType.Guid);
        var deleted = 0;

        foreach (var ids in candidates.Chunk(_IdChunkSize))
        {
            // A requeue may move a candidate back to Idle after the read, so the delete checks it again.
            await using var delete = session.Command(
                $"{JobsSqlHints.DeleteBySeek(Tables, table.Sql, table.PrimaryKey)} WHERE {inIds} "
                    + $"AND {table.Status} = @status AND {table.ExecutedAt} <= @cutoff"
            );
            delete.Ids("ids", ids).Enum("status", status).Instant("cutoff", cutoff);
            var deletedInChunk = await delete.ExecuteAsync(cancellationToken).ConfigureAwait(false);

            Guid[] kept = [];

            if (deletedInChunk != ids.Length)
            {
                await using var remaining = session.Command(
                    $"SELECT {table.Id} FROM {table.Sql} {JobsSqlHints.Seek(Tables, table.PrimaryKey)} WHERE {inIds}"
                );
                remaining.Ids("ids", ids);
                kept =
                [
                    .. await remaining
                        .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
                        .ConfigureAwait(false),
                ];
            }

            await _DeleteOwnerValuesAsync(
                    session,
                    JobValueOwnerKind.CronJobOccurrence,
                    kept.Length == 0 ? ids : [.. ids.Except(kept)],
                    cancellationToken
                )
                .ConfigureAwait(false);
            deleted += deletedInChunk;
        }

        return deleted;
    }

    private sealed record FinishedRoot(Guid Id, DateTimeOffset ExecutedAt);
}
