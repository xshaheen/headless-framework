// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

#pragma warning disable MA0048 // Topic file grouping ICoordinatedJobWriter with its internal keyed-write result carrier.

namespace Headless.Jobs;

/// <summary>
/// Internal outcome of a coordinated keyed schedule write: the public <see cref="JobScheduleResult" /> plus the id of
/// the superseded row when <see cref="JobScheduleResult.Disposition" /> is <see cref="JobScheduleDisposition.Replaced" />,
/// so post-commit change-marker re-stamping covers both rows without widening the public result type.
/// </summary>
internal readonly record struct KeyedJobWriteResult(JobScheduleResult Result, Guid? ReplacedRunId = null);

/// <summary>Feature-specific relational prerequisites checked when capturing a coordinated unit of work.</summary>
internal enum CoordinatedContextValidation
{
    None = 0,
    Keyed = 1,
    Idempotency = 2,
    Signal = 3,
}

/// <summary>
/// Narrow seam for writing job rows inside the caller's active unit of work. It is deliberately separate from
/// <see cref="IJobPersistenceProvider" />: only the relational providers implement
/// it, so the in-memory provider needs no throwing stub and the public persistence contract is unchanged. The
/// manager discovers it by pattern-match (<c>persistenceProvider is ICoordinatedJobWriter</c>); a joinable
/// relational unit of work active while the provider is <em>not</em> an
/// <see cref="ICoordinatedJobWriter" /> is a mis-wire and fails loud.
/// </summary>
/// <remarks>
/// Implementations write rows <b>only</b> — no immediate dispatch, scheduler restart, notification, or cache
/// invalidation. Those side effects are the manager's responsibility and are registered on
/// <c>IUnitOfWork.OnCompleted</c> so they fire only after the caller's transaction commits (and never on
/// rollback). <see cref="InvalidateCronExpressionsCacheAsync" /> is exposed here because the cron-expressions cache
/// is owned by the provider; the manager runs it from the post-commit worker rather than letting it fire on a
/// pre-commit snapshot.
/// </remarks>
internal interface ICoordinatedJobWriter
{
    /// <summary>Validates actual configured database compatibility and exact live caller handles before middleware.</summary>
    void ValidateContext(
        IRelationalUnitOfWorkResource relationalResource,
        CoordinatedContextValidation validation = CoordinatedContextValidation.None
    );

