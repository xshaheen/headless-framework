// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>Runs a burst of long-running jobs past the budget's backlog on the in-memory store, through a real host.</summary>
public sealed class InMemoryLongRunningRefusalTests : TestBase
{
    private const int _JobCount = 8;
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task should_run_every_refused_job_without_waiting_for_the_fallback_period()
    {
        // given: one slot and two waiting places, and a fallback period far longer than the test
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<Gate>();
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<GatedLongRunningJobsModule>();
                    jobs.ConfigureScheduler(static scheduler =>
                    {
                        scheduler.MaxLongRunningConcurrency = 1;
                        scheduler.FallbackIntervalChecker = TimeSpan.FromHours(1);
                    });
                });
            })
            .Build();
        await host.StartAsync(AbortToken);
        var gate = host.Services.GetRequiredService<Gate>();

        try
        {
            var manager = host.Services.GetRequiredService<ITimeJobManager>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider>();
            var ids = new List<Guid>();

            for (var i = 0; i < _JobCount; i++)
            {
                var job = await manager.AddAsync(
                    new TimeJobEntity { Function = GatedLongRunningJobsModule.FunctionName },
                    AbortToken
                );
                ids.Add(job.Id);
            }

            async Task<JobStatus[]> readStatusesAsync(CancellationToken cancellationToken)
            {
                var statuses = new List<JobStatus>();
                foreach (var id in ids)
                {
                    statuses.Add((await store.GetTimeJobByIdAsync(id, cancellationToken))!.Status);
                }

                return [.. statuses];
            }

            // A refused job stays Queued until the scheduler hands it back, which happens after AddAsync returns.
            await Eventually.UntilAsync(
                readStatusesAsync,
                static statuses => statuses.Contains(JobStatus.Idle),
                _WaitBudget,
                cancellationToken: AbortToken
            );

            // when
            gate.Open.SetResult();

            // then
            await Eventually.UntilAsync(
                readStatusesAsync,
                static statuses => statuses.All(static status => status == JobStatus.Succeeded),
                _WaitBudget,
                cancellationToken: AbortToken
            );
        }
        finally
        {
            gate.Open.TrySetResult();
            await host.StopAsync(CancellationToken.None);
        }
    }

    private sealed class Gate
    {
        public TaskCompletionSource Open { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class GatedLongRunningJobsModule : IJobsModule
    {
        public const string FunctionName = "GatedLongRunning_Sample";

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    [FunctionName] = new JobFunctionRegistration
                    {
                        CronExpression = string.Empty,
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.LongRunning,
                        Delegate = static async (services, _, cancellationToken) =>
                        {
                            await services.GetRequiredService<Gate>().Open.Task.WaitAsync(cancellationToken);

                            return Result.Success;
                        },
                        MaxConcurrency = 0,
                        JobType = typeof(GatedLongRunningJob),
                    },
                }
            );
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    [FunctionName] = new(FunctionName, null, string.Empty, JobPriority.LongRunning, 0),
                }
            );
        }
    }

    private sealed class GatedLongRunningJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}
