// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Checks;
using Headless.Fencing;

namespace Headless.Jobs;

/// <summary>
/// Operational-store SPI for the Jobs scheduler: the durable persistence contract a backend provider (for
/// example a relational store, or the built-in in-memory provider) implements to queue, claim,
/// lease, renew, and terminalize time jobs and cron occurrences. Applications do not call this directly — they
/// schedule work through <c>ITimeJobManager</c> / <c>ICronJobManager</c>, and the scheduler drives this
/// provider. Implementations own the atomicity and ownership fencing described on each member.
/// </summary>
/// <remarks>
/// <para>
/// <b>Provider SPI, not application API.</b> This interface is a service-provider interface: it exists so a
/// storage backend can plug into the Jobs scheduler, and its shape is dictated by what the scheduler loop needs
/// rather than by what application code finds ergonomic. It is <see langword="public"/> because third-party
/// backends must be able to implement it, not because applications are expected to consume it. Application code
/// that calls these members directly bypasses the manager-level validation, coordination, and cache-invalidation
/// that <c>ITimeJobManager</c> / <c>ICronJobManager</c> perform, and is on its own for ownership fencing.
/// </para>
/// <para>
/// <b>Additive-only evolution policy.</b> Expect this interface to grow: the scheduler's needs are still
/// settling, and new capabilities (new sweeps, new projections, new claim shapes) land here first. New members
/// are added as <b>default interface methods</b> wherever a correct — if unoptimized — implementation can be
/// expressed in terms of the members already on this interface, so an existing implementer keeps compiling and
/// keeps working without edits. <see cref="GetCronOccurrenceGraphStatusCountsAsync"/> is the reference example:
/// the default projects through <see cref="GetAllCronJobOccurrencesAsync"/>, and providers override it only to
/// push the aggregation into storage. Where no such fallback exists — anything that requires an atomic,
/// storage-level claim or fence that cannot be composed from existing members without losing atomicity — the
/// member is added as abstract and is a breaking change for implementers, called out in the release notes.
/// Implementers should therefore treat "a new optional member appeared" as the normal case and review each
/// release's notes for the rarer abstract additions. Existing members are not renamed, reordered, or
/// semantically redefined; a semantic change ships as a new member instead.
/// </para>
/// <para>
/// <b>Ownership and fencing vocabulary</b> used throughout the member docs:
/// <list type="bullet">
/// <item><description>
/// <i>Owner</i> — the <c>cluster/node@incarnation</c> identity of the node holding a row, stored as the lease's
/// <see cref="RowLeaseSnapshot.Holder"/>.
/// </description></item>
/// <item><description>
/// <i>Lease</i> — the row's <see cref="RowLeaseSnapshot"/>: a generation every claim draws anew, a state, and the
/// deadline after which another node may reclaim the row. Providers judge the deadline on their own time authority:
/// the injected <see cref="TimeProvider"/> for in-memory storage, the database clock for relational storage. A lease
/// that ends (settled, released, revoked, or abandoned) keeps its holder and deadline for diagnostics.
/// </description></item>
/// <item><description>
/// <i>Claimed row</i> — the <see cref="FencedRow{TKey}"/> a claim hands out (<see cref="JobExecutionState.ClaimedRow"/>):
/// the row id and the generation it was granted. Every write a run makes is fenced on that generation, so a write
/// from an attempt whose lease expired or ended is refused, even when the same owner has since claimed the row
/// again.
/// </description></item>
/// <item><description>
/// <i>Claim owner</i> — the owner stamped on a row when this node claimed it, carried with the run in
/// <see cref="JobExecutionState.ClaimOwner"/> and passed to the owner-fenced members. It outlives the node's live
/// identity, which disappears when the node leaves membership or passes its self-fence deadline.
/// </description></item>
/// <item><description>
/// <i>Completion fence</i> — an update applies only while the claimed row's generation is still the row's live
/// lease: same generation, active, and before its deadline on the store clock. A sweep, cancel, delete, or edit that
/// changes the row ends the lease in the same write, so a late completion cannot clobber it. Settling writes
/// (completion, failure, retry count, progress, release) need only this fence, so a run that finishes after its node
/// left still records its outcome while its lease is live. Writes that extend or start ownership (lease renewal,
/// admission to <c>InProgress</c>) additionally require the node's live identity to equal the claim owner, so a
/// fenced node cannot keep its rows alive.
/// </description></item>
/// <item><description>
/// <i>Acquirable</i> — the row is <c>Idle</c> or <c>Queued</c> and holds no live lease, so this node may claim it.
/// </description></item>
/// </list>
/// </para>
/// <para>
/// <b>Cancellation.</b> Every member honours its <c>cancellationToken</c> and surfaces cancellation as
/// <see cref="OperationCanceledException"/>. Providers do not swallow it, with one exception: an immediate claim
/// (<see cref="AcquireImmediateTimeJobsAsync"/>, <see cref="AcquireImmediateCronOccurrencesAsync"/>) that has already
/// claimed a row returns what it claimed. Storage faults surface as the backing
/// store's own exception type (for example the database driver's <c>DbException</c> for a relational provider);
/// those types are deliberately not named in these docs because this package takes no dependency on any
/// storage stack.
/// </para>
/// </remarks>
public partial interface IJobPersistenceProvider
{
    #region Time_Ticker_Core_Methods

