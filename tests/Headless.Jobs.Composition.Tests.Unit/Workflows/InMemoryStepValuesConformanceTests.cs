// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Workflows;

/// <summary>Runs the step-values, checkpoints, and fatal-failure conformance suite on the in-memory store.</summary>
public sealed class InMemoryStepValuesConformanceTests : TestBase
{
    [Fact]
    public Task sequential_step_results_null_missing_and_incompatible() =>
        _RunLiveAsync(JobsStepValuesScenarios.SequentialStepResultsNullMissingAndIncompatibleAsync);

    [Fact]
    public Task typed_fan_out_branch_own_read_join_and_descendant_ordered_reads() =>
        _RunLiveAsync(JobsStepValuesScenarios.TypedFanOutBranchOwnReadJoinAndDescendantOrderedReadsAsync);

    [Fact]
    public Task checkpoints_survive_retry_requeue_and_clear_on_success_and_owner_delete() =>
        _RunLiveAsync(JobsStepValuesScenarios.CheckpointsSurviveRetryRequeueAndClearOnSuccessAndOwnerDeleteAsync);

    [Fact]
    public Task owner_deletion_work_replacement_and_fenced_persistence_invariants() =>
        _RunStoppedAsync(JobsStepValuesScenarios.OwnerDeletionWorkReplacementAndFencedPersistenceInvariantsAsync);

    [Fact]
    public Task job_context_fail_bypasses_retries_and_catching_middleware_and_triggers_catch() =>
        _RunLiveAsync(JobsStepValuesScenarios.JobContextFailBypassesRetriesAndCatchingMiddlewareAndTriggersCatchAsync);

    private async Task _RunLiveAsync(Func<IServiceProvider, CancellationToken, Task> scenario)
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddJobStateObserver();
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<StepValuesTestModule>();
                    jobs.ConfigureScheduler(scheduler =>
                    {
                        scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(50);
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
                    jobs.AddModule<StepValuesTestModule>();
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
