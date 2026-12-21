// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

    [Fact]
    public virtual async Task stale_worker_fenced_writes_cannot_corrupt_results_or_checkpoints()
    {
        await using var host = await _StartStoppedHostAsync("sv-fenced", AbortToken);
        await JobsStepValuesScenarios.StaleWorkerFencedWritesCannotCorruptResultsOrCheckpointsAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task concurrent_branch_completions_schedule_join_exactly_once_with_all_results()
    {
        await using var host = await _StartLiveHostAsync("sv-conc-join", AbortToken);
        await JobsStepValuesScenarios.ConcurrentBranchCompletionsScheduleJoinExactlyOnceWithAllResultsAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task results_and_checkpoints_are_isolated_across_instances_branches_and_executions()
    {
        await using var host = await _StartLiveHostAsync("sv-isolation", AbortToken);
        await JobsStepValuesScenarios.ResultsAndCheckpointsAreIsolatedAcrossInstancesBranchesAndExecutionsAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task retention_and_cleanup_never_delete_values_prematurely()
    {
        await using var host = await _StartStoppedHostAsync("sv-retention", AbortToken);
        await JobsStepValuesScenarios.RetentionAndCleanupNeverDeleteValuesPrematurelyAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task idempotent_enqueue_and_immediate_fail_termination()
    {
        await using var host = await _StartLiveHostAsync("sv-idem-fail", AbortToken);
        await JobsStepValuesScenarios.IdempotentEnqueueAndImmediateFailTerminationAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task step_result_write_fault_rolls_back_job_completion_and_preserves_checkpoints()
    {
        var fault = new FailOnceStepResultSaveInterceptor();
        using var host = fixture.BuildHost(
            "sv-atomic-fault",
            interceptor: fault,
            configureJobs: static jobs => jobs.AddModule<StepValuesTestModule>(),
            runBackgroundServices: false
        );
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();

            var corr = Guid.NewGuid().ToString("N");
            StepValuesTestModule.RegisterRun(corr);
            var key = new JobStepKey<string>("atomic.out", "v1");
            var wf = JobWorkflow.Named("atomic-fault-wf").Start(new StepValuesArgs(corr, "produce-unset"));
            wf.Root.Named(key).Then(new StepValuesArgs(corr, "produce-unset")).Named("reader");
            var wfId = await scheduler.EnqueueAsync(wf.Build(), AbortToken);
            var readerId = (await store.GetTimeJobByIdAsync(wfId, AbortToken))!.Children.Single().Id;

            var claimed = await store.AcquireImmediateTimeJobsAsync([wfId], AbortToken);
            claimed.Should().ContainSingle();
            var gen = claimed[0].Lease.Generation;
            var holder = claimed[0].Lease.Holder;

            // Save a checkpoint that must survive if Succeeded + StepResult rolls back.
            (
                await store.SaveJobCheckpointAsync(
                    JobValueOwnerKind.TimeJob,
                    wfId,
                    gen,
                    "cursor",
                    "v1",
                    Encoding.UTF8.GetBytes("{\"page\":4}"),
                    maxKeysPerRow: 32,
                    AbortToken
                )
            )
                .Should()
                .BeTrue();

            var settlement = new JobExecutionState
            {
                JobId = wfId,
                WorkflowId = wfId,
                FunctionName = StepValuesTestModule.StepFunction,
                Type = JobType.TimeJob,
                ClaimOwner = holder,
                ClaimGeneration = gen,
            };
            settlement
                .SetProperty(x => x.Status, JobStatus.Succeeded)
                .SetProperty(x => x.ExecutedAt, now)
                .SetProperty(x => x.ElapsedTime, 3L)
                .SetProperty(
                    x => x.PendingStepResult,
                    new JobPendingStepResult
                    {
                        Name = key.Name,
                        Version = key.Version,
                        Payload = Encoding.UTF8.GetBytes("\"committed\""),
                    }
                );

            // Inject fault right when saving the StepResult JobValueEntity -> entire transaction must roll back.
            fault.Arm();
            var actFault = () => store.UpdateTimeJobAsync(settlement, AbortToken);
            await actFault.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Simulated JobValues fault*");

            // Job must still be InProgress, checkpoint still intact, and NO step result persisted.
            var afterFaultRow = (await store.GetTimeJobByIdAsync(wfId, AbortToken))!;
            afterFaultRow
                .Status.Should()
                .Be(JobStatus.InProgress, "rolled-back settlement must not mark job Succeeded");
            (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, wfId, "cursor", AbortToken))
                .Should()
                .NotBeNull("rolled-back settlement must not delete checkpoints");
            var readAfterFault = await store.ReadWorkflowStepResultAsync(
                wfId,
                readerId,
                callerTenantId: null,
                rejectCrossTenant: false,
                key.Name,
                AbortToken
            );
            readAfterFault.Payload.Should().BeNull("rolled-back settlement must not persist step result");

            // Retrying the same generation once the fault clears commits atomically.
            (await store.UpdateTimeJobAsync(settlement, AbortToken)).Should().Be(1);
            var afterCommitRow = (await store.GetTimeJobByIdAsync(wfId, AbortToken))!;
            afterCommitRow.Status.Should().Be(JobStatus.Succeeded);
            (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, wfId, "cursor", AbortToken))
                .Should()
                .BeNull();
            var readAfterCommit = await store.ReadWorkflowStepResultAsync(
                wfId,
                readerId,
                callerTenantId: null,
                rejectCrossTenant: false,
                key.Name,
                AbortToken
            );
            Encoding.UTF8.GetString(readAfterCommit.Payload!).Should().Be("\"committed\"");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private sealed class FailOnceStepResultSaveInterceptor : SaveChangesInterceptor
    {
        private int _armed;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                eventData.Context is not null
                && eventData
                    .Context.ChangeTracker.Entries<JobValueEntity>()
                    .Any(static e => e.State == EntityState.Added && e.Entity.ValueKind == JobValueKind.StepResult)
                && Interlocked.Exchange(ref _armed, 0) == 1
            )
            {
                throw new InvalidOperationException("Simulated JobValues fault during atomic step-result commit.");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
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
                    // Ensure the 6-branch barrier conformance test never starves on low-vCPU runners.
                    scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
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
