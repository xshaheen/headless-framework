// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Provider-neutral relational conformance suite for step results, checkpoints, fenced settlement replay,
/// owner-deletion cleanup, and <see cref="JobContext.Fail"/>. Runs on PostgreSQL, SQL Server (RC), and SQL Server
/// (RCSI).
/// </summary>
public abstract class JobsStepValuesConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual async Task sequential_step_results_null_missing_and_incompatible()
    {
        await using var host = await _StartLiveHostAsync("sv-seq", AbortToken);
        await JobsStepValuesScenarios.SequentialStepResultsNullMissingAndIncompatibleAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task typed_fan_out_branch_own_read_join_and_descendant_ordered_reads()
    {
        await using var host = await _StartLiveHostAsync("sv-fanout", AbortToken);
        await JobsStepValuesScenarios.TypedFanOutBranchOwnReadJoinAndDescendantOrderedReadsAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task checkpoints_survive_retry_requeue_and_clear_on_success_and_owner_delete()
    {
        await using var host = await _StartLiveHostAsync("sv-cp", AbortToken);
        await JobsStepValuesScenarios.CheckpointsSurviveRetryRequeueAndClearOnSuccessAndOwnerDeleteAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task owner_deletion_work_replacement_and_fenced_persistence_invariants()
    {
        await using var host = await _StartStoppedHostAsync("sv-invariants", AbortToken);
        await JobsStepValuesScenarios.OwnerDeletionWorkReplacementAndFencedPersistenceInvariantsAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task job_context_fail_bypasses_retries_and_catching_middleware_and_triggers_catch()
    {
        await using var host = await _StartLiveHostAsync("sv-fail", AbortToken);
        await JobsStepValuesScenarios.JobContextFailBypassesRetriesAndCatchingMiddlewareAndTriggersCatchAsync(
            host.Services,
            AbortToken
        );
    }

    private Task<StartedJobsHost> _StartLiveHostAsync(string nodeId, CancellationToken ct) =>
        fixture.StartHostAsync(
            nodeId,
            configureServices: static services => services.AddJobStateObserver(),
            configureJobs: static jobs =>
            {
                jobs.AddModule<StepValuesTestModule>();
                jobs.ConfigureScheduler(scheduler =>
                {
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(150);
                });
            },
            runBackgroundServices: true,
            cancellationToken: ct
        );

    private Task<StartedJobsHost> _StartStoppedHostAsync(string nodeId, CancellationToken ct) =>
        fixture.StartHostAsync(
            nodeId,
            configureJobs: static jobs => jobs.AddModule<StepValuesTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );
}
