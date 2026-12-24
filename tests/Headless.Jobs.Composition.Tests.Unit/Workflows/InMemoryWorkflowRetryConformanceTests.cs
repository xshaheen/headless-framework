// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Workflows;

/// <summary>Runs the forward workflow retry conformance suite on the in-memory store.</summary>
public sealed class InMemoryWorkflowRetryConformanceTests : TestBase
{
    [Fact]
    public Task retry_topology_scenarios() =>
        _RunLiveAsync((services, ct) => JobsWorkflowRetryScenarios.TopologyScenariosAsync(services, ct));

    [Fact]
    public Task retry_timing_and_wait_scenarios() =>
        _RunLiveAsync(
            (services, ct) =>
                JobsWorkflowRetryScenarios.TimingAndWaitScenariosAsync(
                    services,
                    (stepId, executionTimeUtc, _) =>
                    {
                        var store = _Store(services);
                        store.SetTimeJobExecutionTimeForTest(stepId, executionTimeUtc);
                        services.GetService<IJobsHostScheduler>()?.RestartIfNeeded(executionTimeUtc);
                        return Task.CompletedTask;
                    },
                    ct
                )
        );

    [Fact]
    public Task retry_post_retry_lifecycle_scenarios() =>
        _RunLiveAsync(
            (services, ct) =>
                JobsWorkflowRetryScenarios.PostRetryLifecycleScenariosAsync(
                    services,
                    (wfId, deadlineAt, _) =>
                    {
                        var store = _Store(services);
                        store.SetWorkflowDeadlineAtForTest(wfId, deadlineAt);
                        services.GetService<IJobsHostScheduler>()?.RestartIfNeeded(deadlineAt.UtcDateTime);
                        return Task.CompletedTask;
                    },
                    ct
                )
        );

    [Fact]
    public Task retry_refusal_scenarios() =>
        _RunStoppedAsync(
            (services, ct) =>
                JobsWorkflowRetryScenarios.RefusalScenariosAsync(
                    services,
                    (wfId, deadlineAt, _) =>
                    {
                        _Store(services).SetWorkflowDeadlineAtForTest(wfId, deadlineAt);
                        return Task.CompletedTask;
                    },
                    (_, _, _) => Task.CompletedTask,
                    ct
                )
        );

    [Fact]
    public Task retry_concurrency_and_atomicity_scenarios() =>
        _RunStoppedAsync(
            (services, ct) =>
            {
                var store = _Store(services);
                return JobsWorkflowRetryScenarios.ConcurrencyAndAtomicityScenariosAsync(
                    services,
                    (wfId, purgeAfter, _) =>
                    {
                        store.SetWorkflowPurgeAfterForTest(wfId, purgeAfter);
                        return Task.CompletedTask;
                    },
                    (_, _, _) => Task.CompletedTask,
                    hook =>
                        store.OnRetryWorkflowBeforePublish = hook is null
                            ? null
                            : () => hook(1).GetAwaiter().GetResult(),
                    ct
                );
            }
        );

