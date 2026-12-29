// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Linq.Expressions;
using Headless.Caching;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;

#pragma warning disable MA0133 // EF must keep DateTime.UtcNow in expression trees so providers translate the database clock before the DateTimeOffset assignment.
namespace Headless.Jobs.Infrastructure;

internal sealed partial class JobsEfCorePersistenceProvider<TDbContext, TTimeJob, TCronJob>
    : BasePersistenceProvider<TDbContext, TTimeJob, TCronJob>,
        IJobPersistenceProvider<TTimeJob, TCronJob>,
        IJobImmediateAdmission<TCronJob>,
        ICoordinatedJobWriter<TTimeJob, TCronJob>
    where TDbContext : DbContext
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    private const int _MaxTreeDeleteRetryAttempts = 3;

    private static readonly ResiliencePropertyKey<bool> _TreeDeleteCommitStartedKey = new(
        "headless.jobs.tree-delete.commit-started"
    );

    // Set once an attempt's transaction began, so a timed-out statement is told from a connection that never opened.
    private static readonly ResiliencePropertyKey<bool> _TreeDeleteConnectionOpenedKey = new(
        "headless.jobs.tree-delete.connection-opened"
    );

    private static readonly ResiliencePropertyKey<int> _TreeDeleteRootIdCountKey = new(
        "headless.jobs.tree-delete.root-id-count"
    );

    // The registered options template, cloned per coordinated write so the context attaches to the caller's
    // connection while reusing the cached compiled model / internal service provider — no model recompilation.
    private readonly DbContextOptions<TDbContext> _coordinatedWriteOptions;
    private readonly ResiliencePipeline _treeDeleteRetryPipeline;

    // Test seam for the discovery/delete race. Always null in production and intentionally fires on every attempt.
    internal Func<Task>? OnTreeDeleteBeforeFirstDelete { get; set; }

    // Compiled (DbContextOptions<TDbContext>) constructor delegate — the same constructor EF Core's DbContext pooling
    // requires, so any context usable with the pooled factory works here too. Cached per closed generic so coordinated
    // writes never pay reflection, and a context missing that constructor fails with a clear message instead of the
    // raw MissingMethodException Activator.CreateInstance would surface mid-transaction.
    private static readonly Func<DbContextOptions<TDbContext>, TDbContext> _CreateContext = _BuildContextFactory();

    public JobsEfCorePersistenceProvider(
        IDbContextFactory<TDbContext> dbContextFactory,
        DbContextOptions<TDbContext> coordinatedWriteOptions,
        TimeProvider timeProvider,
        IGuidGenerator guidGenerator,
        IJobsOwnerIdentity ownerIdentity,
        SchedulerOptionsBuilder optionsBuilder,
        ICache? cache,
        IJobsClaimStrategy<TTimeJob, TCronJob> claimStrategy,
        ILogger logger,
        JobsRunFilter? runFilter = null,
        JobsClusterConcurrency? clusterConcurrency = null,
        TimeProvider? autonomousRetryClock = null
    )
        : base(
            dbContextFactory,
            timeProvider,
            guidGenerator,
            ownerIdentity,
            optionsBuilder,
            cache,
            claimStrategy,
            logger,
            runFilter,
            clusterConcurrency,
            autonomousRetryClock
        )
    {
        _coordinatedWriteOptions = coordinatedWriteOptions;
        _treeDeleteRetryPipeline = _BuildTreeDeleteRetryPipeline();
    }

    private static Func<DbContextOptions<TDbContext>, TDbContext> _BuildContextFactory()
    {
        // Registration validates this constructor up front (see CoordinatedWriteContextFactory) so a misconfigured
        // context fails at DI-build with the direct message; this call is the defense-in-depth net for a provider
        // constructed outside that path.
        var constructor = CoordinatedWriteContextFactory.RequireOptionsConstructor<TDbContext>();

        var optionsParameter = Expression.Parameter(typeof(DbContextOptions<TDbContext>), "options");

        return Expression
            .Lambda<Func<DbContextOptions<TDbContext>, TDbContext>>(
                Expression.New(constructor, optionsParameter),
                optionsParameter
            )
            .Compile();
    }

    #region Coordinated_Write_Implementations

    async Task<TimeJobDueTimeSeedResult> ICoordinatedJobWriter<TTimeJob, TCronJob>.WriteTimeJobsAsync(
        TTimeJob[] jobs,
        TimeJobDueTimeSeeder? seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken
    )
    {
        foreach (var job in jobs)
        {
            JobIntentFingerprint.RejectOrdinaryMutation(job);
            _RejectCallerWorkflowMetadata(job);
        }

        await using var dbContext = _CreateCoordinatedContext(relationalResource);

        // The STATEMENT clock, read inside the caller's transaction: that transaction may have opened long before this
        // write, and a run-now job anchored at its start would be stamped earlier than it was written.
        var storeNow = seeder is null
            ? (DateTimeOffset?)null
            : await _ResolveDueTimesAsync(dbContext, jobs, seeder, cancellationToken).ConfigureAwait(false);

        await dbContext.Set<TTimeJob>().AddRangeAsync(jobs, cancellationToken).ConfigureAwait(false);
        await _GuardTimeJobParentReferencesAsync(
                dbContext,
                dbContext.ChangeTracker.Entries<TTimeJob>().Select(entry => entry.Entity.Id),
                cancellationToken
            )
            .ConfigureAwait(false);
        var affected = await dbContext
            .SaveChangesAndStampAsync<TTimeJob, TCronJob>(cancellationToken)
            .ConfigureAwait(false);

        return new TimeJobDueTimeSeedResult { StoreNow = storeNow, AffectedRows = affected };
    }

    async Task<CronSchedulePositionSeedResult> ICoordinatedJobWriter<TTimeJob, TCronJob>.WriteCronJobsAsync(
        TCronJob[] jobs,
        CronSchedulePositionSeeder seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken
    )
    {
        await using var dbContext = _CreateCoordinatedContext(relationalResource);

        // The caller's transaction may have opened long before this call, which is exactly why the anchor is the
        // STATEMENT clock: PostgreSQL's now() would report that transaction's start and position the definition
        // before it existed. The seed is still bounded by commit time — a caller that holds its transaction open for
        // minutes after enqueuing seeds a slightly stale position — but that direction only produces a small backlog
        // for the missed-run policy to resolve, never a silently skipped tick.
        var storeNow = await JobsStoreClock.GetStatementUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);

        var earliestNextDueAt = _ApplySchedulePositionSeed(jobs, seeder, storeNow);

        await dbContext.Set<TCronJob>().AddRangeAsync(jobs, cancellationToken).ConfigureAwait(false);
        var affected = await dbContext
            .SaveChangesAndStampAsync<TTimeJob, TCronJob>(cancellationToken)
            .ConfigureAwait(false);

        return new CronSchedulePositionSeedResult
        {
            StoreNow = storeNow,
            AffectedRows = affected,
            EarliestNextDueAt = earliestNextDueAt,
        };
    }

    // Stamps each definition with the position the seeder derives from the store's anchor and reports the earliest one
    // written, so the caller arms its scheduler restart from persisted state instead of a node-clock projection.
    private static DateTimeOffset? _ApplySchedulePositionSeed(
        TCronJob[] jobs,
        CronSchedulePositionSeeder seeder,
        DateTimeOffset storeNow
    )
    {
        DateTimeOffset? earliestNextDueAt = null;

        foreach (var job in jobs)
        {
            var seed = seeder(job, storeNow);
            job.ReconciledThrough = seed.ReconciledThrough;
            job.NextDueAt = seed.NextDueAt;
            job.EvaluationFingerprint = seed.EvaluationFingerprint;

            if (earliestNextDueAt is null || seed.NextDueAt < earliestNextDueAt.Value)
            {
                earliestNextDueAt = seed.NextDueAt;
            }
        }

        return earliestNextDueAt;
    }

    // The cron-expressions cache is owned by the base provider (it holds the ICache + key); the manager registers
    // this on OnCommit so the coordinated cron path invalidates only after the caller's transaction commits.
    Task ICoordinatedJobWriter<TTimeJob, TCronJob>.InvalidateCronExpressionsCacheAsync()
    {
        return InvalidateCronExpressionsCacheAsync();
    }

    #endregion

    #region Time_Ticker_Implementations

    public Task<TTimeJob?> GetTimeJobByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        // Reading a row with its children takes shared locks on two index paths, which SQL Server can choose as the
        // deadlock victim against a status write. The read has no side effects, so it runs again.
        return ExecuteReadWithDeadlockRetryAsync(
            (dbContext, ct) =>
                dbContext
                    .Set<TTimeJob>()
                    .AsNoTracking()
                    .WhereVisibleTimeJob()
                    .Include(x => x.Children)
                    .FirstOrDefaultAsync(x => x.Id == id, ct),
            cancellationToken
        );
    }

    public Task<JobJoinBranch[]> GetJoinBranchesAsync(Guid joinId, CancellationToken cancellationToken = default)
    {
        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                // The explicit IS NOT NULL repeats the JoinId index's filter, so the engine matches the filtered index
                // for a parameterized lookup instead of reading the whole table.
                var branches = await dbContext
                    .Set<TTimeJob>()
                    .AsNoTracking()
                    .Where(x => x.JoinId != null && x.JoinId == joinId)
                    .OrderBy(x => x.Id)
                    .Select(x => new JobJoinBranch(x.Id, x.Function, x.Status))
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);

                // SQL Server orders uniqueidentifier by its last six bytes rather than .NET Guid order, so sort in
                // memory to match PostgreSQL and the in-memory store.
                Array.Sort(branches, static (left, right) => left.Id.CompareTo(right.Id));
                return branches;
            },
            cancellationToken
        );
    }

    public Task<TTimeJob[]> GetTimeJobsAsync(
        Expression<Func<TTimeJob, bool>>? predicate,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                var baseQuery = dbContext
                    .Set<TTimeJob>()
                    .WhereVisibleTimeJob()
                    .Include(x => x.Children)
                        .ThenInclude(x => x.Children)
                    .AsNoTracking();

                if (predicate != null)
                {
                    baseQuery = baseQuery.Where(predicate);
                }

                return await baseQuery
                    .Where(x => x.ParentId == null)
                    .OrderByDescending(x => x.ScheduledAt)
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<PaginationResult<TTimeJob>> GetTimeJobsPaginatedAsync(
        Expression<Func<TTimeJob, bool>>? predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync(
            (dbContext, ct) =>
            {
                var baseQuery = dbContext
                    .Set<TTimeJob>()
                    .WhereVisibleTimeJob()
                    .Include(x => x.Children)
                        .ThenInclude(x => x.Children)
                    .AsNoTracking();

                if (predicate != null)
                {
                    baseQuery = baseQuery.Where(predicate);
                }

                // A batch enqueue stamps one scheduled time on every root; Id breaks the tie so OFFSET paging never
                // repeats or skips a row between pages.
                baseQuery = baseQuery
                    .Where(x => x.ParentId == null)
                    .OrderByDescending(x => x.ScheduledAt)
                    .ThenByDescending(x => x.Id);

                return baseQuery.ToPaginatedListAsync(pageNumber, pageSize, ct);
            },
            cancellationToken
        );
    }

    public Task<IList<(JobStatus Status, int Count)>> GetTimeJobStatusCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync<IList<(JobStatus Status, int Count)>>(
            async (dbContext, ct) =>
            {
                var timeJobs = dbContext.Set<TTimeJob>().AsNoTracking().WhereVisibleTimeJob();

                var statusRows = await timeJobs
                    .Where(x => x.ParentId == null)
                    .GroupBy(x => x.Status)
                    .Select(group => new
                    {
                        Status = group.Key,
                        Count = group.Count(),
                        LastSeen = group.Max(x => x.ScheduledAt),
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                // Recency ordering mirrors the first-appearance order the dashboard used to get from materializing
                // rows ordered by scheduled time, so merged multi-source counts keep a stable status order.
                return
                [
                    .. statusRows
                        .OrderByDescending(x => x.LastSeen ?? DateTimeOffset.MinValue)
                        .Select(x => (x.Status, x.Count)),
                ];
            },
            cancellationToken
        );
    }

    public Task<IList<(DateTime Date, JobStatus Status, int Count)>> GetTimeJobDailyStatusCountsAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        // Half-open bound is the exact translation of the inclusive .Date window the dashboard used to pass as
        // a predicate, and keeps the range sargable against a scheduled-time index.
        var start = JobsStoreClock.AsInstant(startDate.Date);
        DateTimeOffset? exclusiveEnd =
            endDate.Date < DateTime.MaxValue.Date ? JobsStoreClock.AsInstant(endDate.Date.AddDays(1)) : null;

        return ExecuteReadWithDeadlockRetryAsync<IList<(DateTime Date, JobStatus Status, int Count)>>(
            async (dbContext, ct) =>
            {
                var timeJobs = dbContext.Set<TTimeJob>().AsNoTracking().WhereVisibleTimeJob();

                var scheduledQuery = timeJobs
                    .Where(x => x.ParentId == null)
                    .Where(x => x.ScheduledAt != null && x.ScheduledAt >= start);
                if (exclusiveEnd is { } end)
                {
                    scheduledQuery = scheduledQuery.Where(x => x.ScheduledAt < end);
                }

                var scheduled = scheduledQuery.Select(x => new ScheduledRun
                {
                    ScheduledAt = x.ScheduledAt!.Value,
                    Status = x.Status,
                });

                var aggregateRows = await _WithUtcDay(dbContext, scheduled)
                    .GroupBy(x => new { x.Date, x.Status })
                    .Select(group => new
                    {
                        group.Key.Date,
                        group.Key.Status,
                        Count = group.Count(),
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                return aggregateRows.ConvertAll(x => (_AsUtc(x.Date), x.Status, x.Count));
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Adds the UTC day of each run. The columns hold UTC, so the date of the stored value is that day. On SQLite the
    /// converted column is a <see cref="DateTime"/>, the only type whose date SQLite translates; the other providers
    /// translate the date of the instant and reject the cast.
    /// </summary>
    private static IQueryable<ScheduledRunDay> _WithUtcDay(TDbContext dbContext, IQueryable<ScheduledRun> runs)
    {
        return dbContext.Database.ProviderName is JobsSqlDialects.Sqlite
            ? runs.Select(x => new ScheduledRunDay { Date = ((DateTime)(object)x.ScheduledAt).Date, Status = x.Status })
            : runs.Select(x => new ScheduledRunDay { Date = x.ScheduledAt.Date, Status = x.Status });
    }

    // A date the database computed carries no kind on SQL Server and SQLite.
    private static DateTime _AsUtc(DateTime day) => DateTime.SpecifyKind(day, DateTimeKind.Utc);

    private sealed class ScheduledRun
    {
        public required DateTimeOffset ScheduledAt { get; init; }

        public required JobStatus Status { get; init; }
    }

    private sealed class ScheduledRunDay
    {
        public required DateTime Date { get; init; }

        public required JobStatus Status { get; init; }
    }

    public Task<IList<(string OwnerId, int Count)>> GetTimeJobLockedOwnerCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync<IList<(string OwnerId, int Count)>>(
            async (dbContext, ct) =>
            {
                var timeJobs = dbContext.Set<TTimeJob>().AsNoTracking().WhereVisibleTimeJob();

                var ownerRows = await timeJobs
                    .Where(x => x.ParentId == null && x.Lease.State == RowLeaseState.Active && x.Lease.Holder != null)
                    .GroupBy(x => x.Lease.Holder!)
                    .Select(group => new
                    {
                        group.Key,
                        Count = group.Count(),
                        LastSeen = group.Max(x => x.ScheduledAt),
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                return
                [
                    .. ownerRows
                        .OrderByDescending(x => x.LastSeen ?? DateTimeOffset.MinValue)
                        .Select(x => (OwnerId: x.Key, x.Count)),
                ];
            },
            cancellationToken
        );
    }

    public async Task<int> AddTimeJobsAsync(TTimeJob[] jobs, CancellationToken cancellationToken = default)
    {
        var result = await _AddTimeJobsAsync(jobs, seeder: null, cancellationToken).ConfigureAwait(false);
        return result.AffectedRows;
    }

    public Task<TimeJobDueTimeSeedResult> AddTimeJobsAsync(
        TTimeJob[] jobs,
        TimeJobDueTimeSeeder seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(seeder);
        return _AddTimeJobsAsync(jobs, seeder, cancellationToken);
    }

    private async Task<TimeJobDueTimeSeedResult> _AddTimeJobsAsync(
        TTimeJob[] jobs,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken
    )
    {
        foreach (var job in jobs)
        {
            JobIntentFingerprint.RejectOrdinaryMutation(job);
            _RejectCallerWorkflowMetadata(job);
        }

        var hasParentReferences = jobs.Any(job =>
            job.ParentId is not null || job.Parent is not null || job.Children is { Count: > 0 }
        );

        return await _InsertAsync(
                jobs,
                async (dbContext, ct) =>
                {
                    // The clock is read inside the retried operation so a retry re-anchors the due times at the
                    // attempt that actually writes them, rather than at a failed earlier one.
                    var storeNow = seeder is null
                        ? (DateTimeOffset?)null
                        : await _ResolveDueTimesAsync(dbContext, jobs, seeder, ct).ConfigureAwait(false);

                    await dbContext.Set<TTimeJob>().AddRangeAsync(jobs, ct).ConfigureAwait(false);
                    if (hasParentReferences)
                    {
                        await _GuardTimeJobParentReferencesAsync(
                                dbContext,
                                dbContext.ChangeTracker.Entries<TTimeJob>().Select(entry => entry.Entity.Id),
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    var affected = await dbContext
                        .SaveChangesAndStampAsync<TTimeJob, TCronJob>(ct)
                        .ConfigureAwait(false);

                    return new TimeJobDueTimeSeedResult { StoreNow = storeNow, AffectedRows = affected };
                },
                // The parent guard and the insert must see the same rows.
                needsTransaction: hasParentReferences,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="insert" /> so that no retry follows a commit that may already have stored the rows: a
    /// second insert of the same ids would fail on the primary key and report a failure for work that will run.
    /// </summary>
    /// <remarks>
    /// EF's own retry of a save starts again after a lost commit reply, so a retrying strategy always gets the explicit
    /// transaction. Without one the save runs once and needs no extra round trips to begin and commit. A replay inserts
    /// the caller's own instances again, so it first gives them back the values the caller passed.
    /// <para>
    /// SQLite always gets the transaction too. Outside one, SQLite commits a save of one row when EF finishes reading
    /// its result. Unless the file is in WAL mode, that commit fails at once when another connection reads the file.
    /// <c>Microsoft.Data.Sqlite</c> 11.0 before 11.0.3 can hide the failure, and the caller would get the id of a job
    /// that was never stored. The commit of a transaction waits for the read to end.
    /// </para>
    /// </remarks>
    private async Task<TResult> _InsertAsync<TResult>(
        IEnumerable<object> entities,
        Func<TDbContext, CancellationToken, Task<TResult>> insert,
        bool needsTransaction,
        CancellationToken cancellationToken
    )
    {
        // Open until the last attempt ends, because the intent restores through its entries.
        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        JobsInsertIntent? intent = null;
        if (dbContext.Database.CreateExecutionStrategy().RetriesOnFailure)
        {
            intent = JobsInsertIntent.Capture(dbContext, entities);
        }
        else if (!needsTransaction && dbContext.Database.ProviderName is not JobsSqlDialects.Sqlite)
        {
            // The insert may read the store clock first, so both run on one connection.
            return await JobsHeldConnection
                .RunAsync(dbContext, ct => insert(dbContext, ct), cancellationToken)
                .ConfigureAwait(false);
        }

        var isReplay = false;

        return await JobsStoreTransaction
            .ExecuteAsync(
                DbContextFactory,
                async (attempt, ct) =>
                {
                    if (isReplay)
                    {
                        intent?.Restore();
                    }

                    isReplay = true;
                    var result = await insert(attempt.DbContext, ct).ConfigureAwait(false);
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    return result;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<DateTimeOffset> _ResolveDueTimesAsync(
        TDbContext dbContext,
        IEnumerable<TTimeJob> roots,
        TimeJobDueTimeSeeder seeder,
        CancellationToken cancellationToken
    )
    {
        var storeNow = await _GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);

        TimeJobDueTimeSeeding.Apply(roots, seeder, storeNow);
        return storeNow;
    }

    // The host clock is acceptable for a backend without a registered statement clock: an embedded store (such as
    // SQLite) runs in the host process, so the host clock is the store clock.
    private async Task<DateTimeOffset> _GetStoreUtcNowAsync(DbContext dbContext, CancellationToken cancellationToken)
    {
        return await JobsStoreClock.TryGetStatementUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false)
            ?? TimeProvider.GetUtcNow();
    }

    public async Task<int> UpdateTimeJobsAsync(TTimeJob[] timeJobs, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        dbContext.Set<TTimeJob>().UpdateRange(timeJobs);

        foreach (var candidate in dbContext.ChangeTracker.Entries<TTimeJob>())
        {
            JobIntentFingerprint.RejectOrdinaryMetadata(candidate.Entity);
            if (JobContract.IsWorkflowCompletionFunction(candidate.Entity.Function))
            {
                throw TimeJobEditGuard.WorkflowCompletionRowRefused();
            }

            if (candidate.State == EntityState.Added && candidate.Entity.WorkflowId is not null)
            {
                throw TimeJobEditGuard.WorkflowIdCallerSuppliedRefused();
            }

            if (
                candidate.State == EntityState.Added
                    ? TimeJobEditGuard.HasCallerSuppliedWorkflowMetadataOnCreate(candidate.Entity)
                    : TimeJobEditGuard.HasCallerSuppliedWorkflowMetadata(candidate.Entity)
            )
            {
                throw TimeJobEditGuard.WorkflowMetadataCallerSuppliedRefused();
            }
        }

        // Capture the complete tracked graph after FK fixup, including consumer-mapped properties.
        var intent = dbContext
            .ChangeTracker.Entries<TTimeJob>()
            .Select(entry => (Entry: entry, Values: entry.CurrentValues.Clone()))
            .ToArray();
        var editedIds = timeJobs.Select(job => job.Id).Distinct().ToArray();
        var (affected, persisted) = await _ExecuteKeyedTransactionAsync(
                async (context, ct) =>
                {
                    var candidates = intent.Select(item => ((TTimeJob)item.Values.ToObject()).Clone()).ToArray();
                    for (var i = 0; i < candidates.Length; i++)
                    {
                        // UpdateRange may mark new children Added and generate their keys during the initial fixup.
                        context.Entry(candidates[i]).State = intent[i].Entry.State;
                    }

                    var updatedIds = candidates.Select(candidate => candidate.Id).ToArray();
                    await _GuardTimeJobParentReferencesAsync(context, updatedIds, ct).ConfigureAwait(false);
                    if (
                        await context
                            .Set<TTimeJob>()
                            .AnyAsync(
                                row =>
                                    updatedIds.Contains(row.Id)
                                    && row.Function == JobContract.WorkflowCompletionFunction,
                                ct
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        throw TimeJobEditGuard.WorkflowCompletionRowRefused();
                    }

                    if (
                        await context
                            .Set<TTimeJob>()
                            .AnyAsync(row => updatedIds.Contains(row.Id) && row.WorkflowId != null, ct)
                            .ConfigureAwait(false)
                    )
                    {
                        throw TimeJobEditGuard.WorkflowMemberEditRefused();
                    }

                    if (
                        await context
                            .Set<TTimeJob>()
                            .AnyAsync(row => updatedIds.Contains(row.Id) && row.BusinessKey != null, ct)
                            .ConfigureAwait(false)
                    )
                    {
                        throw new InvalidOperationException(
                            "Ordinary updates, resets, and retries cannot mutate retained keyed jobs. Use generation-fenced keyed control."
                        );
                    }

                    await _RejectFanOutShapeChangesAsync(context, candidates, ct).ConfigureAwait(false);
                    await _ReleaseEditedTimeJobsAsync(context, editedIds, candidates, ct).ConfigureAwait(false);

                    // Detect in-place edits that replace work (Function, ContractVersion, or Request) before saving
                    // so stale checkpoints are cleared in the same transaction.
                    Guid[] workReplacedIds = [];
                    if (JobValuesMapped())
                    {
                        var modifiedCandidates = context
                            .ChangeTracker.Entries<TTimeJob>()
                            .Where(static entry => entry.State == EntityState.Modified)
                            .Select(static entry => entry.Entity)
                            .ToArray();
                        if (modifiedCandidates.Length > 0)
                        {
                            var modifiedIds = modifiedCandidates.Select(static c => c.Id).ToArray();
                            var storedWork = await context
                                .Set<TTimeJob>()
                                .AsNoTracking()
                                .Where(row => ((IEnumerable<Guid>)modifiedIds).Contains(row.Id))
                                .Select(row => new
                                {
                                    row.Id,
                                    row.Function,
                                    row.ContractVersion,
                                    row.Request,
                                })
                                .ToDictionaryAsync(static row => row.Id, ct)
                                .ConfigureAwait(false);

                            workReplacedIds =
                            [
                                .. modifiedCandidates
                                    .Where(candidate =>
                                        storedWork.TryGetValue(candidate.Id, out var stored)
                                        && (
                                            !string.Equals(
                                                stored.Function,
                                                candidate.Function,
                                                StringComparison.Ordinal
                                            )
                                            || !string.Equals(
                                                stored.ContractVersion,
                                                candidate.ContractVersion,
                                                StringComparison.Ordinal
                                            )
                                            || !_RequestsEqual(stored.Request, candidate.Request)
                                        )
                                    )
                                    .Select(static candidate => candidate.Id),
                            ];
                        }
                    }

                    // Ownership, business lineage, and the scheduling trace context are captured at scheduling;
                    // ordinary edits cannot replace them. The run state belongs to the scheduler and the executing
                    // node, and the guard above already wrote the release, so the caller's copy never reaches it.
                    foreach (var entry in context.ChangeTracker.Entries<TTimeJob>())
                    {
                        entry.Property(nameof(BaseJobEntity.TenantId)).IsModified = false;
                        entry.Property(nameof(BaseJobEntity.Culture)).IsModified = false;
                        entry.Property(nameof(BaseJobEntity.UICulture)).IsModified = false;
                        entry.Property(nameof(BaseJobEntity.CorrelationId)).IsModified = false;
                        entry.Property(nameof(BaseJobEntity.CausationId)).IsModified = false;
                        entry.Property(nameof(TimeJobEntity.TraceParent)).IsModified = false;

                        // Fan-out and workflow membership is fixed at enqueue; an edit never writes it from the caller's copy.
                        if (entry.State == EntityState.Modified)
                        {
                            entry.Property(nameof(TimeJobEntity.JoinId)).IsModified = false;
                            entry.Property(nameof(TimeJobEntity.JoinPolicy)).IsModified = false;
                            entry.Property(nameof(TimeJobEntity.WorkflowId)).IsModified = false;
                            entry.Property(nameof(TimeJobEntity.StepName)).IsModified = false;
                            entry.Property(nameof(TimeJobEntity.ResultName)).IsModified = false;
                            entry.Property(nameof(TimeJobEntity.ResultVersion)).IsModified = false;
                            entry.Property(nameof(TimeJobEntity.DecisionPath)).IsModified = false;
                            entry.Property(nameof(TimeJobEntity.DeclaredDecisionPaths)).IsModified = false;
                        }

                        if (entry.State == EntityState.Modified)
                        {
                            foreach (var runtimeProperty in TimeJobEditGuard.RuntimeProperties)
                            {
                                // The lease maps as a complex property, which the scalar-property lookup rejects.
                                // Sync OriginalValue(s) before clearing IsModified, because EF Core reverts CurrentValue
                                // to OriginalValue when IsModified is set to false.
                                if (entry.Metadata.FindComplexProperty(runtimeProperty) is not null)
                                {
                                    foreach (var prop in entry.ComplexProperty(runtimeProperty).Properties)
                                    {
                                        prop.OriginalValue = prop.CurrentValue;
                                        prop.IsModified = false;
                                    }
                                }
                                else
                                {
                                    var prop = entry.Property(runtimeProperty);
                                    prop.OriginalValue = prop.CurrentValue;
                                    prop.IsModified = false;
                                }
                            }
                        }
                    }

                    var savedCount = await context
                        .SaveChangesAndStampAsync<TTimeJob, TCronJob>(ct)
                        .ConfigureAwait(false);

                    if (workReplacedIds.Length > 0)
                    {
                        await DeleteOwnerCheckpointsAsync(context, JobValueOwnerKind.TimeJob, workReplacedIds, ct)
                            .ConfigureAwait(false);
                    }

                    return (savedCount, candidates);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        for (var i = 0; i < intent.Length; i++)
        {
            intent[i].Entry.CurrentValues.SetValues(persisted[i]);
            intent[i].Entry.Entity.Lease = persisted[i].Lease;
        }

        return affected;
    }

    // A stored branch or join keeps its parent and run condition and stays timed: the join's claim finds its group by
    // those columns, and an untimed row would run in-tree with its parent instead of waiting for the group.
    private static async Task _RejectFanOutShapeChangesAsync(
        TDbContext context,
        TTimeJob[] candidates,
        CancellationToken cancellationToken
    )
    {
        var editedIds = candidates.Select(candidate => candidate.Id).ToArray();
        var storedGroupRows = await context
            .Set<TTimeJob>()
            .AsNoTracking()
            .Where(row => editedIds.Contains(row.Id) && (row.JoinId != null || row.JoinPolicy != null))
            .ToDictionaryAsync(row => row.Id, cancellationToken)
            .ConfigureAwait(false);

        foreach (var candidate in candidates)
        {
            if (
                storedGroupRows.TryGetValue(candidate.Id, out var stored)
                && TimeJobEditGuard.ChangesFanOutShape(stored, candidate)
            )
            {
                throw TimeJobEditGuard.FanOutShapeRefused();
            }
        }
    }

    // Lets an edit through only on rows no node has started, and releases any claim on them in the same transaction.
    // Each statement fences its own predicate, so a count short of the rows asked for means a row is running,
    // finished, or owned by other work; throwing rolls the whole edit back. The stamp is the store's statement clock:
    // UpdatedAt is the exact-match token a claim compares, and a transaction-start clock or the node's clock could
    // stamp a value older than one a claim already wrote.
    private async Task _ReleaseEditedTimeJobsAsync(
        TDbContext context,
        Guid[] editedIds,
        TTimeJob[] candidates,
        CancellationToken cancellationToken
    )
    {
        var jobs = context.Set<TTimeJob>();
        var isSqlite = string.Equals(context.Database.ProviderName, JobsSqlDialects.Sqlite, StringComparison.Ordinal);
        var storeNow = isSqlite
            ? await _ReadSqliteUtcNowAsync(context, cancellationToken).ConfigureAwait(false)
            : await _GetStoreUtcNowAsync(context, cancellationToken).ConfigureAwait(false);

        var trackedExistingIds = isSqlite
            ?
            [
                .. candidates
                    .Where(candidate =>
                        editedIds.Contains(candidate.Id) || context.Entry(candidate).State == EntityState.Modified
                    )
                    .Select(static candidate => candidate.Id),
            ]
            : editedIds;

        // Read before the release clears it: a pre-claimed root's loaded children carry this owner, and on SQLite
        // the stored UpdatedAt clamps the edit stamp so it never moves backward behind an earlier claim or seed.
        var beforeEdit = await jobs.AsNoTracking()
            .Where(row => trackedExistingIds.Contains(row.Id))
            .Select(row => new
            {
                row.Id,
                Owner = row.Lease.State == RowLeaseState.Active ? row.Lease.Holder : null,
                row.UpdatedAt,
            })
            .ToDictionaryAsync(static row => row.Id, cancellationToken)
            .ConfigureAwait(false);

        var editableRoots = jobs.Where(row => editedIds.Contains(row.Id))
            .Where(TimeJobEditGuard.EditableRule<TTimeJob>());
        var released = isSqlite
            ? await editableRoots
                .ExecuteUpdateAsync(
                    setter =>
                        setter
                            .SetChangedAt()
                            .SetProperty(row => row.Status, JobStatus.Idle)
                            .SetProperty(
                                row => row.UpdatedAt,
                                row => row.UpdatedAt > storeNow ? row.UpdatedAt : storeNow
                            )
                            // The edit ends any claim's lease in the same statement, so the claimed attempt is refused at
                            // its admission instead of running the edited row.
                            .EndLease(RowLeaseState.Revoked),
                    cancellationToken
                )
                .ConfigureAwait(false)
            : await editableRoots
                .ExecuteUpdateAsync(
                    setter =>
                        setter
                            .SetChangedAt()
                            .SetProperty(row => row.Status, JobStatus.Idle)
                            .SetProperty(row => row.UpdatedAt, storeNow)
                            .EndLease(RowLeaseState.Revoked),
                    cancellationToken
                )
                .ConfigureAwait(false);

        if (released != editedIds.Length)
        {
            throw TimeJobEditGuard.Refused();
        }

        var byId = candidates.ToDictionary(candidate => candidate.Id);
        var descendants = new List<(Guid Id, string? RootOwner)>();
        foreach (var candidate in candidates)
        {
            if (editedIds.Contains(candidate.Id))
            {
                candidate.Status = JobStatus.Idle;
                candidate.Lease = _Revoked(candidate.Lease);
                var storedUpdatedAt = beforeEdit[candidate.Id].UpdatedAt;
                candidate.UpdatedAt = isSqlite && storedUpdatedAt > storeNow ? storedUpdatedAt : storeNow;
            }
            else if (context.Entry(candidate).State == EntityState.Modified)
            {
                descendants.Add((candidate.Id, beforeEdit[_EditedRootOf(candidate, byId, editedIds)].Owner));
            }
        }

        foreach (var group in descendants.GroupBy(descendant => descendant.RootOwner, StringComparer.Ordinal))
        {
            var ids = group.Select(descendant => descendant.Id).ToArray();
            var editableDescendants = jobs.Where(row => ids.Contains(row.Id))
                .Where(_CarriedDescendantEditable(group.Key));
            var cleared = isSqlite
                ? await editableDescendants
                    .ExecuteUpdateAsync(
                        setter =>
                            setter
                                .SetChangedAt()
                                .SetProperty(
                                    row => row.UpdatedAt,
                                    row => row.UpdatedAt > storeNow ? row.UpdatedAt : storeNow
                                )
                                .EndLease(RowLeaseState.Revoked),
                        cancellationToken
                    )
                    .ConfigureAwait(false)
                : await editableDescendants
                    .ExecuteUpdateAsync(
                        setter =>
                            setter
                                .SetChangedAt()
                                .SetProperty(row => row.UpdatedAt, storeNow)
                                .EndLease(RowLeaseState.Revoked),
                        cancellationToken
                    )
                    .ConfigureAwait(false);

            if (cleared != ids.Length)
            {
                throw TimeJobEditGuard.Refused();
            }

            foreach (var id in ids)
            {
                byId[id].Lease = _Revoked(byId[id].Lease);
                var storedUpdatedAt = beforeEdit[id].UpdatedAt;
                byId[id].UpdatedAt = isSqlite && storedUpdatedAt > storeNow ? storedUpdatedAt : storeNow;
            }
        }
    }

    private static async Task<DateTimeOffset> _ReadSqliteUtcNowAsync(
        DbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        const string sql = """SELECT strftime('%Y-%m-%d %H:%M:%f', 'now') AS "Value" """;
        var raw = await SqlCancellation
            .ObserveAsync(
                dbContext.RunStatementAsync(
                    ct => dbContext.Database.SqlQueryRaw<string>(sql).SingleAsync(ct),
                    cancellationToken
                ),
                cancellationToken
            )
            .ConfigureAwait(false);

        return DateTimeOffset.Parse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal
        );
    }

    // The in-memory mirror of EndLease, so the persisted intent matches the row the statement wrote.
    private static RowLeaseSnapshot _Revoked(RowLeaseSnapshot lease)
    {
        return lease.State == RowLeaseState.Active
            ? lease with
            {
                State = RowLeaseState.Revoked,
                TakeoverCount = 0,
            }
            : lease;
    }

    // Binds the guard's root-owner parameter to a captured value, so EF sends it as a query parameter.
    private static Expression<Func<TTimeJob, bool>> _CarriedDescendantEditable(string? rootOwnerBeforeEdit)
    {
        var rule = TimeJobEditGuard.CarriedDescendantEditableRule<TTimeJob>();
        Expression<Func<string?>> rootOwner = () => rootOwnerBeforeEdit;

        return Expression.Lambda<Func<TTimeJob, bool>>(
            ReplacingExpressionVisitor.Replace(rule.Parameters[1], rootOwner.Body, rule.Body),
            rule.Parameters[0]
        );
    }

    private static Guid _EditedRootOf(TTimeJob descendant, Dictionary<Guid, TTimeJob> byId, Guid[] editedIds)
    {
        var current = descendant;
        while (current.ParentId is { } parentId && byId.TryGetValue(parentId, out var parent))
        {
            if (editedIds.Contains(parentId))
            {
                return parentId;
            }

            current = parent;
        }

        // Not reachable from an edited row: the caller attached an existing row it does not own through this edit.
        throw TimeJobEditGuard.Refused();
    }

    private static async Task _GuardTimeJobParentReferencesAsync(
        TDbContext context,
        IEnumerable<Guid> writtenIds,
        CancellationToken cancellationToken
    )
    {
        // Consumer EF code can populate internal FK setters. Fence the stored parent, not just the input metadata.
        var parentIds = context
            .ChangeTracker.Entries<TTimeJob>()
            .Where(entry => entry.Entity.ParentId.HasValue)
            .Select(entry => entry.Entity.ParentId!.Value)
            .Distinct()
            .ToArray();
        await JobsKeyLock
            .AcquireRunsAsync(context, writtenIds.Concat(parentIds), cancellationToken)
            .ConfigureAwait(false);
        if (
            parentIds.Length > 0
            && await context
                .Set<TTimeJob>()
                .AnyAsync(row => parentIds.Contains(row.Id) && row.BusinessKey != null, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            throw new InvalidOperationException(
                "An ordinary job cannot attach to a retained keyed parent. Keyed JobWorkflow scheduling is unsupported."
            );
        }

        if (
            parentIds.Length > 0
            && await context
                .Set<TTimeJob>()
                .AnyAsync(row => parentIds.Contains(row.Id) && row.WorkflowId != null, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            throw TimeJobEditGuard.WorkflowAttachRefused();
        }

        // A fan-out group is written whole at enqueue: nothing hangs under a stored branch or join, and a group row
        // written now must have its fan-out node in the same write, not stored, or no join would wait for it.
        var groupParentIds = context
            .ChangeTracker.Entries<TTimeJob>()
            .Where(entry =>
                entry.State == EntityState.Added
                && entry.Entity.ParentId.HasValue
                && (entry.Entity.JoinId.HasValue || entry.Entity.JoinPolicy.HasValue)
            )
            .Select(entry => entry.Entity.ParentId!.Value)
            .Distinct()
            .ToArray();
        if (
            parentIds.Length > 0
            && await context
                .Set<TTimeJob>()
                .AnyAsync(
                    row =>
                        (parentIds.Contains(row.Id) && (row.JoinId != null || row.JoinPolicy != null))
                        || groupParentIds.Contains(row.Id),
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            throw TimeJobEditGuard.FanOutAttachRefused();
        }
    }

    private static void _RejectCallerWorkflowMetadata(TTimeJob job)
    {
        var pending = new Stack<TTimeJob>();
        var visited = new HashSet<TTimeJob>(ReferenceEqualityComparer.Instance);
        pending.Push(job);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
            {
                continue;
            }

            if (JobContract.IsWorkflowCompletionFunction(current.Function))
            {
                throw TimeJobEditGuard.WorkflowCompletionRowRefused();
            }

            if (current.WorkflowId is not null)
            {
                throw TimeJobEditGuard.WorkflowIdCallerSuppliedRefused();
            }

            if (TimeJobEditGuard.HasCallerSuppliedWorkflowMetadataOnCreate(current))
            {
                throw TimeJobEditGuard.WorkflowMetadataCallerSuppliedRefused();
            }

            foreach (var child in current.Children)
            {
                pending.Push(child);
            }
        }
    }

    public Task<int> RemoveTimeJobsAsync(Guid[] timeJobIds, CancellationToken cancellationToken = default)
    {
        return _RemoveTimeJobsAsync(timeJobIds, rootGuard: null, cancellationToken);
    }

    public async Task<bool> RemoveTimeJobIfUnchangedAsync(
        Guid jobId,
        DateTimeOffset expectedChangedAt,
        CancellationToken cancellationToken = default
    )
    {
        return await _RemoveTimeJobsAsync(
                    [jobId],
                    x => x.Id == jobId && x.ChangedAt == expectedChangedAt && x.Status != JobStatus.InProgress,
                    cancellationToken
                )
                .ConfigureAwait(false) > 0;
    }

    public async Task<bool> RemoveCancelRequestedTimeJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        // A chain member, workflow member, or keyed row fails the guard here, so the keyed retention check below never
        // throws for it, and the guard's row lock and its child check commit with the delete.
        return await _RemoveTimeJobsAsync(
                    [jobId],
                    x =>
                        x.Id == jobId
                        && x.Status == JobStatus.InProgress
                        && x.CancelRequested
                        && x.WorkflowId == null
                        && x.BusinessKey == null
                        && x.ParentId == null
                        && !x.Children.Any(),
                    cancellationToken
                )
                .ConfigureAwait(false) > 0;
    }

    public async Task<bool> RemoveCronJobOccurrenceIfUnchangedAsync(
        Guid occurrenceId,
        DateTimeOffset expectedChangedAt,
        CancellationToken cancellationToken = default
    )
    {
        if (!JobValuesMapped())
        {
            return await ExecuteWriteWithDeadlockRetryAsync(
                        (dbContext, ct) =>
                            dbContext
                                .Set<CronJobOccurrenceEntity<TCronJob>>()
                                .Where(x =>
                                    x.Id == occurrenceId
                                    && x.ChangedAt == expectedChangedAt
                                    && x.Status != JobStatus.InProgress
                                )
                                .ExecuteDeleteAsync(ct),
                        cancellationToken
                    )
                    .ConfigureAwait(false) > 0;
        }

        return await ExecuteTransactionWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, ct) =>
                {
                    var deleted = await attempt
                        .DbContext.Set<CronJobOccurrenceEntity<TCronJob>>()
                        .Where(x =>
                            x.Id == occurrenceId && x.ChangedAt == expectedChangedAt && x.Status != JobStatus.InProgress
                        )
                        .ExecuteDeleteAsync(ct)
                        .ConfigureAwait(false);

                    if (deleted == 0)
                    {
                        return false;
                    }

                    await DeleteOwnerValuesAsync(
                            attempt.DbContext,
                            JobValueOwnerKind.CronJobOccurrence,
                            [occurrenceId],
                            ct
                        )
                        .ConfigureAwait(false);
                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<int> _RemoveTimeJobsAsync(
        Guid[] timeJobIds,
        Expression<Func<TTimeJob, bool>>? rootGuard,
        CancellationToken cancellationToken
    )
    {
        if (timeJobIds.Length == 0)
        {
            return 0;
        }

        var resilienceContext = ResilienceContextPool.Shared.Get(cancellationToken);
        resilienceContext.Properties.Set(_TreeDeleteRootIdCountKey, timeJobIds.Length);

        try
        {
            return await _treeDeleteRetryPipeline
                .ExecuteAsync(
                    static async (context, state) =>
                        await state
                            .Provider._RemoveTimeJobsAttemptAsync(state.Ids, state.Guard, context)
                            .ConfigureAwait(false),
                    resilienceContext,
                    (Provider: this, Ids: timeJobIds, Guard: rootGuard)
                )
                .ConfigureAwait(false);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(resilienceContext);
        }
    }

    // With a root guard, the call deletes one root only while the guard still matches it: an Operation's
    // compare-and-set on the change marker, or a force delete's "still running with cancel requested", checked under
    // the row lock the delete then holds through commit.
    private async ValueTask<int> _RemoveTimeJobsAttemptAsync(
        Guid[] timeJobIds,
        Expression<Func<TTimeJob, bool>>? rootGuard,
        ResilienceContext resilienceContext
    )
    {
        resilienceContext.Properties.Set(_TreeDeleteCommitStartedKey, value: false);
        resilienceContext.Properties.Set(_TreeDeleteConnectionOpenedKey, value: false);
        var cancellationToken = resilienceContext.CancellationToken;

        // The conflict retry above wraps the context's execution strategy: the strategy replays transient faults, and
        // the pipeline replays the foreign-key race the strategy does not classify as transient.
        return await JobsStoreTransaction
            .ExecuteAsync<TDbContext, int>(
                DbContextFactory,
                async (attempt, _) =>
                {
                    resilienceContext.Properties.Set(_TreeDeleteConnectionOpenedKey, value: true);
                    var dbContext = attempt.DbContext;

                    // Inspect requested rows for workflow membership BEFORE running rootGuard so workflow delete locks
                    // the instance row first (preserving the global instance -> rows lock order) and refuses running
                    // workflows or single-member deletes before taking row locks.
                    var requestedWorkflowRows = await dbContext
                        .Set<TTimeJob>()
                        .AsNoTracking()
                        .Where(x => ((IEnumerable<Guid>)timeJobIds).Contains(x.Id))
                        .Select(x => new
                        {
                            x.Id,
                            x.Function,
                            x.ParentId,
                            x.WorkflowId,
                            x.CompensationForStepId,
                        })
                        .ToArrayAsync(cancellationToken)
                        .ConfigureAwait(false);

                    if (requestedWorkflowRows.Length == 0)
                    {
                        return 0;
                    }

                    // Restrict discovery and deletion to the rows visible at this snapshot so a concurrent coordinated
                    // workflow enqueue that commits after this check cannot be deleted without locking its instance.
                    var existingIds = requestedWorkflowRows.Select(static x => x.Id).ToArray();

                    if (
                        Array.Exists(requestedWorkflowRows, static x =>
                            JobContract.IsWorkflowCompletionFunction(x.Function)
                        )
                    )
                    {
                        if (rootGuard is not null)
                        {
                            return 0;
                        }

                        throw TimeJobEditGuard.WorkflowCompletionRowRefused();
                    }

                    if (Array.Exists(requestedWorkflowRows, static x => x.CompensationForStepId is not null))
                    {
                        if (rootGuard is not null)
                        {
                            return 0;
                        }

                        throw TimeJobEditGuard.CompensationJobMutationRefused();
                    }

                    if (
                        Array.Exists(requestedWorkflowRows, static x =>
                            x.WorkflowId is not null && x.ParentId is not null
                        )
                    )
                    {
                        if (rootGuard is not null)
                        {
                            return 0;
                        }

                        throw TimeJobEditGuard.WorkflowMemberDeleteRefused();
                    }

                    var workflowIds = requestedWorkflowRows
                        .Where(static x => x.WorkflowId is not null)
                        .Select(static x => x.WorkflowId!.Value)
                        .Distinct()
                        .Order()
                        .ToArray();

                    if (workflowIds.Length > 0 && _IsWorkflowInstanceMapped(dbContext))
                    {
                        foreach (var workflowId in workflowIds)
                        {
                            var lockedInstance = await _LockWorkflowInstanceAsync(
                                    dbContext,
                                    workflowId,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                            if (lockedInstance is not null && !lockedInstance.Status.IsFinal())
                            {
                                if (rootGuard is not null)
                                {
                                    return 0;
                                }

                                throw TimeJobEditGuard.WorkflowRunningDeleteRefused();
                            }
                        }
                    }

                    // The Parent/Children FK is DeleteBehavior.NoAction (TimeJobConfigurations): neither EF nor the
                    // database cascades, so the subtree must be resolved explicitly. A surviving descendant is never
                    // harmless — a non-timed one is unreachable forever (every claim path requires ScheduledAt !=
                    // null), and a timed one whose ParentId was nulled passes the ParentId == null arm of the
                    // parent-terminal gate and runs unconditionally at its scheduled time. Walked one level at a time
                    // rather than with a recursive CTE so a single query shape serves every relational provider; the
                    // visited set also terminates a corrupted cycle. The foreign key is the atomicity fence: a
                    // conflicting write rolls this scope back and fresh discovery runs.
                    var levels = new List<Guid[]> { existingIds };
                    var visited = new HashSet<Guid>(existingIds);
                    var frontier = existingIds;

                    while (frontier.Length > 0)
                    {
                        var parentIds = frontier;

                        var childIds = await dbContext
                            .Set<TTimeJob>()
                            .AsNoTracking()
                            .Where(x => x.ParentId != null && ((IEnumerable<Guid>)parentIds).Contains(x.ParentId.Value))
                            .Select(x => x.Id)
                            .ToArrayAsync(cancellationToken)
                            .ConfigureAwait(false);

                        frontier = [.. childIds.Where(visited.Add)];

                        if (frontier.Length > 0)
                        {
                            levels.Add(frontier);
                        }
                    }

                    Guid[] workflowCompletionIds = [];
                    if (workflowIds.Length > 0)
                    {
                        var workflowRows = await dbContext
                            .Set<TTimeJob>()
                            .AsNoTracking()
                            .Where(x => x.WorkflowId != null && workflowIds.Contains(x.WorkflowId.Value))
                            .Select(x => new { x.Id, x.Function })
                            .ToArrayAsync(cancellationToken)
                            .ConfigureAwait(false);

                        workflowCompletionIds =
                        [
                            .. workflowRows
                                .Where(static x => JobContract.IsWorkflowCompletionFunction(x.Function))
                                .Select(static x => x.Id),
                        ];

                        var extraIds = workflowRows
                            .Where(static x => !JobContract.IsWorkflowCompletionFunction(x.Function))
                            .Select(static x => x.Id)
                            .Where(visited.Add)
                            .ToArray();
                        if (extraIds.Length > 0)
                        {
                            levels.Add(extraIds);
                        }
                    }

                    if (OnTreeDeleteBeforeFirstDelete is { } beforeFirstDelete)
                    {
                        await beforeFirstDelete().ConfigureAwait(false);
                    }

                    // Deepest level first: with a non-cascading FK a row may only be deleted once its children are
                    // gone. Acquire advisory run locks BEFORE taking any TimeJobs row lock (including rootGuard) so
                    // lock order matches UpdateTimeJobsAsync, ScheduleKeyedTimeJobAsync, and AddTimeJobsAsync.
                    var retainedIds = visited.ToArray();
                    await JobsKeyLock.AcquireRunsAsync(dbContext, retainedIds, cancellationToken).ConfigureAwait(false);

                    if (rootGuard is not null)
                    {
                        // A no-op write takes the root's row lock, so no claim, requeue, or completion can move the
                        // row between this check and the delete.
                        var held = await dbContext
                            .Set<TTimeJob>()
                            .Where(rootGuard)
                            .ExecuteUpdateAsync(
                                setter => setter.SetProperty(x => x.Status, x => x.Status),
                                cancellationToken
                            )
                            .ConfigureAwait(false);

                        if (held == 0)
                        {
                            return 0;
                        }
                    }
                    if (
                        await dbContext
                            .Set<TTimeJob>()
                            .AnyAsync(row => retainedIds.Contains(row.Id) && row.BusinessKey != null, cancellationToken)
                            .ConfigureAwait(false)
                    )
                    {
                        throw new InvalidOperationException(
                            "Keyed jobs and all historical generations are retained indefinitely. No member of this delete batch was removed."
                        );
                    }

                    // A branch or join goes only with its fan-out node, whose subtree is the whole group.
                    var groupParentIds = await dbContext
                        .Set<TTimeJob>()
                        .AsNoTracking()
                        .Where(row => retainedIds.Contains(row.Id) && (row.JoinId != null || row.JoinPolicy != null))
                        .Select(row => row.ParentId)
                        .ToArrayAsync(cancellationToken)
                        .ConfigureAwait(false);
                    if (groupParentIds.Any(parentId => parentId is not { } id || !visited.Contains(id)))
                    {
                        if (rootGuard is not null)
                        {
                            return 0;
                        }

                        throw TimeJobEditGuard.FanOutPartialDeleteRefused();
                    }

                    var deleted = 0;
                    // A deleted row leaves no marker behind, so a surviving parent carries the change: its chain lost
                    // a member. Read before the delete, which removes the rows that name the parent.
                    var survivingParentIds = (
                        await dbContext
                            .Set<TTimeJob>()
                            .AsNoTracking()
                            .Where(x => ((IEnumerable<Guid>)existingIds).Contains(x.Id) && x.ParentId != null)
                            .Select(x => x.ParentId!.Value)
                            .ToArrayAsync(cancellationToken)
                            .ConfigureAwait(false)
                    )
                        .Where(parentId => !visited.Contains(parentId))
                        .Distinct()
                        .ToArray();

                    for (var level = levels.Count - 1; level >= 0; level--)
                    {
                        var ids = levels[level];

                        deleted += await dbContext
                            .Set<TTimeJob>()
                            .Where(x => ((IEnumerable<Guid>)ids).Contains(x.Id))
                            .ExecuteDeleteAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (workflowCompletionIds.Length > 0)
                    {
                        await dbContext
                            .Set<TTimeJob>()
                            .Where(x => ((IEnumerable<Guid>)workflowCompletionIds).Contains(x.Id))
                            .ExecuteDeleteAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }

                    // JobValues has no FK to its polymorphic owners; delete matching rows in the same transaction.
                    var deletedValueOwnerIds =
                        workflowCompletionIds.Length == 0 ? retainedIds : [.. retainedIds, .. workflowCompletionIds];
                    await DeleteOwnerValuesAsync(
                            dbContext,
                            JobValueOwnerKind.TimeJob,
                            deletedValueOwnerIds,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    // Deleting a workflow detaches its signal keys instead of deleting them: payloads are removed above,
                    // open Reserved/Armed keys close, and tombstones stay until TombstoneExpiresAt.
                    if (workflowIds.Length > 0)
                    {
                        await _DetachSignalKeysForDeletedWorkflowsInTxAsync(dbContext, workflowIds, cancellationToken)
                            .ConfigureAwait(false);

                        if (_IsCompensationDescriptorsMapped(dbContext))
                        {
                            await dbContext
                                .Set<JobCompensationDescriptorEntity>()
                                .Where(x => workflowIds.Contains(x.WorkflowId))
                                .ExecuteDeleteAsync(cancellationToken)
                                .ConfigureAwait(false);
                        }

                        if (_IsWorkflowEventsMapped(dbContext))
                        {
                            await dbContext
                                .Set<JobWorkflowEventEntity>()
                                .Where(x => workflowIds.Contains(x.WorkflowId))
                                .ExecuteDeleteAsync(cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }

                    if (workflowIds.Length > 0 && _IsWorkflowInstanceMapped(dbContext))
                    {
                        await dbContext
                            .Set<JobWorkflowInstanceEntity>()
                            .Where(x => workflowIds.Contains(x.Id))
                            .ExecuteDeleteAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (survivingParentIds.Length > 0)
                    {
                        await dbContext
                            .Set<TTimeJob>()
                            .Where(x => ((IEnumerable<Guid>)survivingParentIds).Contains(x.Id))
                            .ExecuteUpdateAsync(setters => setters.SetChangedAt(), cancellationToken)
                            .ConfigureAwait(false);
                    }

                    resilienceContext.Properties.Set(_TreeDeleteCommitStartedKey, value: true);
                    await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                    return deleted;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private ResiliencePipeline _BuildTreeDeleteRetryPipeline()
    {
        var logger = Logger;

        return new ResiliencePipelineBuilder()
            .AddRetry(
                new RetryStrategyOptions
                {
                    ShouldHandle = args => new ValueTask<bool>(
                        args.Outcome.Exception is { } exception
                            && !(
                                args.Context.Properties.GetValue(_TreeDeleteConnectionOpenedKey, defaultValue: false)
                                && CommandTimeoutFaults.IsDriverTimeout(exception)
                            )
                            && JobsTreeDeleteConflicts.IsRetryableTreeDeleteFailure(
                                exception,
                                args.Context.Properties.GetValue(_TreeDeleteCommitStartedKey, defaultValue: false),
                                args.Context.CancellationToken
                            )
                    ),
                    MaxRetryAttempts = _MaxTreeDeleteRetryAttempts,
                    BackoffType = DelayBackoffType.Exponential,
                    Delay = TimeSpan.FromMilliseconds(50),
                    MaxDelay = TimeSpan.FromMilliseconds(500),
                    UseJitter = true,
                    OnRetry = args =>
                    {
                        logger.LogTreeDeleteConflictRetry(
                            args.AttemptNumber + 2,
                            _MaxTreeDeleteRetryAttempts + 1,
                            args.RetryDelay,
                            args.Context.Properties.GetValue(_TreeDeleteRootIdCountKey, 0),
                            args.Outcome.Exception
                        );

                        return default;
                    },
                }
            )
            .Build();
    }

    #endregion

    #region Cron_Ticker_Implementations

    public Task<TCronJob?> GetCronJobByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return ExecuteReadWithDeadlockRetryAsync(
            (dbContext, ct) => dbContext.Set<TCronJob>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct),
            cancellationToken
        );
    }

    public async Task<TCronJob?> PauseCronJobAsync(
        Guid cronJobId,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken = default
    )
    {
        return await ExecuteTransactionWithDeadlockRetryAsync<TCronJob?>(
                async (attempt, markCommitStarted, _) =>
                {
                    var dbContext = attempt.DbContext;

                    var accepted = await dbContext
                        .Set<TCronJob>()
                        .Where(x => x.Id == cronJobId && !x.IsPaused)
                        .ExecuteUpdateAsync(
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.IsPaused, valueExpression: true)
                                    .SetProperty(x => x.ScheduleRevision, x => x.ScheduleRevision + 1)
                                    .SetProperty(x => x.UpdatedAt, auditAt),
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    if (accepted == 0)
                    {
                        return null;
                    }

                    await dbContext
                        .Set<CronJobOccurrenceEntity<TCronJob>>()
                        .Where(x =>
                            x.CronJobId == cronJobId && (x.Status == JobStatus.Idle || x.Status == JobStatus.Queued)
                        )
                        .ExecuteUpdateAsync(
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.Status, JobStatus.Skipped)
                                    .SetProperty(x => x.ExecutedAt, auditAt)
                                    .SetProperty(x => x.UpdatedAt, auditAt)
                                    .SetProperty(x => x.SkippedReason, "Cron definition paused")
                                    // A paused definition must not fire; resume creates its own occurrence. Nothing is
                                    // owed at this instant, so the retired row accounts for it.
                                    .SetProperty(x => x.Disposition, CronOccurrenceDisposition.Accounted)
                                    // A claimed occurrence's attempt must not start the retired row.
                                    .EndLease(RowLeaseState.Revoked),
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    var result = await dbContext
                        .Set<TCronJob>()
                        .AsNoTracking()
                        .SingleAsync(x => x.Id == cronJobId, cancellationToken)
                        .ConfigureAwait(false);
                    markCommitStarted();
                    await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                    await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);

                    return result;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<TCronJob?> ResumeCronJobAsync(
        Guid cronJobId,
        long expectedScheduleRevision,
        Func<DateTimeOffset, CronJobOccurrenceEntity<TCronJob>?> nextOccurrenceFactory,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken = default
    )
    {
        return await ExecuteTransactionWithDeadlockRetryAsync<TCronJob?>(
                async (attempt, markCommitStarted, _) =>
                {
                    var dbContext = attempt.DbContext;

                    // The schedule position moves inside the SAME transition that clears the pause and bumps the
                    // revision, so no window exposes a resumed definition still carrying its pre-pause position — which
                    // would read as a backlog spanning the entire pause and hand recovery an interval that was
                    // deliberately not running.
                    //
                    var accepted = await dbContext
                        .Set<TCronJob>()
                        .Where(x => x.Id == cronJobId && x.IsPaused && x.ScheduleRevision == expectedScheduleRevision)
                        .ExecuteUpdateAsync(
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.IsPaused, valueExpression: false)
                                    .SetProperty(x => x.ScheduleRevision, x => x.ScheduleRevision + 1)
                                    .SetProperty(x => x.ReconciledThrough, _ => DateTime.UtcNow)
                                    .SetProperty(x => x.UpdatedAt, auditAt),
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    if (accepted == 0)
                    {
                        return null;
                    }

                    var scheduleAnchor = await dbContext
                        .Set<TCronJob>()
                        .AsNoTracking()
                        .Where(x => x.Id == cronJobId)
                        .Select(x => x.ReconciledThrough)
                        .SingleAsync(cancellationToken)
                        .ConfigureAwait(false);
                    var nextOccurrence = nextOccurrenceFactory(scheduleAnchor);
                    if (nextOccurrence is null || nextOccurrence.CronJobId != cronJobId)
                    {
                        return null;
                    }

                    var resumeProjection = nextOccurrence.ScheduledAt;
                    var evaluationFingerprint = nextOccurrence.CronJob?.EvaluationFingerprint;
                    await dbContext
                        .Set<TCronJob>()
                        .Where(x => x.Id == cronJobId)
                        .ExecuteUpdateAsync(
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.NextDueAt, resumeProjection)
                                    .SetProperty(x => x.EvaluationFingerprint, evaluationFingerprint)
                                    .SetProperty(x => x.FingerprintFailureCount, 0)
                                    .SetProperty(x => x.FingerprintRetryAfter, _ => null),
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    var contractDefinition = await dbContext
                        .Set<TCronJob>()
                        .AsNoTracking()
                        .SingleAsync(x => x.Id == cronJobId, cancellationToken)
                        .ConfigureAwait(false);
                    if (
                        !await _DefersReplacementToMaterializationAsync(
                                dbContext,
                                cronJobId,
                                contractDefinition.OnOverlap,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        nextOccurrence.SnapshotContract(contractDefinition);
                        nextOccurrence.CronJob = null!;
                        await dbContext
                            .Set<CronJobOccurrenceEntity<TCronJob>>()
                            .AddAsync(nextOccurrence, cancellationToken);
                        await dbContext
                            .SaveChangesAndStampAsync<TTimeJob, TCronJob>(cancellationToken)
                            .ConfigureAwait(false);
                    }

                    var result = await dbContext
                        .Set<TCronJob>()
                        .AsNoTracking()
                        .SingleAsync(x => x.Id == cronJobId, cancellationToken)
                        .ConfigureAwait(false);
                    markCommitStarted();
                    await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                    await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);

                    return result;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a schedule edit or resume must leave its next occurrence to materialization instead of inserting it now.
    /// </summary>
    /// <remarks>
    /// Under <see cref="CronOverlapPolicy.Skip"/>, a replacement inserted next to a still-unfinished occurrence would
    /// later be claimed without any overlap check — the timed-out sweep takes every past-due idle row. Leaving the
    /// instant empty lets materialization create it when due and judge overlap then, by which time the unfinished
    /// occurrence may well have finished. The caller has already locked the definition row and retired its idle and
    /// queued occurrences, so what remains unfinished here is an execution that is really running or awaiting retry.
    /// </remarks>
    private static async Task<bool> _DefersReplacementToMaterializationAsync(
        DbContext dbContext,
        Guid cronJobId,
        CronOverlapPolicy onOverlap,
        CancellationToken cancellationToken
    )
    {
        return CronOverlapRule.ForbidsOverlap(onOverlap)
            && await dbContext
                .Set<CronJobOccurrenceEntity<TCronJob>>()
                .AnyAsync(CronOverlapRule.UnfinishedOccurrenceOf<TCronJob>(cronJobId), cancellationToken)
                .ConfigureAwait(false);
    }

    public async Task<TCronJob[]?> UpdateCronJobsAtomicallyAsync(
        CronJobAtomicUpdate<TCronJob>[] updates,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken = default
    )
    {
        if (updates.Select(x => x.Definition.Id).ToHashSet().Count != updates.Length)
        {
            return null;
        }

        return await ExecuteTransactionWithDeadlockRetryAsync<TCronJob[]?>(
                async (attempt, markCommitStarted, _) =>
                {
                    var dbContext = attempt.DbContext;
                    var definitionIds = updates.Select(x => x.Definition.Id).ToArray();
                    var currentById = await dbContext
                        .Set<TCronJob>()
                        .AsNoTracking()
                        .Where(x => definitionIds.Contains(x.Id))
                        .ToDictionaryAsync(x => x.Id, cancellationToken)
                        .ConfigureAwait(false);
                    // The caller's definitions change only after the commit: a rolled-back attempt must leave nothing on
                    // them, because the next attempt reads them again and the caller keeps them when no edit applied.
                    var applied = new (TCronJob Current, bool RevisionChanged)[updates.Length];

                    foreach (
                        var (update, inputIndex) in updates
                            .Select((update, index) => (update, index))
                            .OrderBy(x => x.update.Definition.Id)
                    )
                    {
                        if (
                            !currentById.TryGetValue(update.Definition.Id, out var current)
                            || current.ScheduleRevision != update.ExpectedScheduleRevision
                        )
                        {
                            return null;
                        }

                        var scheduleChanged =
                            !string.Equals(current.Expression, update.Definition.Expression, StringComparison.Ordinal)
                            || !string.Equals(
                                current.TimeZoneId,
                                update.Definition.TimeZoneId,
                                StringComparison.Ordinal
                            );
                        var recoveryChanged =
                            current.OnMissedRun != update.Definition.OnMissedRun
                            || current.MissedRunGraceSeconds != update.Definition.MissedRunGraceSeconds;
                        var revisionChanged = scheduleChanged || recoveryChanged;

                        if (scheduleChanged && !current.IsPaused && update.NextOccurrenceFactory is null)
                        {
                            return null;
                        }

                        // A schedule-changing edit rebases the position in the same transition that bumps the revision,
                        // so the old expression's projection never survives the edit. A metadata-only edit leaves both
                        // untouched — the schedule did not move, so neither should the position. The provider stamps
                        // its own clock first, then supplies that exact persisted anchor to the occurrence factory
                        // before this transaction commits.
                        var rebasePosition = scheduleChanged && !current.IsPaused;

                        var affected = await dbContext
                            .Set<TCronJob>()
                            .Where(x => x.Id == current.Id && x.ScheduleRevision == update.ExpectedScheduleRevision)
                            .ExecuteUpdateAsync(
                                setter =>
                                    setter
                                        .SetChangedAt()
                                        .SetProperty(x => x.Function, update.Definition.Function)
                                        .SetProperty(x => x.ContractVersion, update.Definition.ContractVersion)
                                        .SetProperty(x => x.Description, update.Definition.Description)
                                        .SetProperty(x => x.Expression, update.Definition.Expression)
                                        .SetProperty(x => x.TimeZoneId, update.Definition.TimeZoneId)
                                        .SetProperty(x => x.Culture, update.Definition.Culture)
                                        .SetProperty(x => x.UICulture, update.Definition.UICulture)
                                        .SetProperty(x => x.Request, update.Definition.Request)
                                        .SetProperty(x => x.Retries, update.Definition.Retries)
                                        .SetProperty(x => x.RetryDelays, update.Definition.RetryDelays)
                                        .SetProperty(x => x.OnNodeDeath, update.Definition.OnNodeDeath)
                                        // The runtime API is the AUTHORITY for these two. The attribute only seeds them
                                        // at creation and is never reapplied, so persisting them here is what makes an
                                        // operator override survive restarts. They change recovery semantics and
                                        // therefore bump the same revision fence used by recovery, without replacing
                                        // the schedule occurrence.
                                        .SetProperty(x => x.OnMissedRun, update.Definition.OnMissedRun)
                                        .SetProperty(
                                            x => x.MissedRunGraceSeconds,
                                            update.Definition.MissedRunGraceSeconds
                                        )
                                        // Same authority rule, but no revision bump: materialization reads the overlap
                                        // policy from the definition row it has just locked, like OnNodeDeath, so no
                                        // stale copy of it travels on a dispatch candidate that a fence would need to
                                        // reject.
                                        .SetProperty(x => x.OnOverlap, update.Definition.OnOverlap)
                                        .SetProperty(
                                            x => x.ScheduleRevision,
                                            revisionChanged ? current.ScheduleRevision + 1 : current.ScheduleRevision
                                        )
                                        .SetProperty(
                                            x => x.EvaluationFingerprint,
                                            x =>
                                                revisionChanged
                                                    ? update.Definition.EvaluationFingerprint ?? x.EvaluationFingerprint
                                                    : x.EvaluationFingerprint
                                        )
                                        .SetProperty(
                                            x => x.FingerprintFailureCount,
                                            x => revisionChanged ? 0 : x.FingerprintFailureCount
                                        )
                                        .SetProperty(
                                            x => x.FingerprintRetryAfter,
                                            x => revisionChanged ? null : x.FingerprintRetryAfter
                                        )
                                        .SetProperty(
                                            x => x.ReconciledThrough,
                                            x => rebasePosition ? DateTime.UtcNow : x.ReconciledThrough
                                        )
                                        .SetProperty(x => x.UpdatedAt, auditAt),
                                cancellationToken
                            )
                            .ConfigureAwait(false);

                        if (affected == 0)
                        {
                            return null;
                        }

                        CronJobOccurrenceEntity<TCronJob>? replacement = null;
                        if (rebasePosition)
                        {
                            var scheduleAnchor = await dbContext
                                .Set<TCronJob>()
                                .AsNoTracking()
                                .Where(x => x.Id == current.Id)
                                .Select(x => x.ReconciledThrough)
                                .SingleAsync(cancellationToken)
                                .ConfigureAwait(false);
                            replacement = update.NextOccurrenceFactory!(scheduleAnchor);
                            if (replacement is null || replacement.CronJobId != current.Id)
                            {
                                return null;
                            }

                            await dbContext
                                .Set<TCronJob>()
                                .Where(x => x.Id == current.Id)
                                .ExecuteUpdateAsync(
                                    setter =>
                                        setter.SetProperty(x => x.NextDueAt, replacement.ScheduledAt).SetChangedAt(),
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                        }

                        if (scheduleChanged)
                        {
                            await dbContext
                                .Set<CronJobOccurrenceEntity<TCronJob>>()
                                .Where(x =>
                                    x.CronJobId == current.Id
                                    && (x.Status == JobStatus.Idle || x.Status == JobStatus.Queued)
                                )
                                .ExecuteUpdateAsync(
                                    setter =>
                                        setter
                                            .SetChangedAt()
                                            .SetProperty(x => x.Status, JobStatus.Skipped)
                                            .SetProperty(x => x.ExecutedAt, auditAt)
                                            .SetProperty(x => x.UpdatedAt, auditAt)
                                            .SetProperty(x => x.SkippedReason, "Cron definition updated")
                                            // KTD1a: the SAME SkippedReason the seeding migration writes, and the
                                            // opposite accounting answer. This path rebases the projection and creates
                                            // the replacement occurrence itself just below (or leaves a paused
                                            // definition idle until resume), so the new schedule already owns what
                                            // comes next. Stamping ReplacementOwed here would double-run every
                                            // expression edit — which is exactly why the rule reads this column and
                                            // never the free-form string the two producers share.
                                            .SetProperty(x => x.Disposition, CronOccurrenceDisposition.Superseded)
                                            .EndLease(RowLeaseState.Revoked),
                                    cancellationToken
                                )
                                .ConfigureAwait(false);

                            if (
                                !current.IsPaused
                                && !await _DefersReplacementToMaterializationAsync(
                                        dbContext,
                                        current.Id,
                                        update.Definition.OnOverlap,
                                        cancellationToken
                                    )
                                    .ConfigureAwait(false)
                            )
                            {
                                replacement!.CronJobId = current.Id;
                                var contractDefinition = await dbContext
                                    .Set<TCronJob>()
                                    .AsNoTracking()
                                    .SingleAsync(x => x.Id == current.Id, cancellationToken)
                                    .ConfigureAwait(false);
                                replacement.SnapshotContract(contractDefinition);
                                replacement.CronJob = null!;
                                await dbContext
                                    .Set<CronJobOccurrenceEntity<TCronJob>>()
                                    .AddAsync(replacement, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                        }

                        applied[inputIndex] = (current, revisionChanged);
                    }

                    await dbContext
                        .SaveChangesAndStampAsync<TTimeJob, TCronJob>(cancellationToken)
                        .ConfigureAwait(false);

                    // Read the committed schedule position back for each result, the same way the pause and resume
                    // paths already re-read their definition. The watermark is stamped by the DATABASE clock inside the
                    // update statement, so the caller's definition instance cannot know it — and JobsManager publishes
                    // whatever this returns, so without this the edit path would broadcast an unset position while the
                    // store holds the rebased one.
                    var committedPositions = await dbContext
                        .Set<TCronJob>()
                        .AsNoTracking()
                        .Where(x => definitionIds.Contains(x.Id))
                        .Select(x => new
                        {
                            x.Id,
                            x.ReconciledThrough,
                            x.NextDueAt,
                        })
                        .ToDictionaryAsync(x => x.Id, cancellationToken)
                        .ConfigureAwait(false);

                    markCommitStarted();
                    await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                    var results = new TCronJob[updates.Length];
                    for (var i = 0; i < updates.Length; i++)
                    {
                        var (current, revisionChanged) = applied[i];
                        var result = updates[i].Definition;
                        result.CorrelationId = current.CorrelationId;
                        result.CausationId = current.CausationId;
                        result.IsPaused = current.IsPaused;
                        result.ScheduleRevision = revisionChanged
                            ? current.ScheduleRevision + 1
                            : current.ScheduleRevision;
                        result.EvaluationFingerprint = revisionChanged
                            ? result.EvaluationFingerprint ?? current.EvaluationFingerprint
                            : current.EvaluationFingerprint;
                        result.FingerprintFailureCount = revisionChanged ? 0 : current.FingerprintFailureCount;
                        result.FingerprintRetryAfter = revisionChanged ? null : current.FingerprintRetryAfter;
                        result.CreatedAt = current.CreatedAt;
                        result.UpdatedAt = auditAt;
                        if (committedPositions.TryGetValue(result.Id, out var position))
                        {
                            result.ReconciledThrough = position.ReconciledThrough;
                            result.NextDueAt = position.NextDueAt;
                        }

                        results[i] = result;
                    }

                    await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);

                    return results;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<TCronJob[]> GetCronJobsAsync(
        Expression<Func<TCronJob, bool>>? predicate,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync(
            (dbContext, ct) =>
            {
                var baseQuery = dbContext.Set<TCronJob>().AsNoTracking();

                if (predicate != null)
                {
                    baseQuery = baseQuery.Where(predicate);
                }

                return baseQuery.OrderByDescending(x => x.CreatedAt).ToArrayAsync(ct);
            },
            cancellationToken
        );
    }

    public Task<PaginationResult<TCronJob>> GetCronJobsPaginatedAsync(
        Expression<Func<TCronJob, bool>>? predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync(
            (dbContext, ct) =>
            {
                var baseQuery = dbContext.Set<TCronJob>().AsNoTracking();

                if (predicate != null)
                {
                    baseQuery = baseQuery.Where(predicate);
                }

                // A seed stamps one creation time on every definition; Id breaks the tie for stable OFFSET paging.
                baseQuery = baseQuery.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id);

                return baseQuery.ToPaginatedListAsync(pageNumber, pageSize, ct);
            },
            cancellationToken
        );
    }

    public async Task<int> InsertCronJobsAsync(TCronJob[] jobs, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(jobs);

        if (jobs.Length == 0)
        {
            return 0;
        }

        var remaining = _DistinctFirstById(jobs, static x => x.Id);
        // Capture caller values once so any rolled-back unique-violation retry starts from the original intent and
        // skipped rows are never left mutated by interceptors from a failed attempt.
        await using var intentContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        var intent = JobsInsertIntent.Capture(intentContext, remaining);
        var result = 0;

        for (var raceAttempt = 0; ; raceAttempt++)
        {
            if (raceAttempt > 0)
            {
                intent.Restore();
            }

            try
            {
                result = await _InsertAsync(
                        remaining,
                        async (dbContext, ct) =>
                        {
                            var existingIds = await _FindExistingIdsAsync<TCronJob>(
                                    dbContext,
                                    [.. remaining.Select(static x => x.Id)],
                                    ct
                                )
                                .ConfigureAwait(false);
                            var toInsert = remaining.Where(x => !existingIds.Contains(x.Id)).ToArray();
                            if (toInsert.Length == 0)
                            {
                                return 0;
                            }

                            await dbContext.Set<TCronJob>().AddRangeAsync(toInsert, ct).ConfigureAwait(false);

                            return await dbContext
                                .SaveChangesAndStampAsync<TTimeJob, TCronJob>(ct)
                                .ConfigureAwait(false);
                        },
                        needsTransaction: false,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                break;
            }
            catch (DbUpdateException ex)
                when (raceAttempt < _MaxSkipConflictRetries && RelationalFaults.IsUniqueViolation(ex))
            {
                var nowExisting = await _FindExistingIdsInFreshContextAsync<TCronJob>(
                        [.. remaining.Select(static x => x.Id)],
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (nowExisting.Count == 0)
                {
                    throw;
                }

                remaining = [.. remaining.Where(x => !nowExisting.Contains(x.Id))];
                if (remaining.Length == 0)
                {
                    intent.Restore();
                    result = 0;
                    break;
                }
            }
        }

        // Direct (non-coordinated) cron enqueue owns its cache invalidation here, post-SaveChanges. The coordinated
        // enqueue path is a pure row write (WriteCronJobsAsync) and invalidates from the manager post-commit instead
        // — see JobsManager._RunCoordinatedCronJob(s)(Batch)SideEffectsAsync. Keep both sites in sync.
        if (result > 0)
        {
            await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
        }

        return result;
    }

    public async Task<CronSchedulePositionSeedResult> InsertCronJobsAsync(
        TCronJob[] jobs,
        CronSchedulePositionSeeder seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(jobs);
        Argument.IsNotNull(seeder);

        if (jobs.Length == 0)
        {
            return CronSchedulePositionSeedResult.Empty;
        }

        var remaining = _DistinctFirstById(jobs, static x => x.Id);
        await using var intentContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        var intent = JobsInsertIntent.Capture(intentContext, remaining);
        CronSchedulePositionSeedResult result;

        for (var raceAttempt = 0; ; raceAttempt++)
        {
            if (raceAttempt > 0)
            {
                intent.Restore();
            }

            try
            {
                // One transaction so the anchor and the rows it positions commit together: a crash between them would
                // leave a definition claiming to be reconciled through an instant no row records. The statement clock
                // read inside it is what makes this safe on PostgreSQL, where an EF-translated DateTime.UtcNow would
                // freeze at the transaction's start instead — the same rule the coordinated path is bound by, kept
                // identical here so the two creation paths cannot drift.
                result = await _InsertAsync(
                        remaining,
                        async (dbContext, ct) =>
                        {
                            var storeNow = await JobsStoreClock
                                .GetStatementUtcNowAsync(dbContext, ct)
                                .ConfigureAwait(false);

                            var existingIds = await _FindExistingIdsAsync<TCronJob>(
                                    dbContext,
                                    [.. remaining.Select(static x => x.Id)],
                                    ct
                                )
                                .ConfigureAwait(false);
                            var toInsert = remaining.Where(x => !existingIds.Contains(x.Id)).ToArray();
                            if (toInsert.Length == 0)
                            {
                                return new CronSchedulePositionSeedResult
                                {
                                    StoreNow = storeNow,
                                    AffectedRows = 0,
                                    EarliestNextDueAt = null,
                                };
                            }

                            var earliestNextDueAt = _ApplySchedulePositionSeed(toInsert, seeder, storeNow);

                            await dbContext.Set<TCronJob>().AddRangeAsync(toInsert, ct).ConfigureAwait(false);
                            var affected = await dbContext
                                .SaveChangesAndStampAsync<TTimeJob, TCronJob>(ct)
                                .ConfigureAwait(false);

                            return new CronSchedulePositionSeedResult
                            {
                                StoreNow = storeNow,
                                AffectedRows = affected,
                                EarliestNextDueAt = earliestNextDueAt,
                            };
                        },
                        needsTransaction: true,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                break;
            }
            catch (DbUpdateException ex)
                when (raceAttempt < _MaxSkipConflictRetries && RelationalFaults.IsUniqueViolation(ex))
            {
                var nowExisting = await _FindExistingIdsInFreshContextAsync<TCronJob>(
                        [.. remaining.Select(static x => x.Id)],
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (nowExisting.Count == 0)
                {
                    throw;
                }

                remaining = [.. remaining.Where(x => !nowExisting.Contains(x.Id))];
                if (remaining.Length == 0)
                {
                    intent.Restore();
                    await using var clockContext = await DbContextFactory
                        .CreateDbContextAsync(cancellationToken)
                        .ConfigureAwait(false);
                    var storeNow = await JobsStoreClock
                        .GetStatementUtcNowAsync(clockContext, cancellationToken)
                        .ConfigureAwait(false);
                    result = new CronSchedulePositionSeedResult
                    {
                        StoreNow = storeNow,
                        AffectedRows = 0,
                        EarliestNextDueAt = null,
                    };
                    break;
                }
            }
        }

        if (result.AffectedRows > 0)
        {
            await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
        }

        return result;
    }

    public async Task<int> UpdateCronJobsAsync(TCronJob[] cronJobs, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(cronJobs);

        if (cronJobs.Length == 0)
        {
            return 0;
        }

        var distinctJobs = _DistinctLastById(cronJobs, static x => x.Id);

        // Open until the last attempt ends, because the intent restores through its entries.
        await using var intentContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        var intent = JobsInsertIntent.Capture(intentContext, distinctJobs);
        var isReplay = false;
        var result = 0;

        for (var raceAttempt = 0; ; raceAttempt++)
        {
            try
            {
                result = await JobsStoreTransaction
                    .ExecuteAsync<TDbContext, int>(
                        DbContextFactory,
                        async (attempt, ct) =>
                        {
                            if (isReplay)
                            {
                                intent.Restore();
                            }

                            isReplay = true;
                            var dbContext = attempt.DbContext;
                            var existingIds = await _FindExistingIdsAsync<TCronJob>(
                                    dbContext,
                                    [.. distinctJobs.Select(static x => x.Id)],
                                    ct
                                )
                                .ConfigureAwait(false);
                            var existingJobs = distinctJobs.Where(x => existingIds.Contains(x.Id)).ToArray();
                            if (existingJobs.Length == 0)
                            {
                                return 0;
                            }

                            dbContext.Set<TCronJob>().UpdateRange(existingJobs);

                            // Dashboard forms omit lineage; preserve the original scheduling cause for future
                            // occurrences. They omit the seed marker too, which belongs to the seed: writing it would
                            // strip a seeded row's ownership, and the next seed would then refuse the row at its own id.
                            foreach (var entry in dbContext.ChangeTracker.Entries<TCronJob>())
                            {
                                entry.Property(nameof(BaseJobEntity.CorrelationId)).IsModified = false;
                                entry.Property(nameof(BaseJobEntity.CausationId)).IsModified = false;
                                entry.Property(nameof(BaseJobEntity.InitIdentifier)).IsModified = false;
                            }

                            var updated = await dbContext
                                .SaveChangesAndStampAsync<TTimeJob, TCronJob>(ct)
                                .ConfigureAwait(false);
                            await attempt.CommitAsync(ct).ConfigureAwait(false);

                            return updated;
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                break;
            }
            catch (DbUpdateConcurrencyException) when (raceAttempt < _MaxSkipConflictRetries)
            {
                // A row was concurrently deleted between the existence check and SaveChanges; retry so the remaining
                // existing definitions still update and the deleted one is skipped.
            }
        }

        if (result > 0)
        {
            await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
        }

        return result;
    }

    public async Task<int> RemoveCronJobsAsync(Guid[] cronJobIds, CancellationToken cancellationToken = default)
    {
        if (cronJobIds.Length == 0)
        {
            return 0;
        }

        int result;
        if (!JobValuesMapped())
        {
            result = await ExecuteWriteWithDeadlockRetryAsync(
                    (dbContext, ct) =>
                        dbContext
                            .Set<TCronJob>()
                            .Where(x => ((IEnumerable<Guid>)cronJobIds).Contains(x.Id))
                            .ExecuteDeleteAsync(ct),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            var orderedIds = cronJobIds.Distinct().Order().ToArray();
            result = await ExecuteTransactionWithDeadlockRetryAsync(
                    async (attempt, markCommitStarted, ct) =>
                    {
                        var dbContext = attempt.DbContext;
                        // Lock parent definitions in key order before reading their occurrences so no occurrence is
                        // inserted after the read and before the cascading delete.
                        foreach (var id in orderedIds)
                        {
                            await dbContext
                                .Set<TCronJob>()
                                .Where(x => x.Id == id)
                                .ExecuteUpdateAsync(
                                    setter => setter.SetProperty(x => x.ScheduleRevision, x => x.ScheduleRevision),
                                    ct
                                )
                                .ConfigureAwait(false);
                        }

                        var occurrenceIds = await dbContext
                            .Set<CronJobOccurrenceEntity<TCronJob>>()
                            .AsNoTracking()
                            .Where(o => ((IEnumerable<Guid>)orderedIds).Contains(o.CronJobId))
                            .Select(o => o.Id)
                            .ToArrayAsync(ct)
                            .ConfigureAwait(false);

                        // Delete the definitions (cascading occurrences) before sweeping JobValues so any concurrent
                        // SaveJobCheckpointAsync holding an occurrence lock finishes first and cannot insert a fresh
                        // checkpoint after the JobValues sweep. This also matches SaveJobCheckpointAsync's lock order.
                        var deleted = await dbContext
                            .Set<TCronJob>()
                            .Where(x => ((IEnumerable<Guid>)orderedIds).Contains(x.Id))
                            .ExecuteDeleteAsync(ct)
                            .ConfigureAwait(false);

                        await DeleteOwnerValuesAsync(dbContext, JobValueOwnerKind.CronJobOccurrence, occurrenceIds, ct)
                            .ConfigureAwait(false);

                        markCommitStarted();
                        await attempt.CommitAsync(ct).ConfigureAwait(false);
                        return deleted;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);

        return result;
    }

    public async Task<int?> RemoveIdleCronJobAsync(Guid cronJobId, CancellationToken cancellationToken = default)
    {
        var removed = await ExecuteTransactionWithDeadlockRetryAsync<int?>(
                async (attempt, markCommitStarted, ct) =>
                {
                    var dbContext = attempt.DbContext;

                    // The same no-op write every occurrence insert takes first, so no occurrence is added to this
                    // definition until the delete commits or rolls back.
                    var held = await dbContext
                        .Set<TCronJob>()
                        .Where(x => x.Id == cronJobId)
                        .ExecuteUpdateAsync(
                            setter => setter.SetProperty(x => x.ScheduleRevision, x => x.ScheduleRevision),
                            ct
                        )
                        .ConfigureAwait(false);

                    if (held == 0)
                    {
                        return null;
                    }

                    // Locking every stored occurrence makes a start that has not committed wait for this delete, and
                    // the check below sees every start that committed first. The locked count is the cascade's reach.
                    var occurrences = dbContext
                        .Set<CronJobOccurrenceEntity<TCronJob>>()
                        .Where(x => x.CronJobId == cronJobId);
                    var stored = await occurrences
                        .ExecuteUpdateAsync(setter => setter.SetProperty(x => x.Status, x => x.Status), ct)
                        .ConfigureAwait(false);

                    if (await occurrences.AnyAsync(x => x.Status == JobStatus.InProgress, ct).ConfigureAwait(false))
                    {
                        return null;
                    }

                    if (stored > 0 && JobValuesMapped())
                    {
                        var occurrenceIds = await occurrences
                            .AsNoTracking()
                            .Select(x => x.Id)
                            .ToArrayAsync(ct)
                            .ConfigureAwait(false);
                        await DeleteOwnerValuesAsync(dbContext, JobValueOwnerKind.CronJobOccurrence, occurrenceIds, ct)
                            .ConfigureAwait(false);
                    }

                    // The occurrence and attempt keys cascade, so the definition's delete removes its whole history.
                    await dbContext
                        .Set<TCronJob>()
                        .Where(x => x.Id == cronJobId)
                        .ExecuteDeleteAsync(ct)
                        .ConfigureAwait(false);
                    markCommitStarted();
                    await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                    return stored;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (removed is not null)
        {
            await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
        }

        return removed;
    }

    #endregion

    #region Cron_TickerOccurrence_Implementations

    public Task<CronJobOccurrenceEntity<TCronJob>[]> GetAllCronJobOccurrencesAsync(
        Expression<Func<CronJobOccurrenceEntity<TCronJob>, bool>>? predicate,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync(
            (dbContext, ct) =>
            {
                var cronJobOccurrenceContext = dbContext.Set<CronJobOccurrenceEntity<TCronJob>>().AsNoTracking();

                var query =
                    predicate == null
                        ? cronJobOccurrenceContext.Include(x => x.CronJob)
                        : cronJobOccurrenceContext.Include(x => x.CronJob).Where(predicate);

                return query.OrderByDescending(x => x.ScheduledAt).ToArrayAsync(ct);
            },
            cancellationToken
        );
    }

    public Task<CronOccurrenceStatusCount[]> GetCronOccurrenceGraphStatusCountsAsync(
        Guid cronJobId,
        DateTime today,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                var occurrences = dbContext.Set<CronJobOccurrenceEntity<TCronJob>>().AsNoTracking();

                var scheduled = occurrences
                    .Where(x => x.CronJobId == cronJobId)
                    .Select(x => new ScheduledRun { ScheduledAt = x.ScheduledAt, Status = x.Status });

                var occurrenceDates = await _WithUtcDay(dbContext, scheduled)
                    .Select(x => x.Date)
                    .Distinct()
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);
                var range = CronOccurrenceGraphRangeSelector.Select(occurrenceDates.Select(_AsUtc), today);
                var start = JobsStoreClock.AsInstant(range.StartDate.Date);
                DateTimeOffset? exclusiveEnd =
                    range.EndDate.Date < DateTime.MaxValue.Date
                        ? JobsStoreClock.AsInstant(range.EndDate.Date.AddDays(1))
                        : null;

                var windowed = scheduled.Where(x => x.ScheduledAt >= start);
                if (exclusiveEnd is { } end)
                {
                    windowed = windowed.Where(x => x.ScheduledAt < end);
                }

                var aggregateRows = await _WithUtcDay(dbContext, windowed)
                    .GroupBy(x => new { x.Date, x.Status })
                    .Select(group => new
                    {
                        group.Key.Date,
                        group.Key.Status,
                        Count = group.Count(),
                    })
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);

                var counts = aggregateRows.Select(x => new CronOccurrenceStatusCount
                {
                    Date = _AsUtc(x.Date),
                    Status = x.Status,
                    Count = x.Count,
                });

                return CronOccurrenceGraphRangeSelector.AddRangeBoundaries(counts, range);
            },
            cancellationToken
        );
    }

    public Task<IList<(JobStatus Status, int Count)>> GetCronOccurrenceStatusCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync<IList<(JobStatus Status, int Count)>>(
            async (dbContext, ct) =>
            {
                var occurrences = dbContext.Set<CronJobOccurrenceEntity<TCronJob>>().AsNoTracking();

                var statusRows = await occurrences
                    .GroupBy(x => x.Status)
                    .Select(group => new
                    {
                        Status = group.Key,
                        Count = group.Count(),
                        LastSeen = group.Max(x => x.ScheduledAt),
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                // Recency ordering mirrors the first-appearance order the dashboard used to get from materializing
                // rows ordered by scheduled time, so merged multi-source counts keep a stable status order.
                return [.. statusRows.OrderByDescending(x => x.LastSeen).Select(x => (x.Status, x.Count))];
            },
            cancellationToken
        );
    }

    public Task<IList<(DateTime Date, JobStatus Status, int Count)>> GetCronOccurrenceDailyStatusCountsAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        return _GetCronOccurrenceDailyStatusCountsAsync(cronJobId: null, startDate, endDate, cancellationToken);
    }

    public Task<IList<(DateTime Date, JobStatus Status, int Count)>> GetCronOccurrenceDailyStatusCountsAsync(
        Guid cronJobId,
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        return _GetCronOccurrenceDailyStatusCountsAsync(cronJobId, startDate, endDate, cancellationToken);
    }

    private Task<IList<(DateTime Date, JobStatus Status, int Count)>> _GetCronOccurrenceDailyStatusCountsAsync(
        Guid? cronJobId,
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken
    )
    {
        // Half-open bound is the exact translation of the inclusive .Date window the dashboard used to pass as
        // a predicate, and keeps the range sargable against a scheduled-time index.
        var start = JobsStoreClock.AsInstant(startDate.Date);
        DateTimeOffset? exclusiveEnd =
            endDate.Date < DateTime.MaxValue.Date ? JobsStoreClock.AsInstant(endDate.Date.AddDays(1)) : null;

        return ExecuteReadWithDeadlockRetryAsync<IList<(DateTime Date, JobStatus Status, int Count)>>(
            async (dbContext, ct) =>
            {
                var occurrences = dbContext.Set<CronJobOccurrenceEntity<TCronJob>>().AsNoTracking();
                if (cronJobId is { } definitionId)
                {
                    occurrences = occurrences.Where(x => x.CronJobId == definitionId);
                }

                var windowed = occurrences.Where(x => x.ScheduledAt >= start);
                if (exclusiveEnd is { } end)
                {
                    windowed = windowed.Where(x => x.ScheduledAt < end);
                }

                var scheduled = windowed.Select(x => new ScheduledRun
                {
                    ScheduledAt = x.ScheduledAt,
                    Status = x.Status,
                });

                var aggregateRows = await _WithUtcDay(dbContext, scheduled)
                    .GroupBy(x => new { x.Date, x.Status })
                    .Select(group => new
                    {
                        group.Key.Date,
                        group.Key.Status,
                        Count = group.Count(),
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                return aggregateRows.ConvertAll(x => (_AsUtc(x.Date), x.Status, x.Count));
            },
            cancellationToken
        );
    }

    public Task<IList<(string OwnerId, int Count)>> GetCronOccurrenceLockedOwnerCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync<IList<(string OwnerId, int Count)>>(
            async (dbContext, ct) =>
            {
                var occurrences = dbContext.Set<CronJobOccurrenceEntity<TCronJob>>().AsNoTracking();

                var ownerRows = await occurrences
                    .Where(x => x.Lease.State == RowLeaseState.Active && x.Lease.Holder != null)
                    .GroupBy(x => x.Lease.Holder!)
                    .Select(group => new
                    {
                        group.Key,
                        Count = group.Count(),
                        LastSeen = group.Max(x => x.ScheduledAt),
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                return [.. ownerRows.OrderByDescending(x => x.LastSeen).Select(x => (OwnerId: x.Key, x.Count))];
            },
            cancellationToken
        );
    }

    public Task<PaginationResult<CronJobOccurrenceEntity<TCronJob>>> GetAllCronJobOccurrencesPaginatedAsync(
        Expression<Func<CronJobOccurrenceEntity<TCronJob>, bool>>? predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync(
            (dbContext, ct) =>
            {
                var baseQuery = dbContext
                    .Set<CronJobOccurrenceEntity<TCronJob>>()
                    .Include(x => x.CronJob)
                    .AsNoTracking();

                if (predicate != null)
                {
                    baseQuery = baseQuery.Where(predicate);
                }

                // Id breaks scheduled-time ties for stable OFFSET paging when the predicate spans definitions.
                baseQuery = baseQuery.OrderByDescending(x => x.ScheduledAt).ThenByDescending(x => x.Id);

                return baseQuery.ToPaginatedListAsync(pageNumber, pageSize, ct);
            },
            cancellationToken
        );
    }

    public Task<int> InsertCronJobOccurrencesAsync(
        CronJobOccurrenceEntity<TCronJob>[] cronJobOccurrences,
        CancellationToken cancellationToken = default
    )
    {
        return _InsertCronJobOccurrencesAsync(cronJobOccurrences, stampRunNow: false, cancellationToken);
    }

    public async Task<DateTimeOffset> InsertRunNowCronJobOccurrenceAsync(
        CronJobOccurrenceEntity<TCronJob> occurrence,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(occurrence);
        await _InsertCronJobOccurrencesAsync([occurrence], stampRunNow: true, cancellationToken).ConfigureAwait(false);
        return occurrence.ScheduledAt;
    }

    private const int _MaxSkipConflictRetries = 3;
    private const int _ExistingIdQueryBatchSize = 1000;

    private static T[] _DistinctFirstById<T>(T[] items, Func<T, Guid> getId)
    {
        var seen = new HashSet<Guid>(items.Length);
        var distinct = new List<T>(items.Length);
        foreach (var item in items)
        {
            if (seen.Add(getId(item)))
            {
                distinct.Add(item);
            }
        }

        return [.. distinct];
    }

    private static T[] _DistinctLastById<T>(T[] items, Func<T, Guid> getId)
    {
        var lastIndexById = new Dictionary<Guid, int>(items.Length);
        for (var i = 0; i < items.Length; i++)
        {
            lastIndexById[getId(items[i])] = i;
        }

        var distinct = new List<T>(lastIndexById.Count);
        for (var i = 0; i < items.Length; i++)
        {
            if (lastIndexById[getId(items[i])] == i)
            {
                distinct.Add(items[i]);
            }
        }

        return [.. distinct];
    }

    private static async Task<HashSet<Guid>> _FindExistingIdsAsync<TEntity>(
        TDbContext dbContext,
        Guid[] ids,
        CancellationToken cancellationToken
    )
        where TEntity : class
    {
        var existing = new HashSet<Guid>();
        if (ids.Length == 0)
        {
            return existing;
        }

        foreach (var chunk in ids.Chunk(_ExistingIdQueryBatchSize))
        {
            var found = await dbContext
                .Set<TEntity>()
                .AsNoTracking()
                .Where(x => ((IEnumerable<Guid>)chunk).Contains(EF.Property<Guid>(x, "Id")))
                .Select(x => EF.Property<Guid>(x, "Id"))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var id in found)
            {
                existing.Add(id);
            }
        }

        return existing;
    }

    private async Task<HashSet<Guid>> _FindExistingIdsInFreshContextAsync<TEntity>(
        Guid[] ids,
        CancellationToken cancellationToken
    )
        where TEntity : class
    {
        await using var context = await DbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await _FindExistingIdsAsync<TEntity>(context, ids, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> _InsertCronJobOccurrencesAsync(
        CronJobOccurrenceEntity<TCronJob>[] cronJobOccurrences,
        bool stampRunNow,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(cronJobOccurrences);

        if (cronJobOccurrences.Length == 0)
        {
            return 0;
        }

        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        var intent = cronJobOccurrences.Select(row => dbContext.Entry(row).CurrentValues.Clone()).ToArray();

        int inserted;
        CronJobOccurrenceEntity<TCronJob>[] persisted;
        bool[] insertedMask;

        for (var raceAttempt = 0; ; raceAttempt++)
        {
            Guid[] attemptedIds = [];
            try
            {
                (inserted, persisted, insertedMask) = await _ExecuteKeyedTransactionAsync(
                        async (context, ct) =>
                        {
                            var candidates = intent
                                .Select(values => (CronJobOccurrenceEntity<TCronJob>)values.ToObject())
                                .ToArray();
                            var definitionIds = candidates.Select(x => x.CronJobId).Distinct().Order().ToArray();
                            foreach (var definitionId in definitionIds)
                            {
                                // Serialize every materialization with definition edits, including payload-only
                                // changes. A set update cannot guarantee the .NET Guid lock order shared with other
                                // definition writers.
                                var affected = await context
                                    .Set<TCronJob>()
                                    .Where(x => x.Id == definitionId)
                                    .ExecuteUpdateAsync(
                                        setters =>
                                            setters.SetProperty(x => x.ScheduleRevision, x => x.ScheduleRevision),
                                        ct
                                    )
                                    .ConfigureAwait(false);
                                if (affected == 0)
                                {
                                    throw new InvalidOperationException(
                                        "A cron occurrence requires an existing definition."
                                    );
                                }
                            }

                            // All definitions stay protected from edits and deletion throughout this single snapshot read.
                            Dictionary<Guid, TCronJob> definitions =
                                definitionIds.Length == 0
                                    ? []
                                    : await context
                                        .Set<TCronJob>()
                                        .AsNoTracking()
                                        .Where(x => definitionIds.Contains(x.Id))
                                        .ToDictionaryAsync(x => x.Id, ct)
                                        .ConfigureAwait(false);

                            var existingIds = await _FindExistingIdsAsync<CronJobOccurrenceEntity<TCronJob>>(
                                    context,
                                    [.. candidates.Select(static x => x.Id).Distinct()],
                                    ct
                                )
                                .ConfigureAwait(false);
                            var seenIds = new HashSet<Guid>(existingIds);
                            var toInsert = new List<CronJobOccurrenceEntity<TCronJob>>(candidates.Length);
                            var mask = new bool[candidates.Length];

                            // Read inside the retried attempt so a retry stamps the instant of the write that lands.
                            DateTimeOffset? storeNow = stampRunNow
                                ? await _GetStoreUtcNowAsync(context, ct).ConfigureAwait(false)
                                : null;

                            for (var i = 0; i < candidates.Length; i++)
                            {
                                var occurrence = candidates[i];
                                if (!seenIds.Add(occurrence.Id))
                                {
                                    occurrence.CronJob = null!;
                                    continue;
                                }

                                occurrence.SnapshotContract(definitions[occurrence.CronJobId]);
                                occurrence.CronJob = null!;
                                if (storeNow is { } runNowAt)
                                {
                                    occurrence.ScheduledAt = runNowAt;
                                }

                                toInsert.Add(occurrence);
                                mask[i] = true;
                            }

                            if (toInsert.Count == 0)
                            {
                                return (0, candidates, mask);
                            }

                            attemptedIds = [.. toInsert.Select(static x => x.Id)];
                            await context
                                .Set<CronJobOccurrenceEntity<TCronJob>>()
                                .AddRangeAsync(toInsert, ct)
                                .ConfigureAwait(false);
                            return (
                                await context.SaveChangesAndStampAsync<TTimeJob, TCronJob>(ct).ConfigureAwait(false),
                                candidates,
                                mask
                            );
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                break;
            }
            catch (DbUpdateException ex)
                when (raceAttempt < _MaxSkipConflictRetries
                    && attemptedIds.Length > 0
                    && RelationalFaults.IsUniqueViolation(ex)
                )
            {
                // Retry only when a concurrent insert claimed one of our primary-key ids; a (CronJobId, ScheduledAt)
                // live-occurrence unique conflict must continue to propagate.
                var nowExisting = await _FindExistingIdsInFreshContextAsync<CronJobOccurrenceEntity<TCronJob>>(
                        attemptedIds,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (nowExisting.Count == 0)
                {
                    throw;
                }
            }
        }

        for (var i = 0; i < cronJobOccurrences.Length; i++)
        {
            if (insertedMask[i])
            {
                dbContext.Entry(cronJobOccurrences[i]).CurrentValues.SetValues(persisted[i]);
            }

            cronJobOccurrences[i].CronJob = null!;
        }

        return inserted;
    }

    public async Task<int> RemoveCronJobOccurrencesAsync(
        Guid[] cronJobOccurrences,
        CancellationToken cancellationToken = default
    )
    {
        if (cronJobOccurrences.Length == 0)
        {
            return 0;
        }

        if (!JobValuesMapped())
        {
            return await ExecuteWriteWithDeadlockRetryAsync(
                    (dbContext, ct) =>
                        dbContext
                            .Set<CronJobOccurrenceEntity<TCronJob>>()
                            .Where(x => ((IEnumerable<Guid>)cronJobOccurrences).Contains(x.Id))
                            .ExecuteDeleteAsync(ct),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return await ExecuteTransactionWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, ct) =>
                {
                    var deleted = await attempt
                        .DbContext.Set<CronJobOccurrenceEntity<TCronJob>>()
                        .Where(x => ((IEnumerable<Guid>)cronJobOccurrences).Contains(x.Id))
                        .ExecuteDeleteAsync(ct)
                        .ConfigureAwait(false);

                    if (deleted > 0)
                    {
                        await DeleteOwnerValuesAsync(
                                attempt.DbContext,
                                JobValueOwnerKind.CronJobOccurrence,
                                cronJobOccurrences,
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);
                    return deleted;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static bool _RequestsEqual(byte[]? left, byte[]? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is null || right is null)
        {
            return (left?.Length ?? 0) == (right?.Length ?? 0);
        }

        return left.AsSpan().SequenceEqual(right);
    }

    Task<TimeJobEntity[]> IJobImmediateAdmission<TCronJob>.QueueImmediateTimeJobsAsync(
        Guid[] ids,
        CancellationToken cancellationToken
    ) => AcquireImmediateTimeJobsAsync(ids, JobStatus.Queued, cancellationToken);

    Task<CronJobOccurrenceEntity<TCronJob>[]> IJobImmediateAdmission<TCronJob>.QueueImmediateCronOccurrencesAsync(
        Guid[] occurrenceIds,
        CancellationToken cancellationToken
    ) => _AcquireImmediateCronOccurrencesAsync(occurrenceIds, JobStatus.Queued, cancellationToken);

    public Task<CronJobOccurrenceEntity<TCronJob>[]> AcquireImmediateCronOccurrencesAsync(
        Guid[]? occurrenceIds,
        CancellationToken cancellationToken = default
    ) => _AcquireImmediateCronOccurrencesAsync(occurrenceIds, JobStatus.InProgress, cancellationToken);

    private async Task<CronJobOccurrenceEntity<TCronJob>[]> _AcquireImmediateCronOccurrencesAsync(
        Guid[]? occurrenceIds,
        JobStatus status,
        CancellationToken cancellationToken
    )
    {
        if (occurrenceIds == null || occurrenceIds.Length == 0 || !OwnerIdentity.TryGetStampOwner(out var owner))
        {
            return [];
        }

        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        // The connection goes back to the pool before the load below, which opens its own context.
        var granted = await JobsHeldConnection
            .RunAsync(
                dbContext,
                ct => _GrantImmediateCronOccurrencesAsync(dbContext, occurrenceIds, status, owner, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (granted.Count == 0)
        {
            return [];
        }

        var grantedIds = granted.Select(x => x.Id).ToArray();

        // Read after the grant, so each occurrence carries the lease its run fences on. The grant is durable, so a load
        // that fails strands these rows under this node's lease; it only reads, so a transient fault runs it again, and
        // the caller's cancellation is ignored, because a caller that gets the rows can hand them back.
        return await JobsClaimRetry
            .RunAsync(
                JobsClaimRetry.LoadImmediateCronOccurrences,
                DbContextFactory,
                async (attempt, ct) =>
                {
                    await using var loadContext = await DbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

                    return await JobsHeldConnection
                        .RunAsync(
                            loadContext,
                            attempt,
                            token =>
                                loadContext
                                    .Set<CronJobOccurrenceEntity<TCronJob>>()
                                    .AsNoTracking()
                                    .Where(x => ((IEnumerable<Guid>)grantedIds).Contains(x.Id))
                                    .Include(x => x.CronJob)
                                    .ToArrayAsync(token),
                            ct
                        )
                        .ConfigureAwait(false);
                },
                TimeProvider,
                Logger,
                CancellationToken.None
            )
            .ConfigureAwait(false);
    }

    private async Task<List<JobsGrantedRow>> _GrantImmediateCronOccurrencesAsync(
        TDbContext dbContext,
        Guid[] occurrenceIds,
        JobStatus status,
        string owner,
        CancellationToken cancellationToken
    )
    {
        var occurrences = dbContext.Set<CronJobOccurrenceEntity<TCronJob>>();

        // The EF predicates pick the candidates; the grant re-checks each one on the row it updates through the
        // version token it was read at, so an occurrence edited or claimed since is left alone.
        var candidates = await dbContext
            .RunStatementAsync(
                ct =>
                    occurrences
                        .AsNoTracking()
                        .Where(x => ((IEnumerable<Guid>)occurrenceIds).Contains(x.Id))
                        .WhereRunnable(RunFilter)
                        .WhereNotClusterLimited(ClusterConcurrency)
                        .WhereCanAcquireUsingDatabaseClock(owner)
                        .Select(x => new { x.Id, x.UpdatedAt })
                        .ToArrayAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (candidates.Length == 0)
        {
            return [];
        }

        // LEASE-DEADLINE WRITE — commits on its own, so the expiry is the statement's database clock. Each candidate
        // binds its id and version token, so the grant runs in chunks that stay under SQL Server's 2100 parameters per
        // request.
        return await GrantImmediateClaimAsync(
                candidates,
                chunk =>
                {
                    var set = JobsRowSet.For<CronJobOccurrenceEntity<TCronJob>>(dbContext);
                    var idColumn = set.Column(nameof(CronJobOccurrenceEntity<>.Id));
                    var updatedColumn = set.Column(nameof(CronJobOccurrenceEntity<>.UpdatedAt));
                    var tokens = string.Join(
                        " OR ",
                        chunk.Select(c =>
                            $"({idColumn} = {set.Parameter(nameof(CronJobOccurrenceEntity<>.Id), c.Id)} AND {updatedColumn} = {set.Parameter(nameof(CronJobOccurrenceEntity<>.UpdatedAt), c.UpdatedAt)})"
                        )
                    );
                    set.Value(nameof(CronJobOccurrenceEntity<>.Status), status)
                        .DatabaseNow(nameof(CronJobOccurrenceEntity<>.UpdatedAt));

                    return JobsLeaseGrant.GrantAsync<CronJobOccurrenceEntity<TCronJob>>(
                        JobsLeaseRows.CronOccurrences<TCronJob>(dbContext),
                        dbContext,
                        set,
                        chunk.Select(c => c.Id).ToArray(),
                        tokens,
                        deadline: null,
                        LeaseDuration,
                        owner,
                        // Mirrors the acquire predicate's owner arm; the new generation fences off the earlier dispatch.
                        reclaimOwn: true,
                        supersededBefore: null,
                        CancellationToken.None
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    #endregion
}

internal static partial class JobsEfCorePersistenceProviderLog
{
    [LoggerMessage(
        EventId = 3002,
        EventName = "TimeJobTreeDeleteConflictRetry",
        Level = LogLevel.Warning,
        Message = "Time-job tree delete hit a conflict; retrying attempt {AttemptNumber}/{MaxAttempts} after {Delay} "
            + "for {RootIdCount} root ids."
    )]
    internal static partial void LogTreeDeleteConflictRetry(
        this ILogger logger,
        int attemptNumber,
        int maxAttempts,
        TimeSpan delay,
        int rootIdCount,
        Exception? exception
    );

    [LoggerMessage(
        EventId = 3003,
        EventName = "WorkflowPurgeRowFailed",
        Level = LogLevel.Warning,
        Message = "Skipping expired workflow {WorkflowId} after a non-transient purge error; later expired workflows "
            + "in the pass will still be processed."
    )]
    internal static partial void LogWorkflowPurgeRowFailed(this ILogger logger, Exception exception, Guid workflowId);

    [LoggerMessage(
        EventId = 3004,
        EventName = "WorkflowPurgeSkippedActiveMember",
        Level = LogLevel.Warning,
        Message = "Skipping expired workflow {WorkflowId} because one of its rows is still non-terminal, holds a live "
            + "lease, or carries a business key."
    )]
    internal static partial void LogWorkflowPurgeSkippedActiveMember(this ILogger logger, Guid workflowId);
}
