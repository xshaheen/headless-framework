// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Schedules generated <c>[Job]</c> classes without requiring callers to construct persistence entities or
/// copy durable job identities. A job with arguments is addressed by its argument type, and a job without arguments
/// by its class.
/// </summary>
public interface IJobScheduler
{
    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<Guid> ScheduleAsync<TArgs>(TArgs request, DateTime scheduledAt, CancellationToken cancellationToken = default);

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<Guid> ScheduleAsync<TArgs>(
        TArgs request,
        DateTime scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    );

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<JobScheduleResult> ScheduleKeyedAsync<TArgs>(
        JobKey key,
        TArgs request,
        DateTime scheduledAt,
        CancellationToken cancellationToken = default
    );

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<JobScheduleResult> ScheduleKeyedAsync<TArgs>(
        JobKey key,
        TArgs request,
        DateTime scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    );

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<JobScheduleResult> ReplaceKeyedAsync<TArgs>(
        JobKey key,
        long expectedGeneration,
        TArgs request,
        DateTime scheduledAt,
        CancellationToken cancellationToken = default
    );

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<JobScheduleResult> ReplaceKeyedAsync<TArgs>(
        JobKey key,
        long expectedGeneration,
        TArgs request,
        DateTime scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    );

    /// <summary>Schedules one durable keyed intent at an absolute instant. Repeating the same intent observes its current run, including terminal runs.</summary>
    /// <remarks>
    /// Within the key scope, intent consists of contract version, exact durable request bytes after middleware,
    /// and the UTC due instant truncated to microseconds. Retry and node-death policy differences, including
    /// explicit overrides, observe the existing generation without changing its captured policy.
    /// Options validation still applies.
    /// </remarks>
    Task<JobScheduleResult> ScheduleKeyedAsync<TArgs>(
        JobKey key,
        TArgs request,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    );

    /// <inheritdoc cref="ScheduleKeyedAsync{TArgs}(JobKey, TArgs, DateTimeOffset, CancellationToken)"/>
    Task<JobScheduleResult> ScheduleKeyedAsync<TArgs>(
        JobKey key,
        TArgs request,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    );

    /// <summary>Replaces or reschedules only a pending, unclaimed observed generation. A replay cannot advance another generation.</summary>
    /// <remarks>A successful replacement captures the call's resolved execution policy in generation N+1, even when its intent equals generation N.</remarks>
    Task<JobScheduleResult> ReplaceKeyedAsync<TArgs>(
        JobKey key,
        long expectedGeneration,
        TArgs request,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    );

    /// <inheritdoc cref="ReplaceKeyedAsync{TArgs}(JobKey, long, TArgs, DateTimeOffset, CancellationToken)"/>
    Task<JobScheduleResult> ReplaceKeyedAsync<TArgs>(
        JobKey key,
        long expectedGeneration,
        TArgs request,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    );

