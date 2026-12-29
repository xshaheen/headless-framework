// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Headless.Jobs.Infrastructure;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs;

internal sealed class SqlServerJobsClaimStrategy<TDbContext>(
    IDbContextFactory<TDbContext> dbContextFactory,
    TimeProvider timeProvider,
    [FromKeyedServices(SetupSqlServerJobsEntityFramework.GuidGeneratorKey)] IGuidGenerator guidGenerator,
    IJobsOwnerIdentity ownerIdentity,
    SchedulerOptionsBuilder optionsBuilder,
    ILogger<SqlServerJobsClaimStrategy<TDbContext>> logger,
    JobsRunFilter? runFilter = null,
    JobsClusterConcurrency? clusterConcurrency = null,
    JobsMetrics? metrics = null
) : IJobsClaimStrategy
    where TDbContext : DbContext
{
    private readonly JobsMetrics _metrics = metrics ?? JobsMetrics.Default;

    private static readonly string _DueSlackSeconds = JobsDueSlack.Seconds.ToString(CultureInfo.InvariantCulture);

    private static readonly SqlColumnType[] _DirectCandidateTypes = [SqlColumnType.Guid, SqlColumnType.Timestamp];

    // Function names are matched as the column stores them, in the database's default collation.
    private static readonly SqlColumnType _FunctionType = SqlColumnType.Text(0);
    private readonly TimeSpan _leaseDuration = optionsBuilder.LeaseDuration;

    // The maximum number of nodes on a root-to-leaf path the tree claim leases (root = depth 1). A timed
    // descendant is a boundary — not descended into, claimed independently.
    private readonly int _maxChainDepth = optionsBuilder.MaxChainDepth;

    // Gates every root claim, including the direct claim whose candidates a filtered peek already chose, so a claim
    // never depends on its caller having filtered.
    private readonly JobsRunFilter _runFilter = runFilter ?? JobsRunFilter.All;

    // Caps every root claim and occurrence lease of a cluster-limited function at its free slots.
    private readonly JobsClusterConcurrency _clusterConcurrency = clusterConcurrency ?? JobsClusterConcurrency.None;

    public async IAsyncEnumerable<TimeJobEntity> ClaimTimeJobsAsync(
        TimeJobEntity[] timeJobs,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        if (!ownerIdentity.TryGetStampOwner(out var owner) || timeJobs.Length == 0)
        {
            yield break;
        }

        var claim = await _ExecuteWithRetryAsync(
                JobsClaimRetry.ClaimTimeJobs,
                async (attempt, ct) =>
                {
                    await using var claimTransaction = await JobsClaimTransaction<TDbContext>.CreateAsync(
                        dbContextFactory,
                        attempt,
                        ct
                    );
                    var dbContext = claimTransaction.DbContext;
                    var mapping = TimeJobRelationalMapping.Create<TDbContext>(dbContext);
                    var wfMapping = WorkflowInstanceRelationalMapping.TryCreate(dbContext);
                    var batch = timeJobs.Take(JobsClaimStrategyDefaults.MaxCandidatePageSize).ToArray();
                    // Order candidates to match SQL Server's ORDER BY (ScheduledAt, Id) so chunked PK-pinned claims
                    // preserve due-time priority while locking at most the remaining batch size per round trip.
                    Array.Sort(batch, static (a, b) =>
                    {
                        var timeOrder = Nullable.Compare(a.ScheduledAt, b.ScheduledAt);
                        return timeOrder != 0 ? timeOrder : new SqlGuid(a.Id).CompareTo(new SqlGuid(b.Id));
                    });
                    var attemptClaim = await _ClaimTreesAsync(
                            dbContext,
                            claimTransaction.Transaction,
                            mapping,
                            _DirectCandidateFilter(mapping, wfMapping)
                                + _TimeJobRunnableClause(_runFilter, mapping.Function),
                            // Unscheduled roots first, as the CAS path visits them; SQL Server sorts NULL first.
                            [mapping.ScheduledAt, mapping.Id],
                            owner,
                            batch.Select(x => x.Function),
                            directCandidates: batch,
                            () => _RunnableParameters(_runFilter),
                            ct
                        )
                        .ConfigureAwait(false);
                    await claimTransaction.CommitAsync(ct).ConfigureAwait(false);

                    return attemptClaim;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        // Counted once the claim committed, so a transient retry of the claim is not a conflict. Only the candidate page
        // the claim was asked for counts; candidates past it were never attempted.
        if (_metrics.ClaimConflictsEnabled)
        {
            _metrics.ClaimConflicts(
                JobsMetrics.ClaimStrategySqlServer,
                JobsClaimConflicts.CountLost(
                    timeJobs.Take(JobsClaimStrategyDefaults.MaxCandidatePageSize),
                    claim.Roots,
                    _runFilter,
                    _clusterConcurrency
                )
            );
        }

        // The peek-hydrated tree may include non-idle nodes (and their tails) the claim did not lease; prune to
        // the claimed set (root + leased non-timed descendants) so nothing runs unclaimed — parity with the CAS path.
        var claimedIds = claim.Generations.Keys.ToHashSet();
        foreach (var timeJob in timeJobs)
        {
            if (!claim.Roots.TryGetValue(timeJob.Id, out var root))
            {
                continue;
            }

            timeJob.UpdatedAt = root.UpdatedAt;
            timeJob.Status = JobStatus.Queued;
            TimeJobSubtreeOperations.PruneToClaimedSet(timeJob, claimedIds);
            JobsLeaseGrant.StampClaimedTree(timeJob, claim.Generations, root.ExpiresAt, owner);
            yield return timeJob;
        }
    }

    public async IAsyncEnumerable<TimeJobEntity> ClaimTimedOutTimeJobsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        if (!ownerIdentity.TryGetStampOwner(out var owner))
        {
            yield break;
        }

        TimeJobEntity[] claimed;
        var claim = await _ExecuteWithRetryAsync(
                JobsClaimRetry.ClaimTimedOutTimeJobs,
                async (attempt, ct) =>
                {
                    await using var claimTransaction = await JobsClaimTransaction<TDbContext>.CreateAsync(
                        dbContextFactory,
                        attempt,
                        ct
                    );
                    var dbContext = claimTransaction.DbContext;
                    var mapping = TimeJobRelationalMapping.Create<TDbContext>(dbContext);
                    var wfMapping = WorkflowInstanceRelationalMapping.TryCreate(dbContext);
                    // The fallback selects timed rows directly, so the parent gate is mirrored in its WHERE
                    // clause — a timed descendant is a candidate only once its parent reached its matching terminal
                    // state. Top-level Status IN ('Idle', 'Queued') lets SQL Server prove implication for the filtered
                    // claimable index and honor FORCESEEK even on small tables, so the sweep seeks strictly past
                    // ScheduledAt IS NULL descendants instead of scanning PK_TimeJobs and locking them.
                    var filter = $"""
                        {mapping.Status} IN ('{nameof(JobStatus.Idle)}', '{nameof(JobStatus.Queued)}')
                          AND {mapping.ScheduledAt} IS NOT NULL
                          AND {mapping.ScheduledAt} <= DATEADD(second, -1, {SqlDialectTokens.Now})
                          AND {AcquirePredicateSql.Fallback(mapping.Status, mapping.Lease, reclaimOwn: true)}
                          AND {AcquirePredicateSql.NotIncompatibleBackedOff(mapping.IncompatibleBackoffUntil)}
                          AND {AcquirePredicateSql.NotWorkflowOrGroupCancelRequested(
                            mapping.WorkflowId,
                            mapping.JoinId,
                            mapping.JoinPolicy,
                            mapping.CancelRequested,
                            "Microsoft.EntityFrameworkCore.SqlServer"
                        )}
                          {WorkflowDeadlineGateSql.Build(mapping, wfMapping, "Microsoft.EntityFrameworkCore.SqlServer")}
                          {TimedChildGateSql.Build(mapping, JobsSqlDialects.SqlServerSeekHint(mapping.IdIndex))}
                          {JoinGroupGateSql.Build(mapping, _JoinBranchHint(mapping))}
                          {WorkflowCompletionGateSql.Build(mapping, _WorkflowMemberHint(mapping))}
                          {_TimeJobRunnableClause(_runFilter, mapping.Function)}
                        """;
                    var attemptClaim = await _ClaimTreesAsync(
                            dbContext,
                            claimTransaction.Transaction,
                            mapping,
                            filter,
                            [mapping.ScheduledAt, mapping.Id],
                            owner,
                            candidateFunctions: null,
                            directCandidates: null,
                            () =>
                                [
                                    new SqlParameter("idle", nameof(JobStatus.Idle)),
                                    new SqlParameter("queued", nameof(JobStatus.Queued)),
                                    .. _RunnableParameters(_runFilter),
                                ],
                            ct
                        )
                        .ConfigureAwait(false);
                    await claimTransaction.CommitAsync(ct).ConfigureAwait(false);

                    return attemptClaim;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (claim.Roots.Count == 0)
        {
            claimed = [];
        }
        else
        {
            var rootIds = claim.Roots.Keys.ToArray();
            // The claim is durable from here on, so a reload that fails strands its rows under this node's lease until
            // the lease lapses. The reload only reads, so a transient fault runs it again.
            var roots = await _ExecuteWithRetryAsync(
                    JobsClaimRetry.ClaimTimedOutTimeJobs,
                    async (attempt, ct) =>
                    {
                        await using var dbContext = await dbContextFactory
                            .CreateDbContextAsync(ct)
                            .ConfigureAwait(false);

                        return await JobsHeldConnection
                            .RunAsync(
                                dbContext,
                                attempt,
                                async token =>
                                {
                                    // Reload the claimed roots flat and rebuild their non-timed subtree to MaxChainDepth in
                                    // memory (a recursive .Select is not EF-translatable), then prune to the claim's leased set
                                    // so deep leased nodes are returned and non-idle tails are dropped.
                                    var loaded = await dbContext
                                        .Set<TimeJobEntity>()
                                        .AsNoTracking()
                                        .Where(x => rootIds.Contains(x.Id) && x.Lease.Holder == owner)
                                        .Select(MappingExtensions.ForFlatTimeJob())
                                        .ToArrayAsync(token)
                                        .ConfigureAwait(false);

                                    await MappingExtensions
                                        .AttachNonTimedDescendantsAsync(
                                            dbContext.Set<TimeJobEntity>().AsNoTracking(),
                                            loaded,
                                            _maxChainDepth,
                                            token
                                        )
                                        .ConfigureAwait(false);

                                    return loaded;
                                },
                                ct
                            )
                            .ConfigureAwait(false);
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            var claimedIds = claim.Generations.Keys.ToHashSet();
            foreach (var root in roots)
            {
                TimeJobSubtreeOperations.PruneToClaimedSet(root, claimedIds);
                JobsLeaseGrant.StampClaimedTree(root, claim.Generations, claim.Roots[root.Id].ExpiresAt, owner);
            }

            claimed = roots;
        }

        foreach (var timeJob in claimed)
        {
            timeJob.Status = JobStatus.Queued;
            yield return timeJob;
        }
    }

    public async IAsyncEnumerable<CronJobOccurrenceEntity> ClaimCronJobOccurrencesAsync(
        (DateTimeOffset Key, JobManagerDispatchContext[] Items) cronJobOccurrences,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        if (!ownerIdentity.TryGetStampOwner(out var owner) || cronJobOccurrences.Items.Length == 0)
        {
            yield break;
        }

        var (claimed, lostCount) = await _ExecuteWithRetryAsync(
                JobsClaimRetry.ClaimCronJobOccurrences,
                async (attempt, ct) =>
                {
                    CronJobOccurrenceEntity[] attemptClaimed = [];
                    var lost = 0;
                    await using var claimTransaction = await JobsClaimTransaction<TDbContext>.CreateAsync(
                        dbContextFactory,
                        attempt,
                        ct
                    );
                    var dbContext = claimTransaction.DbContext;
                    var transaction = claimTransaction.Transaction;
                    var mapping = CronOccurrenceRelationalMapping.Create<TDbContext>(dbContext);
                    var definitionMapping = CronDefinitionRelationalMapping.Create<TDbContext>(dbContext);
                    // Cluster locks are taken before the definition locks, as every claim takes them before any row
                    // lock, so two claims never wait on each other in a cycle.
                    var freeSlots = await JobsClusterClaim
                        .ReserveAsync(dbContext, _clusterConcurrency, _LimitedFunctions(cronJobOccurrences.Items), ct)
                        .ConfigureAwait(false);
                    var activeItems = new HashSet<JobManagerDispatchContext>();
                    // All batches take definition locks in the same order, even when dispatch order differs.
                    foreach (var item in cronJobOccurrences.Items.OrderBy(x => x.Id))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (
                            !await _LockActiveCronDefinitionAsync(transaction, definitionMapping, item, _runFilter, ct)
                                .ConfigureAwait(false)
                        )
                        {
                            continue;
                        }

                        activeItems.Add(item);
                    }

                    // Read snapshots only after locking definitions so edits cannot race the batch read and insert.
                    var definitionIds = activeItems
                        .Where(x => x.NextCronOccurrence is null)
                        .Select(x => x.Id)
                        .ToArray();
                    var definitions =
                        definitionIds.Length == 0
                            ? []
                            : await dbContext
                                .Set<CronJobEntity>()
                                .AsNoTracking()
                                .Where(x => definitionIds.Contains(x.Id))
                                .ToDictionaryAsync(x => x.Id, ct)
                                .ConfigureAwait(false);
                    var claimedIds = new List<Guid>();
                    foreach (var item in cronJobOccurrences.Items.Where(activeItems.Contains))
                    {
                        // A limited function with no free slot still materializes its occurrence, unleased, so the
                        // fallback sweep runs it once a slot frees; an existing occurrence is left for that sweep.
                        var limited = freeSlots.TryGetValue(item.FunctionName, out var slots);
                        var lease = !limited || slots > 0;
                        var occurrenceId =
                            item.NextCronOccurrence is null
                                ? await _InsertCronOccurrenceAsync(
                                        dbContext,
                                        transaction,
                                        mapping,
                                        item,
                                        definitions[item.Id],
                                        cronJobOccurrences.Key,
                                        lease,
                                        ct
                                    )
                                    .ConfigureAwait(false)
                            : lease
                                ? await _ClaimExistingCronOccurrenceAsync(
                                        dbContext,
                                        transaction,
                                        mapping,
                                        item,
                                        cronJobOccurrences.Key,
                                        owner,
                                        ct
                                    )
                                    .ConfigureAwait(false)
                            : null;

                        // A lease this claim meant to take and could not: another node holds the occurrence or wrote the
                        // instant first.
                        if (lease && occurrenceId is null)
                        {
                            lost++;
                        }

                        if (lease && occurrenceId is { } id)
                        {
                            claimedIds.Add(id);
                            if (limited)
                            {
                                freeSlots[item.FunctionName] = slots - 1;
                            }
                        }
                    }

                    if (claimedIds.Count > 0)
                    {
                        await _GrantCronOccurrenceLeasesAsync(
                                dbContext,
                                transaction,
                                mapping,
                                [.. claimedIds],
                                owner,
                                _leaseDuration,
                                ct
                            )
                            .ConfigureAwait(false);

                        // Hydrate once after the final write, preserving stored contracts, retry state and clock precision.
                        var occurrences = await dbContext
                            .Set<CronJobOccurrenceEntity>()
                            .AsNoTracking()
                            .Where(x => claimedIds.Contains(x.Id) && x.Lease.Holder == owner)
                            .Include(x => x.CronJob)
                            .ToDictionaryAsync(x => x.Id, ct)
                            .ConfigureAwait(false);
                        attemptClaimed = [.. claimedIds.Select(id => occurrences[id])];
                    }

                    await claimTransaction.CommitAsync(ct).ConfigureAwait(false);
                    return (attemptClaimed, lost);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        _metrics.ClaimConflicts(JobsMetrics.ClaimStrategySqlServer, lostCount);

        foreach (var occurrence in claimed)
        {
            yield return occurrence;
        }
    }

    private static async Task<bool> _LockActiveCronDefinitionAsync(
        IDbContextTransaction transaction,
        CronDefinitionRelationalMapping mapping,
        JobManagerDispatchContext item,
        JobsRunFilter runFilter,
        CancellationToken cancellationToken
    )
    {
        var connection = (SqlConnection)transaction.GetDbTransaction().Connection!;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        await using var command = new SqlCommand(
            $"""
            SELECT 1
            FROM {mapping.Table} WITH (UPDLOCK, ROWLOCK)
            WHERE {mapping.Id} = @id
              AND {mapping.IsPaused} = 0
              AND {mapping.ScheduleRevision} = @scheduleRevision
              {_RunnableClause(runFilter, mapping.Function)}
            """,
            connection,
            (SqlTransaction)transaction.GetDbTransaction()
        );
#pragma warning restore CA2100
        command.Parameters.Add(new SqlParameter("id", SqlDbType.UniqueIdentifier) { Value = item.Id });
        command.Parameters.Add(
            new SqlParameter("scheduleRevision", SqlDbType.BigInt) { Value = item.ScheduleRevision }
        );
        command.Parameters.AddRange(_RunnableParameters(runFilter));

        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    public async IAsyncEnumerable<CronJobOccurrenceEntity> ClaimTimedOutCronJobOccurrencesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        if (!ownerIdentity.TryGetStampOwner(out var owner))
        {
            yield break;
        }

        CronJobOccurrenceEntity[] claimed;
        var wonIds = await _ExecuteWithRetryAsync(
                JobsClaimRetry.ClaimTimedOutCronJobOccurrences,
                async (attempt, ct) =>
                {
                    await using var claimTransaction = await JobsClaimTransaction<TDbContext>.CreateAsync(
                        dbContextFactory,
                        attempt,
                        ct
                    );
                    var dbContext = claimTransaction.DbContext;
                    var transaction = claimTransaction.Transaction;
                    var mapping = CronOccurrenceRelationalMapping.Create<TDbContext>(dbContext);
                    var definitionMapping = CronDefinitionRelationalMapping.Create<TDbContext>(dbContext);
                    var parts = await JobsClusterClaim
                        .PlanAsync(
                            dbContext,
                            SqlServerDialect.Instance,
                            _clusterConcurrency,
                            _runFilter,
                            mapping.Function,
                            candidateFunctions: null,
                            JobsClaimStrategyDefaults.MaxClaimBatchSize,
                            ct
                        )
                        .ConfigureAwait(false);
                    var attemptWonIds = new List<Guid>();
                    foreach (var part in parts)
                    {
                        attemptWonIds.AddRange(
                            await _ClaimFallbackCronOccurrencesAsync(
                                    dbContext,
                                    transaction,
                                    mapping,
                                    definitionMapping,
                                    _runFilter,
                                    owner,
                                    _leaseDuration,
                                    part,
                                    ct
                                )
                                .ConfigureAwait(false)
                        );
                    }

                    await claimTransaction.CommitAsync(ct).ConfigureAwait(false);
                    return attemptWonIds.ToArray();
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (wonIds.Length == 0)
        {
            claimed = [];
        }
        else
        {
            // The claim is durable from here on, so a reload that fails strands its rows under this node's lease until
            // the lease lapses. The reload only reads, so a transient fault runs it again.
            claimed = await _ExecuteWithRetryAsync(
                    JobsClaimRetry.ClaimTimedOutCronJobOccurrences,
                    async (attempt, ct) =>
                    {
                        await using var dbContext = await dbContextFactory
                            .CreateDbContextAsync(ct)
                            .ConfigureAwait(false);

                        return await JobsHeldConnection
                            .RunAsync(
                                dbContext,
                                attempt,
                                token =>
                                    dbContext
                                        .Set<CronJobOccurrenceEntity>()
                                        .AsNoTracking()
                                        .Where(x => wonIds.Contains(x.Id) && x.Lease.Holder == owner)
                                        .Include(x => x.CronJob)
                                        .Select(MappingExtensions.ForQueueCronJobOccurrence())
                                        .ToArrayAsync(token),
                                ct
                            )
                            .ConfigureAwait(false);
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        foreach (var occurrence in claimed)
        {
            yield return occurrence;
        }
    }

    // The change marker a claim stamps: the statement clock, or one datetimeoffset tick past the row's previous marker when
    // the clock has not moved past it. A CASE rather than GREATEST, which needs SQL Server 2022.
    private static string _NextChangedAt(string column, string now = SqlDialectTokens.Now) =>
        $"CASE WHEN DATEADD(nanosecond, 100, {column}) > {now} "
        + $"THEN DATEADD(nanosecond, 100, {column}) ELSE {now} END";

    // Grants every occurrence the wave claimed in one statement, after the inserts and token claims, so each row takes
    // its own generation and the database clock stamps its expiry. The wave holds every row's lock until commit, so
    // the fence matches each one; the hydrate reads only the rows this owner holds, so a row it did not match is
    // simply not returned.
    private static async Task _GrantCronOccurrenceLeasesAsync(
        TDbContext dbContext,
        IDbContextTransaction transaction,
        CronOccurrenceRelationalMapping mapping,
        Guid[] occurrenceIds,
        string owner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    )
    {
        var dialect = SqlServerDialect.Instance;
        var scope = JobsLeaseGrant.Scope(JobsLeaseRows.CronOccurrences(dbContext));
        await using var command = _CreateCommand(dbContext, transaction);
#pragma warning disable CA2100 // SQL structure contains only provider-delimited EF metadata identifiers and fixed clauses;
        command.CommandText = dialect.Render(
            new SqlClockedStatement(
                $"""
                UPDATE {mapping.Table}
                SET {scope.Assignments()},
                    {mapping.UpdatedAt} = {SqlDialectTokens.Now}
                WHERE {dialect.InList(mapping.Id, "occurrenceIds", SqlColumnType.Guid)}
                  AND {AcquirePredicateSql.Build(mapping.Status, mapping.Lease)};
                """
            )
        );
#pragma warning restore CA2100
        scope.Bind(command, leaseDuration, owner);
        dialect.AddListParameter(command, "occurrenceIds", SqlColumnType.Guid, occurrenceIds);
        command.Parameters.Add(new SqlParameter("idle", nameof(JobStatus.Idle)));
        command.Parameters.Add(new SqlParameter("queued", nameof(JobStatus.Queued)));
        command.Parameters.Add(new SqlParameter("owner", owner));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<Guid?> _InsertCronOccurrenceAsync(
        TDbContext dbContext,
        IDbContextTransaction transaction,
        CronOccurrenceRelationalMapping mapping,
        JobManagerDispatchContext item,
        CronJobEntity definition,
        DateTimeOffset scheduledAt,
        bool lease,
        CancellationToken cancellationToken
    )
    {
        // The row is inserted unleased: a leased one is granted with the rest of the wave, and an unleased one is
        // materialized Idle for the fallback sweep to claim later.
        var dialect = SqlServerDialect.Instance;
        var id = guidGenerator.Create();
        var snapshot = new CronJobOccurrenceEntity { Id = id };
        snapshot.SnapshotContract(definition);
        await using var command = _CreateCommand(dbContext, transaction);
        // Hand-written rather than SqlInsertIfAbsent: the guard is the occupied-instant accounting predicate over
        // (CronJobId, ScheduledAt), not a simple key. Existing rows take only a point UPDLOCK with REPEATABLEREAD and
        // FORCESEEK (never HOLDLOCK range locks, which deadlock concurrent disjoint-key writers); when absent, a
        // per-(CronJobId, ScheduledAt) transaction-owned sp_getapplock serializes first writers of that exact instant.
        var tableLiteral = mapping.Table.Replace("'", "''", StringComparison.Ordinal);
        var keySignature = $"{mapping.CronJobId},{mapping.ScheduledAt}".Replace("'", "''", StringComparison.Ordinal);
#pragma warning disable CA2100
        command.CommandText = dialect.Render(
            new SqlClockedStatement(
                $"""
                IF NOT EXISTS (
                    SELECT 1
                    FROM {mapping.Table} WITH (UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK)
                    WHERE {mapping.CronJobId} = @cronJobId AND {mapping.ScheduledAt} = @scheduledAt
                      AND {mapping.AccountsForInstantPredicate("@unaccountedStatus", "@unaccountedDisposition")}
                )
                BEGIN
                    IF @@TRANCOUNT = 0 THROW 51004, N'This statement requires an active transaction on SQL Server.', 1;
                    DECLARE @hfLockResource nvarchar(255) = N'hf:key:' + CONVERT(nvarchar(64), HASHBYTES('SHA2_256', CONVERT(varbinary(max), N'{tableLiteral}') + 0x00000000 + CONVERT(varbinary(max), N'{keySignature}') + 0x00000000 + CONVERT(binary(4), ISNULL(DATALENGTH(@cronJobId), -1)) + ISNULL(CONVERT(varbinary(max), @cronJobId), 0x) + CONVERT(binary(4), ISNULL(DATALENGTH(@scheduledAt), -1)) + ISNULL(CONVERT(varbinary(max), @scheduledAt), 0x)), 2);
                    DECLARE @hfLockResult int, @hfLockError int, @hfLockMessage nvarchar(2048);
                    EXEC @hfLockResult = sp_getapplock @Resource = @hfLockResource, @LockMode = N'Exclusive', @LockOwner = N'Transaction';
                    IF @hfLockResult < 0 BEGIN SET @hfLockError = CASE @hfLockResult WHEN -3 THEN {SqlErrorCodes.SqlServer.ApplicationLockDeadlockVictim} WHEN -1 THEN {SqlErrorCodes.SqlServer.ApplicationLockTimeout} WHEN -2 THEN {SqlErrorCodes.SqlServer.ApplicationLockCanceled} ELSE 51000 END; SET @hfLockMessage = CASE @hfLockResult WHEN -3 THEN N'The application lock request was chosen as a deadlock victim.' WHEN -1 THEN N'The application lock request timed out.' WHEN -2 THEN N'The application lock request was canceled.' ELSE N'The application lock was not granted.' END; THROW @hfLockError, @hfLockMessage, 1; END;
                    IF NOT EXISTS (
                        SELECT 1
                        FROM {mapping.Table} WITH (UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK)
                        WHERE {mapping.CronJobId} = @cronJobId AND {mapping.ScheduledAt} = @scheduledAt
                          AND {mapping.AccountsForInstantPredicate("@unaccountedStatus", "@unaccountedDisposition")}
                    )
                    BEGIN
                        INSERT INTO {mapping.Table}
                            ({mapping.Id}, {mapping.Status}, {mapping.ScheduledAt}, {mapping.CronJobId},
                             {mapping.OnNodeDeath}, {mapping.ElapsedMilliseconds}, {mapping.RetryCount},
                             {mapping.CreatedAt}, {mapping.UpdatedAt}, {mapping.Disposition},
                             {mapping.Function}, {mapping.ContractVersion}, {mapping.Request}, {mapping.CorrelationId}, {mapping.CausationId}, {mapping.Culture}, {mapping.UICulture})
                        OUTPUT inserted.{mapping.Id}
                        VALUES (
                            @id, @status, @scheduledAt, @cronJobId,
                            @onNodeDeath, @elapsedMilliseconds, @retryCount,
                            {SqlDialectTokens.Now}, {SqlDialectTokens.Now}, @disposition,
                            @function, @contractVersion, @request, @correlationId, @causationId, @culture, @uiCulture
                        );
                    END;
                END;
                """
            )
        );
#pragma warning restore CA2100
        command.Parameters.Add(new SqlParameter("id", id));
        command.Parameters.Add(
            new SqlParameter("function", SqlDbType.NVarChar) { Value = (object?)snapshot.Function ?? DBNull.Value }
        );
        command.Parameters.Add(
            new SqlParameter("contractVersion", SqlDbType.NVarChar)
            {
                Value = (object?)snapshot.ContractVersion ?? DBNull.Value,
            }
        );
        command.Parameters.Add(
            new SqlParameter("request", SqlDbType.VarBinary) { Value = (object?)snapshot.Request ?? DBNull.Value }
        );
        command.Parameters.Add(
            new SqlParameter("correlationId", SqlDbType.NVarChar)
            {
                Value = (object?)snapshot.CorrelationId ?? DBNull.Value,
            }
        );
        command.Parameters.Add(
            new SqlParameter("causationId", SqlDbType.NVarChar)
            {
                Value = (object?)snapshot.CausationId ?? DBNull.Value,
            }
        );
        command.Parameters.Add(
            new SqlParameter("culture", SqlDbType.NVarChar) { Value = (object?)snapshot.Culture ?? DBNull.Value }
        );
        command.Parameters.Add(
            new SqlParameter("uiCulture", SqlDbType.NVarChar) { Value = (object?)snapshot.UICulture ?? DBNull.Value }
        );
        command.Parameters.Add(new SqlParameter("status", lease ? nameof(JobStatus.Queued) : nameof(JobStatus.Idle)));
        // A row that ACCOUNTS for the instant blocks the insert — every live status, every terminal status,
        // and any status this binary does not recognize (the predicate is a negation, so unknown values fall on the
        // suppressing side). The single exception is the seeding migration's ReplacementOwed retirement, which
        // retired the row without creating a replacement and therefore still owes the fire. Predicate and literals
        // come from CronOccurrenceAccounting via the mapping, so this SQL cannot drift from the LINQ providers or
        // from the PostgreSQL sibling. The lock hints stay: they are what make the read-then-insert atomic here.
        command.Parameters.Add(
            new SqlParameter("unaccountedStatus", CronOccurrenceRelationalMapping.UnaccountedStatusValue)
        );
        command.Parameters.Add(
            new SqlParameter("unaccountedDisposition", CronOccurrenceRelationalMapping.UnaccountedDispositionValue)
        );
        command.Parameters.Add(new SqlParameter("disposition", nameof(CronOccurrenceDisposition.Accounted)));
        command.Parameters.Add(_InstantParameter("scheduledAt", scheduledAt));
        command.Parameters.Add(new SqlParameter("cronJobId", item.Id));
        command.Parameters.Add(new SqlParameter("onNodeDeath", item.OnNodeDeath.ToString()));
        command.Parameters.Add(new SqlParameter("elapsedMilliseconds", SqlDbType.BigInt) { Value = 0L });
        command.Parameters.Add(new SqlParameter("retryCount", SqlDbType.Int) { Value = 0 });

        object? inserted;
        try
        {
            inserted = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException ex) when (dialect.Classify(ex) is SqlErrorKind.UniqueViolation)
        {
            return null;
        }

        return inserted is Guid insertedId ? insertedId : null;
    }

    private static async Task<Guid?> _ClaimExistingCronOccurrenceAsync(
        TDbContext dbContext,
        IDbContextTransaction transaction,
        CronOccurrenceRelationalMapping mapping,
        JobManagerDispatchContext item,
        DateTimeOffset scheduledAt,
        string owner,
        CancellationToken cancellationToken
    )
    {
        // Locks and marks the occurrence; the wave's grant leases it with the rest.
        var dialect = SqlServerDialect.Instance;
        var occurrence = item.NextCronOccurrence!;
        await using var command = _CreateCommand(dbContext, transaction);
#pragma warning disable CA2100
        command.CommandText = dialect.Render(
            new SqlClaimNext(
                mapping.Table,
                [mapping.Id],
                $"""
                {mapping.Id} = @id
                  AND {mapping.ScheduledAt} = @scheduledAt
                  AND {AcquirePredicateSql.Build(mapping.Status, mapping.Lease)}
                """,
                [mapping.Id],
                $"""
                {mapping.UpdatedAt} = {SqlDialectTokens.Now},
                    {mapping.ChangedAt} = {_NextChangedAt(mapping.ChangedAt)},
                    {mapping.Status} = @queued,
                    {mapping.OnNodeDeath} = @onNodeDeath
                """,
                [mapping.Id]
            )
        );
#pragma warning restore CA2100
        command.Parameters.Add(new SqlParameter("id", occurrence.Id));
        command.Parameters.Add(_InstantParameter("scheduledAt", scheduledAt));
        command.Parameters.Add(new SqlParameter("idle", nameof(JobStatus.Idle)));
        command.Parameters.Add(new SqlParameter("queued", nameof(JobStatus.Queued)));
        command.Parameters.Add(new SqlParameter("owner", owner));
        command.Parameters.Add(new SqlParameter("onNodeDeath", item.OnNodeDeath.ToString()));
        var claimed = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        return claimed is Guid claimedId ? claimedId : null;
    }

    private static async Task<Guid[]> _ClaimFallbackCronOccurrencesAsync(
        TDbContext dbContext,
        IDbContextTransaction transaction,
        CronOccurrenceRelationalMapping mapping,
        CronDefinitionRelationalMapping definitionMapping,
        JobsRunFilter runFilter,
        string owner,
        TimeSpan leaseDuration,
        JobsClusterClaimPart part,
        CancellationToken cancellationToken
    )
    {
        var dialect = SqlServerDialect.Instance;
        var scope = JobsLeaseGrant.Scope(JobsLeaseRows.CronOccurrences(dbContext));
        await using var command = _CreateCommand(dbContext, transaction);
        // A paused definition's occurrence stays where it is: an occurrence reclaimed to Idle after the pause would
        // otherwise be leased once per lease period only for the start transition to refuse it. READPAST keeps the
        // claim from waiting on a definition another transaction is writing; that definition's occurrences wait for
        // the next sweep.
        //
        // The top-level Status IN repeats the claimable index's filter, which SQL Server does not derive from the OR inside
        // the fallback predicate. Without it, a backlog of due occurrences makes the claim walk the finished history in
        // time order, with a lookup per row.
#pragma warning disable CA2100
        command.CommandText = dialect.Render(
            new SqlClaimNext(
                mapping.Table,
                [mapping.Id],
                $"""
                {mapping.Status} IN ('{nameof(JobStatus.Idle)}', '{nameof(JobStatus.Queued)}')
                  AND {mapping.ScheduledAt} <= DATEADD(second, -1, {SqlDialectTokens.Now})
                  AND {AcquirePredicateSql.Fallback(mapping.Status, mapping.Lease, reclaimOwn: false)}
                  AND {mapping.CronJobId} IN (
                      SELECT {definitionMapping.Id}
                      FROM {definitionMapping.Table} WITH (READPAST, READCOMMITTEDLOCK)
                      WHERE {definitionMapping.IsPaused} = 0)
                  {_RunnableClause(runFilter, mapping.Function)}{part.Filter}
                """,
                [mapping.ScheduledAt, mapping.Id],
                $"""
                {scope.Assignments()},
                    {mapping.UpdatedAt} = {SqlDialectTokens.Now},
                    {mapping.ChangedAt} = {_NextChangedAt(mapping.ChangedAt)},
                    {mapping.Status} = @queued
                """,
                [mapping.Id],
                BatchSizeParameter: "batchSize"
            )
        );
#pragma warning restore CA2100
        command.Parameters.Add(new SqlParameter("idle", nameof(JobStatus.Idle)));
        command.Parameters.Add(new SqlParameter("queued", nameof(JobStatus.Queued)));
        scope.Bind(command, leaseDuration, owner);
        command.Parameters.Add(_BatchSizeParameter(part.BatchSize));
        command.Parameters.AddRange(_RunnableParameters(runFilter));
        command.Parameters.AddRange(part.Parameters());

        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetGuid(0));
        }

        return [.. ids];
    }

    // The CAS pairs each id with its own expected UpdatedAt, so the pairs are matched as whole rows: two separate
    // lists would also match an id against another job's stamp. One list parameter carries every pair, so the
    // candidate page size no longer approaches the engine's parameter limit.
    private static string _DirectCandidateFilter(
        TimeJobRelationalMapping mapping,
        WorkflowInstanceRelationalMapping? wfMapping
    )
    {
        return SqlServerDialect.Instance.InTuples([mapping.Id, mapping.UpdatedAt], "requested", _DirectCandidateTypes)
            + " AND "
            + AcquirePredicateSql.Build(mapping.Status, mapping.Lease)
            + " AND "
            + AcquirePredicateSql.NotIncompatibleBackedOff(mapping.IncompatibleBackoffUntil)
            + " AND "
            + AcquirePredicateSql.NotWorkflowOrGroupCancelRequested(
                mapping.WorkflowId,
                mapping.JoinId,
                mapping.JoinPolicy,
                mapping.CancelRequested,
                "Microsoft.EntityFrameworkCore.SqlServer"
            )
            + $" AND (({mapping.Function} = '{JobContract.WorkflowWaitFunction}' AND {mapping.ScheduledAt} IS NOT NULL AND {mapping.ScheduledAt} <= {SqlDialectTokens.Now}) OR ({mapping.Function} <> '{JobContract.WorkflowWaitFunction}' AND ({mapping.ScheduledAt} IS NULL OR {mapping.ScheduledAt} <= DATEADD(second, {_DueSlackSeconds}, {SqlDialectTokens.Now}))))"
            + " "
            + WorkflowDeadlineGateSql.Build(mapping, wfMapping, "Microsoft.EntityFrameworkCore.SqlServer")
            + " "
            + TimedChildGateSql.Build(mapping, JobsSqlDialects.SqlServerSeekHint(mapping.IdIndex))
            + " "
            + JoinGroupGateSql.Build(mapping, _JoinBranchHint(mapping))
            + " "
            + WorkflowCompletionGateSql.Build(mapping, _WorkflowMemberHint(mapping));
    }

    // Pins the join's branch lookup to the filtered JoinId index when the model has it: a correlated lookup on a
    // filtered index can otherwise be planned as a scan of the whole table.
    private static string _JoinBranchHint(TimeJobRelationalMapping mapping)
    {
        return JobsSqlDialects.SqlServerSeekHint(mapping.JoinIdIndex);
    }

    // Pins the completion gate's member lookup to the filtered WorkflowId index when the model has it.
    private static string _WorkflowMemberHint(TimeJobRelationalMapping mapping)
    {
        return JobsSqlDialects.SqlServerSeekHint(mapping.WorkflowIdIndex);
    }

    // The acquire predicate's @owner is bound by _ClaimRootsAsync, which every root claim runs through.
    private static DbParameter[] _DirectCandidateParameters(TimeJobEntity[] timeJobs)
    {
        return
        [
            .. SqlServerDialect.Instance.CreateTupleListParameters(
                "requested",
                _DirectCandidateTypes,
                [.. timeJobs.Select(static job => (IReadOnlyList<object>)[job.Id, job.UpdatedAt])]
            ),
            new SqlParameter("idle", nameof(JobStatus.Idle)),
            new SqlParameter("queued", nameof(JobStatus.Queued)),
        ];
    }

    /// <summary>
    /// Claims the roots <paramref name="filter"/> selects and leases their non-timed subtrees, in one statement per
    /// cluster claim part so a limited function is never leased past its free slots.
    /// </summary>
    private async Task<TreeClaim> _ClaimTreesAsync(
        TDbContext dbContext,
        IDbContextTransaction transaction,
        TimeJobRelationalMapping mapping,
        string filter,
        IReadOnlyList<string> orderBy,
        string owner,
        IEnumerable<string>? candidateFunctions,
        TimeJobEntity[]? directCandidates,
        Func<DbParameter[]> filterParameters,
        CancellationToken cancellationToken
    )
    {
        var parts = await JobsClusterClaim
            .PlanAsync(
                dbContext,
                SqlServerDialect.Instance,
                _clusterConcurrency,
                _runFilter,
                mapping.Function,
                candidateFunctions,
                JobsClaimStrategyDefaults.MaxClaimBatchSize,
                cancellationToken
            )
            .ConfigureAwait(false);
        var roots = new Dictionary<Guid, ClaimedRoot>();
        var generations = new Dictionary<Guid, long>();
        foreach (var part in parts)
        {
            List<ClaimedRoot> claim;
            if (directCandidates is not null)
            {
                var partCandidates = part.MatchesFunction is null
                    ? directCandidates
                    : [.. directCandidates.Where(x => part.MatchesFunction(x.Function))];
                claim = [with(Math.Min(part.BatchSize, partCandidates.Length))];
                var offset = 0;
                // Chunk in peek order by the remaining batch size so a PK-pinned UPDLOCK never holds U locks on
                // candidates past the batch size (which would block peer claimers scanning the same peek page).
                while (offset < partCandidates.Length && claim.Count < part.BatchSize)
                {
                    var remaining = part.BatchSize - claim.Count;
                    var chunkLength = Math.Min(remaining, partCandidates.Length - offset);
                    var slice = partCandidates[offset..(offset + chunkLength)];
                    offset += chunkLength;

                    var chunkClaim = await _ClaimRootsAsync(
                            dbContext,
                            transaction,
                            mapping,
                            filter + part.Filter,
                            orderBy,
                            owner,
                            _leaseDuration,
                            remaining,
                            mapping.IdIndex,
                            cancellationToken,
                            [.. _DirectCandidateParameters(slice), .. filterParameters(), .. part.Parameters()]
                        )
                        .ConfigureAwait(false);
                    claim.AddRange(chunkClaim);
                }
            }
            else
            {
                claim = await _ClaimRootsAsync(
                        dbContext,
                        transaction,
                        mapping,
                        filter + part.Filter,
                        orderBy,
                        owner,
                        _leaseDuration,
                        part.BatchSize,
                        mapping.ClaimableIndex,
                        cancellationToken,
                        [.. filterParameters(), .. part.Parameters()]
                    )
                    .ConfigureAwait(false);
            }

            foreach (var root in claim)
            {
                roots[root.Id] = root;
                generations[root.Id] = root.Generation;
            }

            await _StampDescendantsAsync(
                    dbContext,
                    transaction,
                    mapping,
                    [.. claim.Select(static root => root.Id)],
                    owner,
                    _leaseDuration,
                    _maxChainDepth,
                    generations,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return new TreeClaim(roots, generations);
    }

    private static async Task<List<ClaimedRoot>> _ClaimRootsAsync(
        TDbContext dbContext,
        IDbContextTransaction transaction,
        TimeJobRelationalMapping mapping,
        string filter,
        IReadOnlyList<string> orderBy,
        string owner,
        TimeSpan leaseDuration,
        int batchSize,
        string? indexHint,
        CancellationToken cancellationToken,
        params DbParameter[] filterParameters
    )
    {
        var dialect = SqlServerDialect.Instance;
        var scope = JobsLeaseGrant.Scope(JobsLeaseRows.TimeJobs(dbContext));
        var baseDeadline = dialect.ShiftByDuration(SqlDialectTokens.Now, $"{scope.Prefix}Duration");
        var clampedDeadline = AcquirePredicateSql.ClampedUndoDeadline(
            mapping.CompensationForStepId,
            mapping.CompensationAttemptTimeoutTicks,
            baseDeadline,
            "Microsoft.EntityFrameworkCore.SqlServer"
        );
        var setClause = $"""
            {scope.Assignments(clampedDeadline)},
                {mapping.UpdatedAt} = {SqlDialectTokens.Now},
                {mapping.ChangedAt} = {_NextChangedAt(mapping.ChangedAt)},
                {mapping.Status} = @queuedStatus
            """;
        string[] returning = [.. scope.Returning, mapping.UpdatedAt];
        await using var command = _CreateCommand(dbContext, transaction);
        // SQL structure contains only provider-delimited EF metadata identifiers and fixed clauses;
        // every runtime value remains a command parameter. Each root takes its own generation and a deadline from the
        // statement's clock; UpdatedAt is returned so the run's CAS starts from the stored stamp.
        //
        // When an index hint is present (PK for direct claims by @requested id list, or the filtered claimable index
        // for fallback sweeps over ScheduledAt IS NOT NULL), FORCESEEK keeps SQL Server from walking into
        // ScheduledAt IS NULL descendants under UPDLOCK, which would hold transaction-duration U locks on
        // non-matching descendants until commit and deadlock concurrent claimers in _StampDescendantsAsync.
#pragma warning disable CA2100
        command.CommandText = indexHint is not null
            ? $"""
                DECLARE @now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
                WITH candidate AS (
                    SELECT TOP (@batchSize) *
                    FROM {mapping.Table} WITH (INDEX({indexHint}), FORCESEEK, UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK)
                    WHERE {filter.Replace(SqlDialectTokens.Now, "@now", StringComparison.Ordinal)}
                    ORDER BY {string.Join(", ", orderBy)}
                )
                UPDATE candidate
                SET {setClause.Replace(SqlDialectTokens.Now, "@now", StringComparison.Ordinal)}
                OUTPUT {string.Join(", ", returning.Select(static c => "inserted." + c))};
                """
            : dialect.Render(
                new SqlClaimNext(
                    mapping.Table,
                    [mapping.Id],
                    filter,
                    orderBy,
                    setClause,
                    returning,
                    BatchSizeParameter: "batchSize"
                )
            );
#pragma warning restore CA2100
        scope.Bind(command, leaseDuration, owner);
        command.Parameters.Add(new SqlParameter("owner", owner));
        command.Parameters.Add(new SqlParameter("queuedStatus", nameof(JobStatus.Queued)));
        command.Parameters.Add(_BatchSizeParameter(batchSize));
        command.Parameters.AddRange(filterParameters);

        var roots = new List<ClaimedRoot>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            roots.Add(
                new ClaimedRoot(
                    reader.GetGuid(0),
                    reader.GetInt64(1),
                    await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken).ConfigureAwait(false),
                    await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken).ConfigureAwait(false)
                )
            );
        }

        return roots;
    }

    private static async Task _StampDescendantsAsync(
        TDbContext dbContext,
        IDbContextTransaction transaction,
        TimeJobRelationalMapping mapping,
        Guid[] rootIds,
        string owner,
        TimeSpan leaseDuration,
        int maxChainDepth,
        Dictionary<Guid, long> generations,
        CancellationToken cancellationToken
    )
    {
        if (rootIds.Length == 0)
        {
            return;
        }

        var dialect = SqlServerDialect.Instance;
        var scope = JobsLeaseGrant.Scope(JobsLeaseRows.TimeJobs(dbContext));
        var wfMapping = WorkflowInstanceRelationalMapping.TryCreate(dbContext);
        var deadlineClause = WorkflowDeadlineGateSql.Build(
            mapping,
            wfMapping,
            "Microsoft.EntityFrameworkCore.SqlServer",
            rowAlias: "job",
            nowExpression: "TODATETIMEOFFSET(SYSUTCDATETIME(), 0)"
        );
        await using var command = _CreateCommand(dbContext, transaction);
        // Bounded recursive CTE that leases the non-timed idle subtree down to maxChainDepth (root = depth 1,
        // so direct children are depth 2). Mirrors the generic-EF frontier claim: descend only THROUGH idle non-timed
        // nodes, so a subtree below a non-idle node (terminalized/running) or a timed boundary (claimed independently)
        // is never leased. Descendants stay Idle. Each one takes its own generation, so a write from an earlier
        // attempt on that node is refused, and expires with the root it was claimed under: the walk carries the
        // root's id and reads its stored deadline, so no clock is read here. OUTPUT returns the leased ids and
        // generations so the caller prunes the hydrated tree to the claimed set and fences each node. No kit shape
        // walks a tree, so the statement stays hand-written. MAXRECURSION is sized from maxChainDepth (bounded by
        // JobWorkflow.MaxStructuralDepth = 64, well under the 32767 ceiling). SQL structure contains only
        // provider-delimited EF metadata identifiers and fixed clauses; every runtime value remains a command
        // parameter.
        //
        // Every lookup is pinned to a seek by id or parent id, so the statement reads only the claimed trees and never
        // waits for the rows of a tree another node is claiming.
        var byId = JobsSqlDialects.SqlServerSeekHint(mapping.IdIndex);
        var byParent = JobsSqlDialects.SqlServerSeekHint(mapping.ParentIdIndex);
        var rootDeadline =
            $"(SELECT root.{mapping.Lease.ExpiresAt} FROM {mapping.Table} AS root {byId} WHERE root.{mapping.Id} = descendants.root_id)";
#pragma warning disable CA2100
        command.CommandText = $"""
            WITH descendants (node_id, depth, root_id) AS (
                SELECT child.{mapping.Id}, 2, child.{mapping.ParentId}
                FROM {mapping.Table} AS child {byParent}
                INNER JOIN {mapping.Table} AS parent {byId} ON parent.{mapping.Id} = child.{mapping.ParentId}
                WHERE {dialect.InList($"child.{mapping.ParentId}", "rootIds", SqlColumnType.Guid)}
                  AND parent.{mapping.Function} <> '{JobContract.WorkflowWaitFunction}'
                  AND child.{mapping.Status} = @idle
                  AND child.{mapping.ScheduledAt} IS NULL
                  AND child.{mapping.Function} <> '{JobContract.WorkflowWaitFunction}'
                  AND @maxDepth >= 2
                UNION ALL
                SELECT child.{mapping.Id}, descendants.depth + 1, descendants.root_id
                FROM {mapping.Table} AS child {byParent}
                INNER JOIN descendants ON descendants.node_id = child.{mapping.ParentId}
                WHERE descendants.depth < @maxDepth
                  AND child.{mapping.Status} = @idle
                  AND child.{mapping.ScheduledAt} IS NULL
                  AND child.{mapping.Function} <> '{JobContract.WorkflowWaitFunction}'
            )
            UPDATE job
            SET {scope.Assignments(rootDeadline)},
                {mapping.UpdatedAt} = (SELECT root.{mapping.UpdatedAt} FROM {mapping.Table} AS root {byId} WHERE root.{mapping.Id} = descendants.root_id),
                {mapping.ChangedAt} = {_NextChangedAt(
                "job." + mapping.ChangedAt,
                "TODATETIMEOFFSET(SYSUTCDATETIME(), 0)"
            )}
            OUTPUT inserted.{mapping.Id}, inserted.{mapping.Lease.Generation}
            FROM {mapping.Table} AS job {byId}
            INNER JOIN descendants ON job.{mapping.Id} = descendants.node_id
            WHERE job.{mapping.Status} = @idle
              {deadlineClause}
            OPTION (MAXRECURSION {maxChainDepth.ToString(CultureInfo.InvariantCulture)});
            """;
#pragma warning restore CA2100
        scope.Bind(command, leaseDuration, owner);
        dialect.AddListParameter(command, "rootIds", SqlColumnType.Guid, rootIds);
        command.Parameters.Add(new SqlParameter("idle", nameof(JobStatus.Idle)));
        command.Parameters.Add(new SqlParameter("maxDepth", SqlDbType.Int) { Value = maxChainDepth });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            generations[reader.GetGuid(0)] = reader.GetInt64(1);
        }
    }

    private Task<TResult> _ExecuteWithRetryAsync<TResult>(
        string operation,
        Func<SqlAutonomousAttempt, CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken
    )
    {
        return JobsClaimRetry.RunAsync(operation, dbContextFactory, action, timeProvider, logger, cancellationToken);
    }

    /// <summary>A root the claim granted: its generation, its lease deadline, and the stamp the claim stored.</summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct ClaimedRoot(
        Guid Id,
        long Generation,
        DateTimeOffset ExpiresAt,
        DateTimeOffset UpdatedAt
    );

    /// <summary>The claimed roots, and the generation every leased node (roots and descendants) was granted.</summary>
    private readonly record struct TreeClaim(Dictionary<Guid, ClaimedRoot> Roots, Dictionary<Guid, long> Generations);

    private static SqlCommand _CreateCommand(TDbContext dbContext, IDbContextTransaction transaction)
    {
        var connection =
            dbContext.Database.GetDbConnection() as SqlConnection
            ?? throw new InvalidOperationException(
                "SQL Server Jobs claims require a Microsoft.Data.SqlClient connection."
            );
        return new SqlCommand { Connection = connection, Transaction = (SqlTransaction)transaction.GetDbTransaction() };
    }

    // Empty on an unfiltered host, so its statements keep claiming rows of every function.
    private static string _RunnableClause(JobsRunFilter runFilter, string functionColumn) =>
        runFilter.IsFiltered
            ? " AND " + SqlServerDialect.Instance.InList(functionColumn, "runnableFunctions", _FunctionType)
            : string.Empty;

    // Workflow completion and wait rows run on every host, even when a RunOnly filter restricts user functions.
    private static string _TimeJobRunnableClause(JobsRunFilter runFilter, string functionColumn) =>
        runFilter.IsFiltered
            ? $" AND ({functionColumn} IN ('{JobContract.WorkflowCompletionFunction}', '{JobContract.WorkflowWaitFunction}') OR {SqlServerDialect.Instance.InList(functionColumn, "runnableFunctions", _FunctionType)})"
            : string.Empty;

    private static DbParameter[] _RunnableParameters(JobsRunFilter runFilter) =>
        runFilter.RunnableFunctions is { } runnable
            ? [SqlServerDialect.Instance.CreateListParameter("runnableFunctions", _FunctionType, runnable)]
            : [];

    private static SqlParameter _BatchSizeParameter(int batchSize)
    {
        return new SqlParameter("batchSize", SqlDbType.Int) { Value = batchSize };
    }

    private string[] _LimitedFunctions(JobManagerDispatchContext[] items) =>
        [
            .. items
                .Select(x => x.FunctionName)
                .Where(_clusterConcurrency.IsLimited)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal),
        ];

    private static SqlParameter _InstantParameter(string name, DateTimeOffset value)
    {
        // A datetimeoffset column keeps the offset it is given, and the daily counts read the day from the stored value.
        return new(name, SqlDbType.DateTimeOffset) { Value = value.ToUniversalTime() };
    }
}
