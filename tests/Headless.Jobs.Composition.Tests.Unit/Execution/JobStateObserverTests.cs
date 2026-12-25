// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Execution;

public sealed class JobStateObserverTests : TestBase
{
    private static readonly DateTimeOffset _FixedNow = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task should_return_immediately_when_status_was_already_observed()
    {
        // given
        var observer = new JobStateObserver();
        var jobId = Guid.NewGuid();
        observer.OnStateChanged(
            new JobStateTransition
            {
                JobId = jobId,
                Type = JobType.TimeJob,
                FunctionName = "orders.process",
                Status = JobStatus.Succeeded,
                ObservedAt = _FixedNow,
            }
        );

        // when
        var result = await observer.WaitForStatusAsync(jobId, JobStatus.Succeeded, cancellationToken: AbortToken);

        // then
        result.JobId.Should().Be(jobId);
        result.Status.Should().Be(JobStatus.Succeeded);
        result.IsTerminal.Should().BeTrue();
    }

    [Fact]
    public async Task should_wait_until_matching_terminal_status_arrives()
    {
        // given
        var observer = new JobStateObserver();
        var jobId = Guid.NewGuid();
        var waitTask = observer.WaitForTerminalAsync(jobId, cancellationToken: AbortToken);

        observer.OnStateChanged(
            new JobStateTransition
            {
                JobId = jobId,
                Type = JobType.TimeJob,
                Status = JobStatus.Queued,
                ObservedAt = _FixedNow,
            }
        );
        observer.OnStateChanged(
            new JobStateTransition
            {
                JobId = jobId,
                Type = JobType.TimeJob,
                Status = JobStatus.InProgress,
                ObservedAt = _FixedNow,
            }
        );
        waitTask.IsCompleted.Should().BeFalse();

        // when
        observer.OnStateChanged(
            new JobStateTransition
            {
                JobId = jobId,
                Type = JobType.TimeJob,
                Status = JobStatus.Failed,
                ExceptionDetails = "boom",
                ObservedAt = _FixedNow,
            }
        );
        var terminal = await waitTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        terminal.Status.Should().Be(JobStatus.Failed);
        terminal.ExceptionDetails.Should().Be("boom");
        observer.Transitions.Should().HaveCount(3);
    }

    [Fact]
    public async Task should_match_custom_predicate_for_cron_occurrence_by_parent_id()
    {
        // given
        var observer = new JobStateObserver();
        var cronJobId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        var waitTask = observer.WaitForAsync(
            t => t.Type == JobType.CronJobOccurrence && t.ParentId == cronJobId && t.IsTerminal,
            cancellationToken: AbortToken
        );

        // when
        observer.OnStateChanged(
            new JobStateTransition
            {
                JobId = occurrenceId,
                Type = JobType.CronJobOccurrence,
                ParentId = cronJobId,
                FunctionName = "billing.sweep",
                Status = JobStatus.DueDone,
                ObservedAt = _FixedNow,
            }
        );
        var transition = await waitTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        transition.JobId.Should().Be(occurrenceId);
        transition.ParentId.Should().Be(cronJobId);
        transition.Status.Should().Be(JobStatus.DueDone);
    }

    [Fact]
    public async Task should_throw_timeout_exception_with_observed_statuses_when_wait_expires()
    {
        // given
        var observer = new JobStateObserver();
        var jobId = Guid.NewGuid();
        observer.OnStateChanged(
            new JobStateTransition
            {
                JobId = jobId,
                Type = JobType.TimeJob,
                Status = JobStatus.InProgress,
                ObservedAt = _FixedNow,
            }
        );

        // when
        var act = () =>
            observer.WaitForStatusAsync(
                jobId,
                JobStatus.Succeeded,
                timeout: TimeSpan.FromMilliseconds(20),
                cancellationToken: AbortToken
            );

        // then
        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*InProgress*");
    }

    [Fact]
    public async Task should_clear_recorded_transitions_without_breaking_subsequent_waits()
    {
        // given
        var observer = new JobStateObserver();
        var jobId = Guid.NewGuid();
        observer.OnStateChanged(
            new JobStateTransition
            {
                JobId = jobId,
                Type = JobType.TimeJob,
                Status = JobStatus.Succeeded,
                ObservedAt = _FixedNow,
            }
        );

        observer.Clear();
        observer.Transitions.Should().BeEmpty();

        var waitTask = observer.WaitForStatusAsync(jobId, JobStatus.Failed, cancellationToken: AbortToken);
        waitTask.IsCompleted.Should().BeFalse();

        // when
        observer.OnStateChanged(
            new JobStateTransition
            {
                JobId = jobId,
                Type = JobType.TimeJob,
                Status = JobStatus.Failed,
                ObservedAt = _FixedNow,
            }
        );
        var transition = await waitTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        transition.Status.Should().Be(JobStatus.Failed);
    }

    [Fact]
    public void should_register_job_state_observer_idempotently()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.AddJobStateObserver().AddJobStateObserver();
        using var provider = services.BuildServiceProvider();