    /// <summary>Cancels the observed current generation. Claimed cancellation is cooperative.</summary>
    Task<JobScheduleResult> CancelKeyedAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Durably requests cooperative cancellation of the one-shot job identified by <paramref name="jobId"/>.
    /// </summary>
    /// <param name="jobId">The time-job identifier.</param>
    /// <param name="cancellationToken">Cancels only the durable request operation.</param>
    /// <returns><see langword="true"/> only when this call records a new cancellation transition.</returns>
    /// <remarks>
    /// Cancelling a workflow fan-out step that already succeeded cancels its group while the join has not finished:
    /// each branch or join still waiting ends <c>Cancelled</c>, each one already claimed gets a cooperative request,
    /// and the join never runs its handler. A step that has not finished cancels as one row, and its group is skipped
    /// with it.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<bool> CancelAsync(Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Durably cancels the workflow identified by <paramref name="workflowId"/>: pending members move to
    /// <c>Cancelled</c>, claimed or running members receive a cooperative cancellation request, and the workflow
    /// instance records <c>CancelRequested</c> when at least one member was still unfinished.
    /// </summary>
    /// <param name="workflowId">The workflow identifier (equal to the root job's identifier).</param>
    /// <param name="cancellationToken">Cancels only the durable request operation.</param>
    /// <returns>
    /// <see langword="true"/> when this call recorded cancellation against at least one unfinished member;
    /// <see langword="false"/> when the workflow is unknown, already finished, already cancelling, had no unfinished
    /// members, or is refused by the caller's tenant scope.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<bool> CancelWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the persisted workflow instance and its per-status step counts (excluding the internal completion row).
    /// </summary>
    /// <param name="workflowId">The workflow identifier (equal to the root job's identifier).</param>
    /// <param name="cancellationToken">Cancels the read operation.</param>
    /// <returns>
    /// The workflow run projection, or <see langword="null"/> when the workflow does not exist or is refused by the
    /// caller's tenant scope.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads an ordered, bounded page of persisted workflow instance transition events strictly after
    /// <paramref name="afterRevision"/>.
    /// </summary>
    /// <param name="workflowId">The workflow identifier (equal to the root job's identifier).</param>
    /// <param name="afterRevision">Optional exclusive revision cursor; <see langword="null"/> starts from revision 1.</param>
    /// <param name="limit">Maximum events to return (default 100, maximum 200).</param>
    /// <param name="cancellationToken">Cancels the read operation.</param>
    /// <returns>
    /// The ordered events page, or <see langword="null"/> when the workflow does not exist or access is refused by the
    /// caller's tenant scope.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is outside <c>1..200</c> or <paramref name="afterRevision"/> is negative.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<IReadOnlyList<JobWorkflowEvent>?> GetWorkflowEventsAsync(
        Guid workflowId,
        long? afterRevision = null,
        int limit = 100,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Resets failed compensation undo jobs of <paramref name="workflowId"/> in place with fresh retry budgets,
    /// returning the workflow from <see cref="JobWorkflowStatus.CompensationFailed"/> to
    /// <see cref="JobWorkflowStatus.Compensating"/> and re-arming workflow completion.
    /// </summary>
    /// <param name="workflowId">The workflow identifier.</param>
    /// <param name="repair">Optimistic concurrency revision, trusted operator actor, and reason.</param>
    /// <param name="cancellationToken">Cancels the repair operation.</param>
    /// <returns>
    /// <see langword="true"/> when the transition committed; <see langword="false"/> when missing, unauthorized by
    /// tenant scope, revision mismatch, wrong state, active rollback leases remain, or there is nothing to resume.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="repair"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="repair"/> has blank, oversized, or invalid <c>Actor</c> or <c>Reason</c>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="repair"/> has <c>ExpectedRevision &lt; 1</c>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<bool> ResumeCompensationAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Waives a single failed undo job (<paramref name="compensationJobId"/>) of <paramref name="workflowId"/>.
    /// When this clears the last failure, returns the workflow to <see cref="JobWorkflowStatus.Compensating"/> and
    /// re-arms completion.
    /// </summary>
    /// <param name="workflowId">The workflow identifier.</param>
    /// <param name="compensationJobId">Identifier of the failed undo job to waive.</param>
    /// <param name="repair">Optimistic concurrency revision, trusted operator actor, and reason.</param>
    /// <param name="cancellationToken">Cancels the repair operation.</param>
    /// <returns>
    /// <see langword="true"/> when the waiver committed; <see langword="false"/> when missing, unauthorized, revision
    /// mismatch, wrong state, active rollback leases remain, or <paramref name="compensationJobId"/> is not a failed
    /// undo of this workflow.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="repair"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="repair"/> has blank, oversized, or invalid <c>Actor</c> or <c>Reason</c>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="repair"/> has <c>ExpectedRevision &lt; 1</c>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<bool> SkipCompensationAsync(
        Guid workflowId,
        Guid compensationJobId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Accepts the outstanding rollback risk for <paramref name="workflowId"/> in
    /// <see cref="JobWorkflowStatus.CompensationFailed"/>, marks pending/failed descriptors resolved, settles
    /// completion, stamps <c>CompletedAt</c> and <c>PurgeAfter</c>, and transitions the workflow to
    /// <see cref="JobWorkflowStatus.Resolved"/>.
    /// </summary>
    /// <param name="workflowId">The workflow identifier.</param>
    /// <param name="repair">Optimistic concurrency revision, trusted operator actor, and reason.</param>
    /// <param name="cancellationToken">Cancels the repair operation.</param>
    /// <returns>
    /// <see langword="true"/> when the workflow ended <see cref="JobWorkflowStatus.Resolved"/>; <see langword="false"/>
    /// when missing, unauthorized, revision mismatch, wrong state, or active rollback leases remain.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="repair"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="repair"/> has blank, oversized, or invalid <c>Actor</c> or <c>Reason</c>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="repair"/> has <c>ExpectedRevision &lt; 1</c>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<bool> ResolveWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reopens a <see cref="JobWorkflowStatus.Failed"/> workflow (with <see cref="JobWorkflowEndReason.Failure"/>,
    /// no rollback jobs, and an absent or unexpired deadline on the store clock) by atomically resetting the unhandled
    /// failure frontier, its causal descendants, and the workflow completion row while preserving untouched steps,
    /// results, checkpoints, attempts, and lease generations.
    /// </summary>
    /// <param name="workflowId">The workflow identifier.</param>
    /// <param name="repair">Optimistic concurrency revision, trusted operator actor, and reason.</param>
    /// <param name="cancellationToken">Cancels the repair operation.</param>
    /// <returns>
    /// <see langword="true"/> when the retry committed and the workflow returned to
    /// <see cref="JobWorkflowStatus.Running"/>; <see langword="false"/> when missing, unauthorized by tenant scope,
    /// revision mismatch, wrong status or end reason, deadline elapsed, rollback jobs exist, or the selected reset
    /// set is empty or includes a success, cancellation, non-run-condition skip, or armed/consumed/closed wait.
    /// <see langword="false"/> is also returned for a recurring workflow whose definition forbids overlap and has
    /// other unfinished work.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="repair"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="repair"/> has blank, oversized, or invalid <c>Actor</c> or <c>Reason</c>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="repair"/> has <c>ExpectedRevision &lt; 1</c>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<bool> RetryWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Creates or replaces a schedule policy and, in the same transaction, moves the next run of every cron definition
    /// that follows it to an instant the new calendar admits.
    /// </summary>
    /// <param name="policy">The policy. Its version and seed owner are ignored.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The stored policy, with the version the store gave it.</returns>
    /// <remarks>
    /// Date providers the policy names are asked here, never while a job is scheduled. Policies are shared by every
    /// tenant. A policy declared in code is overwritten by the next seed.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// The policy is invalid, admits no instant, or references itself through another policy.
    /// </exception>
    /// <exception cref="JobSchedulePolicyNotFoundException">A referenced policy does not exist.</exception>
    Task<SchedulePolicy> UpsertSchedulePolicyAsync(
        SchedulePolicy policy,
        CancellationToken cancellationToken = default
    );