    [Fact]
    public Task retry_in_memory_publishes_parents_before_children_and_blocks_sweep_race() =>
        _RunStoppedAsync(
            async (services, ct) =>
            {
                var store = _Store(services);
                var now = new DateTimeOffset(
                    DateTime.SpecifyKind(
                        (await store.GetNextWorkflowDeadlineAsync(ct)).StoreUtcNow!.Value,
                        DateTimeKind.Utc
                    )
                );

                // Explicitly pick childId < parentId so ascending-Id publication would publish child before parent.
                var childId = Guid.Parse("00000000-0000-0000-0000-000000000001");
                var parentId = Guid.Parse("00000000-0000-0000-0000-000000000002");
                var completionId = Guid.Parse("00000000-0000-0000-0000-000000000003");
                childId.CompareTo(parentId).Should().BeNegative();

                var child = new TimeJobEntity
                {
                    Id = childId,
                    ParentId = parentId,
                    WorkflowId = parentId,
                    Function = WorkflowRetryTestModule.StepFunction,
                    RunCondition = RunCondition.OnSuccess,
                    ExecutionTime = now.UtcDateTime.AddHours(2),
                    AuthoredExecutionTime = now.UtcDateTime.AddHours(2),
                    Status = JobStatus.Skipped,
                    SkippedReason = ChainRunConditionRules.RunConditionMismatchReason,
                    CreatedAt = now,
                    UpdatedAt = now,
                    ExecutedAt = now,
                };
                var parent = new TimeJobEntity
                {
                    Id = parentId,
                    WorkflowId = parentId,
                    Function = WorkflowRetryTestModule.StepFunction,
                    ExecutionTime = now.UtcDateTime,
                    AuthoredExecutionTime = now.UtcDateTime,
                    Status = JobStatus.Failed,
                    CreatedAt = now,
                    UpdatedAt = now,
                    ExecutedAt = now,
                    Children = [child],
                };
                var completion = new TimeJobEntity
                {
                    Id = completionId,
                    WorkflowId = parentId,
                    Function = JobContract.WorkflowCompletionFunction,
                    ExecutionTime = now.UtcDateTime,
                    Status = JobStatus.Succeeded,
                    OnNodeDeath = NodeDeathPolicy.Retry,
                    CreatedAt = now,
                    UpdatedAt = now,
                    ExecutedAt = now,
                };
                var instance = new JobWorkflowInstanceEntity
                {
                    Id = parentId,
                    Name = "inmem-sweep-race",
                    RootFunction = WorkflowRetryTestModule.StepFunction,
                    Status = JobWorkflowStatus.Failed,
                    EndReason = JobWorkflowEndReason.Failure,
                    Revision = 2,
                    CreatedAt = now,
                    CompletedAt = now,
                    ChangedAt = now.UtcDateTime,
                };

                await store.AddWorkflowAsync(instance, parent, completion, [], null, null, ct);

                var publishOrder = new List<Guid>();
                Task<int>? concurrentSweep = null;
                store.OnRetryWorkflowAfterRowPublish = id =>
                {
                    publishOrder.Add(id);
                    if (publishOrder.Count == 1)
                    {
                        // Fire a concurrent sweep from another thread right after the first row is published.
                        concurrentSweep = Task.Run(() => store.SkipStrandedTimedChildrenAsync(ct), ct);
                    }
                };

                try
                {
                    var rev = (await store.GetWorkflowAsync(parentId, ct))!.Revision;
                    var res = await store.RetryWorkflowAsync(
                        parentId,
                        new JobWorkflowRepair
                        {
                            ExpectedRevision = rev,
                            Actor = "ops",
                            Reason = "sweep-race-test",
                        },
                        null,
                        false,
                        ct
                    );
                    res.Accepted.Should().BeTrue();
                }
                finally
                {
                    store.OnRetryWorkflowAfterRowPublish = null;
                }

                concurrentSweep.Should().NotBeNull();
                (await concurrentSweep!).Should().Be(0, "a sweep racing retry must never skip a reset child");
                publishOrder.IndexOf(parentId).Should().BeLessThan(publishOrder.IndexOf(childId));
                (await store.GetTimeJobByIdAsync(parentId, ct))!.Status.Should().Be(JobStatus.Idle);
                (await store.GetTimeJobByIdAsync(childId, ct))!.Status.Should().Be(JobStatus.Idle);
            }
        );

    private static JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> _Store(IServiceProvider services) =>
        (JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>)
            services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

    private async Task _RunLiveAsync(Func<IServiceProvider, CancellationToken, Task> scenario)
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddJobStateObserver();
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<WorkflowRetryTestModule>();
                    jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
                    jobs.SetWorkflowCancellationGrace(TimeSpan.FromSeconds(5));
                    jobs.ConfigureScheduler(scheduler =>
                    {
                        scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(50);
                        scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                    });
                });
            })
            .Build();

        await host.StartAsync(AbortToken);
        try
        {
            await scenario(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private async Task _RunStoppedAsync(Func<IServiceProvider, CancellationToken, Task> scenario)
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<WorkflowRetryTestModule>();
                    jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();

        await host.StartAsync(AbortToken);
        try
        {
            await scenario(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}
