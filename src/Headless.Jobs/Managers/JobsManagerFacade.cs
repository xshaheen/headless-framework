// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;

namespace Headless.Jobs.Managers;

// Facade over the singleton JobsManager core that fixes the unit of work its Add/keyed-schedule writes enlist in:
// null for the autonomous receiver registered in DI, the bound unit for the receivers behind unit.Jobs. The unit
// is captured at construction, never read from ambient state. Update/Delete never touched coordination and
// forward straight through.
internal sealed class JobsManagerFacade(JobsManager core, IUnitOfWork? unitOfWork = null)
    : ICronJobManager,
        ITimeJobManager,
        IWorkflowTimeJobManager
{
    private readonly JobsManager _core = Argument.IsNotNull(core);

    Task<TimeJobEntity> ITimeJobManager.AddAsync(
        TimeJobEntity entity,
        TimeSpan delay,
        CancellationToken cancellationToken
    ) => _core.AddTimeJobAfterAsync(entity, delay, unitOfWork, cancellationToken);

    Task<TimeJobEntity> ITimeJobManager.AddIdempotentAsync(
        TimeJobEntity entity,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeSpan delay,
        CancellationToken cancellationToken
    ) =>
        _core.AddIdempotentTimeJobAfterAsync(
            entity,
            idempotencyKey,
            idempotencyTtl,
            delay,
            unitOfWork,
            cancellationToken
        );

    Task<CronJobEntity> ICronJobManager.AddAsync(CronJobEntity entity, CancellationToken cancellationToken) =>
        _core.AddCronJobAsync(entity, unitOfWork, cancellationToken);

    Task<TimeJobEntity> ITimeJobManager.AddAsync(TimeJobEntity entity, CancellationToken cancellationToken) =>
        _core.AddTimeJobAsync(entity, unitOfWork, cancellationToken);

    Task<TimeJobEntity> ITimeJobManager.AddIdempotentAsync(
        TimeJobEntity entity,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        CancellationToken cancellationToken
    ) => _core.AddIdempotentTimeJobAsync(entity, idempotencyKey, idempotencyTtl, unitOfWork, cancellationToken);

    Task<JobResult<CronJobEntity>> ICronJobManager.UpdateAsync(
        CronJobEntity cronJob,
        CancellationToken cancellationToken
    ) => _core.UpdateCronJobAsync(cronJob, cancellationToken);

    Task<JobResult<TimeJobEntity>> ITimeJobManager.UpdateAsync(
        TimeJobEntity timeJob,
        CancellationToken cancellationToken
    ) => _core.UpdateTimeJobAsync(timeJob, cancellationToken);

    Task<JobResult<CronJobEntity>> ICronJobManager.DeleteAsync(Guid id, CancellationToken cancellationToken) =>
        _core.DeleteCronJobAsync(id, cancellationToken);

    Task<JobResult<TimeJobEntity>> ITimeJobManager.DeleteAsync(Guid id, CancellationToken cancellationToken) =>
        _core.DeleteTimeJobAsync(id, cancellationToken);

    Task<List<TimeJobEntity>> ITimeJobManager.AddBatchAsync(
        List<TimeJobEntity> entities,
        CancellationToken cancellationToken
    ) => _core.AddTimeJobsBatchAsync(entities, unitOfWork, cancellationToken);

    Task<JobResult<List<TimeJobEntity>>> ITimeJobManager.UpdateBatchAsync(
        List<TimeJobEntity> timeJobs,
        CancellationToken cancellationToken
    ) => _core.UpdateTimeJobsBatchAsync(timeJobs, cancellationToken);

    Task<JobResult<TimeJobEntity>> ITimeJobManager.DeleteBatchAsync(
        List<Guid> ids,
        CancellationToken cancellationToken
    ) => _core.DeleteTimeJobsBatchAsync(ids, cancellationToken);

    Task<List<CronJobEntity>> ICronJobManager.AddBatchAsync(
        List<CronJobEntity> entities,
        CancellationToken cancellationToken
    ) => _core.AddCronJobsBatchAsync(entities, unitOfWork, cancellationToken);

    Task<JobResult<List<CronJobEntity>>> ICronJobManager.UpdateBatchAsync(
        List<CronJobEntity> cronJobs,
        CancellationToken cancellationToken
    ) => _core.UpdateCronJobsBatchAsync(cronJobs, cancellationToken);

    Task<JobResult<CronJobEntity>> ICronJobManager.DeleteBatchAsync(
        List<Guid> ids,
        CancellationToken cancellationToken
    ) => _core.DeleteCronJobsBatchAsync(ids, cancellationToken);

    Task<JobScheduleResult> ITimeJobManager.ScheduleKeyedAsync(
        JobKey key,
        TimeJobEntity entity,
        long? expectedGeneration,
        CancellationToken cancellationToken
    ) => _core.ScheduleKeyedTimeJobAsync(key, entity, expectedGeneration, unitOfWork, cancellationToken);

    Task<JobScheduleResult> ITimeJobManager.CancelKeyedAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        CancellationToken cancellationToken
    ) => _core.CancelKeyedTimeJobAsync(scope, key, expectedGeneration, unitOfWork, cancellationToken);

    Task<TimeJobEntity> IWorkflowTimeJobManager.AddWorkflowAsync(
        TimeJobEntity root,
        string? workflowName,
        IReadOnlyList<PendingStaticCompensation> staticCompensations,
        TimeSpan? deadlineDuration,
        DateTimeOffset? deadlineAt,
        CancellationToken cancellationToken
    ) =>
        _core.AddWorkflowAsync(
            root,
            workflowName,
            staticCompensations,
            deadlineDuration,
            deadlineAt,
            unitOfWork,
            cancellationToken
        );

    Task<JobWorkflowRun?> IWorkflowTimeJobManager.GetWorkflowAsync(
        Guid workflowId,
        CancellationToken cancellationToken
    ) => _core.GetWorkflowAsync(workflowId, cancellationToken);

    Task<IReadOnlyList<JobWorkflowEvent>?> IWorkflowTimeJobManager.GetWorkflowEventsAsync(
        Guid workflowId,
        long? afterRevision,
        int limit,
        CancellationToken cancellationToken
    ) => _core.GetWorkflowEventsAsync(workflowId, afterRevision, limit, cancellationToken);

    Task<bool> IWorkflowTimeJobManager.CancelWorkflowAsync(Guid workflowId, CancellationToken cancellationToken) =>
        _core.CancelWorkflowAsync(workflowId, cancellationToken);

    Task<bool> IWorkflowTimeJobManager.ResumeCompensationAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    ) => _core.ResumeCompensationAsync(workflowId, repair, cancellationToken);

    Task<bool> IWorkflowTimeJobManager.SkipCompensationAsync(
        Guid workflowId,
        Guid compensationJobId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    ) => _core.SkipCompensationAsync(workflowId, compensationJobId, repair, cancellationToken);

    Task<bool> IWorkflowTimeJobManager.ResolveWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    ) => _core.ResolveWorkflowAsync(workflowId, repair, cancellationToken);

    Task<bool> IWorkflowTimeJobManager.RetryWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    ) => _core.RetryWorkflowAsync(workflowId, repair, cancellationToken);

    Task<JobSignalOutcome> IWorkflowTimeJobManager.SendWorkflowSignalAsync(
        string signalName,
        string version,
        string occurrence,
        string payloadDigest,
        byte[] payload,
        JobSignalOptions? options,
        CancellationToken cancellationToken
    ) =>
        _core.SendWorkflowSignalAsync(
            signalName,
            version,
            occurrence,
            payloadDigest,
            payload,
            options,
            unitOfWork,
            cancellationToken
        );
}