    /// <summary>Deletes a schedule policy nothing follows.</summary>
    /// <param name="name">The policy name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="false"/> when no policy has the name.</returns>
    /// <exception cref="JobSchedulePolicyInUseException">
    /// A cron definition, paused ones included, or another policy references it.
    /// </exception>
    Task<bool> DeleteSchedulePolicyAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Durably pauses one cron definition and prevents pending occurrences from starting.</summary>
    /// <param name="cronJobId">The cron-definition identifier.</param>
    /// <param name="cancellationToken">Cancels the durable pause operation.</param>
    /// <returns><see langword="true"/> only when this call changes the definition to paused.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<bool> PauseCronAsync(Guid cronJobId, CancellationToken cancellationToken = default);

    /// <summary>Durably resumes one cron definition and schedules exactly its first occurrence after resume time.</summary>
    /// <param name="cronJobId">The cron-definition identifier.</param>
    /// <param name="cancellationToken">Cancels the durable resume operation.</param>
    /// <returns><see langword="true"/> only when this call changes the definition to active.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<bool> ResumeCronAsync(Guid cronJobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts a <c>Failed</c> standalone time job back to <c>Idle</c> so it runs again as soon as a node claims it.
    /// </summary>
    /// <param name="timeJobId">The time-job identifier.</param>
    /// <param name="cancellationToken">Cancels only the durable requeue operation.</param>
    /// <returns>
    /// <see cref="JobRequeueOutcome.Requeued"/> when this call moved the row; otherwise the refusal reason, with the row
    /// unchanged.
    /// </returns>
    /// <remarks>
    /// The row restarts its retry budget: <c>RetryCount</c> returns to 0, the stored exception, owner, and lease are
    /// cleared, and its scheduled time moves to the store's current instant. Its stored retry count and delays are
    /// kept. A chain member and a superseded keyed generation are refused. Requeue is one conditional transition from
    /// <c>Failed</c>, so repeating it, or racing it against another requeue, moves the row at most once.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<JobRequeueOutcome> RequeueAsync(Guid timeJobId, CancellationToken cancellationToken = default);