    /// <summary>Atomically inserts or observes a standalone scoped key; an observed generation requests pending-only replacement.</summary>
    Task<JobScheduleResult> ScheduleKeyedTimeJobAsync(
        JobKey key,
        TimeJobEntity job,
        long? expectedGeneration = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically reserves an idempotency key and inserts the job, or observes the live reservation's job ID.
    /// </summary>
    /// <remarks>
    /// Reservation identity is derived from the entity's function, contract version, and final tenant scope
    /// (explicit or ambient-captured — the caller must resolve tenant scope before calling). The entity's
    /// pre-assigned identifier becomes the reserved job ID on creation. When a live reservation exists (its
    /// expiry is in the store's future), nothing is inserted and the stored job ID is returned as
    /// <see cref="JobIdempotencyEnqueueResult.Created"/> = <see langword="false"/>; the payload is not compared.
    /// An expired reservation is atomically replaced by exactly one contender under concurrency. No default
    /// implementation exists because a correct fallback cannot be atomic.
    /// <para>
    /// When <paramref name="seeder"/> is supplied and this call creates the job, call it with the same store instant
    /// that decided the reservation's expiry, set the job's <c>ScheduledAt</c> from it as
    /// <see cref="AddTimeJobsAsync(TimeJobEntity[],TimeJobDueTimeSeeder,CancellationToken)"/> describes, and report that
    /// instant in <see cref="JobIdempotencyEnqueueResult.StoreNow"/>. A dedup hit writes nothing and needs no seed.
    /// </para>
    /// </remarks>
    Task<JobIdempotencyEnqueueResult> AddIdempotentTimeJobAsync(
        TimeJobEntity job,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The job ID of the live reservation <paramref name="idempotencyKey"/> holds for the scope of
    /// <paramref name="job"/> (its function, contract version, and tenant), or <see langword="null"/>. Writes nothing.
    /// </summary>
    /// <remarks>
    /// Judge expiry by the store's clock, as <see cref="AddIdempotentTimeJobAsync"/> does. The scheduler calls it only
    /// when a schedule policy refuses an idempotent enqueue, so that a replay of accepted work returns its job.
    /// </remarks>
    Task<Guid?> FindIdempotentTimeJobIdAsync(
        TimeJobEntity job,
        string idempotencyKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes idempotency reservations whose expiry is in the store's past, so a stream of distinct keys does not
    /// grow the reservation store without bound. The fallback sweep calls it once per fallback interval.
    /// </summary>
    /// <remarks>
    /// Judge expiry by the store's clock, as <see cref="AddIdempotentTimeJobAsync"/> does, and never delete a live
    /// reservation. Deleting an expired one changes no outcome: the next enqueue with that key creates a new job
    /// either way. Delete in bounded batches so one pass never holds a long lock. The default does nothing, which
    /// is correct for a store that keeps no reservations; a store that implements
    /// <see cref="AddIdempotentTimeJobAsync"/> overrides it.
    /// </remarks>
    /// <param name="cancellationToken">Token that aborts the sweep between batches.</param>
    /// <returns>The number of reservations deleted.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> DeleteExpiredIdempotencyReservationsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(0);

    /// <summary>Conditionally cancels only the observed current generation, retaining every generation indefinitely.</summary>
    Task<JobScheduleResult> CancelKeyedTimeJobAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Claims the supplied due time jobs for this node on the main scheduler path: each row that is still
    /// acquirable and unchanged since <paramref name="timeJobs"/> was read is stamped with this node's owner id,
    /// a fresh lease, and <c>Queued</c> status. Idle descendants of a claimed root are claimed alongside it so a
    /// job chain does not fragment across nodes. A row is claimed only when it is due on the store's own clock.
    /// </summary>
    /// <param name="timeJobs">Candidate jobs previously read via <see cref="GetEarliestTimeJobsAsync"/>.</param>
    /// <param name="cancellationToken">Token that aborts the claim sweep between rows.</param>
    /// <returns>
    /// The jobs this node actually won, streamed as each claim commits. Rows lost to a concurrent claimer or
    /// changed since they were read are silently omitted — the caller must execute only what is yielded.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>The caller's entities are mutated in place.</b> The yielded items are the very instances passed in
    /// <paramref name="timeJobs"/>, not copies: on a won row the provider stamps this node's owner id, the granted
    /// lease, <c>Queued</c> status, and the post-claim concurrency token onto the caller's object, and prunes its
    /// child collection to the descendants the claim actually leased. Lost rows are left untouched.
    /// </para>
    /// <para>
    /// The due test is the store's, not the caller's. A row that is not yet due is left untouched even when the
    /// caller's clock says otherwise, so a node whose clock runs ahead cannot claim a job early, and a job never holds
    /// a lease or a cluster-concurrency slot before it is due. A job may start up to one second
    /// before its scheduled instant.
    /// </para>
    /// <para>
    /// A candidate collection therefore belongs to exactly one claim: <b>never share one across concurrent claims
    /// and never reuse one after a claim.</b> The optimistic gate matches on the token each candidate carried when
    /// it was read, so a second claimant reading from a mutated collection would present the winner's refreshed
    /// token and could re-acquire a row that node already owns. Each node peeks through its own
    /// <see cref="GetEarliestTimeJobsAsync"/> call and holds its own instances, which is what makes the gate
    /// arbitrate correctly; re-attempting a sweep requires a fresh peek, not the previous array.
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    IAsyncEnumerable<TimeJobEntity> QueueTimeJobsAsync(
        TimeJobEntity[] timeJobs,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Fallback claim sweep for time jobs the main scheduler path missed: claims acquirable rows whose scheduled
    /// time is more than one second in the past, oldest first, in a capped batch. This is the safety net that
    /// recovers work stranded by a node that dropped out between reading and claiming.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the sweep between rows.</param>
    /// <returns>
    /// The overdue jobs this node actually won, streamed as each claim commits, stamped <c>Queued</c> with a
    /// fresh lease. Rows lost to a concurrent claimer are omitted.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    IAsyncEnumerable<TimeJobEntity> QueueTimedOutTimeJobsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases time jobs this node claimed but will not execute, returning each to <c>Idle</c> with its owner and
    /// lease cleared so another node can pick it up. Used on graceful shutdown and when dispatch is abandoned
    /// after a successful claim.
    /// </summary>
    /// <param name="rows">
    /// The claimed rows to release, each fenced on its own generation. An empty array is a no-op and releases
    /// nothing. Releasable means <c>Queued</c> AND under the given live lease — <c>InProgress</c> work, foreign or
    /// unleased rows, and <c>Idle</c> leased rows (a running chain's claimed descendants) are never matched.
    /// </param>
    /// <param name="claimOwner">
    /// The owner that claimed the rows (<see cref="JobExecutionState.ClaimOwner"/>). The release does not consult the
    /// node's live identity, so a draining node can still hand its claims back after it left membership.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the release.</param>
    /// <returns>
    /// The queued workflow or fan-out members that settled <see cref="JobStatus.Cancelled"/> instead of returning to
    /// <see cref="JobStatus.Idle"/>, or an empty array when none did.
    /// </returns>
    /// <remarks>
    /// Best-effort and silent: rows already terminalized, reclaimed, or owned by another node are skipped, and
    /// the count is not reported.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="rows"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="claimOwner"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CancelledReleasedTimeJob[]> ReleaseAcquiredTimeJobsAsync(
        FencedRow<Guid>[] rows,
        string claimOwner,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Hands a claimed <c>InProgress</c> time job back to <c>Idle</c> without charging its retry budget, for a run the
    /// node chose not to start because the host is stopping gracefully or its pool accepts no work. Owner and lease
    /// are cleared, and <c>RetryCount</c> and <c>ScheduledAt</c> keep their stored values, so the row is due again at
    /// once. A run the stop interrupted, including one waiting between retries, is settled by
    /// <see cref="SettleInterruptedTimeJobAsync"/> instead.
    /// </summary>
    /// <param name="row">
    /// The claimed run (<see cref="JobExecutionState.ClaimedRow"/>). Only an <c>InProgress</c> row whose live lease is
    /// still this generation is released, so a row a peer already reclaimed is left alone.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the release before it starts.</param>
    /// <returns>
    /// The status written (<see cref="JobStatus.Idle"/> when released, or <see cref="JobStatus.Cancelled"/> when a
    /// workflow or fan-out member had <c>CancelRequested</c> set), or <see langword="null"/> when the fence excluded
    /// the row.
    /// </returns>
    /// <remarks>
    /// The write commits even when the host's stop token has fired. It is fenced on the run it releases, so repeating
    /// it after it landed matches no row.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobStatus?> ReleaseInProgressTimeJobAsync(FencedRow<Guid> row, CancellationToken cancellationToken = default);

    /// <summary>
    /// Settles a time job that a graceful host stop interrupted, by the row's <c>OnNodeDeath</c> policy and without
    /// charging its retry budget: <c>Retry</c> → <c>Idle</c> with owner and lease cleared, <c>MarkFailed</c> →
    /// <c>Failed</c>, <c>Skip</c> → <c>Skipped</c>, the last two recording <paramref name="reason"/>.
    /// </summary>
    /// <param name="row">
    /// The claimed run. Only an <c>InProgress</c> row whose live lease is still this generation is settled.
    /// </param>
    /// <param name="reason">The exception message (<c>MarkFailed</c>) or skip reason (<c>Skip</c>) to record.</param>
    /// <param name="retryAfter">
    /// Under <c>Retry</c>, the part of an in-process retry wait the job still owed when the stop caught it, never
    /// negative, or <see langword="null"/> to keep the stored <c>ScheduledAt</c>; ignored by the terminal policies.
    /// The store adds it to its own clock at the write, so the job becomes due after the remaining wait whatever the
    /// settling node's clock says. A store that has no clock of its own adds it to its <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the write before it starts.</param>
    /// <returns>
    /// The status written (<see cref="JobStatus.Idle"/>, <see cref="JobStatus.Failed"/>, <see cref="JobStatus.Skipped"/>,
    /// or <see cref="JobStatus.Cancelled"/> when a workflow or fan-out member had <c>CancelRequested</c> set), or
    /// <see langword="null"/> when the fence excluded the row.
    /// </returns>
    /// <remarks>
    /// Unlike the dead-node and stalled-lease reclaims, this never waits for the lease to lapse and never adds to
    /// <c>RetryCount</c>: the node that ran the job is the one settling it, so the run is known to have stopped. The
    /// write commits even when the host's stop token has fired, and repeating it after it landed matches no row.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retryAfter"/> is negative.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobStatus?> SettleInterruptedTimeJobAsync(
        FencedRow<Guid> row,
        string reason,
        TimeSpan? retryAfter,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Hands a failed <c>InProgress</c> time job back to <c>Idle</c> to wait out a long retry delay in the store
    /// instead of in a worker: <c>RetryCount</c> becomes <paramref name="retryCount"/>, the attempt's lease is
    /// released, and <c>ScheduledAt</c> becomes the store's instant plus <paramref name="retryAfter"/>, so the next claim
    /// runs the retry when it is due. The row's <c>OnNodeDeath</c> policy plays no part: the run is not interrupted,
    /// it failed and has budget left.
    /// </summary>
    /// <param name="row">
    /// The claimed run. Only an <c>InProgress</c> row whose live lease is still this generation is rescheduled, so a
    /// row a peer already reclaimed is left alone.
    /// </param>
    /// <param name="retryCount">The attempts spent so far, the failed one included; never negative.</param>
    /// <param name="retryAfter">
    /// The retry delay, never negative. The store adds it to its own clock at the write, so the retry becomes due
    /// after the delay whatever the writing node's clock says. A store that has no clock of its own adds it to its
    /// <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the write before it starts.</param>
    /// <returns>
    /// The status written (<see cref="JobStatus.Idle"/> when rescheduled, or <see cref="JobStatus.Cancelled"/> when a
    /// workflow or fan-out member had <c>CancelRequested</c> set), or <see langword="null"/> when the fence excluded
    /// the row.
    /// </returns>
    /// <remarks>
    /// The write commits even when the host's stop token has fired, and repeating it after it landed matches no row.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="row"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="retryCount"/> or <paramref name="retryAfter"/> is negative.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobStatus?> RescheduleTimeJobRetryAsync(
        FencedRow<Guid> row,
        int retryCount,
        TimeSpan retryAfter,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reschedules a failed time job as <see cref="RescheduleTimeJobRetryAsync(FencedRow{Guid},int,TimeSpan,CancellationToken)"/>
    /// does, and in the same write records the failed attempt: the run's failure fingerprint becomes
    /// <paramref name="failedAttempt"/>'s, and its open attempt closes with it (or is inserted closed when its open was
    /// lost).
    /// </summary>
    /// <param name="row">The claimed run; see the overload.</param>
    /// <param name="retryCount">The attempts spent so far, the failed one included; never negative.</param>
    /// <param name="retryAfter">The retry delay, never negative; see the overload.</param>
    /// <param name="failedAttempt">
    /// How the failed attempt ended, or <see langword="null"/> to record nothing beyond the reschedule.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the write before it starts.</param>
    /// <returns>
    /// The status written (<see cref="JobStatus.Idle"/> when rescheduled, or <see cref="JobStatus.Cancelled"/> when a
    /// workflow or fan-out member had <c>CancelRequested</c> set), or <see langword="null"/> when the fence excluded
    /// the row.
    /// </returns>
    /// <remarks>
    /// A deferred retry never runs the executor's in-process retry write, so this is the only write that records the
    /// failed attempt. The default ignores <paramref name="failedAttempt"/>, for a provider without attempt history.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="row"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="retryCount"/> or <paramref name="retryAfter"/> is negative.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobStatus?> RescheduleTimeJobRetryAsync(
        FencedRow<Guid> row,
        int retryCount,
        TimeSpan retryAfter,
        JobAttemptEnd? failedAttempt,
        CancellationToken cancellationToken = default
    )
    {
        return RescheduleTimeJobRetryAsync(row, retryCount, retryAfter, cancellationToken);
    }

    /// <summary>
    /// Reads — without claiming — the batch of acquirable time jobs due in the earliest pending one-second
    /// bucket. This is the scheduler's peek: it decides what to attempt next and how long to sleep, and the
    /// scheduler claims the result via <see cref="QueueTimeJobsAsync"/> only once the earliest job is due by the
    /// returned <see cref="EarliestTimeJobs.StoreNow"/>.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// The acquirable jobs whose scheduled time falls inside the earliest pending second, ordered by scheduled time,
    /// with the child hierarchy attached, together with the store instant the read observed;
    /// <see cref="EarliestTimeJobs.Jobs"/> is empty when nothing is due. A provider may return only a bounded page of
    /// that second: the relational providers return at most one claim candidate page, ordered by scheduled time
    /// and then by id. Jobs past the page stay due and a later peek returns them. No ownership or status is mutated, so
    /// two nodes can observe the same batch — the claim step arbitrates.
    /// </returns>
    /// <remarks>
    /// The returned entities are the caller's to own and are consumed destructively by
    /// <see cref="QueueTimeJobsAsync"/>, which mutates them in place. Peek once per claim attempt; do not share the
    /// batch with another claimant or feed it to a second claim.
    /// <para>
    /// <see cref="EarliestTimeJobs.StoreNow"/> must be read in the same statement as the peek, matching
    /// <see cref="CronDispatchCandidates.StoreNow"/>: the caller derives its sleep from it, so a node-clock value
    /// here makes a skewed node oversleep past a job the store already considers due. For the same reason the pending
    /// window must reach back at least one second on the store clock; it may reach further, to rows a node stamped
    /// with its own lagging clock, because the claim still arbitrates every row.
    /// </para>
    /// <para>
    /// The peek omits rows this node already holds. A row the scheduler claimed and dispatched stays <c>Queued</c>
    /// under this node's lease until a worker starts it; peeking it again would admit it to the pool a second time.
    /// The claim keeps accepting such rows, so a node can still re-claim its own rows.
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<EarliestTimeJobs> GetEarliestTimeJobsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a single time job's execution outcome — status, timings, retry count, exception or skip reason —
    /// through the completion fence, persisting only the members named in
    /// <see cref="JobExecutionState.PropertiesToUpdate"/>.
    /// </summary>
    /// <param name="functionContext">
    /// The execution state to stamp; <see cref="JobExecutionState.ClaimedRow"/> selects the row and the generation
    /// the fence requires. The node's live identity is not consulted, so the outcome of a run that finishes after its
    /// node left membership still persists while its lease is live. A terminal status ends the lease as settled in
    /// the same write; a return to <c>Idle</c> releases it.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the update.</param>
    /// <returns>
    /// <c>1</c> when the completion was applied, or <c>0</c> when the fence excluded the row because its lease
    /// expired or ended (a sweep, cancel, or edit), a later claim replaced it, the row no longer exists, or the state
    /// carries no claimed row. <c>0</c> is a normal outcome, not an error — the caller must not retry it as a failure.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> UpdateTimeJobAsync(JobExecutionState functionContext, CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads the serialized request payload for a time job, deserialized by the caller into the function's
    /// declared request type.
    /// </summary>
    /// <param name="id">Identifier of the time job.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// The stored payload bytes, or an <b>empty array</b> when the job carries no payload or does not exist.
    /// Never <see langword="null"/>, and a missing job is not distinguishable from an empty payload.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<byte[]> GetTimeJobRequestAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically requests cooperative cancellation by time-job ID. Idle jobs become terminal Cancelled immediately;
    /// Queued and InProgress jobs retain their status and set <c>CancelRequested</c>. Duplicate, terminal, and unknown
    /// requests return <see langword="false"/> without changing audit state.
    /// </summary>
    /// <param name="jobId">Identifier of the time job to cancel.</param>
    /// <param name="cancellationToken">Token that aborts the cancellation request itself (not the job).</param>
    /// <returns>
    /// <see langword="true"/> when this call was the one that recorded the cancellation request;
    /// <see langword="false"/> when the job is unknown, already terminal, or already had a cancellation recorded.
    /// </returns>
    /// <remarks>
    /// Cancelling an Idle job also propagates down its NON-timed child chain: non-timed children whose run condition
    /// admits a cancelled parent are released to run, and the rest of the non-timed branch is stamped <c>Skipped</c>.
    /// The cancelled parent's <b>timed</b> descendants are reconciled separately via
    /// <see cref="ApplyParentTerminalRunConditionsAsync"/> (the manager drives it right after cancellation so the
    /// released-child scheduler wake is threaded through the same path as the executor/sweep reconcile).
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<bool> RequestTimeJobCancellationAsync(Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels the live fan-out group under <paramref name="fanOutId"/> after the fan-out row itself ended
    /// <c>Succeeded</c> or <c>DueDone</c>, in one transaction that writes the join first and its branches second. Each
    /// group row that is Idle becomes <c>Cancelled</c>; each Queued or InProgress row keeps its status and gets
    /// <c>CancelRequested</c>. A row the cancel ends applies the cancelled-parent rule to its untimed children, as
    /// <see cref="RequestTimeJobCancellationAsync"/> does.
    /// </summary>
    /// <param name="fanOutId">Identifier of the fan-out row, the parent of the join and its branches.</param>
    /// <param name="cancellationToken">Token that aborts the cancellation request itself (not the jobs).</param>
    /// <returns>
    /// Whether the call recorded anything, and the group rows it ended <c>Cancelled</c>. Not accepted when the row is
    /// unknown, did not end <c>Succeeded</c> or <c>DueDone</c>, has no join, or its join already ended or already had a
    /// cancellation recorded with every branch settled the same way.
    /// </returns>
    /// <remarks>
    /// The manager calls it only after <see cref="RequestTimeJobCancellationAsync"/> refused the same id, so a fan-out
    /// row that has not finished keeps the single-row cancel, whose cancelled-parent rule skips the whole group. A
    /// group is live while its join is not terminal. The join is written before the branches so the cancel and a
    /// branch's terminal write never wait on each other's rows in opposite orders. The manager reconciles the timed
    /// children of each ended row with <see cref="ApplyParentTerminalRunConditionsAsync"/> after this commits.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JoinGroupCancellation> RequestJoinGroupCancellationAsync(
        Guid fanOutId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads durable cancellation through the provider's current ownership fence. Returns <see langword="true"/> or
    /// <see langword="false"/> only while this node still owns an InProgress row; <see langword="null"/> means the row
    /// is absent, reclaimed, terminal, or owned by another node.
    /// </summary>
    /// <param name="jobId">Identifier of the running time job to poll.</param>
    /// <param name="cancellationToken">Token that aborts the poll.</param>
    /// <returns>
    /// <see langword="true"/> when cancellation was requested for a row this node still owns and is still running;
    /// <see langword="false"/> when it was not; <see langword="null"/> when the fence does not hold. Callers treat
    /// <see langword="null"/> as lease loss, which is a stronger signal than a plain cancellation request.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<bool?> IsTimeJobCancellationRequestedAsync(Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically moves a <c>Failed</c>, <c>Cancelled</c>, or <c>Skipped</c> standalone time job back to <c>Idle</c>:
    /// <c>RetryCount</c> 0, exception, skip reason, owner, lease, cancellation flag, and run audit cleared, and <c>ScheduledAt</c> set to the store's current
    /// instant so the main peek claims it promptly. Stored <c>Retries</c> and <c>RetryDelays</c> are kept.
    /// <c>TraceParent</c> is replaced with <paramref name="traceParent"/>, because the requeue is the new cause.
    /// </summary>
    /// <param name="jobId">Identifier of the time job to requeue.</param>
    /// <param name="traceParent">W3C <c>traceparent</c> of the requeue request, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Token that aborts the requeue itself.</param>
    /// <returns>
    /// <see cref="JobRequeueOutcome.Requeued"/> when this call moved the row; otherwise the refusal reason. A chain
    /// member (a row with a parent or with children) and a keyed row that is not its key's current generation are
    /// refused. The transition is one conditional write from those states (see <see cref="JobRequeueRules"/>), so of
    /// two concurrent requests at most one moves the row.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobRequeueOutcome> RequeueTimeJobAsync(
        Guid jobId,
        string? traceParent,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reconciles the <b>timed</b> chain descendants (<c>ScheduledAt != null</c>) of parents that have reached a
    /// terminal state — the release/skip half of the timed-descendant gate that the claim paths enforce. For
    /// every idle timed child whose parent is terminal: when its <c>RunCondition</c> matches the parent's terminal
    /// state it is <i>released</i> (a child whose scheduled time already passed is re-stamped to the store's now so the
    /// staleness-filtered main peek claims it promptly); when it does not match it is stamped <c>Skipped</c> together
    /// with its whole subtree. Non-timed descendants are handled by the in-process executor, not here.
    /// </summary>
    /// <param name="parentId">
    /// When non-<see langword="null"/>, only that parent's timed children are reconciled (invoked per-parent right
    /// after a terminal completion). When <see langword="null"/>, every terminal parent's timed children are
    /// reconciled in one set-based pass (invoked after the dead-node / stalled-lease sweeps terminalize parents in
    /// bulk).
    /// </param>
    /// <param name="cancellationToken">Token that aborts the reconcile.</param>
    /// <returns>
    /// The earliest scheduled time among the released children (so the caller can wake the scheduler for it via
    /// <c>IJobsHostScheduler.RestartIfNeeded</c> once the releasing write has committed), or <see langword="null"/>
    /// when nothing was released.
    /// </returns>
    /// <remarks>
    /// Providers that do not implement timed chain descendants may leave the default no-op: the claim gate alone still
    /// prevents a timed child from running before its parent, but a non-matching timed child would then stay idle
    /// until <see cref="SkipStrandedTimedChildrenAsync"/> or a fallback sweep reaches it.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<DateTimeOffset?> ApplyParentTerminalRunConditionsAsync(
        Guid? parentId,
        CancellationToken cancellationToken = default
    ) => Task.FromResult<DateTimeOffset?>(null);

    /// <summary>
    /// Releases the fan-out join under <paramref name="fanOutId"/> after one of its branches reached a terminal
    /// state: when the join is idle, its fan-out node matched its run condition, no branch of its group is still
    /// waiting or running, and its scheduled time passed, re-stamp it to the store's now so the main peek claims it
    /// promptly. Touches no other row.
    /// </summary>
    /// <param name="fanOutId">Identifier of the fan-out node, the parent of the branch that finished.</param>
    /// <param name="cancellationToken">Token that aborts the release.</param>
    /// <returns>The join's scheduled time when it is now claimable, or <see langword="null"/>.</returns>
    /// <remarks>
    /// The default runs <see cref="ApplyParentTerminalRunConditionsAsync"/> for the fan-out node, which is correct when
    /// that reconcile applies the join's group check to its release, but also re-stamps the node's other idle children.
    /// A provider that leaves both as no-ops relies on its fallback claim to pick the join up.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<DateTimeOffset?> ReleaseCompletedJoinAsync(Guid fanOutId, CancellationToken cancellationToken = default) =>
        ApplyParentTerminalRunConditionsAsync(fanOutId, cancellationToken);

    /// <summary>
    /// The skip-only half of <see cref="ApplyParentTerminalRunConditionsAsync"/>, run as a poll-time safety net: for
    /// every idle timed child whose parent reached a <b>non-matching</b> terminal state, stamps it (and its subtree)
    /// <c>Skipped</c>, so a terminalization path that never invoked the per-parent reconcile can never permanently
    /// strand a timed child. It <b>never</b> releases a child — it cannot make one eligible early.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the sweep.</param>
    /// <returns>The number of rows stamped <c>Skipped</c>.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> SkipStrandedTimedChildrenAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

    /// <summary>
    /// Durably skips every eligible <c>Idle</c> descendant (timed or untimed, fan-out branches and joins included)
    /// beneath already-<see cref="JobStatus.Skipped"/> parent rows <paramref name="skippedParentIds"/>, persisting
    /// <paramref name="reason"/> and invoking the pruning hook inside the same write. Pruning stops at independent
    /// timed children whose <see cref="TimeJobEntity.RunCondition"/> is <see langword="null"/> or
    /// <see cref="RunCondition.InProgress"/> (preserving those children and their subtrees). Eligible <c>Idle</c>
    /// descendants may have their leases revoked by the direct cascade.
    /// </summary>
    /// <param name="skippedParentIds">Identifiers of rows already marked <see cref="JobStatus.Skipped"/>.</param>
    /// <param name="reason">The skip reason persisted on each pruned descendant.</param>
    /// <param name="cancellationToken">Token that aborts the prune.</param>
    /// <returns>The number of descendant rows stamped <see cref="JobStatus.Skipped"/>.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> CascadeSkipDescendantsAsync(
        Guid[] skippedParentIds,
        string reason,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Bounded sweep that finishes skip cascades interrupted by a crash: skips up to <paramref name="maxBatchSize"/>
    /// eligible <c>Idle</c> rows (timed or untimed, fan-out branches and joins included) whose parent is already
    /// <see cref="JobStatus.Skipped"/>, persisting a skip reason on each row and invoking the pruning hook. Preserves
    /// independent timed children whose <see cref="TimeJobEntity.RunCondition"/> is <see langword="null"/> or
    /// <see cref="RunCondition.InProgress"/> (and their subtrees) as well as rows holding a live lease. Also brings
    /// forward ready workflow completion rows for affected workflows.
    /// </summary>
    /// <param name="maxBatchSize">Maximum number of rows to skip in this pass; must be positive.</param>
    /// <param name="cancellationToken">Token that aborts the sweep.</param>
    /// <returns>The number of rows stamped <see cref="JobStatus.Skipped"/> in this pass.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxBatchSize"/> is not positive.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> FinishInterruptedSkipCascadesAsync(int maxBatchSize, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies <paramref name="functionContext"/> to the claimed time jobs whose live lease is still the given
    /// generation and returns the IDs that were actually stamped. Callers must execute only the returned IDs.
    /// </summary>
    /// <param name="rows">The claimed rows to stamp with the shared execution state, each fenced on its generation.</param>
    /// <param name="functionContext">
    /// The state to apply to every listed job; only the members named in
    /// <see cref="JobExecutionState.PropertiesToUpdate"/> are persisted. A state with no claim owner stamps nothing.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the batch.</param>
    /// <returns>
    /// The ids of <paramref name="rows"/> that passed the fence, in no guaranteed order. Empty when none survived. A
    /// replayed end (a terminal status, <c>Idle</c>, or a lock release from the generation that already ended the
    /// claim that way) is included, and writes nothing.
    /// </returns>
    /// <remarks>
    /// This is also the claim-to-start recheck. When <paramref name="functionContext"/> carries an
    /// <c>InProgress</c> status the row must additionally still be <c>Queued</c>, so a duplicate scheduler
    /// wrapper cannot re-validate a job that is already running, and the node's live identity must equal the claim
    /// owner, so a node that left membership never starts work it claimed earlier.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<Guid[]> UpdateTimeJobsWithUnifiedContextAsync(
        FencedRow<Guid>[] rows,
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Claims specific time jobs for immediate out-of-band execution — the on-demand "run this now" path — taking
    /// them straight to <c>InProgress</c> with a fresh lease rather than through the <c>Queued</c> hand-off.
    /// </summary>
    /// <param name="ids">
    /// The jobs to claim. An empty array returns an empty result without touching storage.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the claim.</param>
    /// <returns>
    /// Only the jobs this node actually claimed, with unscheduled children attached for chain execution. Rows that
    /// were not acquirable — terminal, leased by another node, or not yet due on the store's clock — are omitted, so
    /// an empty result means the request was fully lost and nothing should be executed.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The caller asks for every run-now root it wrote, for a delayed root whose delay its monotonic clock says has
    /// elapsed since the write, and for an absolute root due on its own clock; the store applies the same due test as
    /// <see cref="QueueTimeJobsAsync"/>, on its own clock, and leaves a row that is not yet due untouched for the
    /// scheduler's claim. A node whose clock runs ahead therefore cannot start a scheduled job early through enqueue.
    /// </para>
    /// <para>
    /// The relational provider returns empty when coordination membership is not established, because it has no
    /// owner identity to stamp.
    /// </para>
    /// <para>
    /// A claim of many rows may commit in several steps. Once a row is claimed, a cancellation, or a store fault on a
    /// later step, ends the claim and returns the rows claimed so far instead of throwing, so the caller can run them or
    /// release them.
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was signalled before any row was claimed.
    /// </exception>
    Task<TimeJobEntity[]> AcquireImmediateTimeJobsAsync(Guid[] ids, CancellationToken cancellationToken = default);

    /// <summary>
    /// Slides the running time job's lease deadline to <c>now + LeaseDuration</c> on the store clock while the node's
    /// live identity equals <paramref name="claimOwner"/> and the row is still running under the claimed generation
    /// (#316), and reads its durable <c>CancelRequested</c> flag in the same statement.
    /// </summary>
    /// <param name="row">The claimed row whose lease is being renewed (<see cref="JobExecutionState.ClaimedRow"/>).</param>
    /// <param name="claimOwner">The owner that claimed the row (<see cref="JobExecutionState.ClaimOwner"/>).</param>
    /// <param name="slideDescendants">
    /// Whether to slide claimed non-timed descendants beneath <paramref name="row"/> after renewal succeeds. Pass
    /// <see langword="false"/> for leaf jobs so renewal costs a single store statement.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the renewal.</param>
    /// <returns>
    /// A <see cref="JobLeaseRenewalResult"/> whose <see cref="JobLeaseRenewalResult.Renewed"/> is <see langword="true"/>
    /// when renewed, reporting <see cref="JobLeaseRenewalResult.CancellationRequested"/>,
    /// <see cref="JobLeaseRenewalResult.DeadlineExpired"/>, and <see cref="JobLeaseRenewalResult.HasWorkflowDeadline"/>
    /// atomically from the same store operation; or <see cref="JobLeaseRenewalResult.Lost"/> when the lease expired or
    /// ended, a later claim replaced it, or the node has no live identity or a different one (it left membership,
    /// passed its self-fence deadline, or restarted as a new incarnation).
    /// </returns>
    /// <remarks>
    /// Renewal slides a <b>running</b> lease only. Extending an <c>Idle</c> or <c>Queued</c> row would read as
    /// "lease held" and suppress cancel-on-loss, so those rows must return <see cref="JobLeaseRenewalResult.Lost"/>.
    /// The live-identity check is what stops a fenced node keeping its rows alive: renewing on the claim owner alone
    /// would let it. This UPDATE is itself the loss and cancellation detector — implementations must not answer from
    /// separate queries.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="claimOwner"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobLeaseRenewalResult> RenewTimeJobLeaseAsync(
        FencedRow<Guid> row,
        string claimOwner,
        bool slideDescendants = true,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Stores the running time job's latest progress report, stamping <c>ProgressUpdatedAt</c> with the store's clock.
    /// Only an <c>InProgress</c> row whose live lease is still the claimed generation is written, so a run that lost
    /// the lease cannot overwrite the next attempt's progress.
    /// </summary>
    /// <param name="row">The claimed running job (<see cref="JobExecutionState.ClaimedRow"/>).</param>
    /// <param name="progress">The report to store; it replaces the stored percent and message whole.</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>
    /// <see langword="true"/> when the row was written; <see langword="false"/> when it is not running under
    /// <paramref name="row"/>'s live generation.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<bool> UpdateTimeJobProgressAsync(
        FencedRow<Guid> row,
        JobProgress progress,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reclaims time jobs stuck <c>InProgress</c> whose lease lapsed on the store clock, independent of
    /// node death (#316 — the gap-closer). Applies the same per-<c>OnNodeDeath</c> transitions as the dead-node
    /// sweep: <c>Retry</c> → released to <c>Idle</c> (re-claimable), <c>MarkFailed</c> → <c>Failed</c>, <c>Skip</c> →
    /// <c>Skipped</c>. A healthy renewing job keeps a future lease and is never matched. Every transition ends the
    /// lapsed lease as abandoned in the same write, so the stalled attempt's late completion is refused. Returns the
    /// rows moved, by transition. A released chain descendant with no scheduled time and a parent-terminal run
    /// condition gets the store's now as its scheduled time, because no claim selects an untimed row once the claim
    /// that would have run it in-tree is gone. Also settles any <c>Idle</c> untimed child of an already-terminal
    /// parent whose claim lapsed or was released (leaving live child claims and never-claimed
    /// <see cref="RowLeaseState.Idle" /> rows untouched, and without incrementing <see cref="JobReclaimCounts" />):
    /// parent-terminal-gated children get the store's now as their scheduled time with any expired active lease
    /// abandoned, and ungated children are skipped with their subtrees.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the sweep.</param>
    /// <returns>The rows this sweep moved, by transition; all zero when nothing had stalled.</returns>
    /// <remarks>
    /// Deliberately <b>not</b> owner-scoped: the trigger is a lapsed lease on any node, not a declared node death,
    /// which is what makes this the gap-closer for a node that vanished without being marked dead. Failed and
    /// skipped rows are stamped with a lease-lapse reason for diagnostics.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobReclaimCounts> ReclaimStalledTimeJobsAsync(CancellationToken cancellationToken = default);

    #endregion

    #region Cron_Ticker_Core_Methods

    /// <summary>
    /// Reconciles the complete set of cron definitions one seed owner declares into durable storage: inserts a row for
    /// each new entry, restores the expression and zone of an existing entry's row when they differ, restores the
    /// payload and contract version of an entry that carries a <see cref="CronSeedDefinition.RequestHash"/> when they
    /// drifted, and removes the owner's previously seeded rows that the set no longer contains. Removed rows with an
    /// InProgress occurrence are retired until no occurrence is running. Any restore bumps the row's revision and
    /// resets its schedule position.
    /// </summary>
    /// <param name="seedOwner">
    /// The seed owner. Only rows whose marker starts with this owner's prefix are matched or deleted, so apps sharing
    /// one store with distinct owners never touch each other's rows.
    /// </param>
    /// <param name="cronJobs">Every entry the owner declares, each with its deterministic id and owned marker.</param>
    /// <param name="cancellationToken">Token that aborts the migration.</param>
    /// <returns>A task that completes when the seed reconciliation has been persisted.</returns>
    /// <remarks>
    /// Rows are matched by the entry's id, never by function, so a re-seed updates the same row rather than inserting
    /// a duplicate, concurrent seeding by several nodes converges on one row, and a runtime row of the same function
    /// is never adopted. The relational provider treats a lost insert race as benign: the winner's row stands, so the
    /// redundant insert is discarded and logged at <c>Debug</c> rather than thrown. Cron definitions created by the
    /// application at runtime carry no seed marker and are never touched by this reconciliation. Policies are written
    /// only when a row is created. An operator's pause on a live seeded row is preserved. An existing row that names
    /// another job than its entry is restored to the entry's job, payload, and contract version.
    /// <para>
    /// For each owned row missing from the set, delete Idle and Queued occurrences first. If an InProgress occurrence
    /// remains, or a workflow the definition started is unfinished, preserve the definition, running occurrences, and
    /// terminal history. Retire the definition by setting
    /// IsPaused to true, refreshing UpdatedAt, and changing its marker to
    /// <c>headless.jobs.seed:{owner}:retired:{kind}:{name}</c> without changing its id. Otherwise delete the definition
    /// and all remaining occurrences. Retired markers retain the owner prefix, so a later seed deletes retired rows
    /// once no occurrence is InProgress and no workflow is unfinished. Re-declaring an entry whose row carries that entry's retired marker restores
    /// the live marker and unpauses it through the full restore path, even without schedule or payload drift. That
    /// restore also retires pending occurrences. It does not unpause a normal live seeded row.
    /// </para>
    /// <para>
    /// The seed validates the set before this call: the owner is not blank and has no <c>:</c>, every entry's marker
    /// starts with the owner's prefix, and no two entries share an id. An implementation can rely on those rules and
    /// need not check them again.
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task MigrateDefinedCronJobsAsync(
        string seedOwner,
        CronSeedDefinition[] cronJobs,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Loads every cron definition so the scheduler can compute the next occurrence for each expression. This is
    /// the hottest read on the cron path — it runs on every scheduler tick.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>All cron definitions currently stored; empty when none are defined.</returns>
    /// <remarks>
    /// Because of its tick-rate call frequency the relational provider serves this from the configured
    /// <c>ICache</c> when one is registered, and invalidates that entry from every cron write path. A provider
    /// that caches must never persist a <see langword="null"/> or empty entry: an empty hit is indistinguishable
    /// from a genuinely empty cron table and would silently suspend all cron scheduling until the entry expires.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CronJobEntity[]> GetAllCronJobExpressionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the earliest non-paused, activation-eligible cron definitions by dispatch projection, together with the
    /// store's own instant. This is the scheduler's selection path: an indexed range scan replacing the
    /// load-every-definition-and-evaluate-every-expression walk that previously ran on every node at every wake.
    /// </summary>
    /// <param name="limit">Maximum definitions to return. The caller needs the earliest instant and its ties, not a page.</param>
    /// <param name="after">
    /// Resume position from a previous read, or <see langword="null"/> to start at the earliest projection. Only
    /// definitions ordering strictly after it are returned.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// The earliest definitions ordered by projection with the store instant they were read against, or
    /// <see langword="null"/> when no selectable definition exists — the scheduler then has no cron work to wake for.
    /// </returns>
    /// <remarks>
    /// Deliberately NOT filtered to due definitions: the scheduler also needs the earliest projection to know how long
    /// to sleep when nothing is due yet. The caller decides due-ness by comparing against the returned store instant —
    /// a store-side decision, since both values come from one server snapshot.
    /// <para>
    /// Unlike <see cref="GetAllCronJobExpressionsAsync"/> this must not be served from a cache. It carries the schedule
    /// position, which every advance moves; a cached projection would hand the scheduler a watermark that has already
    /// been superseded and make every advance lose its fence.
    /// </para>
    /// <para>
    /// <paramref name="after"/> must be applied INSIDE the query, before the <paramref name="limit"/> truncation, and
    /// against the same ordering the result is sorted by. A provider that instead truncates first and drops the
    /// resumed rows afterwards satisfies the signature but not the contract: it returns a short page whose contents
    /// never move past the definitions the caller already rejected, so a caller excluding more definitions than one
    /// page holds would never reach a healthy later one (#830).
    /// </para>
    /// A non-null fingerprint retry boundary is a durable activation quarantine, even after its timestamp expires.
    /// Only a successful sweep rebase or an explicit schedule correction clears it, so deferred invalid definitions
    /// must never reach dispatch directly.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CronDispatchCandidates?> GetEarliestCronDispatchCandidatesAsync(
        int limit,
        CronDispatchCandidateCursor? after = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Compare-and-advances one cron definition's schedule position: the watermark recording the instant through
    /// which its schedule has been reconciled, and the projection of the first occurrence after it. Returns the
    /// committed position and the store's own clock, or <see langword="null"/> when the advance lost its fence.
    /// </summary>
    /// <param name="advance">The observed position to advance from and the position to persist.</param>
    /// <param name="cancellationToken">Token that aborts the advance.</param>
    /// <returns>
    /// The persisted watermark, the persisted projection, and the store instant; <see langword="null"/> when no row
    /// matched — the definition was concurrently advanced, its revision moved, it is paused, or (when
    /// <see cref="CronScheduleAdvance.RequireProjectionDue"/> is set) the store does not consider it due.
    /// </returns>
    /// <remarks>
    /// This is the single write through which a definition's schedule position moves, and it is the mechanism that
    /// makes missed occurrences detectable: the watermark states what was <i>accounted for</i>, so it stays true when
    /// a rule change invalidates the derived projection, and a skip advances it without anything firing.
    /// <para>
    /// Losing the fence is ordinary, not exceptional. On an N-node cluster every node but one loses each race and
    /// must complete without an exception and without a failed insert.
    /// </para>
    /// <para>
    /// Relational providers must express this as a single atomic statement with the store's clock <i>inside</i> it,
    /// never sampled into a parameter, and must not wrap it in an explicit transaction — PostgreSQL freezes
    /// <c>now()</c> at transaction open, which would make the returned instant stale by the transaction's age. The
    /// in-memory provider uses its injected <c>TimeProvider</c> as the coherent single-process authority. This is the
    /// framework's temporal-authority rule: an instant written by one node and evaluated by another comes from the
    /// store's clock, never from a host clock.
    /// </para>
    /// This position-only primitive is for initialization and rebase transitions that intentionally produce no
    /// occurrence. Due dispatch must use <see cref="MaterializeCronScheduleOccurrenceAsync"/> so a position can never
    /// commit without its durable occurrence outcome.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CronScheduleAdvanceResult?> AdvanceCronScheduleAsync(
        CronScheduleAdvance advance,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically advances one due cron schedule position and materializes or recognizes the occurrence that accounts
    /// for the reconciled instant.
    /// </summary>
    /// <param name="materialization">The expected position transition and its exact occurrence instant.</param>
    /// <param name="cancellationToken">Token that aborts the transition before it commits.</param>
    /// <returns>
    /// An explicit durable outcome. A lost fence or future projection changes nothing; every successful position
    /// advance is committed with either a new Idle occurrence or a recognized existing occurrence.
    /// </returns>
    /// <remarks>
    /// The occurrence-key arbitration and position write are one provider-owned transaction or critical section.
    /// New occurrences commit as Idle with no owner or lease. A later claim operation applies store-time ownership.
    /// This operation always requires the persisted projection to equal the requested occurrence instant and be due
    /// by the provider's time authority; <see cref="CronScheduleAdvance.RequireProjectionDue"/> cannot disable that
    /// invariant for materialization.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <see cref="CronScheduleMaterialization.ScheduledAt"/> does not equal the advance's reconciled instant.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CronScheduleMaterializationResult> MaterializeCronScheduleOccurrenceAsync(
        CronScheduleMaterialization materialization,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Applies a recovery policy to a definition whose watermark fell behind: resolves the occurrences already sitting
    /// in the missed window, materializes the policy's run or none, and carries the watermark to the recovery instant.
    /// Returns <see langword="null"/> when the advance fence was lost and nothing was written.
    /// </summary>
    /// <param name="request">The observed position to recover from, the policy, and the recovery instant.</param>
    /// <param name="cancellationToken">Token that aborts the recovery.</param>
    /// <returns>What the recovery did, or <see langword="null"/> when another node recovered first.</returns>
    /// <remarks>
    /// Fenced by the same compare-and-advance as ordinary dispatch, so concurrent nodes recovering the same backlog
    /// produce exactly one winner and the loser writes nothing.
    /// <para>
    /// Unlike the ordinary advance this is expected to be one <b>transaction</b>, not one statement: the occurrence
    /// resolution and the watermark move must not interleave, or a crash between them leaves the backlog partly
    /// resolved with the watermark already past it. That is safe here specifically because
    /// <see cref="CronRecoveryRequest.RecoveredThrough"/> is a caller-supplied store instant rather than a live
    /// clock read, so no database-clock expression is frozen at transaction open.
    /// </para>
    /// <para>
    /// Occurrence resolution follows the not-yet-executing boundary the pause path already uses. An <c>Idle</c> or
    /// <c>Queued</c> row in the window is the policy's to resolve — repurposed as the coalesced run with its ownership
    /// revoked so its former owner's in-progress stamp fails and it drops the row, or transitioned to skipped. An
    /// <c>InProgress</c> or terminal row is stepped past untouched, and its instant is never duplicated: an occurrence
    /// already running or already finished has accounted for that instant.
    /// </para>
    /// <para>
    /// Bounded-prefix selection is part of the contract, not a provider detail. When
    /// <see cref="CronRecoveryRequest.Policy"/> is <see cref="MissedRunPolicy.Coalesce"/>,
    /// <see cref="CronRecoveryRequest.EvaluationSaturated"/> is <see langword="true"/>, and the coalesce walk over
    /// <see cref="CronRecoveryRequest.MissedInstants"/> produces no run because every examined instant is already
    /// accounted for, the provider MUST persist <see cref="CronRecoveryRequest.BoundedProgressThrough"/> and
    /// <see cref="CronRecoveryRequest.NextDueAfterBoundedProgress"/> as the new watermark and projection, NOT
    /// <see cref="CronRecoveryRequest.RecoveredThrough"/> and <see cref="CronRecoveryRequest.NextDueAt"/>. The
    /// evaluation ceiling truncated the walk, so carrying the watermark to the full recovery instant would step past
    /// a tail this pass never examined and nothing would revisit it; stopping at the examined prefix leaves that tail
    /// for a later recovery pass.
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CronRecoveryResult?> ApplyCronRecoveryAsync(
        CronRecoveryRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads definitions whose persisted evaluation fingerprint differs from the fingerprints in <paramref name="request"/>,
    /// independently of whether their projection is due.
    /// </summary>
    /// <param name="request">Known fingerprints and the bounded snapshot/keyset continuation to read.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>Candidate definitions with their store instant and continuation state; candidates are empty when none.</returns>
    /// <remarks>
    /// Selection is deliberately the OPPOSITE criterion from dispatch. A rule change that moves an occurrence
    /// <i>earlier</i> is hidden behind the stale later projection, so a sweep keyed on due-ness would never see the
    /// definitions that most need rebasing — which is why this is its own read and its own hosted service rather than
    /// a branch inside the scheduler loop.
    /// When <see cref="CronFingerprintSweepRequest.AllowWrap"/> is enabled, a provider may use remaining page capacity
    /// for one bounded read from the beginning of the snapshot. It sets <see cref="CronFingerprintSweepPage.Wrapped"/>
    /// only when that wrap opportunity was consumed; a full forward page that merely detects wrapped lookahead keeps
    /// it <see langword="false"/> so the continuation page can return that candidate.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CronFingerprintSweepPage> GetStaleFingerprintDefinitionsAsync(
        CronFingerprintSweepRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically records a deterministic fingerprint-evaluation failure and a provider-time exponential retry
    /// boundary. Returns <see langword="false"/> when the definition position changed first; a lost fence changes no
    /// defer fields.
    /// </summary>
    /// <param name="request">Observed definition state and the provider-time retry delay to record.</param>
    /// <param name="cancellationToken">Token that aborts the fenced update.</param>
    /// <returns><see langword="true"/> when the defer state was recorded; otherwise <see langword="false"/>.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<bool> DeferStaleFingerprintDefinitionAsync(
        CronFingerprintDeferRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Recovers the time jobs held by a node that coordination has declared dead, applying each row's
    /// <c>OnNodeDeath</c> policy: <c>Retry</c> → released to <c>Idle</c>, <c>MarkFailed</c> → <c>Failed</c>,
    /// <c>Skip</c> → <c>Skipped</c>. A released chain descendant with no scheduled time and a parent-terminal run
    /// condition gets the store's now as its scheduled time, as <see cref="ReclaimStalledTimeJobsAsync"/> does.
    /// </summary>
    /// <param name="instanceIdentifier">
    /// The dead node's <c>cluster/node@incarnation</c> owner identity. Only rows owned by exactly this identity are
    /// considered, so a restarted node's new incarnation is never swept by its predecessor's cleanup.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the sweep.</param>
    /// <returns>The rows moved, by transition; all zero when the dead node held nothing recoverable.</returns>
    /// <remarks>
    /// <c>Idle</c> and <c>Queued</c> rows are reclaimed immediately — they were never executing, so nothing can be
    /// in flight. <c>InProgress</c> rows are reclaimed only once their lease has also lapsed, so a job that is
    /// genuinely still running survives a transient membership blip and is left to
    /// <see cref="ReclaimStalledTimeJobsAsync"/> if it truly died.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobReclaimCounts> ReleaseDeadNodeTimeJobResourcesAsync(
        string instanceIdentifier,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the distinct owner identities currently stamped on non-terminal (<c>Idle</c>/<c>Queued</c>/
    /// <c>InProgress</c>) time jobs and cron occurrences. The orphaned-owner sweep diffs this set against the
    /// coordination liveness snapshot to recover rows whose owner identity can no longer be observed at all —
    /// a superseded incarnation (its successor's registration instantly removes it from every snapshot, so it
    /// is never classified <c>Dead</c>) or a dead identity already pruned past its retention window. Rows with
    /// a <see langword="null"/> scheduled time (non-timed chain descendants) are matched by no other sweep in that state.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>Distinct non-null owner identity strings; empty when nothing is stamped.</returns>
    /// <remarks>
    /// Default implementation returns an empty set, which safely disables the orphaned-owner sweep for a
    /// provider that has not opted in; durable providers should override with a storage-side distinct query.
    /// A provider may leave out a row another transaction has locked: the sweep acts only on returned owners, so a
    /// missing one waits for the next sweep.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<string[]> GetActiveOwnerIdsAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Array.Empty<string>());
    }

    #endregion

    #region Cron_TickerOccurrence_Core_Methods

    /// <summary>
    /// Reads — without claiming — the single earliest acquirable occurrence within the main scheduler's
    /// one-second window, restricted to the supplied cron definitions. The cron counterpart of
    /// <see cref="GetEarliestTimeJobsAsync"/>: the scheduler uses it to decide what to attempt next.
    /// </summary>
    /// <param name="ids">
    /// Cron definition identifiers to restrict the search to. An empty array searches all definitions on
    /// providers that support it.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// The earliest acquirable occurrence with its cron definition attached, or <see langword="null"/> when
    /// nothing is available in the window. <b>The return is nullable in practice despite the non-nullable
    /// declared type</b> — this is a known wart in the current SPI shape; callers must null-check.
    /// </returns>
    /// <remarks>
    /// The scheduler reads only scheduling fields from the result, so a provider may leave the occurrence's
    /// <c>Request</c> payload unloaded; read it with <see cref="GetCronJobOccurrenceRequestAsync"/>.
    /// Heavily overdue occurrences are excluded here by design; they are recovered by
    /// <see cref="QueueTimedOutCronJobOccurrencesAsync"/>. The relational provider also returns
    /// <see langword="null"/> when coordination membership is not established.
    /// <para>
    /// The peek omits occurrences this node already holds under a live lease. A claimed occurrence stays
    /// <c>Queued</c> until a worker starts it; peeking it again would re-claim it and admit it to the pool once per
    /// scheduler poll. <see cref="QueueCronJobOccurrencesAsync"/> keeps accepting such rows, so a node can still
    /// re-claim its own occurrences.
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CronJobOccurrenceEntity> GetEarliestAvailableCronOccurrenceAsync(
        Guid[] ids,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Claims occurrences due at one scheduled instant, reusing their durable identities and stamping this node's
    /// owner id, a fresh lease, and <c>Queued</c> status. Direct SPI callers may omit an occurrence identity to retain
    /// compatibility materialization behavior; the scheduler always materializes atomically with the position first.
    /// </summary>
    /// <param name="cronJobOccurrences">
    /// The scheduled instant (<c>Key</c>) and the cron definitions due at it (<c>Items</c>), each carrying the
    /// definition's node-death policy and, when known, the identity of the already-created occurrence row.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the sweep between definitions.</param>
    /// <returns>
    /// The occurrences this node actually created or won, streamed as each write commits. Rows lost to a
    /// concurrent scheduler are omitted.
    /// </returns>
    /// <remarks>
    /// Creation is deduplicated at the storage level by <c>(ScheduledAt, CronJobId)</c> rather than by a coarse
    /// distributed lock — storage dedup is the correctness boundary, and a lock would only serialize independent
    /// occurrences. The node-death policy is re-stamped from the definition on every claim so a policy change
    /// takes effect on re-queue instead of being pinned at row creation.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    IAsyncEnumerable<CronJobOccurrenceEntity> QueueCronJobOccurrencesAsync(
        (DateTimeOffset Key, JobManagerDispatchContext[] Items) cronJobOccurrences,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Fallback claim sweep for cron occurrences the main scheduler path missed: claims acquirable occurrences
    /// whose scheduled time is more than one second in the past, oldest first, in a capped batch. The cron
    /// counterpart of <see cref="QueueTimedOutTimeJobsAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the sweep between rows.</param>
    /// <returns>
    /// The overdue occurrences this node actually won, streamed as each claim commits, stamped <c>Queued</c> with
    /// a fresh lease.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    IAsyncEnumerable<CronJobOccurrenceEntity> QueueTimedOutCronJobOccurrencesAsync(
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Writes a single cron occurrence's execution outcome through the completion fence — the cron mirror of
    /// <see cref="UpdateTimeJobAsync"/> — persisting only the members named in
    /// <see cref="JobExecutionState.PropertiesToUpdate"/>.
    /// </summary>
    /// <param name="functionContext">
    /// The execution state to stamp; <see cref="JobExecutionState.JobId"/> selects the occurrence row and
    /// <see cref="JobExecutionState.ClaimOwner"/> is the owner the fence requires.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the update.</param>
    /// <returns>
    /// <c>1</c> when the completion was applied, or <c>0</c> when the fence excluded the row because the owner is
    /// foreign, the status is already terminal, or the state carries no claim owner. The count deliberately mirrors
    /// <see cref="UpdateTimeJobAsync"/> so the cron fence is observable and testable rather than silent.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> UpdateCronJobOccurrenceAsync(
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Releases cron occurrences this node claimed but will not execute, returning each to <c>Idle</c> with its
    /// owner and lease cleared. The cron mirror of <see cref="ReleaseAcquiredTimeJobsAsync"/>.
    /// </summary>
    /// <param name="rows">
    /// The claimed occurrences to release, each fenced on its generation. An empty array is a no-op and releases
    /// nothing. <c>InProgress</c>, foreign, unleased, and <c>Idle</c> leased rows are never matched.
    /// </param>
    /// <param name="claimOwner">
    /// The owner that claimed the occurrences (<see cref="JobExecutionState.ClaimOwner"/>); see
    /// <see cref="ReleaseAcquiredTimeJobsAsync"/>.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the release.</param>
    /// <returns>A task that completes when the release has been applied.</returns>
    /// <remarks>
    /// Best-effort and silent: rows already terminalized, reclaimed, or foreign-owned are skipped and the count is
    /// not reported.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="rows"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="claimOwner"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task ReleaseAcquiredCronJobOccurrencesAsync(
        FencedRow<Guid>[] rows,
        string claimOwner,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Hands a started cron occurrence back to <c>Idle</c> without charging its retry budget. The cron mirror of
    /// <see cref="ReleaseInProgressTimeJobAsync"/>; the occurrence keeps its scheduled time, which identifies it.
    /// </summary>
    /// <param name="row">
    /// The claimed run. Only an <c>InProgress</c> row whose live lease is still this generation is released.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the release before it starts.</param>
    /// <returns><c>1</c> when the row was released; <c>0</c> when the fence excluded it.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> ReleaseInProgressCronJobOccurrenceAsync(
        FencedRow<Guid> row,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Settles a cron occurrence that a graceful host stop interrupted, by its <c>OnNodeDeath</c> policy and without
    /// charging its retry budget. The cron mirror of <see cref="SettleInterruptedTimeJobAsync"/>; a <c>Skip</c>
    /// settlement also marks the occurrence's instant accounted for, as the dead-node sweep does.
    /// </summary>
    /// <param name="row">
    /// The claimed run. Only an <c>InProgress</c> row whose live lease is still this generation is settled.
    /// </param>
    /// <param name="reason">The exception message (<c>MarkFailed</c>) or skip reason (<c>Skip</c>) to record.</param>
    /// <param name="cancellationToken">Token that aborts the write before it starts.</param>
    /// <returns><c>1</c> when the row was settled; <c>0</c> when the fence excluded it.</returns>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> SettleInterruptedCronJobOccurrenceAsync(
        FencedRow<Guid> row,
        string reason,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Loads the serialized request payload for a cron occurrence. Occurrences carry no payload of their own — the
    /// payload lives on the owning cron definition, and this member resolves it through that relationship.
    /// </summary>
    /// <param name="jobId">Identifier of the cron <i>occurrence</i> (not of the cron definition).</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// The owning definition's payload bytes, or an <b>empty array</b> when there is no payload or the occurrence
    /// does not exist. Never <see langword="null"/>.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<byte[]> GetCronJobOccurrenceRequestAsync(Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies <paramref name="functionContext"/> to still-owned cron occurrences and returns the IDs that were
    /// actually stamped. Callers must execute only the returned IDs.
    /// </summary>
    /// <param name="rows">The claimed occurrences to stamp with the shared execution state, each fenced on its generation.</param>
    /// <param name="functionContext">
    /// The state to apply to every listed occurrence; only the members named in
    /// <see cref="JobExecutionState.PropertiesToUpdate"/> are persisted.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the batch.</param>
    /// <returns>
    /// The ids of <paramref name="rows"/> that passed the fence, in no guaranteed order. A replayed end is included and
    /// writes nothing, as in <see cref="UpdateTimeJobsWithUnifiedContextAsync"/>.
    /// </returns>
    /// <remarks>
    /// The cron mirror of <see cref="UpdateTimeJobsWithUnifiedContextAsync"/>, including the claim-owner fence and the
    /// strict claim-to-start recheck: an <c>InProgress</c> transition additionally requires the occurrence to still
    /// be <c>Queued</c> and the node's live identity to equal the claim owner.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<Guid[]> UpdateCronJobOccurrencesWithUnifiedContextAsync(
        FencedRow<Guid>[] rows,
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Recovers the cron occurrences held by a node that coordination has declared dead, applying each row's
    /// <c>OnNodeDeath</c> policy. The cron mirror of <see cref="ReleaseDeadNodeTimeJobResourcesAsync"/>.
    /// </summary>
    /// <param name="instanceIdentifier">
    /// The dead node's <c>cluster/node@incarnation</c> owner identity. Only occurrences owned by exactly this identity are
    /// considered.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the sweep.</param>
    /// <returns>The occurrences moved, by transition; all zero when the dead node held nothing recoverable.</returns>
    /// <remarks>
    /// <c>Idle</c> and <c>Queued</c> occurrences are reclaimed immediately; <c>InProgress</c> occurrences only
    /// once their lease has also lapsed, leaving a still-leased running occurrence to
    /// <see cref="ReclaimStalledCronJobOccurrencesAsync"/>.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobReclaimCounts> ReleaseDeadNodeOccurrenceResourcesAsync(
        string instanceIdentifier,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Slides the running cron occurrence's lease deadline to <c>now + LeaseDuration</c> on the store clock while the
    /// node's live identity equals <paramref name="claimOwner"/> and the occurrence is still running under the claimed
    /// generation (#316). The cron mirror of <see cref="RenewTimeJobLeaseAsync"/>.
    /// </summary>
    /// <param name="row">The claimed occurrence whose lease is being renewed.</param>
    /// <param name="claimOwner">The owner that claimed the row (<see cref="JobExecutionState.ClaimOwner"/>).</param>
    /// <param name="cancellationToken">Token that aborts the renewal.</param>
    /// <returns>
    /// <see cref="JobLeaseRenewalResult.Active"/> when renewed; <see cref="JobLeaseRenewalResult.Lost"/> when lost —
    /// see <see cref="RenewTimeJobLeaseAsync"/>.
    /// </returns>
    /// <remarks>
    /// As with time jobs, renewal slides a <b>running</b> lease only: an <c>Idle</c> or <c>Queued</c> occurrence
    /// must return <see cref="JobLeaseRenewalResult.Lost"/> so cancel-on-loss is not suppressed.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="claimOwner"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobLeaseRenewalResult> RenewCronJobOccurrenceLeaseAsync(
        FencedRow<Guid> row,
        string claimOwner,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Stores the running cron occurrence's latest progress report. The cron mirror of
    /// <see cref="UpdateTimeJobProgressAsync"/>, with the same generation fence.
    /// </summary>
    /// <param name="row">The claimed running occurrence.</param>
    /// <param name="progress">The report to store; it replaces the stored percent and message whole.</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>
    /// <see langword="true"/> when the row was written; <see langword="false"/> when it is not running under
    /// <paramref name="row"/>'s live generation.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<bool> UpdateCronJobOccurrenceProgressAsync(
        FencedRow<Guid> row,
        JobProgress progress,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reclaims cron occurrences stuck <c>InProgress</c> whose lease lapsed (#316) — the cron mirror of
    /// <see cref="ReclaimStalledTimeJobsAsync"/>, applying the same per-<c>OnNodeDeath</c> transitions. Returns the
    /// occurrences moved, by transition.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the sweep.</param>
    /// <returns>The occurrences this sweep moved, by transition; all zero when nothing had stalled.</returns>
    /// <remarks>
    /// Not owner-scoped: the trigger is a lapsed lease on any node, not a declared node death.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobReclaimCounts> ReclaimStalledCronJobOccurrencesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically moves a <c>Failed</c>, <c>Cancelled</c>, or <c>Skipped</c> cron occurrence back to <c>Idle</c>:
    /// <c>RetryCount</c> 0 and exception, owner, lease, and run audit cleared. <c>ScheduledAt</c> is kept because it
    /// identifies the scheduled instant the occurrence stands for, so the fallback claim picks the row up. <c>TraceParent</c> is replaced with
    /// <paramref name="traceParent"/>, because the requeue is the new cause.
    /// </summary>
    /// <param name="occurrenceId">Identifier of the occurrence to requeue.</param>
    /// <param name="traceParent">W3C <c>traceparent</c> of the requeue request, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Token that aborts the requeue itself.</param>
    /// <returns>
    /// <see cref="JobRequeueOutcome.Requeued"/> when this call moved the row; otherwise the refusal reason. Under a
    /// definition that forbids overlap, another unfinished occurrence of the same definition refuses the request with
    /// <see cref="JobRequeueOutcome.Overlap"/>; another live occurrence at the same instant refuses it with
    /// <see cref="JobRequeueOutcome.Conflict"/>.
    /// </returns>
    /// <remarks>
    /// Both checks and the write run while holding the definition's materialization mutex, the same one occurrence
    /// creation takes, so no new occurrence of the definition can appear between the check and the write.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobRequeueOutcome> RequeueCronJobOccurrenceAsync(
        Guid occurrenceId,
        string? traceParent,
        CancellationToken cancellationToken = default
    );

    #endregion

    #region Time_Ticker_Shared_Methods

    /// <summary>
    /// Loads a single time job by identifier, with its child jobs attached, for management and dashboard reads.
    /// </summary>
    /// <param name="id">Identifier of the time job.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The job with its children, or <see langword="null"/> when no such job exists.</returns>
    /// <remarks>
    /// A read-only projection: it takes no ownership and does not participate in the claim or lease protocol, so
    /// the returned entity must never be written back through this SPI.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<TimeJobEntity?> GetTimeJobByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the identity and status of every fan-out branch of the join <paramref name="joinId"/>: the rows whose
    /// <c>JoinId</c> equals it.
    /// </summary>
    /// <param name="joinId">Identifier of the join row.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The branches ordered by <see cref="JobJoinBranch.Id"/>; empty when the row has no branches.</returns>
    /// <remarks>
    /// The executor decides whether to run a join from this read, so it has no default: a store that returned no
    /// branches would let an <see cref="JoinPolicy.AllSucceeded"/> join run before its branches. Read the committed
    /// status of each branch, not a cached one.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<JobJoinBranch[]> GetJoinBranchesAsync(Guid joinId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Queries root time jobs — those with no parent — with their child hierarchy attached.
    /// </summary>
    /// <param name="predicate">
    /// Optional filter applied before the root restriction; <see langword="null"/> returns all roots. Because the
    /// filter runs before roots are selected, a predicate that matches only child rows yields nothing.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>Matching root jobs ordered by scheduled time, most recent first; empty when nothing matches.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<TimeJobEntity[]> GetTimeJobsAsync(
        Expression<Func<TimeJobEntity, bool>>? predicate,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Page of root time jobs with their child hierarchy attached, for dashboard listings.
    /// </summary>
    /// <param name="predicate">Optional filter applied before the root restriction; <see langword="null"/> returns all roots.</param>
    /// <param name="pageNumber">The <b>1-based</b> page to return.</param>
    /// <param name="pageSize">Maximum number of root jobs on the page.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// The requested page ordered by scheduled time, most recent first, then by <c>Id</c> so roots that share a
    /// scheduled time keep one order across pages, with a total count that reflects matching <b>root</b> jobs only —
    /// child rows are never counted or paged independently.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<PaginationResult<TimeJobEntity>> GetTimeJobsPaginatedAsync(
        Expression<Func<TimeJobEntity, bool>>? predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Inserts new time jobs together with their child chains. This is the raw storage write behind the manager's
    /// enqueue path; it performs no validation and no coordination.
    /// </summary>
    /// <param name="jobs">The root jobs to insert; nested children are inserted with their parent link set.</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>
    /// The number of rows written, which counts inserted <b>children as well as roots</b> and is therefore usually
    /// larger than <c>jobs.Length</c> for job chains.
    /// </returns>
    /// <remarks>
    /// <b>All-or-nothing.</b> The whole call — every root and every nested descendant across all chains — is written
    /// as a single atomic unit: on any failure no row from this call is persisted, so a chain is never left partially
    /// visible. The scheduler's chain enqueue relies on this to persist a multi-node tree atomically (issue #311);
    /// custom providers <b>must</b> preserve the all-or-nothing contract.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> AddTimeJobsAsync(TimeJobEntity[] jobs, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts new time jobs together with their child chains, resolving each root's relative due time against the
    /// store's own clock in the same write.
    /// </summary>
    /// <param name="jobs">The root jobs to insert; nested children are inserted with their parent link set.</param>
    /// <param name="seeder">Returns a root's due time from the store anchor the provider supplies.</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>The store anchor used and the rows written, counting children as well as roots.</returns>
    /// <remarks>
    /// This is the enqueue path for a job that runs now or after a delay;
    /// <see cref="AddTimeJobsAsync(TimeJobEntity[],CancellationToken)"/> remains the raw insert for jobs whose due times are
    /// already absolute. Read the store's clock once for the whole call, pass that instant to
    /// <paramref name="seeder"/> for every root and descendant, and set each row's <c>ScheduledAt</c> to every non-null
    /// result before inserting (for example, a fan-out's branch and join descendants are seeded by
    /// <c>TimeJobDueTimeSeeding.Apply</c>).
    /// <para>
    /// <b>The anchor must be the store's CURRENT STATEMENT clock</b> — PostgreSQL <c>clock_timestamp()</c>, SQL Server
    /// <c>SYSUTCDATETIME()</c> — read after any retry begins, never a transaction-start clock. A store with no such clock
    /// may use the host's <see cref="TimeProvider"/>. The same all-or-nothing contract as the raw insert applies.
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<TimeJobDueTimeSeedResult> AddTimeJobsAsync(
        TimeJobEntity[] jobs,
        TimeJobDueTimeSeeder seeder,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically inserts a workflow instance, its full time-job tree, and its hidden completion row in one
    /// transaction, optionally resolving relative due times and a relative <paramref name="deadlineDuration"/> against
    /// the store's statement clock.
    /// </summary>
    /// <param name="instance">The workflow instance row whose <see cref="JobWorkflowInstanceEntity.Id"/> matches <paramref name="root"/>.</param>
    /// <param name="root">The workflow's root time job with its child tree attached and <c>WorkflowId</c> stamped.</param>
    /// <param name="completionJob">The hidden completion time-job row for the workflow.</param>
    /// <param name="staticCompensations">Static unarmed compensation descriptors declared via <c>CompensateWith</c> on workflow steps.</param>
    /// <param name="deadlineDuration">Optional relative deadline duration counted from the enqueue store write; mutually exclusive with <see cref="JobWorkflowInstanceEntity.DeadlineAt"/>.</param>
    /// <param name="seeder">Optional store-clock due-time seeder for run-now / delayed roots and completion rows.</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>The store anchor used, the persisted workflow deadline (if any), and the number of time-job rows written (excluding the instance row).</returns>
    Task<TimeJobDueTimeSeedResult> AddWorkflowAsync(
        JobWorkflowInstanceEntity instance,
        TimeJobEntity root,
        TimeJobEntity completionJob,
        IReadOnlyList<JobCompensationDescriptorEntity> staticCompensations,
        TimeSpan? deadlineDuration,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads a persisted workflow instance and its per-status step counts (excluding the hidden completion row).
    /// </summary>
    /// <param name="workflowId">Identifier of the workflow instance.</param>
    /// <param name="cancellationToken">Token that aborts the read.</param>
    /// <returns>The workflow run projection, or <see langword="null"/> when no instance exists.</returns>
    Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the current <see cref="JobWorkflowStatus"/> of the workflow instance <paramref name="workflowId"/>, or
    /// <see langword="null"/> when no such instance exists.
    /// </summary>
    /// <param name="workflowId">Identifier of the workflow instance.</param>
    /// <param name="cancellationToken">Token that aborts the read.</param>
    Task<JobWorkflowStatus?> GetWorkflowStatusAsync(Guid workflowId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically cancels a running workflow: locks the instance first, validates tenant access against the instance's
    /// <c>TenantId</c>, locks unfinished non-completion members in <c>Id</c> order, moves <c>Idle</c> members to
    /// <c>Cancelled</c> and stamps <c>CancelRequested</c> on <c>Queued</c>/<c>InProgress</c> members, sets the
    /// instance's <c>CancelRequested</c> and brings any future completion row due time forward to the store's now when
    /// at least one unfinished member was locked, retrying on deadlock.
    /// </summary>
    /// <param name="workflowId">Identifier of the workflow instance.</param>
    /// <param name="callerTenantId">The caller's ambient tenant id, or <see langword="null"/> when outside a tenant.</param>
    /// <param name="rejectCrossTenant">Whether cross-tenant access is refused.</param>
    /// <param name="cancellationToken">Token that aborts the cancellation request.</param>
    /// <returns>Whether cancellation was accepted and which member rows moved from <c>Idle</c> to <c>Cancelled</c>.</returns>
    Task<WorkflowCancellationResult> CancelWorkflowAsync(
        Guid workflowId,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Runs the fenced workflow-completion transaction: locks the instance row, reads all non-completion members,
    /// releases the completion row to <c>Idle</c> without charging a retry if any member is unfinished, or otherwise
    /// computes the outcome under lock, updates the instance's <c>Status</c>, store-clock <c>CompletedAt</c>, and
    /// <c>PurgeAfter</c> while <c>Status == Running</c>, and settles the completion row and its attempt under its
    /// lease fence (rolling back everything if the fence is lost).
    /// </summary>
    /// <param name="completionRow">The claimed completion row and its generation fence.</param>
    /// <param name="workflowId">Identifier of the workflow instance.</param>
    /// <param name="cancellationToken">Token that aborts the transaction.</param>
    Task<WorkflowCompletionResult> CompleteWorkflowAsync(
        FencedRow<Guid> completionRow,
        Guid workflowId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Re-stamps a ready workflow completion row's <c>ScheduledAt</c> to the store's current instant (even when its
    /// due time lies in the future) once no sibling workflow member is <c>Idle</c>, <c>Queued</c>, or
    /// <c>InProgress</c>, so the main peek claims it promptly.
    /// </summary>
    /// <param name="workflowId">Identifier of the workflow instance.</param>
    /// <param name="cancellationToken">Token that aborts the release.</param>
    /// <returns>The completion row's re-stamped scheduled time when ready, or <see langword="null"/> otherwise.</returns>
    Task<DateTimeOffset?> ReleaseWorkflowCompletionAsync(
        Guid workflowId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Peeks the indexed scan of running, undecided workflows with a deadline, returning the store's current UTC
    /// instant, the next wake instant (respecting stored completion retry backoff so backed-off rows neither spin nor
    /// starve peers), and whether any expired workflow's completion row is immediately claimable.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the read.</param>
    Task<WorkflowDeadlinePeek> GetNextWorkflowDeadlineAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims up to <paramref name="maxBatchSize"/> completion rows of running, undecided workflows whose deadline has
    /// elapsed on the store clock (zero slack, skipping the ordinary overdue window and regardless of unfinished
    /// members or the completion row's initial due time, while still respecting any stored retry backoff
    /// <c>RetryCount &gt; 0 &amp;&amp; ScheduledAt &gt; storeNow</c>), ordered by <c>(DeadlineAt, Id)</c>.
    /// </summary>
    /// <param name="maxBatchSize">Maximum number of completion rows to claim in this pass; must be positive.</param>
    /// <param name="cancellationToken">Token that aborts the claim sweep.</param>
    IAsyncEnumerable<TimeJobEntity> ClaimExpiredWorkflowCompletionsAsync(
        int maxBatchSize,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Skips a claimed job that missed its maximum lateness before its first attempt. The store re-checks on its own
    /// clock, inside the settling transaction, that the row is still held under <paramref name="row"/>'s generation,
    /// has never been attempted, carries no cancellation request, and is past the limit. A row that roots a workflow is
    /// also left alone when that workflow has ended or its deadline has elapsed.
    /// </summary>
    /// <remarks>
    /// A row that roots a workflow finalizes the whole workflow as <see cref="JobWorkflowStatus.Skipped"/> with
    /// <see cref="JobWorkflowEndReason.MaxLateness"/>: every unfinished member is skipped, the completion row is
    /// settled, their leases are revoked, and the workflow's open signal keys are closed. Any other row is settled as
    /// <see cref="JobStatus.Skipped"/> alone, and the caller applies its children's run conditions.
    /// </remarks>
    /// <param name="row">The claimed job row fenced on its active generation.</param>
    /// <param name="leasedDescendants">Descendants pre-leased under this claim, each fenced on its own generation.</param>
    /// <param name="cancellationToken">Token that aborts the settlement.</param>
    /// <returns><see langword="true"/> when the job was skipped; <see langword="false"/> when nothing changed.</returns>
    Task<bool> SettleMaxLatenessExpiredJobAsync(
        FencedRow<Guid> row,
        FencedRow<Guid>[] leasedDescendants,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Settles a claimed forward workflow member row and any leased untimed descendants as
    /// <see cref="JobStatus.Cancelled"/> in <c>Id</c> order when the worker's pre-execution lease renewal observed that
    /// the owning workflow's deadline has passed on the store clock.
    /// </summary>
    /// <param name="row">The claimed running member row fenced on its active generation.</param>
    /// <param name="leasedDescendants">Any untimed idle descendants pre-leased under this run's claim, each fenced on its own generation.</param>
    /// <param name="workflowId">Identifier of the owning workflow instance.</param>
    /// <param name="cancellationToken">Token that aborts the settlement.</param>
    /// <returns>The identifiers of rows actually settled to <see cref="JobStatus.Cancelled"/>.</returns>
    Task<Guid[]> SettleDeadlineExpiredMemberAsync(
        FencedRow<Guid> row,
        FencedRow<Guid>[] leasedDescendants,
        Guid workflowId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads a workflow step's durable result for <paramref name="resultName"/> after verifying that
    /// <paramref name="readerJobId"/> belongs to <paramref name="workflowId"/> under
    /// <see cref="JobContract.IsWorkflowTenantAllowed"/> and is authorized to read the producer (a strict predecessor
    /// for a scalar producer, or the branch's own row for a branch of a typed fan-out group). Returns
    /// <see cref="JobStoredStepResult.Unauthorized"/> when the key is unknown, names another fan-out group, or the
    /// reader is not authorized.
    /// </summary>
    /// <param name="workflowId">Identifier of the workflow instance.</param>
    /// <param name="readerJobId">Identifier of the executing workflow step requesting the read.</param>
    /// <param name="callerTenantId">Caller tenant scope, or <see langword="null"/> for system scope.</param>
    /// <param name="rejectCrossTenant">Whether cross-tenant access is refused under <see cref="JobContract.IsWorkflowTenantAllowed"/>.</param>
    /// <param name="resultName">Ordinal step output name to look up.</param>
    /// <param name="cancellationToken">Token that aborts the read.</param>
    Task<JobStoredStepResult> ReadWorkflowStepResultAsync(
        Guid workflowId,
        Guid readerJobId,
        string? callerTenantId,
        bool rejectCrossTenant,
        string resultName,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads every branch's metadata, status, and optional persisted output for the typed fan-out group identified by
    /// <paramref name="resultName"/> in one bounded left join, ordered by branch identifier. Returns an empty list when
    /// <paramref name="resultName"/> is unknown, identifies a scalar step, or <paramref name="readerJobId"/> is neither
    /// the group's join nor a descendant of that join under <see cref="JobContract.IsWorkflowTenantAllowed"/>.
    /// </summary>
    /// <param name="workflowId">Identifier of the workflow instance.</param>
    /// <param name="readerJobId">Identifier of the executing workflow step requesting the read.</param>
    /// <param name="callerTenantId">Caller tenant scope, or <see langword="null"/> for system scope.</param>
    /// <param name="rejectCrossTenant">Whether cross-tenant access is refused under <see cref="JobContract.IsWorkflowTenantAllowed"/>.</param>
    /// <param name="resultName">Ordinal fan-out output name to look up.</param>
    /// <param name="maxTotalPayloadBytes">Maximum total stored payload bytes allowed across all returned branches.</param>
    /// <param name="cancellationToken">Token that aborts the read.</param>
    /// <exception cref="InvalidDataException">The total stored payload bytes exceed <paramref name="maxTotalPayloadBytes"/>.</exception>
    Task<IReadOnlyList<JobStoredJoinBranchResult>> ReadWorkflowJoinBranchResultsAsync(
        Guid workflowId,
        Guid readerJobId,
        string? callerTenantId,
        bool rejectCrossTenant,
        string resultName,
        int maxTotalPayloadBytes,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads the durable checkpoint stored for <paramref name="ownerKind"/> / <paramref name="ownerId"/> under
    /// <paramref name="name"/>, or <see langword="null"/> when no row exists.
    /// </summary>
    /// <param name="ownerKind">Logical owner table (<see cref="JobValueOwnerKind.TimeJob"/> or <see cref="JobValueOwnerKind.CronJobOccurrence"/>).</param>
    /// <param name="ownerId">Identifier of the owning time job or cron occurrence.</param>
    /// <param name="name">Ordinal checkpoint key name.</param>
    /// <param name="cancellationToken">Token that aborts the read.</param>
    Task<JobStoredCheckpoint?> GetJobCheckpointAsync(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        string name,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Replaces or inserts a checkpoint for <paramref name="ownerKind"/> / <paramref name="ownerId"/> in a single
    /// transaction fenced on the owner row being <see cref="JobStatus.InProgress"/> with an active, non-expired lease
    /// matching <paramref name="claimGeneration"/> on the store clock.
    /// </summary>
    /// <param name="ownerKind">Logical owner table.</param>
    /// <param name="ownerId">Identifier of the owning time job or cron occurrence.</param>
    /// <param name="claimGeneration">Active lease generation fencing this attempt.</param>
    /// <param name="name">Ordinal checkpoint key name.</param>
    /// <param name="version">Ordinal checkpoint schema version.</param>
    /// <param name="payload">Serialized checkpoint payload bytes.</param>
    /// <param name="maxKeysPerRow">Maximum distinct checkpoint keys allowed per logical job row.</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns><see langword="true"/> when the checkpoint was saved; <see langword="false"/> when the fence was lost.</returns>
    /// <exception cref="InvalidOperationException">Inserting a new key would exceed <paramref name="maxKeysPerRow"/>.</exception>
    Task<bool> SaveJobCheckpointAsync(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        long claimGeneration,
        string name,
        string version,
        byte[] payload,
        int maxKeysPerRow,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Delivers, stores, deduplicates, or rejects a typed signal for <paramref name="request"/> under the key lock and
    /// workflow lock order (members by ID, completion, signal keys by key), judging wait expiry on the store clock.
    /// </summary>
    /// <param name="request">Validated signal payload, digest, target scope, and early-reply bounds.</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>The classified outcome plus wake and change-restamp hints.</returns>
    /// <exception cref="InvalidOperationException">
    /// Storing a new unmatched early reply would exceed <see cref="JobSignalSendRequest.MaxUnmatchedReplies"/> for this
    /// scope and signal name.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<JobSignalSendResult> SendWorkflowSignalAsync(
        JobSignalSendRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Executes the fenced wait-timeout settlement for a claimed <see cref="JobContract.WorkflowWaitFunction"/> row.
    /// Under locks in ID/key order, if the key is <see cref="JobSignalKeyState.Armed"/> and the store clock has
    /// reached or passed the wait's due time, closes the key, settles the wait <see cref="JobStatus.Failed"/> with
    /// <see cref="JobFailureFingerprints.WaitTimedOut"/>, releases its <c>Catch</c> path, skips its <c>OnSuccess</c>
    /// subtree (closing any signal keys there), and brings completion forward if ready. Releases back to
    /// <see cref="JobStatus.Idle"/> if not yet due or still <see cref="JobSignalKeyState.Reserved"/>.
    /// </summary>
    /// <param name="waitRow">The claimed wait row and its generation fence.</param>
    /// <param name="cancellationToken">Token that aborts the transaction.</param>
    Task<WorkflowWaitTimeoutResult> TimeoutWorkflowWaitAsync(
        FencedRow<Guid> waitRow,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads the consumed signal payload stored in <c>JobValues</c> for the ancestor wait node matching
    /// <paramref name="signalName"/> on <paramref name="readerJobId"/>'s ancestor chain, enforcing
    /// <see cref="JobContract.IsWorkflowTenantAllowed"/>.
    /// </summary>
    /// <param name="workflowId">Identifier of the workflow instance.</param>
    /// <param name="readerJobId">Identifier of the executing workflow step requesting the read.</param>
    /// <param name="callerTenantId">Caller tenant scope, or <see langword="null"/> for system scope.</param>
    /// <param name="rejectCrossTenant">Whether cross-tenant access is refused.</param>
    /// <param name="signalName">Ordinal signal name to look up on the ancestor chain.</param>
    /// <param name="cancellationToken">Token that aborts the read.</param>
    Task<JobStoredSignalValue> ReadWorkflowSignalAsync(
        Guid workflowId,
        Guid readerJobId,
        string? callerTenantId,
        bool rejectCrossTenant,
        string signalName,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Bounded sweep removing expired unmatched early signal replies and expired detached signal key tombstones on the
    /// store clock. Never touches any key row owned by a live wait.
    /// </summary>
    /// <param name="maxBatchSize">Maximum rows removed per category in this pass; must be positive.</param>
    /// <param name="cancellationToken">Token that aborts the sweep.</param>
    Task<JobSignalSweepResult> SweepExpiredSignalKeysAsync(
        int maxBatchSize,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads up to <paramref name="limit"/> active (unexpired) unmatched early signal replies ordered newest-first for
    /// dashboard diagnostics. Never returns signal payloads.
    /// </summary>
    /// <param name="limit">Maximum number of rows to return; must be positive.</param>
    /// <param name="cancellationToken">Token that aborts the read.</param>
    Task<IReadOnlyList<JobUnmatchedSignalReply>> GetUnmatchedSignalRepliesAsync(
        int limit,
        CancellationToken cancellationToken = default
    ) => GetUnmatchedSignalRepliesAsync(limit, after: null, cancellationToken);

    /// <summary>
    /// Reads up to <paramref name="limit"/> active (unexpired) unmatched early signal replies ordered by
    /// <c>(ReceivedAt DESC, ScopeKey ASC, SignalName ASC, Occurrence ASC)</c> strictly after <paramref name="after"/>
    /// when supplied. Never returns signal payloads.
    /// </summary>
    /// <param name="limit">Maximum number of rows to return; must be positive.</param>
    /// <param name="after">Optional keyset cursor from the last item of the previous page.</param>
    /// <param name="cancellationToken">Token that aborts the read.</param>
    Task<IReadOnlyList<JobUnmatchedSignalReply>> GetUnmatchedSignalRepliesAsync(
        int limit,
        JobUnmatchedSignalCursor? after,
        CancellationToken cancellationToken = default
    ) => Task.FromResult<IReadOnlyList<JobUnmatchedSignalReply>>([]);

    /// <summary>
    /// Durably arms the static compensation descriptor of <paramref name="stepRow"/> under its active lease fence,
    /// <c>Status == InProgress</c>, and <c>!CancelRequested</c>, immediately before handler invocation.
    /// </summary>
    Task<JobCompensationArmOutcome> ArmStaticCompensationAsync(
        FencedRow<Guid> stepRow,
        Guid workflowId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Durably registers an armed dynamic compensation descriptor for a forward workflow step under its active lease
    /// fence, enforcing idempotent replay matching, conflict rejection, and per-step / per-workflow bounds.
    /// </summary>
    Task<JobCompensationRegistrationResult> RegisterWorkflowCompensationAsync(
        JobCompensationRegistrationRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Resets failed undo jobs of <paramref name="workflowId"/> in place and returns the workflow from
    /// <see cref="JobWorkflowStatus.CompensationFailed"/> to <see cref="JobWorkflowStatus.Compensating"/>.
    /// </summary>
    Task<WorkflowRepairResult> ResumeWorkflowCompensationAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Waives a single failed undo job of <paramref name="workflowId"/>. When this clears the last failure, returns the
    /// workflow to <see cref="JobWorkflowStatus.Compensating"/> and re-arms completion.
    /// </summary>
    Task<WorkflowRepairResult> SkipWorkflowCompensationAsync(
        Guid workflowId,
        Guid compensationJobId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Accepts outstanding rollback risk for <paramref name="workflowId"/> in
    /// <see cref="JobWorkflowStatus.CompensationFailed"/>, stamps <c>CompletedAt</c> / <c>PurgeAfter</c>, settles
    /// completion, and transitions the workflow to <see cref="JobWorkflowStatus.Resolved"/>.
    /// </summary>
    Task<WorkflowRepairResult> ResolveWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically reopens a <see cref="JobWorkflowStatus.Failed"/> workflow (with
    /// <see cref="JobWorkflowEndReason.Failure"/>, no rollback jobs, and an absent or unexpired deadline on the store
    /// clock) by resetting the unhandled failure frontier, its causal descendants, and the workflow completion row,
    /// clearing <c>EndReason</c>, <c>CompletedAt</c>, and <c>PurgeAfter</c>, advancing <c>Revision</c> and the root
    /// change token, and appending a <see cref="JobWorkflowEventKind.WorkflowRetried"/> event. A workflow that a
    /// recurring definition started is refused while that definition forbids overlap and has another unfinished
    /// occurrence or workflow; the definition is locked before the workflow instance.
    /// </summary>
    Task<WorkflowRepairResult> RetryWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads an ordered, bounded page of persisted workflow transition events strictly after
    /// <paramref name="afterRevision"/>, returning <see langword="null"/> when missing or tenant access is refused.
    /// </summary>
    Task<IReadOnlyList<JobWorkflowEvent>?> GetWorkflowEventsAsync(
        Guid workflowId,
        long? afterRevision,
        int limit,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Releases a claimed workflow member back to <see cref="JobStatus.Idle"/> with
    /// <c>IncompatibleBackoffUntil = storeNow + backoff</c> without modifying <c>EligibleAt</c> or retry count.
    /// </summary>
    Task<bool> BackoffIncompatibleWorkflowMemberAsync(
        FencedRow<Guid> row,
        TimeSpan backoff,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Bounded sweep failing unclaimed, unleased, non-retry-backoff workflow members (forward and undo; waits and
    /// completion rows excluded) whose <c>EligibleAt + dispatchGrace</c> has passed on the store clock.
    /// </summary>
    Task<WorkflowDispatchGraceSweepResult> SweepExpiredWorkflowDispatchGraceAsync(
        TimeSpan dispatchGrace,
        int maxBatchSize,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Bounded retention purge deleting up to <paramref name="maxBatchSize"/> workflows in final statuses whose
    /// <c>PurgeAfter &lt;= storeNow</c>, rechecking status, revision, and expiry under lock and refusing active
    /// rollbacks or pending repairs.
    /// </summary>
    Task<WorkflowPurgeResult> PurgeExpiredWorkflowsAsync(
        int maxBatchSize,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes finished time jobs and cron occurrences whose retention window has passed on the store clock, together
    /// with their attempts and stored values, oldest first and in bounded batches.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A time-job chain is deleted whole or not at all, by its root: every member must be finished and past the window
    /// of its own status. A chain with a keyed member or a member of a workflow is never deleted.
    /// </para>
    /// <para>
    /// A cron occurrence is deleted only when its instant is at or before its definition's
    /// <see cref="CronJobEntity.ReconciledThrough"/>, so the scheduler cannot materialize that instant again, and
    /// only while a later occurrence of the definition has started or finished, so its last run stays readable. Its
    /// window is the request's cron occurrence window for its status, or the general one when that is unset.
    /// </para>
    /// <para>
    /// A row that a requeue moves back to <see cref="JobStatus.Idle"/> while the pass runs must survive. Chains that
    /// cannot be deleted yet must not keep the pass from reaching later ones, and one pass should read them only once.
    /// </para>
    /// </remarks>
    /// <param name="request">The retention windows and the bounds of the pass.</param>
    /// <param name="cancellationToken">Token that aborts the pass; batches already deleted stay deleted.</param>
    /// <returns>The deleted row counts.</returns>
    Task<FinishedJobPurgeResult> PurgeFinishedJobsAsync(
        FinishedJobPurgeRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Overwrites the schedulable fields of existing time jobs and their child chains, refusing any job a node has
    /// started.
    /// </summary>
    /// <param name="jobs">The jobs to write back, each identified by its <c>Id</c>.</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>The number of rows written, counting updated children as well as roots.</returns>
    /// <remarks>
    /// This is the management/dashboard edit path, not the execution path; the scheduler uses
    /// <see cref="UpdateTimeJobAsync"/> or <see cref="UpdateTimeJobsWithUnifiedContextAsync"/>. Implementations
    /// <b>must</b> keep these rules, all-or-nothing for the whole call:
    /// <list type="bullet">
    /// <item>
    /// Every job in <paramref name="jobs"/> must be stored and either <see cref="JobStatus.Idle"/> with no owner or
    /// <see cref="JobStatus.Queued"/>. A queued job's claim is released in the same write (<c>Idle</c>, owner and
    /// lease cleared), so the node that claimed it starts nothing. Any other row refuses the call and no row changes.
    /// </item>
    /// <item>
    /// An existing descendant carried in a job's <c>Children</c> graph must be <see cref="JobStatus.Idle"/> and either
    /// unowned or owned by that job's owner before the edit (the claim stamps a pre-claimed root's descendants with
    /// its owner); its owner and lease are cleared. Any other descendant refuses the call. Newly attached children are
    /// inserted.
    /// </item>
    /// <item>
    /// Stored tenant, correlation, causation, and trace context are preserved, and the run-state columns (status,
    /// owner, lease, retry count, timestamps, execution outcome, progress, cancel request) are never written from the
    /// supplied values. <c>UpdatedAt</c> is stamped from the store's clock, since a claim compares it exactly.
    /// </item>
    /// </list>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// A job is missing, running, finished, or part of a claimed chain, or a carried descendant is not editable.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> UpdateTimeJobsAsync(TimeJobEntity[] jobs, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes time jobs and cascades to their child chains.
    /// </summary>
    /// <param name="jobIds">Identifiers of the root jobs to delete.</param>
    /// <param name="cancellationToken">Token that aborts the delete.</param>
    /// <returns>The number of rows deleted, including cascaded children.</returns>
    /// <remarks>
    /// Unconditional: a running job is deleted out from under its executing node, which surfaces there as lease
    /// loss on the next renewal.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> RemoveTimeJobsAsync(Guid[] jobIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns per-status counts of ROOT time jobs, aggregated in storage — the dashboard's overall-status read.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// One entry per observed status; statuses with no rows are omitted, so callers that need a full status axis
    /// zero-fill client-side. Entries are ordered by the most recent scheduled time carrying that status, most
    /// recent first, so a caller merging several sources' counts keeps a stable first-appearance order.
    /// </returns>
    /// <remarks>
    /// Counts ROOT jobs only, matching <see cref="GetTimeJobsAsync"/> — child rows are never counted. Default
    /// interface method for additive evolution (see the interface remarks): the default projects through
    /// <see cref="GetTimeJobsAsync"/> and aggregates client-side, so existing implementers keep compiling;
    /// providers that can express a <c>GROUP BY</c> should override it.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    async Task<IList<(JobStatus Status, int Count)>> GetTimeJobStatusCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        var timeJobs = await GetTimeJobsAsync(predicate: null, cancellationToken).ConfigureAwait(false);

        return
        [
            .. timeJobs
                .GroupBy(x => x.Status)
                .Select(group => (Status: group.Key, Count: group.Count(), LastSeen: group.Max(x => x.ScheduledAt)))
                .OrderByDescending(x => x.LastSeen ?? DateTimeOffset.MinValue)
                .Select(x => (x.Status, x.Count)),
        ];
    }

    /// <summary>
    /// Returns per-(day, status) counts of ROOT time jobs whose scheduled time falls inside the inclusive UTC date
    /// window, aggregated in storage — the dashboard's time-job graph read.
    /// </summary>
    /// <param name="startDate">First UTC calendar day included.</param>
    /// <param name="endDate">Last UTC calendar day included (inclusive).</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// One entry per observed (date, status) pair; days and statuses with no rows are omitted, so callers zero-fill
    /// their own date axis. Counts are per calendar day in UTC.
    /// </returns>
    /// <remarks>
    /// Counts ROOT jobs only and excludes rows with a <see langword="null"/> scheduled time (non-timed chain
    /// descendants), matching the window the dashboard previously passed to <see cref="GetTimeJobsAsync"/>.
    /// Default interface method: the default projects through <see cref="GetTimeJobsAsync"/> and groups
    /// client-side; providers that can express a <c>GROUP BY</c> should override it.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    async Task<IList<(DateTime Date, JobStatus Status, int Count)>> GetTimeJobDailyStatusCountsAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        var start = _UtcDayStart(startDate);
        DateTimeOffset? exclusiveEnd =
            endDate.Date < DateTime.MaxValue.Date ? _UtcDayStart(endDate.Date.AddDays(1)) : null;
        var timeJobs = await GetTimeJobsAsync(
                exclusiveEnd is { } end
                    ? x => x.ScheduledAt != null && x.ScheduledAt >= start && x.ScheduledAt < end
                    : x => x.ScheduledAt != null && x.ScheduledAt >= start,
                cancellationToken
            )
            .ConfigureAwait(false);

        return timeJobs
            .GroupBy(x => new { x.ScheduledAt!.Value.UtcDateTime.Date, x.Status })
            .Select(group => (group.Key.Date, group.Key.Status, group.Count()))
            .ToList();
    }

    /// <summary>
    /// Returns per-owner counts of ROOT time jobs that currently hold an active lease (<c>Lease.State == Active</c>),
    /// aggregated in storage — the dashboard's machines panel read.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// One entry per distinct non-null owner id, ordered by the most recent scheduled time among that owner's
    /// counted rows, most recent first. Rows with no owner id are omitted.
    /// </returns>
    /// <remarks>
    /// Groups by the owner id's exact string; owner identity is case-insensitive, so a caller that merges several
    /// sources' counts folds case-insensitively client-side (first source's casing wins, matching this member's
    /// recency ordering). Counts ROOT jobs only, matching the read the dashboard previously made through
    /// <see cref="GetTimeJobsAsync"/> with an active-lease predicate. Default interface method: the
    /// default projects through <see cref="GetTimeJobsAsync"/> and aggregates client-side; providers that can
    /// express a <c>GROUP BY</c> should override it.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    async Task<IList<(string OwnerId, int Count)>> GetTimeJobLockedOwnerCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        var timeJobs = await GetTimeJobsAsync(x => x.Lease.State == RowLeaseState.Active, cancellationToken)
            .ConfigureAwait(false);

        return
        [
            .. timeJobs
                .Where(x => x.Lease.Holder != null)
                .GroupBy(x => x.Lease.Holder!)
                .Select(group => (OwnerId: group.Key, Count: group.Count(), LastSeen: group.Max(x => x.ScheduledAt)))
                .OrderByDescending(x => x.LastSeen ?? DateTimeOffset.MinValue)
                .Select(x => (x.OwnerId, x.Count)),
        ];
    }

    #endregion

    #region Cron_Ticker_Shared_Methods

    /// <summary>
    /// Loads a single cron definition by identifier, for management and dashboard reads.
    /// </summary>
    /// <param name="id">Identifier of the cron definition.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The cron definition, or <see langword="null"/> when no such definition exists.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CronJobEntity?> GetCronJobByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically pauses a cron definition and skips its pending Idle or Queued occurrences. InProgress work is
    /// preserved. Returns the updated definition, or <see langword="null"/> when the definition is absent or already
    /// paused.
    /// </summary>
    /// <param name="cronJobId">The cron-definition identifier.</param>
    /// <param name="auditAt">The operation timestamp used for definition and occurrence audit fields.</param>
    /// <param name="cancellationToken">Cancels the atomic pause operation.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<CronJobEntity?> PauseCronJobAsync(
        Guid cronJobId,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically resumes a paused definition and inserts its single replacement occurrence. The schedule revision
    /// fences stale callers. Returns the updated definition, or <see langword="null"/> when the transition loses the
    /// fence. For a definition with a <c>WorkflowTemplate</c>, persist the schedule position from the factory result
    /// but do not insert the returned occurrence, which would run the job alone.
    /// </summary>
    /// <param name="cronJobId">The cron-definition identifier.</param>
    /// <param name="expectedScheduleRevision">The exact durable revision the caller observed.</param>
    /// <param name="nextOccurrenceFactory">
    /// Creates the single first occurrence strictly after the supplied store-authoritative resume instant. The
    /// provider invokes it only after winning the revision/pause fence and inside the atomic transition.
    /// </param>
    /// <param name="auditAt">The operation timestamp used for definition audit fields.</param>
    /// <param name="cancellationToken">Cancels the atomic resume operation.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<CronJobEntity?> ResumeCronJobAsync(
        Guid cronJobId,
        long expectedScheduleRevision,
        Func<DateTimeOffset, CronJobOccurrenceEntity?> nextOccurrenceFactory,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically applies a definition batch. Schedule-changing edits retire pending occurrences and insert their
    /// replacement occurrence while metadata-only edits preserve both the schedule revision and pending work.
    /// Stored correlation and causation are preserved regardless of the supplied values. A definition with a
    /// <c>WorkflowTemplate</c> takes its schedule position from the factory result and gets no inserted occurrence.
    /// </summary>
    /// <param name="updates">
    /// The definitions, expected revisions, and optional factories that derive active schedule replacements from the
    /// exact store anchors supplied by the provider inside the transaction.
    /// </param>
    /// <param name="auditAt">The operation timestamp shared by every accepted update.</param>
    /// <param name="cancellationToken">Cancels the atomic batch operation.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<CronJobEntity[]?> UpdateCronJobsAtomicallyAsync(
        CronJobAtomicUpdate[] updates,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Queries cron definitions.
    /// </summary>
    /// <param name="predicate">Optional filter; <see langword="null"/> returns every definition.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>Matching definitions ordered by creation time, newest first; empty when nothing matches.</returns>
    /// <remarks>
    /// Unlike <see cref="GetAllCronJobExpressionsAsync"/> this is an uncached read intended for management
    /// surfaces; do not call it on the scheduler tick path.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CronJobEntity[]> GetCronJobsAsync(
        Expression<Func<CronJobEntity, bool>>? predicate,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Page of cron definitions, for dashboard listings.
    /// </summary>
    /// <param name="predicate">Optional filter; <see langword="null"/> returns every definition.</param>
    /// <param name="pageNumber">The <b>1-based</b> page to return.</param>
    /// <param name="pageSize">Maximum number of definitions on the page.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// The requested page ordered by creation time, newest first, then by <c>Id</c> so definitions that share a
    /// creation time keep one order across pages, with the total matching count.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<PaginationResult<CronJobEntity>> GetCronJobsPaginatedAsync(
        Expression<Func<CronJobEntity, bool>>? predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Inserts application-defined cron definitions — the runtime counterpart to the code-declared definitions
    /// seeded by <see cref="MigrateDefinedCronJobsAsync"/>.
    /// </summary>
    /// <param name="jobs">The cron definitions to insert.</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>The number of definitions inserted; definitions whose identifier already exists are skipped.</returns>
    /// <remarks>
    /// Implementations that cache <see cref="GetAllCronJobExpressionsAsync"/> must invalidate that entry here,
    /// otherwise the new schedule does not take effect until the cached entry expires.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> InsertCronJobsAsync(CronJobEntity[] jobs, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts cron definitions and gives each one its initial schedule position in the same write, anchored on the
    /// store's instant read inside the inserting transaction.
    /// </summary>
    /// <param name="jobs">The cron definitions to insert. Their position fields are overwritten by the seed.</param>
    /// <param name="seeder">Derives one definition's position from the store anchor the provider supplies.</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>The store anchor used, the rows written, and the earliest position persisted.</returns>
    /// <remarks>
    /// This is the runtime creation path; <see cref="InsertCronJobsAsync(CronJobEntity[],CancellationToken)"/> remains the
    /// raw insert for callers that have already positioned their rows.
    /// <para>
    /// <b>The anchor must be the store's CURRENT STATEMENT clock</b> — PostgreSQL <c>clock_timestamp()</c>, SQL Server
    /// <c>SYSUTCDATETIME()</c> — never a transaction-start clock. PostgreSQL's
    /// <c>now()</c> is frozen at transaction start, and the coordinated write path attaches to a caller
    /// transaction that may have opened long before: seeding from that anchor would position a definition before it
    /// existed and manufacture an immediate false backlog for its missed-run policy to process.
    /// </para>
    /// <para>
    /// Implementations that cache <see cref="GetAllCronJobExpressionsAsync"/> must invalidate that entry here.
    /// Stored correlation and causation are preserved regardless of the supplied values.
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CronSchedulePositionSeedResult> InsertCronJobsAsync(
        CronJobEntity[] jobs,
        CronSchedulePositionSeeder seeder,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Overwrites existing cron definitions wholesale — the management edit path for changing an expression,
    /// payload, or retry policy.
    /// </summary>
    /// <param name="cronJob">The definitions to write back, each identified by its <c>Id</c>.</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>The number of definitions updated; unknown identifiers are skipped.</returns>
    /// <remarks>
    /// Implementations that cache <see cref="GetAllCronJobExpressionsAsync"/> must invalidate that entry here.
    /// Already-materialized occurrences are not retroactively rescheduled; a changed expression takes effect from
    /// the next occurrence the scheduler generates.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> UpdateCronJobsAsync(CronJobEntity[] cronJob, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes cron definitions.
    /// </summary>
    /// <param name="cronJobIds">Identifiers of the definitions to delete.</param>
    /// <param name="cancellationToken">Token that aborts the delete.</param>
    /// <returns>The number of definitions deleted.</returns>
    /// <remarks>
    /// Implementations that cache <see cref="GetAllCronJobExpressionsAsync"/> must invalidate that entry here.
    /// Whether already-materialized occurrences are removed alongside the definition is governed by the store's
    /// cascade configuration, not by this member.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> RemoveCronJobsAsync(Guid[] cronJobIds, CancellationToken cancellationToken = default);

    #endregion

    #region Cron_TickerOccurrence_Shared_Methods

    /// <summary>
    /// Queries cron occurrences with their owning definition attached, for management and dashboard reads.
    /// </summary>
    /// <param name="predicate">Optional filter; <see langword="null"/> returns every occurrence.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// Matching occurrences, newest first; empty when nothing matches. The exact ordering key is provider-defined
    /// — the relational provider orders by scheduled time and the in-memory provider by creation time — so callers
    /// that depend on a precise order must sort the result themselves.
    /// </returns>
    /// <remarks>
    /// Unbounded: this materializes every matching occurrence. Prefer
    /// <see cref="GetAllCronJobOccurrencesPaginatedAsync"/> for user-facing listings and
    /// <see cref="GetCronOccurrenceGraphStatusCountsAsync"/> for aggregates.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<CronJobOccurrenceEntity[]> GetAllCronJobOccurrencesAsync(
        Expression<Func<CronJobOccurrenceEntity, bool>>? predicate,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns storage-reduced status counts for the cron-occurrence dashboard graph, plus zero-count boundary
    /// entries that identify the exact inclusive date range. The default implementation preserves compatibility
    /// for third-party providers by projecting through <see cref="GetAllCronJobOccurrencesAsync"/>; providers
    /// should override it to project distinct dates and aggregate counts in storage.
    /// </summary>
    /// <param name="cronJobId">Identifier of the cron job whose occurrence history is projected.</param>
    /// <param name="today">Current UTC calendar date used to balance the graph around today.</param>
    /// <param name="cancellationToken">Token that can abort the provider query.</param>
    /// <returns>
    /// One entry per observed (date, status) pair inside the selected range, plus two zero-count boundary entries
    /// pinning the range's first and last day so the dashboard can render a stable axis. Counts are per calendar
    /// day in UTC.
    /// </returns>
    /// <remarks>
    /// This is the reference case for the additive-evolution policy on this interface: it is a default interface
    /// method precisely so that adding it did not break existing implementers. The default is correct but loads
    /// every occurrence for the cron job into memory to aggregate it, so any provider that can express a
    /// <c>GROUP BY</c> in storage should override it.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    async Task<CronOccurrenceStatusCount[]> GetCronOccurrenceGraphStatusCountsAsync(
        Guid cronJobId,
        DateTime today,
        CancellationToken cancellationToken = default
    )
    {
        var occurrences = await GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronJobId, cancellationToken)
            .ConfigureAwait(false);
        var range = CronOccurrenceGraphRangeSelector.Select(occurrences.Select(x => x.ScheduledAt.UtcDateTime), today);
        var counts = occurrences
            .Where(x =>
                x.ScheduledAt.UtcDateTime.Date >= range.StartDate && x.ScheduledAt.UtcDateTime.Date <= range.EndDate
            )
            .GroupBy(x => new { x.ScheduledAt.UtcDateTime.Date, x.Status })
            .Select(group => new CronOccurrenceStatusCount
            {
                Date = group.Key.Date,
                Status = group.Key.Status,
                Count = group.Count(),
            });

        return CronOccurrenceGraphRangeSelector.AddRangeBoundaries(counts, range);
    }

    /// <summary>
    /// Page of cron occurrences with their owning definition attached, for dashboard listings.
    /// </summary>
    /// <param name="predicate">
    /// Filter selecting the occurrences to page — typically "belongs to this cron definition".
    /// </param>
    /// <param name="pageNumber">The <b>1-based</b> page to return.</param>
    /// <param name="pageSize">Maximum number of occurrences on the page.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// The requested page, newest first, with the total matching count. As with
    /// <see cref="GetAllCronJobOccurrencesAsync"/> the exact ordering key is provider-defined; ties on it are broken
    /// by <c>Id</c>, so each occurrence appears on exactly one page.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<PaginationResult<CronJobOccurrenceEntity>> GetAllCronJobOccurrencesPaginatedAsync(
        Expression<Func<CronJobOccurrenceEntity, bool>> predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Inserts occurrence rows directly, bypassing the scheduler's materialization path. Used for on-demand
    /// "run this cron now" requests and by management tooling.
    /// </summary>
    /// <param name="cronJobOccurrences">The occurrence rows to insert.</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>The number of occurrences inserted; rows whose identifier already exists are skipped.</returns>
    /// <remarks>
    /// Unlike <see cref="QueueCronJobOccurrencesAsync"/> this takes no ownership and stamps no lease — the rows
    /// land unclaimed and are picked up by a later scheduler sweep.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> InsertCronJobOccurrencesAsync(
        CronJobOccurrenceEntity[] cronJobOccurrences,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Inserts one on-demand "run this cron now" occurrence, stamping its <c>ScheduledAt</c> from the store's own
    /// clock in the same write.
    /// </summary>
    /// <param name="occurrence">
    /// The occurrence to insert. Its incoming <c>ScheduledAt</c> is ignored; on return it carries the persisted one.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>The <c>ScheduledAt</c> the occurrence was persisted with.</returns>
    /// <remarks>
    /// Claims decide due-ness on the store's clock, so an occurrence stamped from a node minutes ahead of the database
    /// would not be claimable until the database caught up whenever its immediate acquire loses (for example to a
    /// saturated cluster limit). Otherwise this behaves as <see cref="InsertCronJobOccurrencesAsync"/>.
    /// <para>
    /// <b>The stamp must be the store's CURRENT STATEMENT clock</b> — PostgreSQL <c>clock_timestamp()</c>, SQL Server
    /// <c>SYSUTCDATETIME()</c> — read inside the inserting write, never a transaction-start clock. A store with no such
    /// clock may use the host's <see cref="TimeProvider"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The occurrence's cron definition does not exist.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<DateTimeOffset> InsertRunNowCronJobOccurrenceAsync(
        CronJobOccurrenceEntity occurrence,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Starts a recurring workflow definition on demand: under the definition's lock, checks overlap and writes the
    /// workflow with a succeeded occurrence that records the firing, all in one transaction.
    /// </summary>
    /// <param name="occurrence">
    /// The occurrence to record, with <c>Id</c> and <c>CronJobId</c> set. The provider stamps its due and completion
    /// times from the store clock.
    /// </param>
    /// <param name="workflow">The workflow built from the definition's template.</param>
    /// <param name="expectedScheduleRevision">
    /// The <see cref="CronJobEntity.ScheduleRevision"/> <paramref name="workflow"/> was built from.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns>What happened. Only <see cref="RecurringWorkflowRunNowOutcome.Started"/> writes anything.</returns>
    /// <remarks>
    /// The overlap rule is the same one the scheduled firing applies: with <see cref="CronOverlapPolicy.Skip"/>, any
    /// workflow of this definition that is not final, or still has an unfinished job, refuses the start.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<RecurringWorkflowRunNowResult> MaterializeRunNowRecurringWorkflowAsync(
        CronJobOccurrenceEntity occurrence,
        RecurringWorkflowRun workflow,
        long expectedScheduleRevision,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Whether any workflow started by the definition is not final, or still has an unfinished job. A definition in
    /// that state cannot be deleted, and under <see cref="CronOverlapPolicy.Skip"/> starts nothing new.
    /// </summary>
    /// <param name="cronJobId">Identifier of the recurring workflow definition.</param>
    /// <param name="cancellationToken">Token that aborts the read.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<bool> HasUnfinishedRecurringWorkflowAsync(Guid cronJobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes cron occurrence rows — the history-pruning path for the dashboard.
    /// </summary>
    /// <param name="cronJobOccurrences">Identifiers of the occurrences to delete.</param>
    /// <param name="cancellationToken">Token that aborts the delete.</param>
    /// <returns>The number of occurrences deleted.</returns>
    /// <remarks>
    /// Unconditional: a running occurrence is deleted out from under its executing node, which surfaces there as
    /// lease loss on the next renewal.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<int> RemoveCronJobOccurrencesAsync(Guid[] cronJobOccurrences, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims specific cron occurrences for immediate out-of-band execution — the on-demand "run this now" path —
    /// taking them straight to <c>InProgress</c> with a fresh lease. The cron mirror of
    /// <see cref="AcquireImmediateTimeJobsAsync"/>.
    /// </summary>
    /// <param name="occurrenceIds">
    /// The occurrences to claim. An empty array returns an empty result without touching storage.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the claim.</param>
    /// <returns>
    /// Only the occurrences this node actually claimed, with their cron definition attached so the function name
    /// and payload are resolvable. An empty result means the request was fully lost and nothing should be executed.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The relational provider returns empty when coordination membership is not established, because it has no
    /// owner identity to stamp.
    /// </para>
    /// <para>
    /// A cancellation or store fault partway through ends the claim as it does for
    /// <see cref="AcquireImmediateTimeJobsAsync"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was signalled before any row was claimed.
    /// </exception>
    Task<CronJobOccurrenceEntity[]> AcquireImmediateCronOccurrencesAsync(
        Guid[] occurrenceIds,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns per-status counts of every cron occurrence, aggregated in storage — the dashboard's overall-status
    /// read. The cron counterpart of <see cref="GetTimeJobStatusCountsAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// One entry per observed status; statuses with no rows are omitted. Entries are ordered by the most recent
    /// scheduled time carrying that status, most recent first, so a caller merging several sources' counts keeps a
    /// stable first-appearance order.
    /// </returns>
    /// <remarks>
    /// Default interface method for additive evolution (see the interface remarks): the default projects through
    /// <see cref="GetAllCronJobOccurrencesAsync"/> and aggregates client-side, so existing implementers keep
    /// compiling; providers that can express a <c>GROUP BY</c> should override it.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    async Task<IList<(JobStatus Status, int Count)>> GetCronOccurrenceStatusCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        var occurrences = await GetAllCronJobOccurrencesAsync(predicate: null, cancellationToken).ConfigureAwait(false);

        return
        [
            .. occurrences
                .GroupBy(x => x.Status)
                .Select(group => (Status: group.Key, Count: group.Count(), LastSeen: group.Max(x => x.ScheduledAt)))
                .OrderByDescending(x => x.LastSeen)
                .Select(x => (x.Status, x.Count)),
        ];
    }

    /// <summary>
    /// Returns per-(day, status) counts of cron occurrences whose scheduled time falls inside the inclusive UTC
    /// date window, aggregated in storage — the dashboard's cron-occurrence graph read.
    /// </summary>
    /// <param name="startDate">First UTC calendar day included.</param>
    /// <param name="endDate">Last UTC calendar day included (inclusive).</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// One entry per observed (date, status) pair; days and statuses with no rows are omitted, so callers zero-fill
    /// their own date axis. Counts are per calendar day in UTC.
    /// </returns>
    /// <remarks>
    /// Default interface method: the default projects through <see cref="GetAllCronJobOccurrencesAsync"/> and
    /// groups client-side; providers that can express a <c>GROUP BY</c> should override it.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    async Task<IList<(DateTime Date, JobStatus Status, int Count)>> GetCronOccurrenceDailyStatusCountsAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        var start = _UtcDayStart(startDate);
        DateTimeOffset? exclusiveEnd =
            endDate.Date < DateTime.MaxValue.Date ? _UtcDayStart(endDate.Date.AddDays(1)) : null;
        var occurrences = await GetAllCronJobOccurrencesAsync(
                exclusiveEnd is { } end
                    ? x => x.ScheduledAt >= start && x.ScheduledAt < end
                    : x => x.ScheduledAt >= start,
                cancellationToken
            )
            .ConfigureAwait(false);

        return occurrences
            .GroupBy(x => new { x.ScheduledAt.UtcDateTime.Date, x.Status })
            .Select(group => (group.Key.Date, group.Key.Status, group.Count()))
            .ToList();
    }

    /// <summary>
    /// Returns per-(day, status) counts of one cron definition's occurrences whose scheduled time falls inside the
    /// inclusive UTC date window, aggregated in storage — the dashboard's per-definition graph read.
    /// </summary>
    /// <param name="cronJobId">The cron definition whose occurrences are counted.</param>
    /// <param name="startDate">First UTC calendar day included.</param>
    /// <param name="endDate">Last UTC calendar day included (inclusive).</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// One entry per observed (date, status) pair; days and statuses with no rows are omitted, so callers zero-fill
    /// their own date axis. Counts are per calendar day in UTC.
    /// </returns>
    /// <remarks>
    /// Default interface method: the default projects through <see cref="GetAllCronJobOccurrencesAsync"/> and
    /// groups client-side; providers that can express a <c>GROUP BY</c> should override it.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    async Task<IList<(DateTime Date, JobStatus Status, int Count)>> GetCronOccurrenceDailyStatusCountsAsync(
        Guid cronJobId,
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        var start = _UtcDayStart(startDate);
        DateTimeOffset? exclusiveEnd =
            endDate.Date < DateTime.MaxValue.Date ? _UtcDayStart(endDate.Date.AddDays(1)) : null;
        var occurrences = await GetAllCronJobOccurrencesAsync(
                exclusiveEnd is { } end
                    ? x => x.CronJobId == cronJobId && x.ScheduledAt >= start && x.ScheduledAt < end
                    : x => x.CronJobId == cronJobId && x.ScheduledAt >= start,
                cancellationToken
            )
            .ConfigureAwait(false);

        return occurrences
            .GroupBy(x => new { x.ScheduledAt.UtcDateTime.Date, x.Status })
            .Select(group => (group.Key.Date, group.Key.Status, group.Count()))
            .ToList();
    }

    private static DateTimeOffset _UtcDayStart(DateTime date) =>
        new(DateTime.SpecifyKind(date.Date, DateTimeKind.Utc), TimeSpan.Zero);

    /// <summary>
    /// Returns per-owner counts of cron occurrences that currently hold an active lease (<c>Lease.State == Active</c>),
    /// aggregated in storage — the dashboard's machines panel read. The cron counterpart of
    /// <see cref="GetTimeJobLockedOwnerCountsAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>
    /// One entry per distinct non-null owner id, ordered by the most recent scheduled time among that owner's
    /// counted rows, most recent first. Rows with no owner id are omitted. Grouping is by the owner id's exact
    /// string; owner identity is case-insensitive, so a caller merging several sources folds case-insensitively
    /// client-side (first source's casing wins).
    /// </returns>
    /// <remarks>
    /// Default interface method: the default projects through <see cref="GetAllCronJobOccurrencesAsync"/> and
    /// aggregates client-side; providers that can express a <c>GROUP BY</c> should override it.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    async Task<IList<(string OwnerId, int Count)>> GetCronOccurrenceLockedOwnerCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        var occurrences = await GetAllCronJobOccurrencesAsync(
                x => x.Lease.State == RowLeaseState.Active,
                cancellationToken
            )
            .ConfigureAwait(false);

        return
        [
            .. occurrences
                .Where(x => x.Lease.Holder != null)
                .GroupBy(x => x.Lease.Holder!)
                .Select(group => (OwnerId: group.Key, Count: group.Count(), LastSeen: group.Max(x => x.ScheduledAt)))
                .OrderByDescending(x => x.LastSeen)
                .Select(x => (x.OwnerId, x.Count)),
        ];
    }

    #endregion

    #region Attempt history

    /// <summary>
    /// Opens the next attempt of a running time job: inserts an attempt numbered one past the run's last, with the
    /// claim owner and start time, when the job is still <c>InProgress</c> under the live lease of
    /// <paramref name="row"/>'s generation.
    /// </summary>
    /// <param name="row">The claimed running job (<see cref="JobExecutionState.ClaimedRow"/>).</param>
    /// <param name="claimOwner">The owner that claimed the run and is about to invoke its handler.</param>
    /// <param name="startedAt">When the executor invokes the handler (UTC).</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns><see langword="true"/> when an attempt was opened.</returns>
    /// <remarks>
    /// The executor calls it once per handler invocation, outside any other write, and treats it as best effort: a
    /// failed open never fails the run, and the write that ends the attempt then inserts it closed. Serialize the open
    /// with the writes that move the run out of <c>InProgress</c> (the relational store locks the run row), so an open
    /// that loses to such a write inserts nothing. The default opens nothing and returns <see langword="false"/>, so a
    /// provider without attempt history keeps working.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<bool> OpenTimeJobAttemptAsync(
        FencedRow<Guid> row,
        string claimOwner,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult(false);
    }

    /// <summary>
    /// Opens the next attempt of a running cron occurrence, as <see cref="OpenTimeJobAttemptAsync"/> describes for a
    /// time job.
    /// </summary>
    /// <param name="row">The claimed running occurrence (<see cref="JobExecutionState.ClaimedRow"/>).</param>
    /// <param name="claimOwner">The owner that claimed the run and is about to invoke its handler.</param>
    /// <param name="startedAt">When the executor invokes the handler (UTC).</param>
    /// <param name="cancellationToken">Token that aborts the write.</param>
    /// <returns><see langword="true"/> when an attempt was opened.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<bool> OpenCronJobOccurrenceAttemptAsync(
        FencedRow<Guid> row,
        string claimOwner,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult(false);
    }

    /// <summary>Returns every attempt of a time job, in attempt order.</summary>
    /// <param name="timeJobId">The time job.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The attempts, first attempt first; empty when the job has none or does not exist.</returns>
    /// <remarks>The default returns no attempts, for a provider without attempt history.</remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<IReadOnlyList<TimeJobAttemptEntity>> GetTimeJobAttemptsAsync(
        Guid timeJobId,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult<IReadOnlyList<TimeJobAttemptEntity>>([]);
    }

    /// <summary>Returns every attempt of a cron occurrence, in attempt order.</summary>
    /// <param name="occurrenceId">The cron occurrence.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The attempts, first attempt first; empty when the occurrence has none or does not exist.</returns>
    /// <remarks>The default returns no attempts, for a provider without attempt history.</remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<IReadOnlyList<CronJobOccurrenceAttemptEntity>> GetCronJobOccurrenceAttemptsAsync(
        Guid occurrenceId,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult<IReadOnlyList<CronJobOccurrenceAttemptEntity>>([]);
    }

    #endregion

    #region Change reads

    /// <summary>
    /// Returns the latest change marker (<see cref="BaseJobEntity.ChangedAt"/>) across time jobs, cron jobs, and cron
    /// job occurrences.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The latest marker, or <see langword="null"/> when the store holds no row.</returns>
    /// <remarks>
    /// One of the two reads <see cref="ReadChangesAsync"/> is built on; a provider that stamps
    /// <see cref="BaseJobEntity.ChangedAt"/> implements both. The default throws, because a store that does not stamp
    /// the marker cannot report changes.
    /// </remarks>
    /// <exception cref="NotSupportedException">The provider does not support change reads.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<DateTimeOffset?> GetLatestChangeMarkerAsync(CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException($"{GetType().Name} does not support Jobs change reads.");
    }

    /// <summary>
    /// Returns at most <paramref name="maxCount"/> rows of one table whose change marker lies after
    /// <paramref name="after"/> and at or before <paramref name="through"/>, ordered by marker and then identifier,
    /// starting after <paramref name="resumeAfter"/>.
    /// </summary>
    /// <param name="kind">The table to read.</param>
    /// <param name="after">Exclusive lower bound of the marker.</param>
    /// <param name="through">Inclusive upper bound of the marker.</param>
    /// <param name="resumeAfter">
    /// The keyset position of the last row an earlier call returned, exclusive, or <see langword="null"/> to start at
    /// <paramref name="after"/>.
    /// </param>
    /// <param name="maxCount">The most rows to return.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The rows, in <c>(ChangedAt, Id)</c> order as the store orders identifiers.</returns>
    /// <remarks>
    /// One of the two reads <see cref="ReadChangesAsync"/> is built on. Back it with an index on
    /// <c>(ChangedAt, Id)</c>: every node with an open dashboard stream calls it on every poll. The default throws.
    /// </remarks>
    /// <exception cref="NotSupportedException">The provider does not support change reads.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    Task<IReadOnlyList<JobChange>> ReadChangedRowsAsync(
        JobChangeKind kind,
        DateTimeOffset after,
        DateTimeOffset through,
        JobChangePosition? resumeAfter,
        int maxCount,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not support Jobs change reads.");
    }

    /// <summary>
    /// Returns a cursor at the store's latest change marker, so reads from it return the rows changed from now on.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The cursor to pass to the first <see cref="ReadChangesAsync"/>.</returns>
    /// <exception cref="NotSupportedException">The provider does not support change reads.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    async Task<JobChangeCursor> GetChangeStartCursorAsync(CancellationToken cancellationToken = default)
    {
        return JobChangeCursor.StartAt(await GetLatestChangeMarkerAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Returns at most <paramref name="pageSize"/> rows changed since <paramref name="cursor"/> across time jobs, cron
    /// jobs, and cron job occurrences, and the cursor to read from next.
    /// </summary>
    /// <param name="cursor">A cursor <see cref="GetChangeStartCursorAsync"/> or an earlier read returned.</param>
    /// <param name="pageSize">The most rows to return.</param>
    /// <param name="overlapWindow">
    /// How far before the end of one pass the next pass starts. Make it longer than the commit delay of the store's
    /// longest autonomous write, the time between stamping a row and committing it.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The changed rows and the next cursor.</returns>
    /// <remarks>
    /// <para>
    /// Reads run in passes (see <see cref="JobChangeCursor"/>). A read pages forward through the current pass; when
    /// the pass is exhausted it starts the next one at the store's latest marker, and when the exhausted pass returned
    /// nothing it reads the first page of the next pass in the same call. A row can be returned by more than one read,
    /// once per write and again while its marker lies inside an overlap window; <see cref="JobChange.Version"/> tells
    /// the repeats apart.
    /// </para>
    /// <para>
    /// A write enlisted in a caller's unit of work commits with the caller's transaction, possibly long after it was
    /// stamped; the unit re-stamps those rows after commit, so the overlap window needs to cover only the store's own
    /// writes. If the process stops between the commit and the re-stamp, the row shows on the next read of it rather
    /// than through a change read.
    /// </para>
    /// <para>
    /// Default interface method built on <see cref="GetLatestChangeMarkerAsync"/> and
    /// <see cref="ReadChangedRowsAsync"/>; a provider implements those two and inherits the pass logic.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="cursor"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="pageSize"/> is not positive, or <paramref name="overlapWindow"/> is negative.
    /// </exception>
    /// <exception cref="NotSupportedException">The provider does not support change reads.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    async Task<JobChangePage> ReadChangesAsync(
        JobChangeCursor cursor,
        int pageSize,
        TimeSpan overlapWindow,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(cursor);
        Argument.IsPositive(pageSize);
        Argument.IsPositiveOrZero(overlapWindow);

        var (changes, next, passComplete) = await _ReadPassPageAsync(cursor, pageSize, cancellationToken)
            .ConfigureAwait(false);

        if (!passComplete)
        {
            return new JobChangePage { Changes = changes, Cursor = next };
        }

        var latest = await GetLatestChangeMarkerAsync(cancellationToken).ConfigureAwait(false);
        var nextPass = cursor.NextPass(latest, overlapWindow);

        if (changes.Count != 0)
        {
            return new JobChangePage { Changes = changes, Cursor = nextPass };
        }

        (changes, next, _) = await _ReadPassPageAsync(nextPass, pageSize, cancellationToken).ConfigureAwait(false);

        return new JobChangePage { Changes = changes, Cursor = next };
    }

    private async Task<(IReadOnlyList<JobChange> Changes, JobChangeCursor Next, bool PassComplete)> _ReadPassPageAsync(
        JobChangeCursor cursor,
        int pageSize,
        CancellationToken cancellationToken
    )
    {
        JobChangeKind[] kinds =
        [
            JobChangeKind.TimeJob,
            JobChangeKind.CronJob,
            JobChangeKind.CronJobOccurrence,
            JobChangeKind.Workflow,
        ];
        var read = new List<JobChange>();
        var exhausted = true;

        foreach (var kind in kinds)
        {
            var rows = await ReadChangedRowsAsync(
                    kind,
                    cursor.PassAfter,
                    cursor.PassThrough,
                    cursor.PositionOf(kind),
                    pageSize,
                    cancellationToken
                )
                .ConfigureAwait(false);

            exhausted &= rows.Count < pageSize;
            read.AddRange(rows);
        }

        // OrderBy is stable, so each table's rows keep the store's (ChangedAt, Id) order and the page takes a prefix
        // of each table: the table's position can move to the last row taken from it.
        var page = read.OrderBy(static change => change.ChangedAt).Take(pageSize).ToArray();
        var next = cursor;

        foreach (var change in page)
        {
            next = next.WithPosition(change.Kind, new JobChangePosition(change.ChangedAt, change.Id));
        }

        return (page, next, exhausted && read.Count <= pageSize);
    }

    #endregion
}
