// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Temps;

internal sealed class NoOpJobsNotificationHubSender : IJobsNotificationHubSender
{
    public Task AddCronJobNotifyAsync(object cronJob)
    {
        return Task.CompletedTask;
    }

    public Task UpdateCronJobNotifyAsync(object cronJob)
    {
        return Task.CompletedTask;
    }

    public Task RemoveCronJobNotifyAsync(Guid id)
    {
        return Task.CompletedTask;
    }

    public Task AddTimeJobNotifyAsync(Guid id)
    {
        return Task.CompletedTask;
    }

    public Task AddTimeJobsBatchNotifyAsync()
    {
        return Task.CompletedTask;
    }

    public Task UpdateTimeJobNotifyAsync(object timeJob)
    {
        return Task.CompletedTask;
    }

    public Task RemoveTimeJobNotifyAsync(Guid id)
    {
        return Task.CompletedTask;
    }

    public void UpdateActiveThreads(object activeThreads) { }

    public void UpdateNextOccurrence(object nextOccurrence) { }

    public void UpdateHostStatus(object active) { }

    public void UpdateHostException(object exceptionMessage) { }

    public Task AddCronOccurrenceAsync(Guid groupId, object occurrence)
    {
        return Task.CompletedTask;
    }

    public Task UpdateCronOccurrenceAsync(Guid groupId, object occurrence)
    {
        return Task.CompletedTask;
    }

    public Task UpdateTimeJobFromExecutionState(JobExecutionState executionState)
    {
        return Task.CompletedTask;
    }

    public Task UpdateCronOccurrenceFromExecutionState(JobExecutionState executionState)
    {
        return Task.CompletedTask;
    }

    public Task CanceledJobNotifyAsync(Guid id)
    {
        return Task.CompletedTask;
    }

    public void UpdateJobProgress(JobExecutionState executionState, JobProgress progress) { }
}