    /// <summary>Puts a <c>Failed</c> cron occurrence back to <c>Idle</c> so it runs again.</summary>
    /// <param name="occurrenceId">The cron-occurrence identifier.</param>
    /// <param name="cancellationToken">Cancels only the durable requeue operation.</param>
    /// <returns>
    /// <see cref="JobRequeueOutcome.Requeued"/> when this call moved the row; otherwise the refusal reason, with the row
    /// unchanged.
    /// </returns>
    /// <remarks>
    /// The occurrence keeps its scheduled time, which identifies the scheduled instant it stands for, so the fallback
    /// claim picks it up rather than the main peek. When its definition forbids overlapping runs, the request is
    /// refused while another occurrence of that definition is unfinished. The check runs under the same definition
    /// lock that occurrence creation takes, so a requeue cannot slip in beside a newly created run.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<JobRequeueOutcome> RequeueOccurrenceAsync(Guid occurrenceId, CancellationToken cancellationToken = default);

    /// <summary>Enqueues a typed job for immediate execution and returns its persisted entity identifier.</summary>
    /// <remarks>
    /// The job is due at the store's instant when its row is written, read inside the write, not at this node's
    /// clock, so a node ahead of the database does not leave a row the store will not claim yet. A store without a
    /// statement clock uses the host's <see cref="TimeProvider"/>.
    /// </remarks>
    Task<Guid> EnqueueAsync<TArgs>(TArgs request, CancellationToken cancellationToken = default);

