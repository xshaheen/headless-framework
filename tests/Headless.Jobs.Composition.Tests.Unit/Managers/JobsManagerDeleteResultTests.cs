// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Managers;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests.Managers;

public sealed class JobsManagerDeleteResultTests : TestBase
{
    // Signal workers are never started here, but the service owns a channel and a cancellation source.
    private readonly List<JobsPostCommitSignalService> _workers = [];

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var worker in _workers)
        {
            worker.Dispose();
        }

        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_return_failed_delete_result_when_provider_throws_database_exception()
    {
        var (manager, provider, scheduler) = _CreateManager();
        var jobId = Guid.NewGuid();
        var failure = new ProviderDbException();
        provider.RemoveTimeJobsAsync(Arg.Any<Guid[]>(), AbortToken).Returns(Task.FromException<int>(failure));

        var result = await manager.DeleteAsync(jobId, AbortToken);

        result.IsSucceeded.Should().BeFalse();
        result.Exception.Should().BeSameAs(failure);
        scheduler.DidNotReceive().Restart();
    }

    [Fact]
    public async Task should_return_affected_rows_and_restart_when_deleted_job_is_executing()
    {
        var jobId = Guid.NewGuid();
        var (manager, provider, scheduler) = _CreateManager(jobId);
        provider.RemoveTimeJobsAsync(Arg.Any<Guid[]>(), AbortToken).Returns(3);

        var result = await manager.DeleteAsync(jobId, AbortToken);

        result.IsSucceeded.Should().BeTrue();
        result.AffectedRows.Should().Be(3);
        result.Result.Should().BeNull();
        scheduler.Received(1).Restart();
    }

    [Fact]
    public void should_not_promise_non_null_result_when_job_result_succeeds()
    {
        var property = typeof(JobResult<TimeJobEntity>).GetProperty(nameof(JobResult<TimeJobEntity>.IsSucceeded))!;
        var attributes = property
            .GetCustomAttributes(typeof(MemberNotNullWhenAttribute), inherit: false)
            .Cast<MemberNotNullWhenAttribute>()
            .ToArray();

        attributes.Should().NotContain(attr => attr.ReturnValue && attr.Members.Contains("Result"));
        attributes.Should().Contain(attr => !attr.ReturnValue && attr.Members.Contains("Exception"));
    }

    [Fact]
    public async Task should_return_failed_delete_result_when_provider_throws_cancellation()
    {
        var (manager, provider, scheduler) = _CreateManager();
        var failure = new OperationCanceledException(AbortToken);
        provider.RemoveTimeJobsAsync(Arg.Any<Guid[]>(), AbortToken).Returns(Task.FromException<int>(failure));

        var result = await manager.DeleteAsync(Guid.NewGuid(), AbortToken);

        result.IsSucceeded.Should().BeFalse();
        result.Exception.Should().BeSameAs(failure);
        scheduler.DidNotReceive().Restart();
    }

    [Fact]
    public async Task should_propagate_scheduler_restart_failure_after_delete()
    {
        var jobId = Guid.NewGuid();
        var (manager, provider, scheduler) = _CreateManager(jobId);
        var failure = new InvalidOperationException("restart failed");
        provider.RemoveTimeJobsAsync(Arg.Any<Guid[]>(), AbortToken).Returns(3);
        scheduler.When(x => x.Restart()).Do(_ => throw failure);

        var action = async () => await manager.DeleteAsync(jobId, AbortToken);

        (await action.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task should_return_one_failed_batch_delete_result_when_provider_throws()
    {
        var (manager, provider, scheduler) = _CreateManager();
        var ids = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        var failure = new ProviderDbException();
        provider.RemoveTimeJobsAsync(Arg.Any<Guid[]>(), AbortToken).Returns(Task.FromException<int>(failure));

        var result = await manager.DeleteBatchAsync(ids, AbortToken);

        result.IsSucceeded.Should().BeFalse();
        result.Exception.Should().BeSameAs(failure);
        await provider.Received(1).RemoveTimeJobsAsync(Arg.Is<Guid[]>(actual => actual.SequenceEqual(ids)), AbortToken);
        scheduler.DidNotReceive().Restart();
    }

    [Fact]
    public async Task should_return_failed_cron_delete_result_when_provider_throws()
    {
        var (_, cronManager, provider, scheduler, notification) = _CreateManagers();
        var jobId = Guid.NewGuid();
        var failure = new ProviderDbException();
        provider.RemoveCronJobsAsync(Arg.Any<Guid[]>(), AbortToken).Returns(Task.FromException<int>(failure));

        var result = await cronManager.DeleteAsync(jobId, AbortToken);

        result.IsSucceeded.Should().BeFalse();
        result.Exception.Should().BeSameAs(failure);
        scheduler.DidNotReceive().Restart();
        await notification.DidNotReceive().RemoveCronJobNotifyAsync(Arg.Any<Guid>());
    }

    [Fact]
    public async Task should_return_failed_cron_batch_delete_result_when_provider_throws()
    {
        var (_, cronManager, provider, scheduler, notification) = _CreateManagers();
        List<Guid> ids = [Guid.NewGuid(), Guid.NewGuid()];
        var failure = new ProviderDbException();
        provider.RemoveCronJobsAsync(Arg.Any<Guid[]>(), AbortToken).Returns(Task.FromException<int>(failure));

        var result = await cronManager.DeleteBatchAsync(ids, AbortToken);

        result.IsSucceeded.Should().BeFalse();
        result.Exception.Should().BeSameAs(failure);
        await provider.Received(1).RemoveCronJobsAsync(Arg.Is<Guid[]>(actual => actual.SequenceEqual(ids)), AbortToken);
        scheduler.DidNotReceive().Restart();
        await notification.DidNotReceive().RemoveCronJobNotifyAsync(Arg.Any<Guid>());
    }

    private (
        ITimeJobManager<TimeJobEntity> Manager,
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> Provider,
        IJobsHostScheduler Scheduler
    ) _CreateManager(Guid? executingJobId = null)
    {
        var (timeJobs, _, provider, scheduler, _) = _CreateManagers(executingJobId);
        return (timeJobs, provider, scheduler);
    }

    private (
        ITimeJobManager<TimeJobEntity> TimeJobs,
        ICronJobManager<CronJobEntity> CronJobs,
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> Provider,
        IJobsHostScheduler Scheduler,
        IJobsNotificationHubSender Notification
    ) _CreateManagers(Guid? executingJobId = null)
    {
        var provider = Substitute.For<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var scheduler = Substitute.For<IJobsHostScheduler>();
        var notification = Substitute.For<IJobsNotificationHubSender>();
        var executionContext = new JobsExecutionContext();
        var functionRegistry = JobFunctionRegistryBuilder.Build([], [], []);

        if (executingJobId is { } jobId)
        {
            executionContext.SetFunctions(
                [
                    new JobExecutionState
                    {
                        JobId = jobId,
                        FunctionName = "executing",
                        Type = JobType.TimeJob,
                    },
                ],
                functionRegistry
            );
        }

        var signals = new JobsPostCommitSignalService(
            TestActivationBarrier.Opened(),
            TimeProvider.System,
            NullLogger<JobsPostCommitSignalService>.Instance
        );
        _workers.Add(signals);

        var manager = new JobsManager<TimeJobEntity, CronJobEntity>(
            provider,
            scheduler,
            TimeProvider.System,
            Substitute.For<IGuidGenerator>(),
            notification,
            executionContext,
            Substitute.For<IJobsDispatcher>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            signals,
            functionRegistry,
            NullLogger<JobsManager<TimeJobEntity, CronJobEntity>>.Instance
        );

        // Delete/Update never touch unit-of-work coordination, so the autonomous facade (no unit) is enough.
        var facade = new JobsManagerFacade<TimeJobEntity, CronJobEntity>(manager);

        return (facade, facade, provider, scheduler, notification);
    }

    private sealed class ProviderDbException : DbException;
}
