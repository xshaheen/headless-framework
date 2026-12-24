// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>Runs the per-job execution timeout conformance suite on the in-memory store.</summary>
public sealed class InMemoryExecutionTimeoutConformanceTests : TestBase
{
    [Fact]
    public async Task execution_timeout_conformance_scenarios()
    {
        using var host = new HostBuilder()
            .UseEnvironment(EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<ExecutionTimeoutTestModule>();
                    jobs.Tune(ExecutionTimeoutTestModule.FailFastFunction, static job =>
                        job.FailurePolicy(static p => p.FailOn<JobTimeoutException>())
                    );
                    jobs.SetWorkflowCancellationGrace(TimeSpan.FromSeconds(1));
                    jobs.ConfigureScheduler(static scheduler =>
                    {
                        scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100);
                        scheduler.LeaseDuration = TimeSpan.FromSeconds(6);
                        scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                    });
                });
            })
            .Build();

        await host.StartAsync(AbortToken);
        try
        {
            await JobsExecutionTimeoutScenarios.ExecutionTimeoutConformanceScenariosAsync(
                host.Services,
                (wfId, deadlineAt, _) =>
                {
                    var store =
                        (JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>)
                            host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
                    store.SetWorkflowDeadlineAtForTest(wfId, deadlineAt);
                    host.Services.GetService<IJobsHostScheduler>()?.RestartIfNeeded(deadlineAt.UtcDateTime);
                    return Task.CompletedTask;
                },
                AbortToken
            );
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}
