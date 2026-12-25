// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs.Internal;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Polly;

namespace Headless.Jobs.Infrastructure;

// Bounded deletion of finished runs past their retention window for the relational provider. Candidates are read one
// status at a time, because an equality on Status lets the (Status, ExecutedAt, Id) index return them oldest first and
// stop at the batch; one query over all statuses would sort the whole expired history for every batch.
internal sealed partial class JobsEfCorePersistenceProvider<TDbContext, TTimeJob, TCronJob>
    where TDbContext : DbContext
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    public async Task<FinishedJobPurgeResult> PurgeFinishedJobsAsync(
        FinishedJobPurgeRequest request,
        CancellationToken cancellationToken = default
    )
    {
        FinishedJobRetentionRules rules;
        await using (
            var dbContext = await DbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false)
        )
        {
            var storeNow = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);
            rules = new FinishedJobRetentionRules(request, storeNow);
        }

        var timeJobs = 0;
        var chains = 0;
        var occurrences = 0;

        foreach (var (status, cutoff) in rules.TimeJobCutoffs)
        {
            var (purgedRows, purgedChains) = await _PurgeFinishedChainsAsync(
                    status,
                    cutoff,
                    rules,
                    rules.MaxPerPass - chains,
                    cancellationToken
                )
                .ConfigureAwait(false);
            timeJobs += purgedRows;
            chains += purgedChains;
        }

        foreach (var (status, cutoff) in rules.OccurrenceCutoffs)
        {
            occurrences += await _PurgeFinishedOccurrencesAsync(
                    status,
                    cutoff,
                    rules.MaxBatchSize,
                    rules.MaxPerPass - occurrences,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return new FinishedJobPurgeResult { PurgedTimeJobs = timeJobs, PurgedCronJobOccurrences = occurrences };
    }

    // Pages past chains it cannot delete yet, so a long run of them at the old end never hides the expired ones behind.
    // The whole pass keeps one position, so it reads that run once however many batches it deletes.
    private async Task<(int Rows, int Chains)> _PurgeFinishedChainsAsync(
        JobStatus status,
        DateTimeOffset cutoff,
        FinishedJobRetentionRules rules,
        int maxChains,
        CancellationToken cancellationToken
    )
    {
        var rows = 0;
        var chains = 0;
        FinishedRow? after = null;

        while (chains < maxChains)
        {
            var roots = await _ReadExpiredRootsAsync(status, cutoff, after, rules.MaxBatchSize, cancellationToken)
                .ConfigureAwait(false);

            // One batch, except on SQLite, which returns every expired root at once.
            foreach (var batch in roots.Chunk(rules.MaxBatchSize))
            {
                if (chains == maxChains)
                {
                    break;
                }

                var (purgedRows, purgedChains) = await _DeleteFinishedChainsAsync(
                        [.. batch.Select(static root => root.Id)],
                        maxChains - chains,
                        rules,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                rows += purgedRows;
                chains += purgedChains;
            }

            if (roots.Length < rules.MaxBatchSize)
            {
                break;
            }

            after = roots[^1];
        }

        return (rows, chains);
    }

    // Leaves the children to the chain walk: SQL Server cannot estimate a check for them here, and falls back to
    // scanning and sorting the whole table for every page.
    private async Task<FinishedRow[]> _ReadExpiredRootsAsync(
        JobStatus status,
        DateTimeOffset cutoff,
        FinishedRow? after,
        int pageSize,
        CancellationToken cancellationToken
    )
    {
        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        var roots = dbContext
            .Set<TTimeJob>()
            .AsNoTracking()
            .Where(x =>
                x.Status == status
                && x.ExecutedAt != null
                && x.ParentId == null
                && x.WorkflowId == null
                && x.BusinessKey == null
            )
            .Select(x => new FinishedRow { Id = x.Id, ExecutedAt = x.ExecutedAt!.Value });

        return await _ReadExpiredPageAsync(dbContext, roots, cutoff, after, pageSize, cancellationToken)
            .ConfigureAwait(false);
    }

    // The page after the given row, oldest first. SQLite returns every remaining row instead, because it has to read
    // them all for any page.
    private static async Task<FinishedRow[]> _ReadExpiredPageAsync(
        TDbContext dbContext,
        IQueryable<FinishedRow> finished,
        DateTimeOffset cutoff,
        FinishedRow? after,
        int pageSize,
        CancellationToken cancellationToken
    )
    {
        if (_IsSqlite(dbContext))
        {
            // SQLite stores a DateTimeOffset as text that EF neither compares nor orders, so both happen here.
            var rows = await dbContext
                .RunStatementAsync(ct => finished.ToArrayAsync(ct), cancellationToken)
                .ConfigureAwait(false);

            return
            [
                .. rows.Where(x =>
                        x.ExecutedAt <= cutoff
                        && (
                            after is null
                            || x.ExecutedAt > after.ExecutedAt
                            || (x.ExecutedAt == after.ExecutedAt && x.Id.CompareTo(after.Id) > 0)
                        )
                    )
                    .OrderBy(static x => x.ExecutedAt)
                    .ThenBy(static x => x.Id),
            ];
        }

        var expired = finished.Where(x => x.ExecutedAt <= cutoff);

        if (after is not null)
        {
            var (afterId, afterTime) = (after.Id, after.ExecutedAt);
            // The plain lower bound lets the database seek to the page; the OR alone would reread every earlier one.
            expired = expired.Where(x =>
                x.ExecutedAt >= afterTime && (x.ExecutedAt > afterTime || x.Id.CompareTo(afterId) > 0)
            );
        }

        return await dbContext
            .RunStatementAsync(
                ct => expired.OrderBy(x => x.ExecutedAt).ThenBy(x => x.Id).Take(pageSize).ToArrayAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static bool _IsSqlite(TDbContext dbContext) =>
        string.Equals(dbContext.Database.ProviderName, JobsSqlDialects.Sqlite, StringComparison.Ordinal);

    private async Task<(int Rows, int Chains)> _DeleteFinishedChainsAsync(
        Guid[] rootIds,
        int maxChains,
        FinishedJobRetentionRules rules,
        CancellationToken cancellationToken
    )
    {
        var resilienceContext = ResilienceContextPool.Shared.Get(cancellationToken);
        resilienceContext.Properties.Set(_TreeDeleteRootIdCountKey, rootIds.Length);

        try
        {
            return await _treeDeleteRetryPipeline
                .ExecuteAsync(
                    static async (context, state) =>
                        await state
                            .Provider._DeleteFinishedChainsAttemptAsync(
                                state.RootIds,
                                state.MaxChains,
                                state.Rules,
                                context
                            )
                            .ConfigureAwait(false),
                    resilienceContext,
                    (Provider: this, RootIds: rootIds, MaxChains: maxChains, Rules: rules)
                )
                .ConfigureAwait(false);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(resilienceContext);
        }
    }

    // A chain can only lose its eligibility by gaining a child, because a requeue refuses every chain member. The
    // non-cascading parent foreign key catches that child: the delete of its parent fails, and the retry walks the
    // chain again. A job without children can be requeued, so the delete repeats the status and finish-time checks.
    private async ValueTask<(int Rows, int Chains)> _DeleteFinishedChainsAttemptAsync(
        Guid[] rootIds,
        int maxChains,
        FinishedJobRetentionRules rules,
        ResilienceContext resilienceContext
    )
    {
        resilienceContext.Properties.Set(_TreeDeleteCommitStartedKey, value: false);
        resilienceContext.Properties.Set(_TreeDeleteConnectionOpenedKey, value: false);

        return await JobsStoreTransaction
            .ExecuteAsync<TDbContext, (int Rows, int Chains)>(
                DbContextFactory,
                async (attempt, ct) =>
                {
                    resilienceContext.Properties.Set(_TreeDeleteConnectionOpenedKey, value: true);
                    var dbContext = attempt.DbContext;
                    // SQLite cannot repeat the finish-time check in the delete, but it admits one writer at a time, so
                    // checking the roots inside this write transaction is as strong.
                    var currentRootIds = _IsSqlite(dbContext)
                        ? await _ReadStillExpiredIdsAsync(dbContext, rootIds, rules, ct).ConfigureAwait(false)
                        : rootIds;
                    var levels = await _ReadExpiredChainLevelsAsync(dbContext, currentRootIds, maxChains, rules, ct)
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
                        foreach (var ids in levels[level].Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
                        {
                            deletedInLevel += await _DeleteFinishedTimeJobsAsync(dbContext, ids, rules, ct)
                                .ConfigureAwait(false);
                        }

                        rows += deletedInLevel;
                        chains = deletedInLevel;
                    }

                    resilienceContext.Properties.Set(_TreeDeleteCommitStartedKey, value: true);
                    await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                    return (rows, chains);
                },
                resilienceContext.CancellationToken
            )
            .ConfigureAwait(false);
    }

    private static async Task<Guid[]> _ReadStillExpiredIdsAsync(
        TDbContext dbContext,
        Guid[] ids,
        FinishedJobRetentionRules rules,
        CancellationToken cancellationToken
    )
    {
        var rows = await dbContext
            .Set<TTimeJob>()
            .AsNoTracking()
            .Where(x => ((IEnumerable<Guid>)ids).Contains(x.Id))
            .Select(x => new
            {
                x.Id,
                x.Status,
                x.ExecutedAt,
            })
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);
        var expired = rows.Where(x => rules.IsTimeJobExpired(x.Status, x.ExecutedAt))
            .Select(static x => x.Id)
            .ToHashSet();

        return [.. ids.Where(expired.Contains)];
    }

    // The ids of the first wholly expired chains, up to the limit, one array per depth. A chain with a member that must
    // stay is left out of all of them.
    private static async Task<List<Guid[]>> _ReadExpiredChainLevelsAsync(
        TDbContext dbContext,
        Guid[] rootIds,
        int maxChains,
        FinishedJobRetentionRules rules,
        CancellationToken cancellationToken
    )
    {
        var rootOf = rootIds.ToDictionary(static id => id);
        var blockedRoots = new HashSet<Guid>();
        var levels = new List<Guid[]> { rootIds };

        for (var frontier = rootIds; frontier.Length > 0; )
        {
            List<Guid> next = [];

            foreach (var parentIds in frontier.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
            {
                var children = await dbContext
                    .Set<TTimeJob>()
                    .AsNoTracking()
                    .Where(x => x.ParentId != null && ((IEnumerable<Guid>)parentIds).Contains(x.ParentId.Value))
                    .Select(x => new
                    {
                        x.Id,
                        ParentId = x.ParentId!.Value,
                        x.Status,
                        x.ExecutedAt,
                        IsRetained = x.WorkflowId != null || x.BusinessKey != null,
                    })
                    .ToArrayAsync(cancellationToken)
                    .ConfigureAwait(false);

                foreach (var child in children)
                {
                    var rootId = rootOf[child.ParentId];

                    if (child.IsRetained || !rules.IsTimeJobExpired(child.Status, child.ExecutedAt))
                    {
                        blockedRoots.Add(rootId);
                    }

                    // The guard also ends the walk of a corrupted parent cycle.
                    if (rootOf.TryAdd(child.Id, rootId))
                    {
                        next.Add(child.Id);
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
        TDbContext dbContext,
        Guid[] ids,
        FinishedJobRetentionRules rules,
        CancellationToken cancellationToken
    )
    {
        var jobs = dbContext.Set<TTimeJob>().Where(x => ((IEnumerable<Guid>)ids).Contains(x.Id));
        var deleted = 0;

        foreach (var (status, cutoff) in rules.TimeJobCutoffs)
        {
            if (deleted == ids.Length)
            {
                break;
            }

            // SQLite cannot compare the finish time; the walk checked it inside this same write transaction.
            var expired = jobs.Where(x => x.Status == status);
            deleted += await (_IsSqlite(dbContext) ? expired : expired.Where(x => x.ExecutedAt <= cutoff))
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        // Stored values carry no foreign key to their owner, so a row that stayed must also keep its own.
        var kept =
            deleted == ids.Length
                ? []
                : await jobs.Select(x => x.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        await DeleteOwnerValuesAsync(
                dbContext,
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
        CancellationToken cancellationToken
    )
    {
        var purged = 0;

        while (purged < maxOccurrences)
        {
            var batchSize = Math.Min(maxBatchSize, maxOccurrences - purged);
            var deleted = await _PurgeFinishedOccurrenceBatchAsync(status, cutoff, batchSize, cancellationToken)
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

    private async Task<int> _PurgeFinishedOccurrenceBatchAsync(
        JobStatus status,
        DateTimeOffset cutoff,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        return await JobsStoreTransaction
            .ExecuteAsync<TDbContext, int>(
                DbContextFactory,
                async (attempt, ct) =>
                {
                    var occurrences = attempt.DbContext.Set<CronJobOccurrenceEntity<TCronJob>>();
                    var finished = occurrences
                        .AsNoTracking()
                        .Where(x => x.Status == status && x.ExecutedAt != null)
                        .Where(x => x.ExecutionTime <= x.CronJob.ReconciledThroughUtc)
                        .Where(x =>
                            occurrences.Any(later =>
                                later.CronJobId == x.CronJobId
                                && later.ExecutionTime > x.ExecutionTime
                                && later.Status != JobStatus.Idle
                                && later.Status != JobStatus.Queued
                            )
                        )
                        .Select(x => new FinishedRow { Id = x.Id, ExecutedAt = x.ExecutedAt!.Value });
                    var candidates = await _ReadExpiredPageAsync(
                            attempt.DbContext,
                            finished,
                            cutoff,
                            after: null,
                            batchSize,
                            ct
                        )
                        .ConfigureAwait(false);

                    var deleted = 0;

                    foreach (
                        var ids in candidates
                            .Take(batchSize)
                            .Select(static x => x.Id)
                            .Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement)
                    )
                    {
                        var batch = occurrences.Where(x => ((IEnumerable<Guid>)ids).Contains(x.Id));

                        // A requeue may move a candidate back to Idle after the read, so the delete checks it again.
                        // SQLite cannot compare the finish time, but its write transaction already spans the read.
                        var expired = batch.Where(x => x.Status == status);
                        var deletedInBatch = await (
                            _IsSqlite(attempt.DbContext) ? expired : expired.Where(x => x.ExecutedAt <= cutoff)
                        )
                            .ExecuteDeleteAsync(ct)
                            .ConfigureAwait(false);
                        var kept =
                            deletedInBatch == ids.Length
                                ? []
                                : await batch.Select(x => x.Id).ToArrayAsync(ct).ConfigureAwait(false);
                        await DeleteOwnerValuesAsync(
                                attempt.DbContext,
                                JobValueOwnerKind.CronJobOccurrence,
                                kept.Length == 0 ? ids : [.. ids.Except(kept)],
                                ct
                            )
                            .ConfigureAwait(false);
                        deleted += deletedInBatch;
                    }

                    await attempt.CommitAsync(ct).ConfigureAwait(false);
                    return deleted;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private sealed class FinishedRow
    {
        public required Guid Id { get; init; }

        public required DateTimeOffset ExecutedAt { get; init; }
    }
}
