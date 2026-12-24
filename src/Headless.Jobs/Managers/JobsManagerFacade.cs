// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;

namespace Headless.Jobs.Managers;

// Facade over the singleton JobsManager core that fixes the unit of work its Add/keyed-schedule writes enlist in:
// null for the autonomous receiver registered in DI, the bound unit for the receivers behind unit.Jobs. The unit
// is captured at construction, never read from ambient state. Update/Delete never touched coordination and
// forward straight through.
internal sealed class JobsManagerFacade<TTimeJob, TCronJob>(
    JobsManager<TTimeJob, TCronJob> core,
    IUnitOfWork? unitOfWork = null
) : ICronJobManager<TCronJob>, ITimeJobManager<TTimeJob>, IWorkflowTimeJobManager<TTimeJob>
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    private readonly JobsManager<TTimeJob, TCronJob> _core = Argument.IsNotNull(core);

    Task<TTimeJob> ITimeJobManager<TTimeJob>.AddAsync(
        TTimeJob entity,
        TimeSpan delay,
        CancellationToken cancellationToken
    ) => _core.AddTimeJobAfterAsync(entity, delay, unitOfWork, cancellationToken);

    Task<TTimeJob> ITimeJobManager<TTimeJob>.AddIdempotentAsync(
        TTimeJob entity,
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

    Task<TCronJob> ICronJobManager<TCronJob>.AddAsync(TCronJob entity, CancellationToken cancellationToken) =>
        _core.AddCronJobAsync(entity, unitOfWork, cancellationToken);

    Task<TTimeJob> ITimeJobManager<TTimeJob>.AddAsync(TTimeJob entity, CancellationToken cancellationToken) =>
        _core.AddTimeJobAsync(entity, unitOfWork, cancellationToken);

    Task<TTimeJob> ITimeJobManager<TTimeJob>.AddIdempotentAsync(
        TTimeJob entity,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        CancellationToken cancellationToken
    ) => _core.AddIdempotentTimeJobAsync(entity, idempotencyKey, idempotencyTtl, unitOfWork, cancellationToken);

    Task<JobResult<TCronJob>> ICronJobManager<TCronJob>.UpdateAsync(
        TCronJob cronJob,
        CancellationToken cancellationToken
    ) => _core.UpdateCronJobAsync(cronJob, cancellationToken);

    Task<JobResult<TTimeJob>> ITimeJobManager<TTimeJob>.UpdateAsync(
        TTimeJob timeJob,
        CancellationToken cancellationToken
    ) => _core.UpdateTimeJobAsync(timeJob, cancellationToken);

    Task<JobResult<TCronJob>> ICronJobManager<TCronJob>.DeleteAsync(Guid id, CancellationToken cancellationToken) =>
        _core.DeleteCronJobAsync(id, cancellationToken);

    Task<JobResult<TTimeJob>> ITimeJobManager<TTimeJob>.DeleteAsync(Guid id, CancellationToken cancellationToken) =>
        _core.DeleteTimeJobAsync(id, cancellationToken);

    Task<List<TTimeJob>> ITimeJobManager<TTimeJob>.AddBatchAsync(
        List<TTimeJob> entities,
        CancellationToken cancellationToken
    ) => _core.AddTimeJobsBatchAsync(entities, unitOfWork, cancellationToken);

    Task<JobResult<List<TTimeJob>>> ITimeJobManager<TTimeJob>.UpdateBatchAsync(
        List<TTimeJob> timeJobs,
        CancellationToken cancellationToken
    ) => _core.UpdateTimeJobsBatchAsync(timeJobs, cancellationToken);

    Task<JobResult<TTimeJob>> ITimeJobManager<TTimeJob>.DeleteBatchAsync(
        List<Guid> ids,
        CancellationToken cancellationToken
    ) => _core.DeleteTimeJobsBatchAsync(ids, cancellationToken);

    Task<List<TCronJob>> ICronJobManager<TCronJob>.AddBatchAsync(
        List<TCronJob> entities,
        CancellationToken cancellationToken
    ) => _core.AddCronJobsBatchAsync(entities, unitOfWork, cancellationToken);

    Task<JobResult<List<TCronJob>>> ICronJobManager<TCronJob>.UpdateBatchAsync(
        List<TCronJob> cronJobs,
        CancellationToken cancellationToken
    ) => _core.UpdateCronJobsBatchAsync(cronJobs, cancellationToken);

    Task<JobResult<TCronJob>> ICronJobManager<TCronJob>.DeleteBatchAsync(
        List<Guid> ids,
        CancellationToken cancellationToken
    ) => _core.DeleteCronJobsBatchAsync(ids, cancellationToken);

    Task<JobScheduleResult> ITimeJobManager<TTimeJob>.ScheduleKeyedAsync(
        JobKey key,
        TTimeJob entity,
        long? expectedGeneration,
        CancellationToken cancellationToken
    ) => _core.ScheduleKeyedTimeJobAsync(key, entity, expectedGeneration, unitOfWork, cancellationToken);

    Task<JobScheduleResult> ITimeJobManager<TTimeJob>.CancelKeyedAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        CancellationToken cancellationToken
    ) => _core.CancelKeyedTimeJobAsync(scope, key, expectedGeneration, unitOfWork, cancellationToken);

    Task<TTimeJob> IWorkflowTimeJobManager<TTimeJob>.AddWorkflowAsync(
        TTimeJob root,
        string? workflowName,
        IReadOnlyList<PendingStaticCompensation<TTimeJob>> staticCompensations,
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

    Task<JobWorkflowRun?> IWorkflowTimeJobManager<TTimeJob>.GetWorkflowAsync(
        Guid workflowId,
        CancellationToken cancellationToken
    ) => _core.GetWorkflowAsync(workflowId, cancellationToken);

    Task<IReadOnlyList<JobWorkflowEvent>?> IWorkflowTimeJobManager<TTimeJob>.GetWorkflowEventsAsync(
        Guid workflowId,
        long? afterRevision,
        int limit,
        CancellationToken cancellationToken
    ) => _core.GetWorkflowEventsAsync(workflowId, afterRevision, limit, cancellationToken);

    Task<bool> IWorkflowTimeJobManager<TTimeJob>.CancelWorkflowAsync(
        Guid workflowId,
        CancellationToken cancellationToken
    ) => _core.CancelWorkflowAsync(workflowId, cancellationToken);

    Task<bool> IWorkflowTimeJobManager<TTimeJob>.ResumeCompensationAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    ) => _core.ResumeCompensationAsync(workflowId, repair, cancellationToken);

    Task<bool> IWorkflowTimeJobManager<TTimeJob>.SkipCompensationAsync(
        Guid workflowId,
        Guid compensationJobId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    ) => _core.SkipCompensationAsync(workflowId, compensationJobId, repair, cancellationToken);

    Task<bool> IWorkflowTimeJobManager<TTimeJob>.ResolveWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    ) => _core.ResolveWorkflowAsync(workflowId, repair, cancellationToken);

    Task<bool> IWorkflowTimeJobManager<TTimeJob>.RetryWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    ) => _core.RetryWorkflowAsync(workflowId, repair, cancellationToken);

    Task<JobSignalOutcome> IWorkflowTimeJobManager<TTimeJob>.SendWorkflowSignalAsync(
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
