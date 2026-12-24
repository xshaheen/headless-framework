// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Managers;

/// <summary>
/// Internal workflow-instance operations implemented by <see cref="JobsManagerFacade{TTimeJob,TCronJob}"/> so
/// <see cref="JobScheduler{TTimeJob,TCronJob}"/> routes both autonomous and unit-of-work-enlisted workflow enqueues
/// through the manager without widening the public <see cref="ITimeJobManager{TTimeJob}"/> contract.
/// </summary>
internal interface IWorkflowTimeJobManager<TTimeJob>
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
{
    Task<TTimeJob> AddWorkflowAsync(
        TTimeJob root,
        string? workflowName,
        IReadOnlyList<PendingStaticCompensation<TTimeJob>> staticCompensations,
        TimeSpan? deadlineDuration,
        DateTimeOffset? deadlineAt,
        CancellationToken cancellationToken
    );

    Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken);

    Task<IReadOnlyList<JobWorkflowEvent>?> GetWorkflowEventsAsync(
        Guid workflowId,
        long? afterRevision,
        int limit,
        CancellationToken cancellationToken
    );

    Task<bool> CancelWorkflowAsync(Guid workflowId, CancellationToken cancellationToken);

    Task<bool> ResumeCompensationAsync(Guid workflowId, JobWorkflowRepair repair, CancellationToken cancellationToken);

    Task<bool> SkipCompensationAsync(
        Guid workflowId,
        Guid compensationJobId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    );

    Task<bool> ResolveWorkflowAsync(Guid workflowId, JobWorkflowRepair repair, CancellationToken cancellationToken);

    Task<bool> RetryWorkflowAsync(Guid workflowId, JobWorkflowRepair repair, CancellationToken cancellationToken);

    Task<JobSignalOutcome> SendWorkflowSignalAsync(
        string signalName,
        string version,
        string occurrence,
        string payloadDigest,
        byte[] payload,
        JobSignalOptions? options,
        CancellationToken cancellationToken
    );
}

/// <summary>Pairs a forward workflow step entity with its unresolved static compensation descriptor before IDs are stamped.</summary>
internal readonly record struct PendingStaticCompensation<TTimeJob>(
    TTimeJob Step,
    JobCompensationDescriptorEntity Descriptor
)
    where TTimeJob : TimeJobEntity<TTimeJob>, new();
