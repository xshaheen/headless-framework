// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Jobs.Provider;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Workflows;

/// <summary>Runs the workflow deadline conformance suite on the in-memory store.</summary>
public sealed class InMemoryWorkflowDeadlineConformanceTests : TestBase
{
    [Fact]
    public Task deadline_lifecycle_scenarios() =>
        _RunLiveAsync(
            (services, ct) =>
                JobsWorkflowDeadlineScenarios.DeadlineLifecycleScenariosAsync(
                    services,
                    (wfId, deadlineAt, _) => _SetWorkflowDeadlineAtAsync(services, wfId, deadlineAt, wake: true),
                    ct
                ),
            cancellationGrace: TimeSpan.FromSeconds(1),
            leaseDuration: TimeSpan.FromSeconds(30)
        );

    [Fact]
    public Task deadline_store_protocol_scenarios() =>
        _RunStoppedAsync(
            (services, ct) =>
                JobsWorkflowDeadlineScenarios.DeadlineStoreProtocolScenariosAsync(
                    services,
                    (wfId, deadlineAt, _) => _SetWorkflowDeadlineAtAsync(services, wfId, deadlineAt, wake: false),
                    ct
                )
        );

    [Fact]
    public Task deadline_retention_scenarios() =>
        _RunStoppedAsync(
            (services, ct) =>
                JobsWorkflowDeadlineScenarios.DeadlineRetentionScenariosAsync(
                    services,
                    (wfId, deadlineAt, _) => _SetWorkflowDeadlineAtAsync(services, wfId, deadlineAt, wake: false),
                    ct
                ),
            workflowRetention: TimeSpan.FromSeconds(1)
        );

    private static Task _SetWorkflowDeadlineAtAsync(
        IServiceProvider services,
        Guid workflowId,
        DateTimeOffset deadlineAt,
        bool wake
    )
    {
        var store =
            (JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>)
                services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        store.SetWorkflowDeadlineAtForTest(workflowId, deadlineAt);
        if (wake)
        {
            services.GetService<IJobsHostScheduler>()?.RestartIfNeeded(deadlineAt.UtcDateTime);
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task sleeping_scheduler_wakes_immediately_when_nearer_deadline_is_enqueued()
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<CompensationTestModule>();
                    jobs.ConfigureScheduler(scheduler =>
                    {
                        // Long fallback interval proves the scheduler woke from the enqueue wake, not fallback polling.
                        scheduler.FallbackIntervalChecker = TimeSpan.FromSeconds(30);
                        scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 4);
                    });
                });
            })
            .Build();

        await host.StartAsync(AbortToken);
        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var peek = await store.GetNextWorkflowDeadlineAsync(AbortToken);
            var storeNow = new DateTimeOffset(DateTime.SpecifyKind(peek.StoreUtcNow!.Value, DateTimeKind.Utc));

            var wf = JobWorkflow
                .Named("inmem-wake-nearer-deadline")
                .Deadline(TimeSpan.FromMilliseconds(300))
                .Start(
                    new CompStepArgs(Guid.NewGuid().ToString("N"), "root", "ok"),
                    storeNow.AddHours(1),
                    new JobOptions { Retries = 0 }
                );

            var wfId = await scheduler.EnqueueAsync(wf.Build(), AbortToken);

            var run = await Eventually.UntilAsync(
                ct => scheduler.GetWorkflowAsync(wfId, ct),
                r => r is not null && r.Status == JobWorkflowStatus.Failed,
                timeout: TimeSpan.FromSeconds(5),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: AbortToken
            );

            run.Should().NotBeNull();
            run!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private async Task _RunLiveAsync(
        Func<IServiceProvider, CancellationToken, Task> scenario,
        TimeSpan? cancellationGrace = null,
        TimeSpan? leaseDuration = null
    )
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddJobStateObserver();
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<CompensationTestModule>();
                    jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
                    if (cancellationGrace is { } cg)
                    {
                        jobs.SetWorkflowCancellationGrace(cg);
                    }

                    jobs.ConfigureScheduler(scheduler =>
                    {
                        scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(50);
                        scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                        if (leaseDuration is { } ld)
                        {
                            scheduler.LeaseDuration = ld;
                        }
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

    private async Task _RunStoppedAsync(
        Func<IServiceProvider, CancellationToken, Task> scenario,
        TimeSpan? workflowRetention = null
    )
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<CompensationTestModule>();
                    jobs.SetWorkflowRetention(workflowRetention ?? TimeSpan.FromDays(7));
                    jobs.SetWorkflowCancellationGrace(TimeSpan.FromSeconds(30));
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