        // then
        var concrete = provider.GetRequiredService<JobStateObserver>();
        var observers = provider.GetServices<IJobStateObserver>().ToArray();
        observers.Should().ContainSingle().Which.Should().BeSameAs(concrete);
    }

    [Fact]
    public async Task should_report_committed_transitions_through_execution_pipeline_and_isolate_throwing_observer()
    {
        // given
        const string functionName = "observer.test";
        var time = new FakeTimeProvider(_FixedNow);
        var registrations = new ServiceCollection();
        registrations.AddSingleton<TimeProvider>(time);
        registrations.AddHeadlessGuidGenerator();
        registrations.AddSingleton<IJobStateObserver, ThrowingJobStateObserver>();
        registrations.AddJobStateObserver();
        await using var services = registrations.BuildServiceProvider();

        var observer = services.GetRequiredService<JobStateObserver>();
        var store = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(services);
        var options = new SchedulerOptionsBuilder();
        var manager = new InternalJobsManager<TimeJobEntity, CronJobEntity>(
            store,
            time,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager<TimeJobEntity, CronJobEntity>>.Instance,
            JobsRequestSerializationOptions.Default,
            services.GetRequiredService<IGuidGenerator>(),
            services,
            options
        );

        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = functionName,
            ExecutionTime = time.GetUtcNow().UtcDateTime,
            Retries = 1,
            RetryDelays = [TimeSpan.Zero],
        };
        (await store.AddTimeJobsAsync([job], AbortToken)).Should().Be(1);
        var queued = await store.QueueTimeJobsAsync([job], AbortToken).ToArrayAsync(AbortToken);
        var claimed = queued.Single();

        var context = new JobExecutionState
        {
            JobId = claimed.Id,
            FunctionName = claimed.Function,
            ContractVersion = claimed.ContractVersion,
            Type = JobType.TimeJob,
            ExecutionTime = claimed.ExecutionTime!.Value,
            Status = claimed.Status,
            RetryCount = claimed.RetryCount,
            Retries = claimed.Retries,
            RetryDelays = claimed.RetryDelays,
            ClaimOwner = claimed.Lease.Holder,
            ClaimGeneration = claimed.Lease.Generation,
        };
        await manager.SetTickersInProgress([context], AbortToken);
        var registry = JobFunctionRegistryBuilder.Build(
            [
                new KeyValuePair<string, JobFunctionRegistration>(
                    functionName,
                    new()
                    {
                        CronExpression = "",
                        Priority = JobPriority.Normal,
                        MaxConcurrency = 0,
                        Delegate = (_, execution, _) =>
                            execution.RetryCount == 0
                                ? throw new InvalidOperationException("first attempt fails")
                                : Task.CompletedTask,
                    }
                ),
            ],
            [],
            [
                new KeyValuePair<string, JobFunctionDescriptor>(
                    functionName,
                    new(functionName, null, "", JobPriority.Normal, 0, claimed.ContractVersion)
                ),
            ]
        );
        JobsExecutionContext.CacheFunctionReferences(context, registry);

        var handler = new JobsExecutionTaskHandler(
            services,
            time,
            Substitute.For<IJobsInstrumentation>(),
            manager,
            registry,
            new JobsExecutionCancellationRegistry(),
            options,
            NullLogger<JobsExecutionTaskHandler>.Instance,
            new JobsFunctionTagBound(registry)
        );

        // when
        await handler.ExecuteTaskAsync(context, isDue: false, AbortToken);
        var terminal = await observer.WaitForTerminalAsync(job.Id, cancellationToken: AbortToken);

        // then
        terminal.Status.Should().Be(JobStatus.Succeeded);
        terminal.FunctionName.Should().Be(functionName);
        terminal.RetryCount.Should().Be(1);
        observer
            .Transitions.Where(t => t.JobId == job.Id)
            .Select(t => t.Status)
            .Should()
            .ContainInOrder(JobStatus.InProgress, JobStatus.Succeeded);
    }

    [Fact]
    public async Task should_not_notify_observers_when_fenced_status_write_affects_zero_rows()
    {
        // given
        var time = new FakeTimeProvider(_FixedNow);
        var registrations = new ServiceCollection();
        registrations.AddSingleton<TimeProvider>(time);
        registrations.AddHeadlessGuidGenerator();
        registrations.AddJobStateObserver();
        await using var services = registrations.BuildServiceProvider();

        var observer = services.GetRequiredService<JobStateObserver>();
        var store = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(services);
        var manager = new InternalJobsManager<TimeJobEntity, CronJobEntity>(
            store,
            time,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager<TimeJobEntity, CronJobEntity>>.Instance,
            JobsRequestSerializationOptions.Default,
            services.GetRequiredService<IGuidGenerator>(),
            services,
            new SchedulerOptionsBuilder()
        );

        var staleState = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = "missing.job",
            Type = JobType.TimeJob,
            ClaimOwner = "cluster/node@1",
            ClaimGeneration = 99,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);

        // when
        var affected = await manager.UpdateTickerAsync(staleState, AbortToken);

        // then
        affected.Should().Be(0);
        observer.Transitions.Should().BeEmpty();
    }

    private sealed class ThrowingJobStateObserver : IJobStateObserver
    {
        public void OnStateChanged(JobStateTransition transition) =>
            throw new InvalidOperationException("observer failure must not break execution");
    }
}