    /// <summary>
    /// Executes the idempotent enqueue inside the caller transaction: reserves the key and inserts the job, or
    /// observes the live reservation's job ID. The result remains provisional until outer commit.
    /// </summary>
    Task<JobIdempotencyEnqueueResult> WriteIdempotentTimeJobAsync(
        TimeJobEntity job,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeJobDueTimeSeeder? seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The job ID of the live reservation <paramref name="idempotencyKey"/> holds for the scope of
    /// <paramref name="job"/>, read on the unit's connection, or <see langword="null"/>. Writes nothing.
    /// </summary>
    Task<Guid?> ReadIdempotentTimeJobIdAsync(
        TimeJobEntity job,
        string idempotencyKey,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    );

    /// <summary>Executes keyed scheduling inside the caller transaction. The result remains provisional until outer commit.</summary>
    Task<KeyedJobWriteResult> WriteKeyedTimeJobAsync(
        JobKey key,
        TimeJobEntity job,
        long? expectedGeneration,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    );

    /// <summary>Executes generation-fenced cancellation inside the caller transaction.</summary>
    Task<JobScheduleResult> CancelKeyedTimeJobAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Writes the time-job rows inside the transaction surfaced by <paramref name="relationalResource" />, preserving
    /// insertion order. Does not dispatch, restart the scheduler, or notify — the manager defers those to commit.
    /// </summary>
    /// <remarks>
    /// With a <paramref name="seeder" />, each root's relative due time is resolved against the store's CURRENT
    /// STATEMENT clock read inside the caller's transaction, for the same reason as
    /// <see cref="WriteCronJobsAsync" />: a transaction-start clock would make a run-now job due before it was written.
    /// Without one, no clock is read and the rows' due times are stored as given.
    /// </remarks>
    Task<TimeJobDueTimeSeedResult> WriteTimeJobsAsync(
        TimeJobEntity[] jobs,
        TimeJobDueTimeSeeder? seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Writes a workflow instance, its time-job tree, its static unarmed compensation descriptors, and its hidden
    /// completion row inside the caller's active relational transaction, resolving any relative due times and relative
    /// <paramref name="deadlineDuration"/> against the store's statement clock.
    /// </summary>
    Task<TimeJobDueTimeSeedResult> WriteWorkflowAsync(
        JobWorkflowInstanceEntity instance,
        TimeJobEntity root,
        TimeJobEntity completionJob,
        IReadOnlyList<JobCompensationDescriptorEntity> staticCompensations,
        TimeSpan? deadlineDuration,
        TimeJobDueTimeSeeder? seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Delivers or stores a workflow signal inside the caller's active relational transaction under a savepoint and
    /// <c>JobsKeyLock</c>, deferring scheduler wake-up and change-marker restamping to <c>IUnitOfWork.OnCompleted</c>.
    /// </summary>
    Task<JobSignalSendResult> WriteWorkflowSignalAsync(
        JobSignalSendRequest request,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Writes the cron-job rows inside the transaction surfaced by <paramref name="relationalResource" />, preserving
    /// insertion order, seeding each definition's schedule position from the store's instant read inside that same
    /// transaction. Does not invalidate the cron-expressions cache or notify — the manager defers those to commit.
    /// </summary>
    /// <remarks>
    /// The anchor must be the store's CURRENT STATEMENT clock, never a transaction-start clock: this write attaches to
    /// a caller transaction that may have opened long before, so PostgreSQL's <c>now()</c> would position the
    /// definition before it existed. The returned result is what the manager arms its deferred restart from — it must
    /// never re-derive a projection from its own clock.
    /// </remarks>
    Task<CronSchedulePositionSeedResult> WriteCronJobsAsync(
        CronJobEntity[] jobs,
        CronSchedulePositionSeeder seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Invalidates the cron-expressions cache. For the coordinated cron path the manager runs this from the post-commit
    /// worker, so the cache is dropped only after the caller's transaction commits — never on a pre-commit snapshot —
    /// and a stalled cache never holds the commit.
    /// Best-effort and deliberately without a <see cref="CancellationToken" />: it runs post-commit as a fire-after-commit
    /// invalidation, and the durable store remains authoritative if the cache layer is unavailable.
    /// </summary>
    Task InvalidateCronExpressionsCacheAsync();

    /// <summary>
    /// The stored schedule policies, read on the unit's connection: a second connection could block behind the unit's
    /// own write lock.
    /// </summary>
    Task<SchedulePolicySnapshot> ReadSchedulePoliciesAsync(
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Re-stamps the change marker of rows a coordinated write wrote, after the caller's transaction committed, so a
    /// change read that already passed their original stamp still sees them. Runs autonomously, one statement per
    /// table.
    /// </summary>
    Task RestampChangesAsync(JobChangeKind kind, Guid[] ids, CancellationToken cancellationToken);

    /// <summary>
    /// Re-stamps the change marker of a workflow instance row after the caller's transaction committed, so bulk-delete
    /// high-water marks and future change reads observe it.
    /// </summary>
    Task RestampWorkflowInstanceChangeAsync(Guid workflowId, CancellationToken cancellationToken);

    // The reads behind unit.JobInspector. Each runs on the unit's connection and transaction, so it sees the rows that
    // unit wrote. Defaults, so a store that only writes keeps compiling and fails loud when read.

    /// <summary>Reads one run inside the unit's transaction.</summary>
    Task<JobRunSummary?> ReadRunAsync(
        Guid id,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not support enlisted Jobs reads.");
    }

    /// <summary>Reads one table's page of runs inside the unit's transaction.</summary>
    Task<IReadOnlyList<JobRunSummary>> ReadRunRowsAsync(
        JobRunKind kind,
        JobRunQuery query,
        JobRunPosition? after,
        int maxCount,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not support enlisted Jobs reads.");
    }

    /// <summary>Counts one table's runs inside the unit's transaction, stopping at <paramref name="limit" />.</summary>
    Task<int> CountRunRowsAsync(
        JobRunKind kind,
        JobRunQuery query,
        int limit,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not support enlisted Jobs reads.");
    }

    /// <summary>Reads which runs are live inside the unit's transaction.</summary>
    Task<IReadOnlySet<Guid>> ReadLiveJobIdsAsync(
        IReadOnlyCollection<Guid> jobIds,
        JobTenantFilter tenant,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not support enlisted Jobs reads.");
    }

    /// <summary>Reads which correlation ids have a live run inside the unit's transaction.</summary>
    Task<IReadOnlySet<string>> ReadLiveCorrelationIdsAsync(
        IReadOnlyCollection<string> correlationIds,
        JobTenantFilter tenant,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not support enlisted Jobs reads.");
    }

    /// <summary>Reads the current generation of a keyed job inside the unit's transaction.</summary>
    Task<KeyedJobSnapshot?> FindKeyedJobAsync(
        JobKeyScope scope,
        JobKey key,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not support enlisted Jobs reads.");
    }
}