    Task<Guid> EnqueueAsync<TArgs>(TArgs request, JobOptions? options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Enqueues a typed <see cref="JobWorkflow"/>: resolves every node's generated descriptor, enforces the configured
    /// maximum chain depth, and persists the root together with its whole descendant tree atomically through the
    /// existing manager add path. Returns the persisted root job identifier.
    /// </summary>
    /// <param name="chain">The immutable chain produced by <c>JobWorkflowBuilder.Build()</c>.</param>
    /// <param name="cancellationToken">Cancels the enqueue before the rows are stored; once stored, the call returns the root id even when immediate start fails or the token is cancelled, and the scheduler starts the job.</param>
    /// <returns>The persisted identifier of the chain's root job.</returns>
    /// <remarks>
    /// Every node is validated before any row is written: an unmapped payload or a descriptor/step mismatch fails
    /// before persistence, and a chain deeper than the configured limit is rejected naming that limit. Each call
    /// materializes fresh entities, so re-enqueueing a wait-free built chain yields independent trees. Workflows that
    /// declare <c>WaitFor</c> reserve each <c>(SignalName, Occurrence)</c> uniquely per tenant scope, and those
    /// reservations survive workflow deletion until signal tombstone retention expires; re-enqueueing the same wait
    /// occurrence in the same scope before purge throws <see cref="InvalidOperationException"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The chain is deeper than the configured maximum chain depth.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled before the rows are stored.</exception>
    Task<Guid> EnqueueAsync(JobWorkflow chain, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a typed signal for the durable workflow wait matching <paramref name="key"/> and
    /// <paramref name="occurrence"/> in the caller's ambient tenant scope (or system scope when none is present).
    /// </summary>
    /// <typeparam name="T">The non-null signal payload type declared by <paramref name="key"/>.</typeparam>
    /// <param name="key">The immutable signal contract shared with the workflow's <c>WaitFor</c> declaration.</param>
    /// <param name="occurrence">Unique business occurrence identity validated like a stable name and compared ordinally.</param>
    /// <param name="payload">
    /// Deterministic payload derived solely from the incoming event or message; non-deterministic values turn
    /// redeliveries into <see cref="JobSignalOutcome.Conflict"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the signal operation.</param>
    /// <returns>The classified <see cref="JobSignalOutcome"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="payload"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="occurrence"/> violates <see cref="JobContract"/> identity rules.</exception>
    /// <exception cref="InvalidOperationException">
    /// The serialized payload exceeds the configured maximum value bytes, or the unmatched early-reply bound for this
    /// scope and signal name has been reached.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    Task<JobSignalOutcome> SignalAsync<T>(
        JobSignalKey<T> key,
        string occurrence,
        T payload,
        CancellationToken cancellationToken = default
    )
        where T : notnull;

    /// <summary>
    /// Sends a typed signal for the durable workflow wait matching <paramref name="key"/> and
    /// <paramref name="occurrence"/> with explicit routing options (such as <see cref="JobSignalOptions.TenantId"/>
    /// for system-scope webhooks or message consumers targeting a tenant's workflow).
    /// </summary>
    /// <inheritdoc cref="SignalAsync{T}(JobSignalKey{T},string,T,CancellationToken)"/>
    /// <param name="options">Optional routing options; when <see langword="null"/>, resolves the ambient tenant or system scope.</param>
    Task<JobSignalOutcome> SignalAsync<T>(
        JobSignalKey<T> key,
        string occurrence,
        T payload,
        JobSignalOptions? options,
        CancellationToken cancellationToken = default
    )
        where T : notnull;

    /// <summary>Schedules a typed one-shot job and returns its persisted entity identifier.</summary>
    Task<Guid> ScheduleAsync<TArgs>(
        TArgs request,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    );

    Task<Guid> ScheduleAsync<TArgs>(
        TArgs request,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    );

    /// <summary>Schedules an ordinary one-shot job due the delay after the store's clock at write time; delay must be non-negative.</summary>
    /// <remarks>
    /// The store adds the delay to its own instant inside the write, so this node's clock skew from the database does
    /// not move the due time. A store without a statement clock (an EF backend other than PostgreSQL or SQL Server)
    /// uses the host's <see cref="TimeProvider"/> instead. Through a unit of work the delay is anchored at the write,
    /// not at the commit. <c>CreatedAt</c> still comes from this node's clock.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="delay"/> is negative (thrown synchronously), or overflows when added to the store's instant (no
    /// row is written).
    /// </exception>
    Task<Guid> ScheduleAfterAsync<TArgs>(TArgs request, TimeSpan delay, CancellationToken cancellationToken = default);

    /// <summary>Schedules an ordinary one-shot job due the delay after the store's clock at write time; delay must be non-negative.</summary>
    Task<Guid> ScheduleAfterAsync<TArgs>(
        TArgs request,
        TimeSpan delay,
        JobOptions? options,
        CancellationToken cancellationToken = default
    );

    /// <summary>Creates a recurring workflow: each firing starts a new workflow from <paramref name="workflow"/>.</summary>
    /// <param name="workflow">The workflow to repeat.</param>
    /// <param name="cronExpression">Six-field cron expression.</param>
    /// <param name="cancellationToken">Token to observe while creating the definition.</param>
    /// <returns>The identifier of the recurring definition.</returns>
    /// <inheritdoc cref="ScheduleRecurringAsync(JobWorkflow,string,RecurringJobOptions?,CancellationToken)" path="/exception"/>
    Task<Guid> ScheduleRecurringAsync(
        JobWorkflow workflow,
        string cronExpression,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Creates a recurring workflow with explicit options: each firing starts a new workflow from
    /// <paramref name="workflow"/>.
    /// </summary>
    /// <param name="workflow">
    /// The workflow to repeat. It is compiled and stored now, so later changes to the job classes' defaults do not
    /// alter it.
    /// </param>
    /// <param name="cronExpression">Six-field cron expression.</param>
    /// <param name="options">
    /// Options of the recurring definition. Retries, retry delays, and node-death policy belong to each step's own
    /// options and are rejected here.
    /// </param>
    /// <param name="cancellationToken">Token to observe while creating the definition.</param>
    /// <returns>The identifier of the recurring definition.</returns>
    /// <exception cref="JobValidationException">
    /// The workflow has an absolute deadline or scheduled time, waits for a signal, or names a tenant: none of these
    /// can repeat. Or <paramref name="options"/> sets a per-step setting.
    /// </exception>
    Task<Guid> ScheduleRecurringAsync(
        JobWorkflow workflow,
        string cronExpression,
        RecurringJobOptions? options,
        CancellationToken cancellationToken = default
    );

    /// <summary>Creates a typed recurring definition and returns the persisted cron-definition identifier.</summary>
    Task<Guid> ScheduleRecurringAsync<TArgs>(
        TArgs request,
        string cronExpression,
        CancellationToken cancellationToken = default
    );

    Task<Guid> ScheduleRecurringAsync<TArgs>(
        TArgs request,
        string cronExpression,
        RecurringJobOptions? options,
        CancellationToken cancellationToken = default
    );

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<Guid> ScheduleAsync<TJob>(DateTime scheduledAt, CancellationToken cancellationToken = default)
        where TJob : IJob;

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<Guid> ScheduleAsync<TJob>(
        DateTime scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob;

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<JobScheduleResult> ScheduleKeyedAsync<TJob>(
        JobKey key,
        DateTime scheduledAt,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob;

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<JobScheduleResult> ScheduleKeyedAsync<TJob>(
        JobKey key,
        DateTime scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob;

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<JobScheduleResult> ReplaceKeyedAsync<TJob>(
        JobKey key,
        long expectedGeneration,
        DateTime scheduledAt,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob;

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    Task<JobScheduleResult> ReplaceKeyedAsync<TJob>(
        JobKey key,
        long expectedGeneration,
        DateTime scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob;

    /// <summary>Enqueues a job that takes no arguments for immediate execution and returns its persisted entity identifier.</summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class to run.</typeparam>
    /// <exception cref="JobFunctionNotFoundException"><typeparamref name="TJob"/> is not a registered job.</exception>
    Task<Guid> EnqueueAsync<TJob>(CancellationToken cancellationToken = default)
        where TJob : IJob;

    /// <inheritdoc cref="EnqueueAsync{TJob}(CancellationToken)"/>
    Task<Guid> EnqueueAsync<TJob>(JobOptions? options, CancellationToken cancellationToken = default)
        where TJob : IJob;

    /// <summary>Schedules a one-shot run of a job that takes no arguments and returns its persisted entity identifier.</summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class to run.</typeparam>
    /// <exception cref="JobFunctionNotFoundException"><typeparamref name="TJob"/> is not a registered job.</exception>
    Task<Guid> ScheduleAsync<TJob>(DateTimeOffset scheduledAt, CancellationToken cancellationToken = default)
        where TJob : IJob;

    /// <inheritdoc cref="ScheduleAsync{TJob}(DateTimeOffset, CancellationToken)"/>
    Task<Guid> ScheduleAsync<TJob>(
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob;

    /// <summary>Schedules a one-shot run of a job that takes no arguments due the delay after the store's clock at write time; delay must be non-negative.</summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class to run.</typeparam>
    Task<Guid> ScheduleAfterAsync<TJob>(TimeSpan delay, CancellationToken cancellationToken = default)
        where TJob : IJob;

    /// <inheritdoc cref="ScheduleAfterAsync{TJob}(TimeSpan, CancellationToken)"/>
    Task<Guid> ScheduleAfterAsync<TJob>(
        TimeSpan delay,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob;

    /// <summary>Creates a recurring definition for a job that takes no arguments and returns the persisted cron-definition identifier.</summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class to run.</typeparam>
    Task<Guid> ScheduleRecurringAsync<TJob>(string cronExpression, CancellationToken cancellationToken = default)
        where TJob : IJob;

    /// <inheritdoc cref="ScheduleRecurringAsync{TJob}(string, CancellationToken)"/>
    Task<Guid> ScheduleRecurringAsync<TJob>(
        string cronExpression,
        RecurringJobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob;

    /// <summary>Schedules a durable keyed intent for a job that takes no arguments at an absolute instant.</summary>
    /// <remarks>
    /// Within the key scope, intent consists of contract version, exact durable request bytes after middleware,
    /// and the UTC due instant truncated to microseconds.
    /// Retry and node-death policy differences, including explicit overrides, preserve the existing generation's
    /// captured policy. Options validation still applies.
    /// </remarks>
    Task<JobScheduleResult> ScheduleKeyedAsync<TJob>(
        JobKey key,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob;

    /// <inheritdoc cref="ScheduleKeyedAsync{TJob}(JobKey, DateTimeOffset, CancellationToken)"/>
    Task<JobScheduleResult> ScheduleKeyedAsync<TJob>(
        JobKey key,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob;

    /// <summary>Replaces or reschedules a pending, unclaimed observed generation of a job that takes no arguments.</summary>
    /// <remarks>A successful replacement captures the call's resolved execution policy in generation N+1, even when its intent equals generation N.</remarks>
    Task<JobScheduleResult> ReplaceKeyedAsync<TJob>(
        JobKey key,
        long expectedGeneration,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob;

    /// <inheritdoc cref="ReplaceKeyedAsync{TJob}(JobKey, long, DateTimeOffset, CancellationToken)"/>
    Task<JobScheduleResult> ReplaceKeyedAsync<TJob>(
        JobKey key,
        long expectedGeneration,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob;

    /// <summary>
    /// Erases one batch of the payloads stored for finished jobs, and keeps their rows and history. It commits on its
    /// own, even when called inside a unit of work.
    /// </summary>
    /// <param name="query">The tenant, filters, and batch size.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The counts per surface, and whether another call is needed.</returns>
    /// <remarks>
    /// <para>
    /// A standalone time job is eligible when its status is terminal and no node holds its lease: its request payload is
    /// cleared and its stored values are deleted. A workflow's jobs are eligible only when the workflow reached a final
    /// outcome, which excludes a running, compensating, or compensation-failed workflow, and no node holds a lease on
    /// any of its jobs: their requests, stored values, and compensation requests are erased. A signal reply is eligible
    /// when no workflow wait owns it, or its owner is such a final workflow. A reply no wait owns is removed, so a
    /// workflow enqueued later never receives it; <see cref="JobPayloadErasureQuery.CompletedBefore"/> keeps recent ones.
    /// </para>
    /// <para>
    /// Pending, claimed, and running jobs are left alone, as are cron definitions, cron occurrences, and their stored
    /// values. A finished job that is requeued or retried after erasure runs without its request.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is outside 1 to <see cref="JobPayloadErasureQuery.MaxBatchSize"/>.</exception>
    /// <exception cref="InvalidOperationException">The query's tenant is refused by the ambient tenant.</exception>
    /// <exception cref="NotSupportedException">The persistence provider does not support payload erasure.</exception>
    Task<JobPayloadErasureResult> ErasePayloadsAsync(
        JobPayloadErasureQuery query,
        CancellationToken cancellationToken = default
    );
}
