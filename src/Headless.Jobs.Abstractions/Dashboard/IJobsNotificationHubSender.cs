// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

internal interface IJobsNotificationHubSender
{
    Task AddCronJobNotifyAsync(object cronJob);
    Task UpdateCronJobNotifyAsync(object cronJob);
    Task RemoveCronJobNotifyAsync(Guid id);
    Task AddTimeJobNotifyAsync(Guid id);
    Task AddTimeJobsBatchNotifyAsync();
    Task UpdateTimeJobNotifyAsync(object timeJob);
    Task RemoveTimeJobNotifyAsync(Guid id);
    void UpdateActiveThreads(object activeThreads);
    void UpdateNextOccurrence(object nextOccurrence);
    void UpdateHostStatus(object active);
    void UpdateHostException(object exceptionMessage);
    Task AddCronOccurrenceAsync(Guid groupId, object occurrence);
    Task UpdateCronOccurrenceAsync(Guid groupId, object occurrence);

    Task UpdateTimeJobFromExecutionState<TTimeJobEntity>(JobExecutionState executionState)
        where TTimeJobEntity : TimeJobEntity<TTimeJobEntity>, new();

    Task UpdateCronOccurrenceFromExecutionState<TCronJobEntity>(JobExecutionState executionState)
        where TCronJobEntity : CronJobEntity, new();

    Task CanceledJobNotifyAsync(Guid id);

    /// <summary>Pushes a running job's stored progress so an open dashboard moves its bar without reloading.</summary>
    void UpdateJobProgress(JobExecutionState executionState, JobProgress progress);

    /// <summary>Notifies dashboard streams that a workflow instance transitioned or was repaired.</summary>
    Task WorkflowChangedNotifyAsync(Guid workflowId) => Task.CompletedTask;
}
