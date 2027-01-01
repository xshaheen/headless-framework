// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.Checks;
using Headless.Context;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Internal;
using Headless.MultiTenancy;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Jobs.Managers;

// Singleton core: stateless with respect to unit-of-work coordination. It takes IUnitOfWork? as an explicit
// argument on every Add/keyed-schedule path; the JobsManagerFacade in front of it passes the unit it was bound
// with (null for the autonomous receiver). Update/Delete never touched coordination and keep their original
// signatures.
internal partial class JobsManager(
    IJobPersistenceProvider persistenceProvider,
    IJobsHostScheduler jobsHostScheduler,
    TimeProvider timeProvider,
    IGuidGenerator guidGenerator,
    IJobsNotificationHubSender notificationHubSender,
    JobsExecutionContext executionContext,
    IJobsDispatcher dispatcher,
    CronScheduleCache cronScheduleCache,
    JobsPostCommitSignalService postCommitSignals,
    JobFunctionRegistry functionRegistry,
    ILogger<JobsManager> logger,
    IServiceScopeFactory? serviceScopeFactory = null,
    ICurrentTenant? currentTenant = null,
    IOptions<JobsTenancyOptions>? tenancyOptions = null,
    SchedulerOptionsBuilder? schedulerOptions = null,
    JobsRequestSerializationOptions? serializationOptions = null,
    JobsMetrics? metrics = null
)
{
    private readonly IJobsHostScheduler _jobsHostScheduler = Argument.IsNotNull(jobsHostScheduler);
    private readonly IJobsDispatcher _dispatcher = Argument.IsNotNull(dispatcher);
    private readonly JobsExecutionContext _executionContext = Argument.IsNotNull(executionContext);
    private readonly CronScheduleCache _cronScheduleCache = Argument.IsNotNull(cronScheduleCache);
    private readonly JobFunctionRegistry _functionRegistry = Argument.IsNotNull(functionRegistry);
    private readonly JobsPostCommitSignalService _postCommitSignals = Argument.IsNotNull(postCommitSignals);
    private readonly ILogger<JobsManager> _logger = Argument.IsNotNull(logger);
    private readonly JobsMetrics _metrics = metrics ?? JobsMetrics.Default;
    private readonly JobsFunctionTagBound _functionTags = new(Argument.IsNotNull(functionRegistry));

    // Read at chain-walk time for the ambient tenant used by the descendant escalation rule. Null in the unit
    // path (no DI registration) and in standalone hosts with no tenancy, where it is treated as no ambient tenant.
    private readonly ICurrentTenant? _currentTenant = currentTenant;
    private readonly bool _rejectCrossTenant = tenancyOptions?.Value.RejectCrossTenantEnqueue ?? false;
    private readonly bool _tenantRequired = tenancyOptions?.Value.TenantContextRequired ?? false;
    private readonly int? _workflowRetentionSeconds = schedulerOptions?.WorkflowRetentionSeconds;
    private readonly TimeSpan _signalEarlyReplyLifetime = schedulerOptions?.SignalEarlyReplyLifetime
        ?? JobValueLimits.DefaultSignalEarlyReplyLifetime;
    private readonly int _maxUnmatchedSignalReplies = schedulerOptions?.MaxUnmatchedSignalReplies
        ?? SchedulerOptionsBuilder.DefaultMaxUnmatchedSignalReplies;
    private readonly int _maxRequestBytes = serializationOptions?.MaxDecompressedRequestBytes
        ?? JobsRequestSerializationOptions.DefaultMaxDecompressedRequestBytes;

    // Add is the transaction-enlisting op: it returns the persisted entity and THROWS on any failure — validation
    // (JobValidationException), a dead/completed enlisted unit of work or a mis-wired provider (InvalidOperationException),
    // and persistence faults all propagate. On the enlisted path a propagated failure is the point: it lets the
    // caller's unit of work roll back rather than complete without the job row. Update/Delete are plain CRUD, never
    // touch coordination, and keep returning JobResult. Called only by JobsManagerFacade.
    internal Task<CronJobEntity> AddCronJobAsync(
        CronJobEntity entity,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        return _AddCronJobAsync(entity, unitOfWork, cancellationToken);
    }

    // See the throw-on-failure note on AddCronJobAsync above — the same applies to the time-job Add path.
    internal Task<TimeJobEntity> AddTimeJobAsync(
        TimeJobEntity entity,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        JobIntentFingerprint.RejectOrdinaryMutation(entity);
        _RejectReservedWorkflowFieldsOnTree(entity);
        return _AddTimeJobAsync(entity, unitOfWork, cancellationToken);
    }

    // Enqueues a job due `delay` after the store's clock at write time. The entity's ScheduledAt must be null on entry:
    // the store resolves it, so the enqueuing node's clock skew never shifts when the job becomes due. A schedule
    // middleware that sets an absolute ScheduledAt wins over the delay.
    internal Task<TimeJobEntity> AddTimeJobAfterAsync(
        TimeJobEntity entity,
        TimeSpan delay,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        _RejectInvalidDelayedEntry(entity, delay);
        JobIntentFingerprint.RejectOrdinaryMutation(entity);
        _RejectReservedWorkflowFieldsOnTree(entity);
        return _AddTimeJobCoreAsync(entity, unitOfWork, idempotency: null, delay, cancellationToken);
    }

    // Called only by JobsManagerFacade, which passes the unit it was bound with (null for the autonomous receiver).
    internal Task<TimeJobEntity> AddIdempotentTimeJobAsync(
        TimeJobEntity entity,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        JobIntentFingerprint.RejectOrdinaryMutation(entity);
        _RejectReservedWorkflowFieldsOnTree(entity);
        return _AddIdempotentTimeJobAsync(
            entity,
            idempotencyKey,
            idempotencyTtl,
            delay: null,
            unitOfWork,
            cancellationToken
        );
    }

    // The idempotent form of AddTimeJobAfterAsync: a creation is due `delay` after the store's clock at write time.
    // Called only by JobsManagerFacade.
    internal Task<TimeJobEntity> AddIdempotentTimeJobAfterAsync(
        TimeJobEntity entity,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeSpan delay,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        _RejectInvalidDelayedEntry(entity, delay);
        JobIntentFingerprint.RejectOrdinaryMutation(entity);
        _RejectReservedWorkflowFieldsOnTree(entity);
        return _AddIdempotentTimeJobAsync(entity, idempotencyKey, idempotencyTtl, delay, unitOfWork, cancellationToken);
    }

    // The delayed entry points are public through ITimeJobManager, so they reject their own bad input synchronously:
    // an entity that already carries an absolute ScheduledAt would silently drop the delay.
    private static void _RejectInvalidDelayedEntry(TimeJobEntity entity, TimeSpan delay)
    {
        Argument.IsNotNull(entity);
        Argument.IsGreaterThanOrEqualTo(delay, TimeSpan.Zero);
        Argument.IsTrue(
            entity.ScheduledAt is null,
            "A delayed time job must not carry a ScheduledAt: the store resolves its due time from the delay.",
            nameof(entity)
        );
    }

    internal Task<JobResult<CronJobEntity>> UpdateCronJobAsync(
        CronJobEntity cronJob,
        CancellationToken cancellationToken
    )
    {
        return _UpdateCronJobAsync(cronJob, cancellationToken);
    }

    internal Task<JobResult<TimeJobEntity>> UpdateTimeJobAsync(
        TimeJobEntity timeJob,
        CancellationToken cancellationToken
    )
    {
        return _UpdateTimeJobAsync(timeJob, cancellationToken);
    }

    internal Task<JobResult<CronJobEntity>> DeleteCronJobAsync(Guid id, CancellationToken cancellationToken)
    {
        return _DeleteCronJobAsync(id, cancellationToken);
    }

    internal Task<JobResult<TimeJobEntity>> DeleteTimeJobAsync(Guid id, CancellationToken cancellationToken)
    {
        return _DeleteTimeJobAsync(id, cancellationToken);
    }

    internal Task<List<TimeJobEntity>> AddTimeJobsBatchAsync(
        List<TimeJobEntity> entities,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        foreach (var entity in entities)
        {
            JobIntentFingerprint.RejectOrdinaryMutation(entity);
        }

        return _AddTimeJobsBatchAsync(entities, unitOfWork, cancellationToken);
    }

    internal Task<JobResult<List<TimeJobEntity>>> UpdateTimeJobsBatchAsync(
        List<TimeJobEntity> timeJobs,
        CancellationToken cancellationToken
    )
    {
        return _UpdateTimeJobsBatchAsync(timeJobs, cancellationToken);
    }

    internal Task<JobResult<TimeJobEntity>> DeleteTimeJobsBatchAsync(
        List<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        return _DeleteTimeJobsBatchAsync(ids, cancellationToken);
    }

    internal Task<List<CronJobEntity>> AddCronJobsBatchAsync(
        List<CronJobEntity> entities,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        return _AddCronJobsBatchAsync(entities, unitOfWork, cancellationToken);
    }

    internal Task<JobResult<List<CronJobEntity>>> UpdateCronJobsBatchAsync(
        List<CronJobEntity> cronJobs,
        CancellationToken cancellationToken
    )
    {
        return _UpdateCronJobsBatchAsync(cronJobs, cancellationToken);
    }

    internal Task<JobResult<CronJobEntity>> DeleteCronJobsBatchAsync(
        List<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        return _DeleteCronJobsBatchAsync(ids, cancellationToken);
    }

    private Task<TimeJobEntity> _AddTimeJobAsync(
        TimeJobEntity entity,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    ) => _AddTimeJobCoreAsync(entity, unitOfWork, idempotency: null, delay: null, cancellationToken);

    private Task<TimeJobEntity> _AddIdempotentTimeJobAsync(
        TimeJobEntity entity,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeSpan? delay,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        // Same bounded-string and TTL rules as every other durable Jobs identity; validated here (not only at
        // option resolution) because the manager is a public surface that receives both values directly.
        JobContract.ValidateName(idempotencyKey);
        JobContract.ValidateIdempotencyTtl(idempotencyTtl);
        return _AddTimeJobCoreAsync(entity, unitOfWork, (idempotencyKey, idempotencyTtl), delay, cancellationToken);
    }

    private async Task<TimeJobEntity> _AddTimeJobCoreAsync(
        TimeJobEntity entity,
        IUnitOfWork? unitOfWork,
        (string Key, TimeSpan Ttl)? idempotency,
        TimeSpan? delay,
        CancellationToken cancellationToken
    )
    {
        // The idempotent branch is savepoint-wrapped like keyed scheduling, so a savepoint-incapable transaction must
        // fail at capture, synchronously and before pipeline work, rather than after the schedule pipeline has run
        // and the unit of work is already retry-prevented.
        var coordinated = _TryCaptureCoordinatedContext(
            unitOfWork,
            entity.Function,
            idempotency is not null ? CoordinatedContextValidation.Idempotency : CoordinatedContextValidation.None
        );
        using var scheduleActivity = JobsDiagnostics.StartSchedule(JobType.TimeJob, entity.Function);
        var traceParent = JobTraceParent.Capture(scheduleActivity);
        var now = timeProvider.GetUtcNow();
        _StampTimeJobTree(entity, now, assignIds: true, traceParent);
        scheduleActivity?.SetTag("headless.job.id", entity.Id.ToString());

        // Mirror the batch path: on any pre-persistence failure, restore captured tenant mutations so a retried
        // entity is not treated as explicitly tenanted with a stale captured value.
        var tenantSnapshot = _SnapshotTreeTenants([entity]);
        var persisted = false;

        try
        {
            await _RunSchedulePipelineAsync(entity, cancellationToken).ConfigureAwait(false);
            _RejectReservedWorkflowFieldsOnTree(entity);
            _StampTimeJobTree(entity, now, assignIds: false, traceParent);
            _ResolveChainTenants(entity);

            if (!_functionRegistry.Functions.ContainsKey(entity.Function))
            {
                throw new JobValidationException($"Cannot find a registered job with identity {entity.Function}");
            }

            _EnsureValidRetries(entity);
            _EnsureValidJoinGroups(entity);

            try
            {
                delay = await _AdmitAsync(entity, delay, coordinated, keyed: false, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
                when (idempotency is not null
                    && exception
                        is JobSchedulePolicyRejectedException
                            or JobSchedulePolicyNotFoundException
                            or ArgumentException
                )
            {
                // A replay of accepted work must return that job, even once its policy would refuse it, is gone, or
                // no longer compiles here. The read reserves nothing, so a refused first call leaves the key free.
                var existing = coordinated is { } readContext
                    ? await readContext
                        .Writer.ReadIdempotentTimeJobIdAsync(
                            entity,
                            idempotency.Value.Key,
                            readContext.Relational,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                    : await persistenceProvider
                        .FindIdempotentTimeJobIdAsync(entity, idempotency.Value.Key, cancellationToken)
                        .ConfigureAwait(false);

                if (existing is not { } existingId)
                {
                    throw;
                }

                _logger.IdempotentEnqueueHit(entity.Function, existingId);
                entity.Id = existingId;
                persisted = true;

                return entity;
            }

            var dueTimes = new RelativeDueTimes();
            _ResolveRootDueTime(entity, delay ?? TimeSpan.Zero, dueTimes);

            _StoreScheduledTimesInUtc(entity);
            _LinkJoinGroups(entity, delay ?? TimeSpan.Zero, dueTimes);
            var seeder = dueTimes.Seeder;

            // The idempotent branch runs after the schedule pipeline and tenant resolution (the reservation
            // identity needs the final tenant scope) but before any write: a hit must not insert a row, arm
            // dispatch/restart/notify side effects, or emit a second set of enqueue effects.
            if (idempotency is { } window)
            {
                JobIdempotencyEnqueueResult result;
                if (coordinated is { } writeContext)
                {
                    _PrepareCoordinatedWrite(writeContext);
                    result = await writeContext
                        .Writer.WriteIdempotentTimeJobAsync(
                            entity,
                            window.Key,
                            window.Ttl,
                            seeder,
                            writeContext.Relational,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
                else
                {
                    result = await persistenceProvider
                        .AddIdempotentTimeJobAsync(entity, window.Key, window.Ttl, seeder, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (!result.Created)
                {
                    // Dedup hit: the reservation owns the first caller's job. Surface its ID through the returned
                    // entity and arm nothing — the creator's side effects already cover this key. Treat the call
                    // as persisted so the restore-finally does not scramble the observed entity's tenants.
                    _logger.IdempotentEnqueueHit(entity.Function, result.JobId);
                    entity.Id = result.JobId;
                    persisted = true;
                    return entity;
                }

                persisted = true;
                var createdDue = _CaptureDue(entity, dueTimes);

                if (coordinated is { } creatorContext)
                {
                    _SignalOnCommit(
                        creatorContext,
                        new TimeJobsCommittedSignal(this, [createdDue]),
                        JobChangeKind.TimeJob,
                        _WrittenTimeJobIds([entity])
                    );
                    return entity;
                }

                await _RunDirectTimeJobSideEffectsAsync([createdDue], cancellationToken).ConfigureAwait(false);
                return entity;
            }

            if (coordinated is { } context)
            {
                _PrepareCoordinatedWrite(context);
                // Write the row inside the caller's transaction; defer dispatch/scheduler/notify to commit. A
                // returned entity means the row was enlisted into the transaction (it commits with it), not that the
                // deferred dispatch ran — a post-commit dispatch failure is recovered by the scheduler's polling sweep.
                await context
                    .Writer.WriteTimeJobsAsync([entity], seeder, context.Relational, cancellationToken)
                    .ConfigureAwait(false);

                persisted = true;

                _SignalOnCommit(
                    context,
                    new TimeJobsCommittedSignal(this, [_CaptureDue(entity, dueTimes)]),
                    JobChangeKind.TimeJob,
                    _WrittenTimeJobIds([entity])
                );

                return entity;
            }

            // Direct path (no coordinator / non-relational scope): persist then run side effects in-band.
            await _InsertTimeJobsAsync([entity], seeder, cancellationToken).ConfigureAwait(false);

            persisted = true;

            await _RunDirectTimeJobSideEffectsAsync([_CaptureDue(entity, dueTimes)], cancellationToken)
                .ConfigureAwait(false);

            return entity;
        }
        finally
        {
            if (!persisted)
            {
                _RestoreTreeTenants(tenantSnapshot);
            }
        }
    }

    // A direct add has stored its rows when this runs, so nothing here may reach the caller as a failed enqueue: a
    // caller that retries would store the job twice. The claim ignores the caller's cancellation, because a cancelled
    // claim may have committed, and its rows would stay leased to nobody until the lease runs out.
    private async Task _RunDirectTimeJobSideEffectsAsync(TimeJobDue[] written, CancellationToken cancellationToken)
    {
        try
        {
            await _RunTimeJobSideEffectsAsync(
                    written,
                    nodeUtcNow: null,
                    claimCancellationToken: CancellationToken.None,
                    dispatchCancellationToken: cancellationToken
                )
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The rows are stored and the scheduler starts them, so a failed start is only logged.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogTimeJobSideEffectsFailed(exception, written.Length);
            _jobsHostScheduler.Restart();
        }

        await _TryNotifyTimeJobsAddedAsync(written).ConfigureAwait(false);
    }

    // Side effects of one time-job write: dispatch the due roots and wake the scheduler for the rest. The caller
    // notifies afterwards, so the dashboard reads the rows as the dispatch left them. Runs in-band on the direct path
    // and after the commit on the coordinated path, where the row is already committed, so the claim on its own
    // connection observes it. `startedTogether` holds the roots a shared pass of the post-commit worker already started.
    private async Task _RunTimeJobSideEffectsAsync(
        TimeJobDue[] written,
        DateTimeOffset? nodeUtcNow,
        CancellationToken claimCancellationToken,
        CancellationToken dispatchCancellationToken,
        IReadOnlySet<Guid>? startedTogether = null
    )
    {
        var due = new List<Guid>();
        DateTimeOffset? earliestWake = null;

        foreach (var job in written)
        {
            // Without a dispatcher (background services disabled) nothing starts here, whatever is due.
            if (!_dispatcher.IsEnabled || !_IsDueNow(job, nodeUtcNow))
            {
                earliestWake = _Earlier(earliestWake, job.ScheduledAt);
            }
            else if (startedTogether?.Contains(job.Id) is not true)
            {
                due.Add(job.Id);
            }

            earliestWake = _Earlier(earliestWake, job.WorkflowDeadlineAt);
        }

        if (due.Count > 0)
        {
            var acquired = await _QueueImmediateTimeJobsAsync([.. due], claimCancellationToken).ConfigureAwait(false);
            var admitted = 0;
            await _DispatchAcquiredAsync(acquired, _ => admitted++, dispatchCancellationToken).ConfigureAwait(false);

            // The ordinary scheduler claims due rows the fast path did not start: cluster-limited jobs, rows another node
            // took, every row of a custom store without immediate admission, and rows the dispatcher handed back. A
            // long-running job refused at the backlog cap counts as admitted: waking now would claim it into the same full
            // backlog, and the scheduler's own dispatch keeps a refused row leased instead of handing it back.
            if (admitted < due.Count)
            {
                _jobsHostScheduler.Restart();
            }
        }

        if (earliestWake is not null)
        {
            _jobsHostScheduler.RestartIfNeeded(earliestWake);
        }
    }

    // A write of many jobs names none of them; the dashboard's change reader picks those rows up.
    private Task _NotifyTimeJobsAddedAsync(TimeJobDue[] written)
    {
        return written is [var single]
            ? notificationHubSender.AddTimeJobNotifyAsync(single.Id)
            : notificationHubSender.AddTimeJobsBatchNotifyAsync();
    }

    // Claims the due roots of several writes in one statement batch, starts them in the order they were written, and
    // reports each one it started. A root it leaves out goes through its own write's side effects instead. One dispatch
    // takes the whole batch, because the dispatcher hands back every claimed row it did not start, whatever stops it.
    private async Task _StartDueTogetherAsync(
        IEnumerable<TimeJobDue> written,
        DateTimeOffset nodeUtcNow,
        Action<Guid> started,
        CancellationToken cancellationToken
    )
    {
        Guid[] due = _dispatcher.IsEnabled
            ? [.. written.Where(job => _IsDueNow(job, nodeUtcNow)).Select(job => job.Id)]
            : [];

        if (due.Length == 0)
        {
            return;
        }

        var acquired = await _QueueImmediateTimeJobsAsync(due, cancellationToken).ConfigureAwait(false);
        // The store returns claimed rows in its own order.
        TimeJobEntity[] ordered = [.. due.Join(acquired, id => id, job => job.Id, (_, job) => job)];
        await _DispatchAcquiredAsync(ordered, state => started(state.JobId), cancellationToken).ConfigureAwait(false);
    }

    private Task _DispatchAcquiredAsync(
        TimeJobEntity[] acquired,
        Action<JobExecutionState>? admitted,
        CancellationToken cancellationToken
    )
    {
        if (acquired.Length == 0)
        {
            return Task.CompletedTask;
        }

        var contexts = _BuildImmediateContextsFromNonGeneric(acquired);
        _CacheFunctionReferences(contexts.AsSpan());

        return _dispatcher.DispatchAsync(contexts, admitted, cancellationToken);
    }

    private static DateTimeOffset? _Earlier(DateTimeOffset? left, DateTimeOffset? right) =>
        left is null || right < left ? right : left;

    private Task<TimeJobEntity[]> _QueueImmediateTimeJobsAsync(Guid[] ids, CancellationToken cancellationToken) =>
        persistenceProvider is IJobImmediateAdmission admission
            ? admission.QueueImmediateTimeJobsAsync(ids, cancellationToken)
            : Task.FromResult(Array.Empty<TimeJobEntity>());

    // A root without a due time runs after `delay` (now when zero), and the store resolves it inside the write. An
    // absolute time (the caller's or a middleware's) keeps its instant.
    private static void _ResolveRootDueTime(TimeJobEntity root, TimeSpan delay, RelativeDueTimes dueTimes)
    {
        if (root.ScheduledAt is null)
        {
            dueTimes.Add(root.Id, delay);
        }
    }

    private async Task _InsertTimeJobsAsync(
        TimeJobEntity[] jobs,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken
    )
    {
        if (seeder is null)
        {
            await persistenceProvider
                .AddTimeJobsAsync(jobs, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await persistenceProvider.AddTimeJobsAsync(jobs, seeder, cancellationToken).ConfigureAwait(false);
        }
    }

    private TimeJobDue _CaptureDue(
        TimeJobEntity root,
        RelativeDueTimes dueTimes,
        DateTimeOffset? workflowDeadlineAt = null
    )
    {
        return new TimeJobDue(
            root.Id,
            root.ScheduledAt,
            dueTimes.DelayOf(root.Id),
            timeProvider.GetTimestamp(),
            workflowDeadlineAt
        );
    }

    /// <summary>
    /// Whether a written root is due now, decided without comparing a store-resolved due time to this node's clock.
    /// </summary>
    /// <remarks>
    /// A relative root was stamped at the store's instant plus its delay, so it is due once the time elapsed since its
    /// write returned covers the delay: <c>due &lt;= storeNow + elapsed + slack</c> reduces to
    /// <c>delay &lt;= elapsed + slack</c>. Elapsed time comes from this node's monotonic clock, which a wall-clock step
    /// cannot move, so a run-now root is always due whatever the node's skew, and still is after a slow commit; the
    /// by-id acquire's database gate makes a wrong guess cost one round trip. An absolute root is in the caller's own
    /// clock domain and is compared to this node's now, read at decision time when <paramref name="nodeUtcNow"/> is
    /// not supplied.
    /// </remarks>
    private bool _IsDueNow(TimeJobDue due, DateTimeOffset? nodeUtcNow)
    {
        if (due.RelativeDelay is { } delay)
        {
            return delay <= timeProvider.GetElapsedTime(due.WrittenAtTimestamp) + JobsDueSlack.Duration;
        }

        var now = nodeUtcNow ?? timeProvider.GetUtcNow();
        return due.ScheduledAt is { } scheduledAt && scheduledAt <= now.Add(JobsDueSlack.Duration);
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct TimeJobDue(
        Guid Id,
        DateTimeOffset? ScheduledAt,
        TimeSpan? RelativeDelay,
        long WrittenAtTimestamp,
        DateTimeOffset? WorkflowDeadlineAt = null
    );

    // The roots of one write whose due time the store resolves, each with its delay after the store's instant. One
    // instance per write, so every relative root of a batch is seeded from the same store read.
    private sealed class RelativeDueTimes
    {
        private readonly Dictionary<Guid, TimeSpan> _delays = [];

        // An all-absolute write passes no seeder, so it reads no clock.
        public TimeJobDueTimeSeeder? Seeder => _delays.Count == 0 ? null : _Seed;

        public void Add(Guid rootId, TimeSpan delay) => _delays[rootId] = delay;

        public TimeSpan? DelayOf(Guid rootId) => _delays.TryGetValue(rootId, out var delay) ? delay : null;

        private DateTimeOffset? _Seed(BaseJobEntity root, DateTimeOffset storeNow) =>
            _delays.TryGetValue(root.Id, out var delay) ? storeNow + delay : null;
    }

    private async Task<CronJobEntity> _AddCronJobAsync(
        CronJobEntity entity,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        var coordinated = _TryCaptureCoordinatedContext(unitOfWork, entity.Function, CoordinatedContextValidation.None);
        var now = timeProvider.GetUtcNow();
        _StampJob(entity, now, assignId: true);

        await _RunSchedulePipelineAsync(entity, cancellationToken).ConfigureAwait(false);
        _StampJob(entity, now, assignId: false);

        if (!_functionRegistry.Functions.ContainsKey(entity.Function))
        {
            throw new JobValidationException($"Cannot find a registered job with identity {entity.Function}");
        }

        _EnsureValidRecoverySettings(entity);
        _EnsureValidRetries(entity.Retries, entity.Function);

        // Rejects an expression that can never fire. Deliberately NOT retained: the position this definition is
        // persisted with, and the wake armed from it, both come back from the store-anchored seed below (#817). A
        // node-clock projection kept alive alongside the persisted one is a second source of truth that disagrees with
        // the row under clock skew.
        var calendar = await _CalendarsFor(coordinated)
            .GetAsync(entity.SchedulePolicyName, cancellationToken)
            .ConfigureAwait(false);
        _EnsureCronExpressionHasFutureOccurrence(entity, now, calendar);

        entity.FingerprintFailureCount = 0;
        entity.FingerprintRetryAfter = null;
        entity.SchedulePolicyVersion = calendar?.Version ?? 0;
        var seeder = _CronPositionSeeder(new Dictionary<Guid, ScheduleCalendar?> { [entity.Id] = calendar });

        if (coordinated is { } context)
        {
            _PrepareCoordinatedWrite(context);
            var coordinatedSeed = await context
                .Writer.WriteCronJobsAsync([entity], seeder, context.Relational, cancellationToken)
                .ConfigureAwait(false);

            // Cron has no immediate-dispatch branch: scheduler restart, cache invalidation, and notify all go to the
            // worker. The signal carries the PERSISTED projection, not a pre-persistence guess.
            _SignalOnCommit(
                context,
                new CronJobsCommittedSignal(
                    this,
                    context.Writer,
                    [entity],
                    coordinatedSeed.EarliestNextDueAt,
                    entity.Id.ToString()
                ),
                JobChangeKind.CronJob,
                [entity.Id]
            );

            return entity;
        }

        var seed = await persistenceProvider
            .InsertCronJobsAsync([entity], seeder, cancellationToken)
            .ConfigureAwait(false);

        _jobsHostScheduler.RestartIfNeeded(seed.EarliestNextDueAt);

        await _TryNotifyCronJobAddedAsync(entity).ConfigureAwait(false);

        return entity;
    }

    /// <summary>
    /// Derives a definition's initial schedule position from the anchor the STORE read inside the inserting
    /// transaction, so the tick window between creation and the first scheduler poll belongs to the definition's
    /// missed-run policy rather than being silently dropped (#817).
    /// </summary>
    /// <remarks>
    /// Identical to the position a first scheduler encounter would install
    /// (<c>InternalJobsManager._InitializeSchedulePositionAsync</c>) — same watermark rule, same projection, same
    /// fingerprint — only anchored at creation instead of at first sight.
    /// </remarks>
    private CronSchedulePositionSeeder _CronPositionSeeder(IReadOnlyDictionary<Guid, ScheduleCalendar?> calendars)
    {
        return (definition, storeNow) =>
        {
            var calendar = calendars.GetValueOrDefault(definition.Id);
            var nextOccurrence = _cronScheduleCache.GetNextOccurrenceOrDefault(
                definition.Expression,
                storeNow,
                definition.TimeZoneId,
                calendar
            );

            return new CronSchedulePositionSeed
            {
                ReconciledThrough = storeNow,
                // DateTimeOffset.MaxValue is the "no further occurrence" projection the advance path already uses;
                // validation above rejects an expression that has none at creation time.
                NextDueAt = nextOccurrence ?? DateTimeOffset.MaxValue,
                EvaluationFingerprint = _cronScheduleCache.ComputeEvaluationFingerprint(
                    definition.TimeZoneId,
                    calendar
                ),
            };
        };
    }

    private ScheduleCalendars _CalendarsFor(CoordinatedJobContext? coordinated)
    {
        return coordinated is { } context
            ? new ScheduleCalendars(token => context.Writer.ReadSchedulePoliciesAsync(context.Relational, token))
            : new ScheduleCalendars(persistenceProvider);
    }

    private void _EnsureCronExpressionHasFutureOccurrence(
        CronJobEntity entity,
        DateTimeOffset validationAnchor,
        ScheduleCalendar? calendar
    )
    {
        DateTimeOffset? nextOccurrence;

        try
        {
            nextOccurrence = _cronScheduleCache.GetNextOccurrenceOrDefault(
                entity.Expression,
                validationAnchor,
                entity.TimeZoneId,
                calendar
            );
        }
        catch (ArgumentException exception)
        {
            throw new JobValidationException(exception.Message);
        }

        if (nextOccurrence is null)
        {
            throw new JobValidationException(
                $"Cron expression '{entity.Expression}' is invalid or has no future occurrence"
            );
        }
    }

    private async Task<JobResult<TimeJobEntity>> _UpdateTimeJobAsync(
        TimeJobEntity timeJob,
        CancellationToken cancellationToken
    )
    {
        if (timeJob is null)
        {
            return new JobResult<TimeJobEntity>(new JobValidationException("Job must not be null!"));
        }

        if (timeJob.ScheduledAt == null)
        {
            return new JobResult<TimeJobEntity>(new JobValidationException("Job ScheduledAt must not be null!"));
        }

        try
        {
            _EnsureAcyclicTimeJobTree(timeJob);
            await _AdmitEditAsync(timeJob, batch: null, cancellationToken).ConfigureAwait(false);

            // The store stamps UpdatedAt from its own clock: it is the token a claim compares, so the node clock never
            // sets it.
            _StoreScheduledTimesInUtc(timeJob);
            _EnsureValidRetries(timeJob);

            if (JobContract.IsWorkflowCompletionFunction(timeJob.Function))
            {
                return new JobResult<TimeJobEntity>(TimeJobEditGuard.WorkflowCompletionRowRefused());
            }

            // Reject any descendant carrying the reserved completion function before hitting storage.
            foreach (var child in timeJob.Children)
            {
                _RejectReservedWorkflowFieldsOnTree(child);
            }

            // New chain descendants attached through UpdateAsync bypass the Add path's tenant resolution/validation, so
            // resolve them against the stored root tenant before persisting. No children → no read, hot path unchanged.
            if (timeJob.Children.Count > 0)
            {
                await _ResolveUpdatedChainTenantsAsync(timeJob, cancellationToken).ConfigureAwait(false);
            }

            var affectedRows = await persistenceProvider
                .UpdateTimeJobsAsync([timeJob], cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (_executionContext.Functions.Any(x => x.JobId == timeJob.Id))
            {
                _jobsHostScheduler.Restart();
            }
            else
            {
                _jobsHostScheduler.RestartIfNeeded(timeJob.ScheduledAt);
            }

            return new JobResult<TimeJobEntity>(timeJob, affectedRows);
        }
        catch (Exception e)
        {
            return new JobResult<TimeJobEntity>(e);
        }
    }

    private async Task<JobResult<CronJobEntity>> _UpdateCronJobAsync(
        CronJobEntity? cronJob,
        CancellationToken cancellationToken = default
    )
    {
        if (cronJob is null)
        {
            return new JobResult<CronJobEntity>(
                new ArgumentNullException(nameof(cronJob), "Cron job must not be null!")
            );
        }

        if (!_functionRegistry.Functions.ContainsKey(cronJob.Function))
        {
            return new JobResult<CronJobEntity>(
                new JobValidationException($"Cannot find a registered job with identity {cronJob.Function}")
            );
        }

        // Cron stays system scope on the update path too: updates bypass the schedule middleware, and letting a
        // tenant through here would produce provider-divergent rows.
        if (cronJob.TenantId is not null)
        {
            return new JobResult<CronJobEntity>(new JobValidationException(JobTenantValidation.CronSystemScopeMessage));
        }

        try
        {
            _EnsureValidRecoverySettings(cronJob);
            _EnsureValidRetries(cronJob.Retries, cronJob.Function);
            (cronJob.Culture, cronJob.UICulture) = JobCultureValidation.ResolveForSchedule(
                cronJob.Culture,
                cronJob.UICulture,
                captureAmbient: false
            );
        }
        catch (JobValidationException exception)
        {
            return new JobResult<CronJobEntity>(exception);
        }

        var now = timeProvider.GetUtcNow();
        ScheduleCalendar? calendar;
        DateTimeOffset? nextOccurrence;
        try
        {
            calendar = await _CalendarsFor(coordinated: null)
                .GetAsync(cronJob.SchedulePolicyName, cancellationToken)
                .ConfigureAwait(false);
            nextOccurrence = _cronScheduleCache.GetNextOccurrenceOrDefault(
                cronJob.Expression,
                now,
                cronJob.TimeZoneId,
                calendar
            );
        }
        catch (JobSchedulePolicyNotFoundException exception)
        {
            return new JobResult<CronJobEntity>(exception);
        }
        catch (ArgumentException exception)
        {
            return new JobResult<CronJobEntity>(new JobValidationException(exception.Message));
        }

        if (nextOccurrence is null)
        {
            return new JobResult<CronJobEntity>(
                new JobValidationException(
                    $"Cron expression '{cronJob.Expression}' is invalid or has no future occurrence"
                )
            );
        }

        cronJob.EvaluationFingerprint = _cronScheduleCache.ComputeEvaluationFingerprint(cronJob.TimeZoneId, calendar);
        cronJob.SchedulePolicyVersion = calendar?.Version ?? 0;
        cronJob.FingerprintFailureCount = 0;
        cronJob.FingerprintRetryAfter = null;

        try
        {
            var current = await persistenceProvider
                .GetCronJobByIdAsync(cronJob.Id, cancellationToken)
                .ConfigureAwait(false);
            if (current is null)
            {
                return new JobResult<CronJobEntity>(cronJob, affectedRows: 0);
            }

            if (_CarryWorkflowTemplate(current, cronJob) is { } templateError)
            {
                return new JobResult<CronJobEntity>(templateError);
            }

            var scheduleChanged =
                !string.Equals(current.Expression, cronJob.Expression, StringComparison.Ordinal)
                || !string.Equals(current.TimeZoneId, cronJob.TimeZoneId, StringComparison.Ordinal)
                || !string.Equals(current.SchedulePolicyName, cronJob.SchedulePolicyName, StringComparison.Ordinal);
            Func<DateTimeOffset, CronJobOccurrenceEntity?>? nextOccurrenceFactory = null;

            if (scheduleChanged && !current.IsPaused)
            {
                nextOccurrenceFactory = CronJobOccurrenceFactory.CreateStoreAnchored(
                    cronJob,
                    _cronScheduleCache,
                    now,
                    guidGenerator,
                    calendar
                );
            }

            var updated = await persistenceProvider
                .UpdateCronJobsAtomicallyAsync(
                    [new CronJobAtomicUpdate(cronJob, current.ScheduleRevision, nextOccurrenceFactory)],
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (updated is null)
            {
                return new JobResult<CronJobEntity>(cronJob, affectedRows: 0);
            }

            cronJob = updated[0];
            if (scheduleChanged)
            {
                _jobsHostScheduler.Restart();
            }

            await _NotifyCronJobUpdatedAsync(cronJob).ConfigureAwait(false);

            return new JobResult<CronJobEntity>(cronJob, affectedRows: 1);
        }
        catch (Exception e)
        {
            return new JobResult<CronJobEntity>(e);
        }
    }

    private async Task<JobResult<CronJobEntity>> _DeleteCronJobAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        int affectedRows;
        try
        {
            affectedRows = await persistenceProvider
                .RemoveCronJobsAsync([id], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            return new JobResult<CronJobEntity>(e);
        }

        if (affectedRows > 0 && _executionContext.Functions.Any(x => x.ParentId == id))
        {
            _jobsHostScheduler.Restart();
        }

        if (affectedRows > 0)
        {
            await _NotifyRemovedAsync([id], "Cron job", notificationHubSender.RemoveCronJobNotifyAsync)
                .ConfigureAwait(false);
        }

        return new JobResult<CronJobEntity>(affectedRows);
    }

    private async Task<JobResult<TimeJobEntity>> _DeleteTimeJobAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        int affectedRows;
        try
        {
            affectedRows = await persistenceProvider
                .RemoveTimeJobsAsync([id], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            return new JobResult<TimeJobEntity>(e);
        }

        if (affectedRows > 0 && _executionContext.Functions.Any(x => x.JobId == id))
        {
            _jobsHostScheduler.Restart();
        }

        if (affectedRows > 0)
        {
            await _NotifyRemovedAsync([id], "Time job", notificationHubSender.RemoveTimeJobNotifyAsync)
                .ConfigureAwait(false);
        }

        return new JobResult<TimeJobEntity>(affectedRows);
    }

    private async Task _RunSchedulePipelineAsync(BaseJobEntity entity, CancellationToken cancellationToken)
    {
        if (!_functionRegistry.Descriptors.TryGetValue(entity.Function, out var descriptor))
        {
            throw new JobValidationException($"Cannot find a registered job with identity {entity.Function}");
        }

        var completed = false;
        ValueTask terminal(CancellationToken _)
        {
            completed = true;
            return ValueTask.CompletedTask;
        }

        if (serviceScopeFactory is null)
        {
            await _functionRegistry
                .Middleware.DispatchScheduleAsync(
                    new(descriptor, entity, EmptyServiceProvider.Instance),
                    terminal,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            await _functionRegistry
                .Middleware.DispatchScheduleAsync(
                    new(descriptor, entity, scope.ServiceProvider),
                    terminal,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        if (!completed)
        {
            throw new JobValidationException(
                $"Job scheduling middleware did not invoke the terminal delegate for {entity.Function}"
            );
        }

        // Re-validate final root tags and tenant after the pipeline completes so application schedule middleware
        // running after Early cannot persist values the built-in middleware would have rejected.
        JobCultureValidation.ValidateFinalTags(entity);
        JobTenantValidation.ValidateFinalTenant(entity, _currentTenant?.Id, _rejectCrossTenant, _tenantRequired);
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public static readonly EmptyServiceProvider Instance = new();

        public object? GetService(Type serviceType) => null;
    }

    // One instant then has one text on every store, whatever offset the caller wrote it with. An idempotency key built
    // from a run's scheduled time relies on that.
    private static void _StoreScheduledTimesInUtc(TimeJobEntity root)
    {
        if (root.Children.Count == 0)
        {
            root.ScheduledAt = root.ScheduledAt?.ToUniversalTime();
            return;
        }

        var pending = new Stack<TimeJobEntity>();
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        pending.Push(root);

        while (pending.TryPop(out var node))
        {
            if (!visited.Add(node))
            {
                continue;
            }

            node.ScheduledAt = node.ScheduledAt?.ToUniversalTime();

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }
    }

    private static void _EnsureAcyclicTimeJobTree(TimeJobEntity root)
    {
        if (root.Children.Count == 0)
        {
            return;
        }

        var pending = new Stack<TimeJobEntity>();
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        pending.Push(root);

        while (pending.TryPop(out var node))
        {
            if (!visited.Add(node))
            {
                throw new JobValidationException("A time-job chain cannot contain cycles or reuse one child instance.");
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }
    }

    // Negative Retries produced a self-contradictory outcome: no retry ever ran, yet the exhausted callback
    // fired announcing an exhausted budget. Reject at enqueue where the mistake is written.
    private static void _EnsureValidRetries(int retries, string function)
    {
        if (retries < 0)
        {
            throw new JobValidationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Retries must be >= 0 for function '{function}' but was {retries}."
                )
            );
        }
    }

    private static void _EnsureValidRecoverySettings(CronJobEntity cronJob)
    {
        var errors = new List<string>();

        if (cronJob.OnMissedRun is not MissedRunPolicy.Coalesce and not MissedRunPolicy.Skip)
        {
            errors.Add(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Missed-run policy value '{(int)cronJob.OnMissedRun}' is not defined for function '{cronJob.Function}'."
                )
            );
        }

        if (cronJob.OnOverlap is not CronOverlapPolicy.Allow and not CronOverlapPolicy.Skip)
        {
            errors.Add(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Overlap policy value '{(int)cronJob.OnOverlap}' is not defined for function '{cronJob.Function}'."
                )
            );
        }

        if (cronJob.MissedRunGraceSeconds <= 0)
        {
            errors.Add(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Missed-run grace must be greater than zero seconds for function '{cronJob.Function}' but was {cronJob.MissedRunGraceSeconds}."
                )
            );
        }

        if (errors.Count != 0)
        {
            throw new JobValidationException(errors);
        }
    }

    private static JobValidationException _AggregateValidationErrors(IEnumerable<Exception> errors)
    {
        var messages = errors
            .SelectMany(error => error is JobValidationException validation ? validation.Errors : [error.Message])
            .ToArray();

        return new JobValidationException(messages);
    }

    // A fan-out is the children of one node: its join (the child carrying JoinPolicy) and every other OnSuccess child,
    // which are the branches the join waits for. The group is claimed row by row, so its shape is checked before any
    // row is written: a branch with children or a mixed tenant scope would let part of the group run under rules the
    // join never sees.
    private static void _EnsureValidJoinGroups(TimeJobEntity root)
    {
        var errors = new List<string>();
        var pending = new Stack<TimeJobEntity>();
        pending.Push(root);

        if (root.JoinPolicy is not null)
        {
            errors.Add($"Function '{root.Function}' is marked as a join but has no parent to fan out from.");
        }

        while (pending.TryPop(out var job))
        {
            TimeJobEntity? join = null;
            foreach (var child in job.Children)
            {
                pending.Push(child);

                if (child.JoinPolicy is not { } policy)
                {
                    continue;
                }

                if (join is not null)
                {
                    errors.Add($"Function '{job.Function}' has more than one join child; a fan-out has exactly one.");
                }

                if (!Enum.IsDefined(policy))
                {
                    errors.Add(
                        $"Join function '{child.Function}' has an undefined join policy '{((int)policy).ToString(CultureInfo.InvariantCulture)}'."
                    );
                }

                if (child.RunCondition != RunCondition.OnSuccess)
                {
                    errors.Add($"Join function '{child.Function}' must run on its parent's success.");
                }

                if (JobContract.IsWorkflowWaitFunction(child.Function))
                {
                    errors.Add("A workflow wait cannot be a fan-out join.");
                }

                join = child;
            }

            if (join is null)
            {
                continue;
            }

            var branchCount = 0;
            foreach (var branch in job.Children)
            {
                if (ReferenceEquals(branch, join) || branch.RunCondition != RunCondition.OnSuccess)
                {
                    continue;
                }

                branchCount++;
                if (JobContract.IsWorkflowWaitFunction(branch.Function))
                {
                    errors.Add("A workflow wait cannot be a fan-out branch.");
                }

                if (branch.Children.Count != 0)
                {
                    errors.Add($"Branch function '{branch.Function}' has children; a fan-out branch is a single step.");
                }

                if (!string.Equals(branch.TenantId, join.TenantId, StringComparison.Ordinal))
                {
                    errors.Add(
                        $"Branch function '{branch.Function}' runs in another tenant scope than its join '{join.Function}'; a fan-out shares one scope."
                    );
                }
            }

            if (branchCount == 0)
            {
                errors.Add($"Join function '{join.Function}' has no branch; a fan-out needs at least one.");
            }
        }

        if (errors.Count != 0)
        {
            throw new JobValidationException(errors);
        }
    }

    // Links each branch to its join once ids are final, and gives every branch and join without a scheduled time the
    // root's due time. They must be timed so the claim gate (parent terminal, group complete) decides when they run; a
    // root's due time is never after the instant its fan-out node can finish, so the row is due as soon as it is
    // eligible. A relative root's time is the store's, so its group takes the same delay and is seeded in the write.
    private static void _LinkJoinGroups(TimeJobEntity root, TimeSpan rootDelay, RelativeDueTimes dueTimes)
    {
        var pending = new Stack<TimeJobEntity>();
        pending.Push(root);

        while (pending.TryPop(out var job))
        {
            TimeJobEntity? join = null;
            foreach (var child in job.Children)
            {
                child.JoinId = null;
                pending.Push(child);
                join ??= child.JoinPolicy is null ? null : child;
            }

            if (join is null)
            {
                continue;
            }

            foreach (var child in job.Children)
            {
                if (ReferenceEquals(child, join))
                {
                    seedGroupRow(child);
                }
                else if (child.RunCondition == RunCondition.OnSuccess)
                {
                    child.JoinId = join.Id;
                    seedGroupRow(child);
                }
            }
        }

        void seedGroupRow(TimeJobEntity row)
        {
            if (row.ScheduledAt is not null)
            {
                return;
            }

            if (root.ScheduledAt is { } rootDue)
            {
                row.ScheduledAt = rootDue;
            }
            else
            {
                dueTimes.Add(row.Id, rootDelay);
            }
        }
    }

    private static void _EnsureValidRetries(TimeJobEntity root)
    {
        var errors = new List<string>();
        var pending = new Stack<TimeJobEntity>();
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        pending.Push(root);

        while (pending.TryPop(out var job))
        {
            if (!visited.Add(job))
            {
                continue;
            }

            if (job.Retries < 0)
            {
                errors.Add(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Retries must be >= 0 for function '{job.Function}' but was {job.Retries}."
                    )
                );
            }

            if (job.MaxLatenessTicks is { } ticks)
            {
                if (ticks <= 0 || ticks > JobContract.MaxSafeWaitTimeout.Ticks)
                {
                    errors.Add(
                        $"Maximum lateness must be positive and at most {JobContract.MaxSafeWaitTimeout} for function '{job.Function}'."
                    );
                }
                else if (!ReferenceEquals(job, root))
                {
                    errors.Add($"Maximum lateness belongs on the root job, not on child function '{job.Function}'.");
                }
            }

            foreach (var child in job.Children.Reverse())
            {
                pending.Push(child);
            }
        }

        if (errors.Count != 0)
        {
            throw new JobValidationException(errors);
        }
    }

    // Batch operations implementation
    private void _CacheFunctionReferences(Span<JobExecutionState> functions)
    {
        for (var i = 0; i < functions.Length; i++)
        {
            ref var context = ref functions[i];
            if (_functionRegistry.Functions.TryGetValue(context.FunctionName, out var tickerItem))
            {
                context.CachedDelegate = tickerItem.Delegate;
                context.CachedPriority = tickerItem.Priority;
                context.CachedMaxConcurrency = tickerItem.MaxConcurrency;
            }

            if (context.TimeJobChildren is { Count: > 0 })
            {
                var childrenSpan = CollectionsMarshal.AsSpan(context.TimeJobChildren);
                _CacheFunctionReferences(childrenSpan);
            }
        }
    }

    private JobExecutionState[] _BuildImmediateContextsFromNonGeneric(IEnumerable<TimeJobEntity> jobs)
    {
        return [.. jobs.Select(job => _BuildContextFromNonGeneric(job, job.Lease.Holder))];
    }

    private JobExecutionState _BuildContextFromNonGeneric(TimeJobEntity job, string? claimOwner)
    {
        var context = new JobExecutionState
        {
            FunctionName = job.Function,
            ContractVersion = job.ContractVersion,
            CorrelationId = job.CorrelationId,
            CausationId = job.CausationId,
            TraceParent = job.TraceParent,
            JobId = job.Id,
            Type = JobType.TimeJob,
            Retries = job.Retries,
            RetryCount = job.RetryCount,
            RetryDelays = job.RetryDelays,
            TenantId = job.TenantId,
            Culture = job.Culture,
            UICulture = job.UICulture,
            ParentId = job.ParentId,
            WorkflowId = job.WorkflowId,
            JoinId = job.JoinId,
            JoinPolicy = job.JoinPolicy,
            StepName = job.StepName,
            ResultName = job.ResultName,
            ResultVersion = job.ResultVersion,
            DecisionPath = job.DecisionPath,
            DeclaredDecisionPaths = job.DeclaredDecisionPaths,
            SelectedDecisionPath = job.SelectedDecisionPath,
            HasDirectWaitChild = job.HasDirectWaitChild,
            HasStaticCompensation = job.HasStaticCompensation,
            CompensationForStepId = job.CompensationForStepId,
            CompensationOrdinal = job.CompensationOrdinal,
            CompensationAttemptTimeoutTicks = job.CompensationAttemptTimeoutTicks,
            ScheduledAt = job.ScheduledAt ?? timeProvider.GetUtcNow(),
            RunCondition = job.RunCondition ?? RunCondition.OnAnyCompletedStatus,
            ClaimOwner = claimOwner,
            ClaimGeneration = job.Lease.Generation,
        };

        context.TimeJobChildren.AddRange(job.Children.Select(child => _BuildContextFromNonGeneric(child, claimOwner)));

        return context;
    }

    private async Task<List<TimeJobEntity>> _AddTimeJobsBatchAsync(
        List<TimeJobEntity>? entities,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken = default
    )
    {
        if (entities == null || entities.Count == 0)
        {
            return entities ?? [];
        }

        var coordinated = _TryCaptureCoordinatedContext(
            unitOfWork,
            $"time-job batch ({entities.Count})",
            CoordinatedContextValidation.None
        );

        // One span for the batch: the rows share the single call that scheduled them.
        using var scheduleActivity = JobsDiagnostics.StartSchedule(
            JobType.TimeJob,
            entities.Count == 1 ? entities[0].Function : null
        );
        var traceParent = JobTraceParent.Capture(scheduleActivity);
        var jobFunctionsHashSet = new HashSet<string>(_functionRegistry.Functions.Keys, StringComparer.Ordinal);
        var now = timeProvider.GetUtcNow();
        var dueTimes = new RelativeDueTimes();
        List<string>? errors = null;

        // Capture every node's TenantId BEFORE the schedule pipeline captures ambient / the chain walk inherits onto
        // descendants. The batch is all-or-nothing: if it ultimately writes nothing (aggregated validation failure or
        // a persistence fault), restore the caller's originals so a retry under a different ambient tenant does not
        // treat a stale captured value as an explicit one.
        var tenantSnapshot = _SnapshotTreeTenants(entities);
        var persisted = false;
        var admissionCalendars = _CalendarsFor(coordinated);

        try
        {
            foreach (var entity in entities)
            {
                _RejectReservedWorkflowFieldsOnTree(entity);
                _StampTimeJobTree(entity, now, assignIds: true, traceParent);

                if (!jobFunctionsHashSet.Contains(entity.Function))
                {
                    // Aggregate every invalid entity and throw once after the loop so the caller sees them all; the
                    // batch is all-or-nothing, so a single invalid entity writes nothing.
                    (errors ??= []).Add($"Cannot find a registered job with identity {entity.Function}");
                    continue;
                }

                try
                {
                    await _RunSchedulePipelineAsync(entity, cancellationToken).ConfigureAwait(false);
                    _RejectReservedWorkflowFieldsOnTree(entity);
                    _StampTimeJobTree(entity, now, assignIds: false, traceParent);
                    _ResolveChainTenants(entity);
                }
                catch (JobValidationException ex)
                {
                    // Aggregate tenant-validation failures alongside the unknown-function errors so a batch that mixes
                    // both surfaces every failure at once, honoring JobValidationException's documented batch contract.
                    errors ??= [];
                    if (ex.Errors.Count > 0)
                    {
                        errors.AddRange(ex.Errors);
                    }
                    else
                    {
                        errors.Add(ex.Message);
                    }

                    continue;
                }

                // Re-check after schedule middleware so a middleware rewrite to an unregistered name cannot persist.
                if (!jobFunctionsHashSet.Contains(entity.Function))
                {
                    (errors ??= []).Add($"Cannot find a registered job with identity {entity.Function}");
                    continue;
                }

                try
                {
                    _EnsureValidRetries(entity);
                    _EnsureValidJoinGroups(entity);
                }
                catch (JobValidationException ex)
                {
                    (errors ??= []).AddRange(ex.Errors.Count > 0 ? ex.Errors : [ex.Message]);
                    continue;
                }

                try
                {
                    await _AdmitAsync(
                            entity,
                            delay: null,
                            coordinated,
                            keyed: false,
                            cancellationToken,
                            admissionCalendars
                        )
                        .ConfigureAwait(false);
                }
                catch (JobSchedulePolicyRejectedException ex)
                {
                    (errors ??= []).Add(ex.Message);
                    continue;
                }

                // A batch root without a due time runs now.
                _ResolveRootDueTime(entity, TimeSpan.Zero, dueTimes);

                _StoreScheduledTimesInUtc(entity);
                _LinkJoinGroups(entity, TimeSpan.Zero, dueTimes);
            }

            if (errors is not null)
            {
                throw new JobValidationException(errors);
            }

            var seeder = dueTimes.Seeder;

            if (coordinated is { } context)
            {
                _PrepareCoordinatedWrite(context);
                // Route every entity through the seam in insertion order; defer the batch side effects once.
                await context
                    .Writer.WriteTimeJobsAsync([.. entities], seeder, context.Relational, cancellationToken)
                    .ConfigureAwait(false);

                // The rows are enlisted in the caller's transaction; the captured tenants are now durable-intent (a
                // rollback discards the whole row, tenant and all), so keep them.
                persisted = true;

                _SignalOnCommit(
                    context,
                    new TimeJobsCommittedSignal(this, [.. entities.Select(x => _CaptureDue(x, dueTimes))]),
                    JobChangeKind.TimeJob,
                    _WrittenTimeJobIds(entities)
                );

                return entities;
            }

            await _InsertTimeJobsAsync([.. entities], seeder, cancellationToken).ConfigureAwait(false);

            persisted = true;

            await _RunDirectTimeJobSideEffectsAsync(
                    [.. entities.Select(x => _CaptureDue(x, dueTimes))],
                    cancellationToken
                )
                .ConfigureAwait(false);

            return entities;
        }
        finally
        {
            if (!persisted)
            {
                _RestoreTreeTenants(tenantSnapshot);
            }
        }
    }

    private async Task<List<CronJobEntity>> _AddCronJobsBatchAsync(
        List<CronJobEntity> entities,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken = default
    )
    {
        var coordinated = _TryCaptureCoordinatedContext(
            unitOfWork,
            $"cron-job batch ({entities.Count})",
            CoordinatedContextValidation.None
        );
        var validEntities = new List<CronJobEntity>();
        List<string>? errors = null;
        var now = timeProvider.GetUtcNow();

        var calendarsForBatch = _CalendarsFor(coordinated);
        Dictionary<Guid, ScheduleCalendar?> entityCalendars = [];

        foreach (var entity in entities)
        {
            _StampJob(entity, now, assignId: true);

            if (!_functionRegistry.Functions.ContainsKey(entity.Function))
            {
                (errors ??= []).Add($"Cannot find a registered job with identity {entity.Function}");
                continue;
            }

            try
            {
                await _RunSchedulePipelineAsync(entity, cancellationToken).ConfigureAwait(false);
                _StampJob(entity, now, assignId: false);
            }
            catch (JobValidationException ex)
            {
                (errors ??= []).AddRange(ex.Errors.Count > 0 ? ex.Errors : [ex.Message]);
                continue;
            }

            // Re-check after schedule middleware so a middleware rewrite to an unregistered name cannot persist.
            if (!_functionRegistry.Functions.ContainsKey(entity.Function))
            {
                (errors ??= []).Add($"Cannot find a registered job with identity {entity.Function}");
                continue;
            }

            var entityIsInvalid = false;
            try
            {
                _EnsureValidRecoverySettings(entity);
            }
            catch (JobValidationException ex)
            {
                (errors ??= []).AddRange(ex.Errors.Count > 0 ? ex.Errors : [ex.Message]);
                entityIsInvalid = true;
            }

            try
            {
                _EnsureValidRetries(entity.Retries, entity.Function);
            }
            catch (JobValidationException ex)
            {
                (errors ??= []).AddRange(ex.Errors.Count > 0 ? ex.Errors : [ex.Message]);
                entityIsInvalid = true;
            }

            if (entityIsInvalid)
            {
                continue;
            }

            // Validation only — the persisted projection comes from the store-anchored seed below, exactly as on the
            // single-add path.
            var calendar = await calendarsForBatch
                .GetAsync(entity.SchedulePolicyName, cancellationToken)
                .ConfigureAwait(false);

            try
            {
                _EnsureCronExpressionHasFutureOccurrence(entity, now, calendar);
            }
            catch (JobValidationException exception)
            {
                (errors ??= []).AddRange(exception.Errors.Count > 0 ? exception.Errors : [exception.Message]);
                continue;
            }

            entity.FingerprintFailureCount = 0;
            entity.FingerprintRetryAfter = null;
            entity.SchedulePolicyVersion = calendar?.Version ?? 0;
            entityCalendars[entity.Id] = calendar;
            validEntities.Add(entity);
        }

        // Batch is all-or-nothing: any invalid entity aggregates here and throws, writing nothing.
        if (errors is not null)
        {
            throw new JobValidationException(errors);
        }

        if (coordinated is { } context)
        {
            _PrepareCoordinatedWrite(context);
            var coordinatedSeed = await context
                .Writer.WriteCronJobsAsync(
                    [.. validEntities],
                    _CronPositionSeeder(entityCalendars),
                    context.Relational,
                    cancellationToken
                )
                .ConfigureAwait(false);

            _SignalOnCommit(
                context,
                new CronJobsCommittedSignal(
                    this,
                    context.Writer,
                    [.. validEntities],
                    coordinatedSeed.EarliestNextDueAt,
                    $"cron batch ({validEntities.Count})"
                ),
                JobChangeKind.CronJob,
                [.. validEntities.Select(x => x.Id)]
            );

            return validEntities;
        }

        var seed = await persistenceProvider
            .InsertCronJobsAsync([.. validEntities], _CronPositionSeeder(entityCalendars), cancellationToken)
            .ConfigureAwait(false);

        if (validEntities.Count != 0)
        {
            // Restart for the earliest position the STORE persisted, never a locally recomputed one.
            _jobsHostScheduler.RestartIfNeeded(seed.EarliestNextDueAt);

            // Send notifications for all
            foreach (var entity in validEntities)
            {
                await _TryNotifyCronJobAddedAsync(entity).ConfigureAwait(false);
            }
        }

        return validEntities;
    }

    // Every node of a chain carries the one scheduling context: the whole tree was written by one scheduling call, and
    // an inline child's execution links to it rather than to its parent's execution span.
    private void _StampTimeJobTree(TimeJobEntity root, DateTimeOffset now, bool assignIds, string? traceParent)
    {
        var pending = new Stack<(TimeJobEntity Job, Guid? ParentId)>();
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        pending.Push((root, null));

        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current.Job))
            {
                throw new JobValidationException("A time-job chain cannot contain cycles or reuse one child instance.");
            }

            _StampJob(current.Job, now, assignIds);
            current.Job.ParentId = current.ParentId;
            current.Job.TraceParent = traceParent;

            if (current.ParentId is not null)
            {
                current.Job.CorrelationId = root.CorrelationId;
                current.Job.CausationId = current.ParentId.Value.ToString("D");
            }

            foreach (var child in current.Job.Children.Reverse())
            {
                pending.Push((child, current.Job.Id));
            }
        }
    }

    private void _StampJob(BaseJobEntity entity, DateTimeOffset now, bool assignId)
    {
        if (assignId)
        {
            entity.Id = guidGenerator.Create();
        }

        entity.CreatedAt = now;
        entity.UpdatedAt = now;
        JobContract.ValidateName(entity.Function);
        JobContract.ValidateVersion(entity.ContractVersion);
        _ValidateLineageId(entity.CorrelationId, nameof(entity.CorrelationId));
        _ValidateLineageId(entity.CausationId, nameof(entity.CausationId));

        // A job scheduled by a running job inherits that run; otherwise one scheduled while a message is consumed
        // inherits the received message through the shared causal scope.
        var parent = JobCausalContext.Current;
        var ambient = parent is null ? CausalScope.Current : null;
        entity.CorrelationId ??= parent?.CorrelationId
            ?? parent?.Id.ToString("D")
            ?? ambient?.CorrelationId
            ?? (entity is CronJobEntity ? null : entity.Id.ToString("D"));
        entity.CausationId ??= parent?.Id.ToString("D") ?? ambient?.CausationId;
    }

    private static void _ValidateLineageId(string? value, string paramName)
    {
        if (value is not null)
        {
            Argument.HasMaxLength(value, CausalScope.IdMaxLength, paramName: paramName);
        }
    }

    // Propagate the middleware-resolved root tenant onto chain descendants before persistence. The schedule
    // middleware only sees the BaseJobEntity root; the typed Children live on TimeJobEntity and are unreachable
    // from there, so the resolution rules are re-applied per descendant here: an unset non-system descendant inherits
    // the root's resolved tenant, a pre-set explicit value wins (validated for blank/length), and a descendant marked
    // IsSystemJob follows the same escalation rule as the root. Without this, chain descendants would persist a null
    // tenant and run system scope — a silent security divergence.
    private void _ResolveChainTenants(TimeJobEntity root)
    {
        if (root.Children.Count == 0)
        {
            return;
        }

        var ambientTenantId = _currentTenant?.Id;
        var rootTenantId = root.TenantId;
        var rootCulture = root.Culture;
        var rootUICulture = root.UICulture;

        var pending = new Stack<TimeJobEntity>();
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance) { root };
        foreach (var child in root.Children)
        {
            pending.Push(child);
        }

        while (pending.TryPop(out var node))
        {
            if (!visited.Add(node))
            {
                continue;
            }

            _ResolveDescendantTenant(node, rootTenantId, ambientTenantId);
            _ResolveDescendantCulture(node, rootCulture, rootUICulture);

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }
    }

    private static void _ResolveDescendantCulture(TimeJobEntity node, string? rootCulture, string? rootUICulture)
    {
        if (node.Culture is not null || node.UICulture is not null)
        {
            var (culture, uiCulture) = JobCultureValidation.ResolveForSchedule(
                node.Culture,
                node.UICulture,
                captureAmbient: false
            );
            node.Culture = culture ?? (node.IsSystemJob ? null : rootCulture);
            node.UICulture = uiCulture;
            return;
        }

        if (!node.IsSystemJob)
        {
            node.Culture = rootCulture;
            node.UICulture = rootUICulture;
        }
    }

    private void _ResolveDescendantTenant(TimeJobEntity node, string? rootTenantId, string? ambientTenantId)
    {
        if (node.IsSystemJob)
        {
            JobTenantValidation.ValidateSystemJob(node.TenantId, !string.IsNullOrWhiteSpace(ambientTenantId));

            node.TenantId = null;
            _logger.ChainDescendantSystemScope(node.Function);

            return;
        }

        if (node.TenantId is { } explicitTenant)
        {
            JobTenantValidation.ValidateTenantId(explicitTenant);

            // Same lateral guard as the root resolution: reject only when the seam opted in, warn otherwise.
            if (JobTenantValidation.CheckCrossTenant(explicitTenant, ambientTenantId, _rejectCrossTenant))
            {
                _logger.ChainDescendantCrossTenant(node.Function);
            }

            return;
        }

        node.TenantId = rootTenantId;
    }

    // Capture the TenantId and culture of every node across a batch of chains so a failed all-or-nothing batch can
    // restore the caller's original values (see _AddTimeJobsBatchAsync).
    private static List<(
        TimeJobEntity Node,
        string? TenantId,
        string? Culture,
        string? UICulture
    )> _SnapshotTreeTenants(List<TimeJobEntity> roots)
    {
        var snapshot = new List<(TimeJobEntity, string?, string?, string?)>();
        // Reference-equality visited set: this walk runs before _StampTimeJobTree's cycle validation, so a cyclic or
        // reused-node graph must not loop here — the stamping walk rejects it right after with JobValidationException.
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<TimeJobEntity>();
        foreach (var root in roots)
        {
            pending.Push(root);
        }

        while (pending.TryPop(out var node))
        {
            if (!visited.Add(node))
            {
                continue;
            }

            snapshot.Add((node, node.TenantId, node.Culture, node.UICulture));

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }

        return snapshot;
    }

    private static void _RestoreTreeTenants(
        List<(TimeJobEntity Node, string? TenantId, string? Culture, string? UICulture)> snapshot
    )
    {
        foreach (var (node, tenantId, culture, uiCulture) in snapshot)
        {
            node.TenantId = tenantId;
            node.Culture = culture;
            node.UICulture = uiCulture;
        }
    }

    // Resolve chain-descendant tenants and cultures for an update. New descendants appended via UpdateAsync/UpdateBatchAsync bypass
    // the schedule-time resolution the Add path runs, so re-apply it here against the STORED root tenant/culture (immutable
    // after schedule): temporarily point the in-memory root at the stored values, run the same per-node walk the Add
    // path uses, then restore the caller's root values — the provider preserves the stored root regardless of them. Existing
    // rows keep their stored tenant/culture (provider-preserved); only brand-new descendants take the resolved values.
    private async Task _ResolveUpdatedChainTenantsAsync(TimeJobEntity timeJob, CancellationToken cancellationToken)
    {
        var stored = await persistenceProvider.GetTimeJobByIdAsync(timeJob.Id, cancellationToken).ConfigureAwait(false);
        var callerRootTenant = timeJob.TenantId;
        var callerRootCulture = timeJob.Culture;
        var callerRootUICulture = timeJob.UICulture;
        timeJob.TenantId = stored?.TenantId;
        timeJob.Culture = stored?.Culture;
        timeJob.UICulture = stored?.UICulture;
        try
        {
            _ResolveChainTenants(timeJob);
        }
        finally
        {
            timeJob.TenantId = callerRootTenant;
            timeJob.Culture = callerRootCulture;
            timeJob.UICulture = callerRootUICulture;
        }
    }

    private async Task<JobResult<List<TimeJobEntity>>> _UpdateTimeJobsBatchAsync(
        List<TimeJobEntity> timeJobs,
        CancellationToken cancellationToken = default
    )
    {
        var validTickers = new List<TimeJobEntity>();
        var errors = new List<Exception>();
        var needsRestart = false;
        var editCalendars = _CalendarsFor(coordinated: null);

        foreach (var timeJob in timeJobs)
        {
            if (timeJob is null)
            {
                errors.Add(new JobValidationException("Job must not be null!"));
                continue;
            }

            if (timeJob.ScheduledAt == null)
            {
                errors.Add(new JobValidationException("Job ScheduledAt must not be null!"));
                continue;
            }

            if (JobContract.IsWorkflowCompletionFunction(timeJob.Function))
            {
                errors.Add(TimeJobEditGuard.WorkflowCompletionRowRefused());
                continue;
            }

            try
            {
                _EnsureAcyclicTimeJobTree(timeJob);

                foreach (var child in timeJob.Children)
                {
                    _RejectReservedWorkflowFieldsOnTree(child);
                }

                await _AdmitEditAsync(timeJob, editCalendars, cancellationToken).ConfigureAwait(false);

                // The store stamps UpdatedAt from its own clock, as on the single-job path.
                _StoreScheduledTimesInUtc(timeJob);
                _EnsureValidRetries(timeJob);
            }
            catch (Exception ex)
            {
                errors.Add(ex);
                continue;
            }

            // New chain descendants attached through UpdateBatchAsync bypass the Add path's tenant resolution, so
            // resolve them against the stored root tenant; aggregate a validation failure like the other batch errors.
            if (timeJob.Children.Count > 0)
            {
                try
                {
                    await _ResolveUpdatedChainTenantsAsync(timeJob, cancellationToken).ConfigureAwait(false);
                }
                catch (JobValidationException ex)
                {
                    errors.Add(ex);
                    continue;
                }
            }

            if (_executionContext.Functions.Any(x => x.JobId == timeJob.Id))
            {
                needsRestart = true;
            }

            validTickers.Add(timeJob);
        }

        if (errors.Count != 0)
        {
            return new JobResult<List<TimeJobEntity>>(errors[0]);
        }

        try
        {
            var affectedRows = await persistenceProvider
                .UpdateTimeJobsAsync([.. validTickers], cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (needsRestart)
            {
                _jobsHostScheduler.Restart();
            }
            else if (validTickers.Count != 0)
            {
                var earliestExecution = validTickers.Min(t => t.ScheduledAt);
                _jobsHostScheduler.RestartIfNeeded(earliestExecution);
            }

            return new JobResult<List<TimeJobEntity>>(validTickers, affectedRows);
        }
        catch (Exception e)
        {
            return new JobResult<List<TimeJobEntity>>(e);
        }
    }

    private async Task<JobResult<List<CronJobEntity>>> _UpdateCronJobsBatchAsync(
        List<CronJobEntity> cronJobs,
        CancellationToken cancellationToken = default
    )
    {
        var errors = new List<Exception>();
        var candidates = new List<(CronJobEntity Definition, DateTimeOffset NextOccurrence)>();
        var updates = new List<CronJobAtomicUpdate>();
        var needsRestart = false;
        var now = timeProvider.GetUtcNow();

        var updateCalendars = _CalendarsFor(coordinated: null);
        Dictionary<Guid, ScheduleCalendar?> updateEntityCalendars = [];

        foreach (var cronJob in cronJobs)
        {
            if (cronJob is null)
            {
                errors.Add(new ArgumentNullException(nameof(cronJobs), "Cron job must not be null!"));
                continue;
            }

            if (!_functionRegistry.Functions.ContainsKey(cronJob.Function))
            {
                errors.Add(
                    new JobValidationException($"Cannot find a registered job with identity {cronJob.Function}")
                );
                continue;
            }

            // Cron stays system scope on the batch update path too; see _UpdateCronJobAsync.
            if (cronJob.TenantId is not null)
            {
                errors.Add(new JobValidationException(JobTenantValidation.CronSystemScopeMessage));
                continue;
            }

            try
            {
                _EnsureValidRecoverySettings(cronJob);
                _EnsureValidRetries(cronJob.Retries, cronJob.Function);
                (cronJob.Culture, cronJob.UICulture) = JobCultureValidation.ResolveForSchedule(
                    cronJob.Culture,
                    cronJob.UICulture,
                    captureAmbient: false
                );
            }
            catch (JobValidationException exception)
            {
                errors.Add(exception);
                continue;
            }

            ScheduleCalendar? calendar;
            DateTimeOffset? nextOccurrence;
            try
            {
                calendar = await updateCalendars
                    .GetAsync(cronJob.SchedulePolicyName, cancellationToken)
                    .ConfigureAwait(false);
                nextOccurrence = _cronScheduleCache.GetNextOccurrenceOrDefault(
                    cronJob.Expression,
                    now,
                    cronJob.TimeZoneId,
                    calendar
                );
            }
            catch (JobSchedulePolicyNotFoundException exception)
            {
                errors.Add(new JobValidationException(exception.Message));
                continue;
            }
            catch (ArgumentException exception)
            {
                errors.Add(new JobValidationException(exception.Message));
                continue;
            }

            if (nextOccurrence is null)
            {
                errors.Add(
                    new JobValidationException(
                        $"Cron expression '{cronJob.Expression}' is invalid or has no future occurrence"
                    )
                );
                continue;
            }

            cronJob.EvaluationFingerprint = _cronScheduleCache.ComputeEvaluationFingerprint(
                cronJob.TimeZoneId,
                calendar
            );
            cronJob.SchedulePolicyVersion = calendar?.Version ?? 0;
            updateEntityCalendars[cronJob.Id] = calendar;
            cronJob.FingerprintFailureCount = 0;
            cronJob.FingerprintRetryAfter = null;

            candidates.Add((cronJob, nextOccurrence.Value));
        }

        if (errors.Count != 0)
        {
            return new JobResult<List<CronJobEntity>>(_AggregateValidationErrors(errors));
        }

        try
        {
            var definitionIds = candidates.Select(x => x.Definition.Id).Distinct().ToArray();
            var currentById = (
                await persistenceProvider
                    .GetCronJobsAsync(x => definitionIds.Contains(x.Id), cancellationToken)
                    .ConfigureAwait(false)
            ).ToDictionary(x => x.Id);
            foreach (var (cronJob, _) in candidates)
            {
                if (!currentById.TryGetValue(cronJob.Id, out var current))
                {
                    errors.Add(new JobValidationException($"Cannot find cron job with id {cronJob.Id}"));
                    continue;
                }

                if (_CarryWorkflowTemplate(current, cronJob) is { } templateError)
                {
                    errors.Add(templateError);
                    continue;
                }

                var scheduleChanged =
                    !string.Equals(current.Expression, cronJob.Expression, StringComparison.Ordinal)
                    || !string.Equals(current.TimeZoneId, cronJob.TimeZoneId, StringComparison.Ordinal)
                    || !string.Equals(current.SchedulePolicyName, cronJob.SchedulePolicyName, StringComparison.Ordinal);
                Func<DateTimeOffset, CronJobOccurrenceEntity?>? nextOccurrenceFactory = null;

                if (scheduleChanged && !current.IsPaused)
                {
                    nextOccurrenceFactory = CronJobOccurrenceFactory.CreateStoreAnchored(
                        cronJob,
                        _cronScheduleCache,
                        now,
                        guidGenerator,
                        updateEntityCalendars[cronJob.Id]
                    );
                }

                updates.Add(new CronJobAtomicUpdate(cronJob, current.ScheduleRevision, nextOccurrenceFactory));
                needsRestart |= scheduleChanged;
            }

            if (errors.Count != 0)
            {
                return new JobResult<List<CronJobEntity>>(_AggregateValidationErrors(errors));
            }

            var updated = await persistenceProvider
                .UpdateCronJobsAtomicallyAsync([.. updates], now, cancellationToken)
                .ConfigureAwait(false);
            if (updated is null)
            {
                return new JobResult<List<CronJobEntity>>(
                    new InvalidOperationException("Cron definitions changed while the batch update was being applied.")
                );
            }

            if (needsRestart)
            {
                _jobsHostScheduler.Restart();
            }

            foreach (var cronJob in updated)
            {
                await _NotifyCronJobUpdatedAsync(cronJob).ConfigureAwait(false);
            }

            return new JobResult<List<CronJobEntity>>([.. updated], updated.Length);
        }
        catch (Exception e)
        {
            return new JobResult<List<CronJobEntity>>(e);
        }
    }

    private async Task _NotifyCronJobUpdatedAsync(CronJobEntity cronJob)
    {
        try
        {
            await notificationHubSender.UpdateCronJobNotifyAsync(cronJob).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogCronControlNotificationFailed(exception, cronJob.Id, "update");
        }
    }

    private async Task<JobResult<TimeJobEntity>> _DeleteTimeJobsBatchAsync(
        List<Guid> ids,
        CancellationToken cancellationToken = default
    )
    {
        int affectedRows;
        try
        {
            affectedRows = await persistenceProvider
                .RemoveTimeJobsAsync([.. ids], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            return new JobResult<TimeJobEntity>(e);
        }

        if (affectedRows > 0 && _executionContext.Functions.Any(x => ids.Contains(x.JobId)))
        {
            _jobsHostScheduler.Restart();
        }

        if (affectedRows > 0)
        {
            await _NotifyRemovedAsync(ids, "Time job", notificationHubSender.RemoveTimeJobNotifyAsync)
                .ConfigureAwait(false);
        }

        return new JobResult<TimeJobEntity>(affectedRows);
    }

    private async Task<JobResult<CronJobEntity>> _DeleteCronJobsBatchAsync(
        List<Guid> ids,
        CancellationToken cancellationToken = default
    )
    {
        int affectedRows;
        try
        {
            affectedRows = await persistenceProvider
                .RemoveCronJobsAsync([.. ids], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            return new JobResult<CronJobEntity>(e);
        }

        if (affectedRows > 0 && _executionContext.Functions.Any(x => ids.Contains(x.ParentId ?? Guid.Empty)))
        {
            _jobsHostScheduler.Restart();
        }

        if (affectedRows > 0)
        {
            await _NotifyRemovedAsync(ids, "Cron job", notificationHubSender.RemoveCronJobNotifyAsync)
                .ConfigureAwait(false);
        }

        return new JobResult<CronJobEntity>(affectedRows);
    }

    // Tells open dashboards an add committed. The add is already durable: a failed notification is logged and never
    // turns the enqueue into an error, because dashboard change readers catch up.
    private async Task _TryNotifyTimeJobsAddedAsync(TimeJobDue[] written)
    {
        try
        {
            await _NotifyTimeJobsAddedAsync(written).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Notification failure must never abort a committed add; change readers recover.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            var scope = written is [var one] ? one.Id.ToString() : $"batch ({written.Length})";
            _logger.LogAddNotificationFailed(exception, "Time job", scope);
        }
    }

    private async Task _TryNotifyCronJobAddedAsync(CronJobEntity entity)
    {
        try
        {
            await notificationHubSender.AddCronJobNotifyAsync(entity).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Notification failure must never abort a committed add; change readers recover.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogAddNotificationFailed(exception, "Cron job", entity.Id.ToString());
        }
    }

    // Tells open dashboards a delete committed, so every client drops the rows instead of showing them until its next
    // reload. The delete is already durable: a failed notification is logged and never turns it into an error.
    // RemoveTimeJobsAsync and RemoveCronJobsAsync report a count, not ids, so every requested id is announced; a
    // client holding none of them just refreshes.
    private async Task _NotifyRemovedAsync(IReadOnlyList<Guid> ids, string kind, Func<Guid, Task> notify)
    {
        foreach (var id in ids)
        {
            try
            {
                await notify(id).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogRemovalNotificationFailed(exception, kind, id);
            }
        }
    }
}

internal static partial class JobsManagerTenancyLog
{
    [LoggerMessage(
        EventId = 3411,
        EventName = "TimeJobSideEffectsFailed",
        Level = LogLevel.Warning,
        Message = "Immediate start for {Count} committed time job(s) failed; the scheduler was woken to claim them."
    )]
    internal static partial void LogTimeJobSideEffectsFailed(this ILogger logger, Exception exception, int count);

    [LoggerMessage(
        EventId = 3412,
        EventName = "JobAddNotificationFailed",
        Level = LogLevel.Warning,
        Message = "{Kind} ({Scope}) was added, but the dashboard notification failed."
    )]
    internal static partial void LogAddNotificationFailed(
        this ILogger logger,
        Exception exception,
        string kind,
        string scope
    );

    [LoggerMessage(
        EventId = 3239,
        EventName = "JobRemovalNotificationFailed",
        Level = LogLevel.Warning,
        Message = "{Kind} {JobId} was deleted, but the dashboard removal notification failed."
    )]
    internal static partial void LogRemovalNotificationFailed(
        this ILogger logger,
        Exception exception,
        string kind,
        Guid jobId
    );

    [LoggerMessage(
        EventId = 3235,
        EventName = "IdempotentEnqueueHit",
        Level = LogLevel.Debug,
        Message = "Idempotent enqueue for function '{Function}' observed a live reservation and returned the reserved job {JobId}; no row was inserted."
    )]
    internal static partial void IdempotentEnqueueHit(this ILogger logger, string function, Guid jobId);

    [LoggerMessage(
        EventId = 3223,
        EventName = "JobChainDescendantSystemScope",
        Level = LogLevel.Debug,
        Message = "Chain descendant job for function '{Function}' resolved to system scope (tenantless)."
    )]
    internal static partial void ChainDescendantSystemScope(this ILogger logger, string function);

    [LoggerMessage(
        EventId = 3224,
        EventName = "JobChainDescendantCrossTenant",
        Level = LogLevel.Warning,
        Message = "A chain descendant for function '{Function}' carries an explicit tenant that differs from the present ambient tenant. Explicit wins by design; enable RejectCrossTenantEnqueue() on the Jobs tenancy seam to reject the lateral path."
    )]
    internal static partial void ChainDescendantCrossTenant(this ILogger logger, string function);
}
