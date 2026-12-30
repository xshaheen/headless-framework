// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

internal interface IInternalJobManager
{
    /// <summary>
    /// Selects and claims whatever is due now and reports when the loop should wake next. The wake is a
    /// <see cref="JobsWakeSchedule"/> — a store-domain decision — so the scheduler never folds a store-derived
    /// duration into a node-domain deadline.
    /// </summary>
    Task<(JobsWakeSchedule Wake, JobExecutionState[] Functions)> GetNextJobs(
        CancellationToken cancellationToken = default
    );

    Task ReleaseAcquiredResources(JobExecutionState[] context, CancellationToken cancellationToken = default);

    Task<JobExecutionState[]> SetTickersInProgress(
        JobExecutionState[] context,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Writes the job's current status to the durable store, fenced on ownership + non-terminal status. Returns the
    /// affected row count: <c>0</c> means the write was fenced out (the row was reclaimed/terminalized by a sweep, e.g.
    /// after a stall) and the recorded status may not reflect the actual outcome — callers completing a job
    /// successfully use this to flag the divergence (#462).
    /// </summary>
    Task<int> UpdateTickerAsync(JobExecutionState context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the run's next attempt under its <see cref="JobExecutionState.ClaimedRow"/> as the executor invokes the
    /// handler. Returns <see langword="false"/> when nothing was opened (no claim, the run left <c>InProgress</c> or
    /// its lease, or the provider keeps no attempt history).
    /// </summary>
    Task<bool> OpenAttemptAsync(
        JobExecutionState context,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Hands a started run back to <c>Idle</c> under its <see cref="JobExecutionState.ClaimedRow"/> without charging
    /// its retry budget, because a graceful stop kept it from starting. Returns the affected row count; <c>0</c>
    /// means a peer already owns the row.
    /// </summary>
    Task<JobStatus?> ReleaseInProgressAsync(JobExecutionState context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Settles a run a graceful stop interrupted, by the row's node-death policy and without charging its retry
    /// budget. <paramref name="retryAfter"/> is the part of a time job's retry wait still owed when the stop caught it
    /// waiting between retries; the store adds it to its own clock. Returns the status written, or <see langword="null"/>
    /// when a peer already owns the row.
    /// </summary>
    Task<JobStatus?> SettleInterruptedAsync(
        JobExecutionState context,
        TimeSpan? retryAfter,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Hands a failed time job with retries left back to <c>Idle</c> with <paramref name="retryCount"/> spent, due
    /// after <paramref name="retryAfter"/> on the store's clock, so the retry waits in the store rather than in a
    /// worker; then wakes the local scheduler so it plans for the new due time. Returns the status written
    /// (<see cref="JobStatus.Idle"/> when rescheduled, or <see cref="JobStatus.Cancelled"/> when cancellation settled
    /// it), or <see langword="null"/> when a peer already owns the row.
    /// </summary>
    Task<JobStatus?> RescheduleRetryAsync(
        JobExecutionState context,
        int retryCount,
        TimeSpan retryAfter,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Renews the running job's lease (#316) under its <see cref="JobExecutionState.ClaimedRow"/>, dispatching to the
    /// time or cron occurrence renew by <see cref="JobExecutionState.Type"/>. Returns
    /// <see cref="JobLeaseRenewalResult.Lost"/> when the lease was lost — including when the node's live identity is
    /// gone or is no longer the claim owner — and carries durable cancellation when renewed.
    /// </summary>
    Task<JobLeaseRenewalResult> RenewLeaseAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Stores the running job's latest progress through the provider's ownership fence, then tells the dashboard.
    /// Returns <see langword="false"/> when the fence matched no row.
    /// </summary>
    Task<bool> UpdateProgressAsync(
        JobExecutionState context,
        JobProgress progress,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Requests the durable time-job cancellation transition and publishes its post-commit side effects. A fan-out row
    /// that already succeeded cancels its live join group instead.
    /// </summary>
    Task<bool> RequestTimeJobCancellationAsync(Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>Applies the durable cron pause transition and publishes its accepted definition update.</summary>
    Task<bool> PauseCronJobAsync(Guid cronJobId, CancellationToken cancellationToken = default);

    /// <summary>Applies the durable cron resume transition and publishes its accepted definition update.</summary>
    Task<bool> ResumeCronJobAsync(Guid cronJobId, CancellationToken cancellationToken = default);

    /// <summary>Applies the durable time-job requeue transition from <c>Failed</c> to <c>Idle</c>.</summary>
    Task<JobRequeueOutcome> RequeueTimeJobAsync(Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>Applies the durable cron-occurrence requeue transition from <c>Failed</c> to <c>Idle</c>.</summary>
    Task<JobRequeueOutcome> RequeueCronJobOccurrenceAsync(
        Guid occurrenceId,
        CancellationToken cancellationToken = default
    );

    /// <summary>Reads the durable cancellation flag through the provider's current owner/status fence.</summary>
    Task<bool?> IsTimeJobCancellationRequestedAsync(Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>Reads the identity and status of every branch of the join <paramref name="joinId"/>.</summary>
    Task<JobJoinBranch[]> GetJoinBranchesAsync(Guid joinId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads and deserializes one predecessor workflow step result (or the executing branch's own result for its typed
    /// fan-out key) while enforcing graph authorization and tenant isolation.
    /// </summary>
    Task<JobStepResult<T>> ReadStepResultAsync<T>(
        Guid workflowId,
        Guid readerJobId,
        string? readerTenantId,
        JobStepKey<T> key,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads and deserializes the signal payload consumed by an ancestor workflow wait matching <paramref name="key"/>
    /// while enforcing graph authorization and tenant isolation.
    /// </summary>
    Task<JobValue<T>> ReadSignalAsync<T>(
        Guid workflowId,
        Guid readerJobId,
        string? readerTenantId,
        JobSignalKey<T> key,
        CancellationToken cancellationToken = default
    )
        where T : notnull;

    /// <summary>
    /// Reads and deserializes every branch result of a typed fan-out group in one bounded read, ordered by branch ID.
    /// </summary>
    Task<IReadOnlyList<JobJoinBranchResult<T>>> ReadJoinBranchResultsAsync<T>(
        Guid workflowId,
        Guid readerJobId,
        string? readerTenantId,
        JobStepKey<T> key,
        CancellationToken cancellationToken = default
    );

    /// <summary>Reads and deserializes a checkpoint scoped to one logical job row.</summary>
    Task<JobValue<T>> GetCheckpointAsync<T>(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        JobCheckpointKey<T> key,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Persists a serialized checkpoint for one logical job row under its active lease generation fence.
    /// Returns <see langword="false"/> when the fence is lost.
    /// </summary>
    Task<bool> SaveCheckpointAsync(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        long claimGeneration,
        string name,
        string version,
        byte[] payload,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads and deserializes the stored request of the job <paramref name="context"/> is executing, after checking
    /// the context's function and contract version against this node's registry.
    /// </summary>
    Task<T?> GetRequestAsync<T>(JobContext context, CancellationToken cancellationToken = default);
    Task<JobExecutionState[]> RunTimedOutTickers(CancellationToken cancellationToken = default);

    /// <summary>Validates one seed owner's set and reconciles it through the persistence provider.</summary>
    /// <exception cref="ArgumentException">
    /// The owner is blank or contains <c>:</c>, an entry's marker is not owned by it, or two entries share an id.
    /// </exception>
    Task MigrateDefinedCronJobs(
        string seedOwner,
        CronSeedDefinition[] cronExpressions,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Processes one bounded keyset page of cron definitions whose persisted evaluation fingerprint no longer matches
    /// the running evaluator, returning outcome counters and stable-snapshot continuation state.
    /// </summary>
    /// <param name="limit">Maximum definitions to evaluate in this page.</param>
    /// <param name="afterId">Exclusive keyset cursor, or <see langword="null"/> to start at the beginning.</param>
    /// <param name="throughId">Inclusive snapshot high-water mark, or <see langword="null"/> to capture one.</param>
    /// <param name="allowWrap">Whether this page may fill once from the beginning after exhausting the forward range.</param>
    /// <param name="cancellationToken">Token that aborts the sweep.</param>
    /// <returns>Outcome counters and the continuation state for the bounded snapshot.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is not positive.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CronFingerprintSweepResult> RebaseStaleFingerprintsAsync(
        int limit,
        Guid? afterId = null,
        Guid? throughId = null,
        bool allowWrap = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Recovers the time jobs and cron occurrences one dead owner held, applying each row's <c>OnNodeDeath</c> policy.
    /// </summary>
    /// <returns>The rows moved, by transition.</returns>
    /// <exception cref="JobReclaimException">
    /// A store sweep or the reconcile failed, or was cancelled after rows moved; it carries the rows that moved.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled with nothing moved and nothing failed.</exception>
    Task<JobReclaimCounts> ReleaseDeadNodeResources(
        string instanceIdentifier,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Recovers the rows several dead owners held, applying each row's <c>OnNodeDeath</c> policy. Every owner is
    /// attempted; failures surface together once the rest ran.
    /// </summary>
    /// <returns>The rows moved across every owner, by transition.</returns>
    /// <exception cref="JobReclaimException">
    /// An owner's sweep or the reconcile failed, or was cancelled after rows moved; it carries the rows every owner
    /// moved.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled with nothing moved and nothing failed.</exception>
    Task<JobReclaimCounts> ReleaseDeadNodeResources(
        IReadOnlyCollection<string> instanceIdentifiers,
        CancellationToken cancellationToken = default
    );

    /// <summary>Distinct owner identities stamped on non-terminal rows (see the provider SPI counterpart).</summary>
    Task<string[]> GetActiveOwnerIdsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reclaims jobs stuck <c>InProgress</c> whose lease lapsed, independent of node death (#316). Runs on the
    /// fallback cadence so a job stalled on a still-live node is recovered within ≈ one lease TTL.
    /// </summary>
    /// <returns>The rows moved, by transition.</returns>
    /// <exception cref="JobReclaimException">
    /// A store sweep or the reconcile failed, or was cancelled after rows moved; it carries the rows that moved.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled with nothing moved and nothing failed.</exception>
    Task<JobReclaimCounts> ReclaimStalledResources(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes expired idempotency reservations (see the provider SPI counterpart). Runs on the fallback cadence so
    /// the reservation store holds about one TTL of keys instead of every key ever used.
    /// </summary>
    Task<int> DeleteExpiredIdempotencyReservationsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reconciles the timed chain descendants of one parent that just reached a terminal state: releases the
    /// children whose run condition matches (re-stamping a past-due child to the store's now) and skips the rest with
    /// their subtrees, then wakes the scheduler for the earliest released time. Invoked per-parent after a terminal
    /// completion — from the executor and the cancellation path — once the terminal write has committed.
    /// </summary>
    Task ApplyParentTerminalRunConditionsAsync(Guid parentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases the join of the fan-out node <paramref name="fanOutId"/> once its group is complete, after a branch's
    /// terminal write committed, then wakes the scheduler for it.
    /// </summary>
    Task ReleaseCompletedJoinAsync(Guid fanOutId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the fenced workflow-completion transaction for the claimed completion row <paramref name="context"/>.
    /// </summary>
    Task<WorkflowCompletionResult> CompleteWorkflowAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Releases the workflow completion row for <paramref name="workflowId"/> once every sibling member is terminal,
    /// waking the scheduler when ready.
    /// </summary>
    Task ReleaseWorkflowCompletionAsync(Guid workflowId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Settles a forward workflow member row and its leased untimed descendants to <see cref="JobStatus.Cancelled"/>
    /// when a worker's pre-execution lease renewal observed an elapsed workflow deadline, then wakes the scheduler so
    /// the deadline scan adjudicates the workflow promptly.
    /// </summary>
    Task<Guid[]> SettleDeadlineExpiredMemberAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Skips a claimed job that missed its maximum lateness before its first attempt, and the whole workflow when the
    /// job is its root. Returns <see langword="false"/> when the store no longer finds the job expired and held.
    /// </summary>
    Task<bool> SettleMaxLatenessExpiredJobAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    );

    /// <summary>Wakes the local host scheduler immediately so the deadline scan adjudicates an expired workflow.</summary>
    void WakeSchedulerForWorkflowDeadline();

    Task UpdateSkipTimeJobsWithUnifiedContextAsync(
        JobExecutionState[] context,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Executes the fenced workflow-wait timeout transaction for the claimed wait row <paramref name="context"/>.
    /// </summary>
    Task<WorkflowWaitTimeoutResult> TimeoutWorkflowWaitAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes expired unmatched early signal replies (recording metric and warning logs) and expired detached
    /// tombstones in a bounded sweep pass.
    /// </summary>
    Task<JobSignalSweepResult> SweepExpiredSignalKeysAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Bounded sweep finishing skip cascades interrupted by a crash, returning the number of rows skipped.
    /// </summary>
    Task<int> FinishInterruptedSkipCascadesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Durably registers an armed dynamic compensation descriptor under the step's active lease fence.
    /// Returns the store outcome (<see cref="JobCompensationRegistrationOutcome.Registered"/>,
    /// <see cref="JobCompensationRegistrationOutcome.Replayed"/>,
    /// <see cref="JobCompensationRegistrationOutcome.FenceLost"/>, or
    /// <see cref="JobCompensationRegistrationOutcome.DeadlineExpired"/>); throws
    /// <see cref="InvalidOperationException"/> on conflict or limit exhaustion.
    /// </summary>
    Task<JobCompensationRegistrationOutcome> RegisterCompensationAsync(
        Guid workflowId,
        Guid stepId,
        long claimGeneration,
        Type? payloadType,
        object? payload,
        Type? jobType,
        JobCompensationOptions? options,
        string? stepCulture,
        string? stepUICulture,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Durably arms the static compensation descriptor of <paramref name="context"/> immediately before handler
    /// invocation under its active lease fence and <c>!CancelRequested</c>. Any outcome other than
    /// <see cref="JobCompensationArmOutcome.Armed"/> or <see cref="JobCompensationArmOutcome.AlreadyArmed"/> means the
    /// handler must not run.
    /// </summary>
    Task<JobCompensationArmOutcome> ArmStaticCompensationAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Releases a claimed workflow member whose handler is not registered on this host, stamping
    /// <c>IncompatibleBackoffUntil</c> without modifying <c>EligibleAt</c> or charging retry count.
    /// </summary>
    Task<bool> BackoffIncompatibleWorkflowMemberAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Runs one bounded pass of the workflow dispatch-grace expiry sweep, failing unclaimed unleased workflow members
    /// past <c>EligibleAt + WorkflowDispatchGrace</c> and reconciling their parents, joins, and workflow completions.
    /// </summary>
    Task<int> SweepExpiredDispatchGraceAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs one bounded pass deleting finished runs older than their retention window. A <see langword="null"/> window
    /// keeps the runs it covers, except that a <see langword="null"/> cron occurrence window applies the general one.
    /// </summary>
    Task<FinishedJobPurgeResult> PurgeFinishedJobsAsync(
        FinishedJobPurgeRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Runs one bounded pass deleting expired finished workflows whose stored <c>PurgeAfter</c> instant has passed on
    /// the store clock.
    /// </summary>
    Task<WorkflowPurgeResult> PurgeExpiredWorkflowsAsync(CancellationToken cancellationToken = default);
}
