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

    [Fact]
    public Task stale_worker_fenced_writes_cannot_corrupt_results_or_checkpoints() =>
        _RunStoppedAsync(JobsStepValuesScenarios.StaleWorkerFencedWritesCannotCorruptResultsOrCheckpointsAsync);

    [Fact]
    public Task concurrent_branch_completions_schedule_join_exactly_once_with_all_results() =>
        _RunLiveAsync(JobsStepValuesScenarios.ConcurrentBranchCompletionsScheduleJoinExactlyOnceWithAllResultsAsync);

    [Fact]
    public Task results_and_checkpoints_are_isolated_across_instances_branches_and_executions() =>
        _RunLiveAsync(
            JobsStepValuesScenarios.ResultsAndCheckpointsAreIsolatedAcrossInstancesBranchesAndExecutionsAsync
        );

    [Fact]
    public Task retention_and_cleanup_never_delete_values_prematurely() =>
        _RunStoppedAsync(JobsStepValuesScenarios.RetentionAndCleanupNeverDeleteValuesPrematurelyAsync);

    [Fact]
    public Task idempotent_enqueue_and_immediate_fail_termination() =>
        _RunLiveAsync(JobsStepValuesScenarios.IdempotentEnqueueAndImmediateFailTerminationAsync);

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
                        // Ensure the 6-branch barrier conformance test never starves on low-vCPU runners.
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
