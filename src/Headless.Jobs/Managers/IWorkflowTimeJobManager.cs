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
    Task<TTimeJob> AddWorkflowAsync(TTimeJob root, string? workflowName, CancellationToken cancellationToken);

    Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken);

    Task<bool> CancelWorkflowAsync(Guid workflowId, CancellationToken cancellationToken);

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
