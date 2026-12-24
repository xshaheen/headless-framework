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
