// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Workflows;

/// <summary>Runs the workflow decider and durable path-pruning conformance suite on the in-memory store.</summary>
public sealed class InMemoryDecisionConformanceTests : TestBase
{
    [Fact]
    public Task untimed_decision_paths_run_selected_prune_rejected_and_expose_dashboard_fields() =>
        _RunLiveAsync(JobsDecisionScenarios.UntimedDecisionPathsRunSelectedPruneRejectedAndExposeDashboardFieldsAsync);

    [Fact]
    public Task timed_decision_paths_gate_and_prune_subtree() =>
        _RunLiveAsync(JobsDecisionScenarios.TimedDecisionPathsGateAndPruneSubtreeAsync);

    [Fact]
    public Task empty_decision_path_prunes_all_other_paths_and_succeeds() =>
        _RunLiveAsync(JobsDecisionScenarios.EmptyDecisionPathPrunesAllOtherPathsAndSucceedsAsync);

    [Fact]
    public Task rejected_path_with_fan_out_and_join_prunes_all_branches_join_and_descendants() =>
        _RunLiveAsync(JobsDecisionScenarios.RejectedPathWithFanOutAndJoinPrunesAllBranchesJoinAndDescendantsAsync);

    [Fact]
    public Task nested_deciders_work_and_outer_rejection_prunes_inner_decider() =>
        _RunLiveAsync(JobsDecisionScenarios.NestedDecidersWorkAndOuterRejectionPrunesInnerDeciderAsync);

    [Fact]
    public Task runtime_validation_rejects_invalid_missing_conflicting_and_handles_terminate_and_catch() =>
        _RunLiveAsync(
            JobsDecisionScenarios.RuntimeValidationRejectsInvalidMissingConflictingAndHandlesTerminateAndCatchAsync
        );

    [Fact]
    public Task ordinal_decision_path_comparison_distinguishes_case() =>
        _RunLiveAsync(JobsDecisionScenarios.OrdinalDecisionPathComparisonDistinguishesCaseAsync);

    [Fact]
    public Task stranded_untimed_decision_children_recover_after_lease_lapse() =>
        _RunStoppedAsync(JobsDecisionScenarios.StrandedUntimedDecisionChildrenRecoverAfterLeaseLapseAsync);

    [Fact]
    public Task bounded_interrupted_skip_cascade_sweep_finishes_crash_interrupted_prunes() =>
        _RunStoppedAsync(JobsDecisionScenarios.BoundedInterruptedSkipCascadeSweepFinishesCrashInterruptedPrunesAsync);

    [Fact]
    public async Task pruning_hook_fires_for_in_memory_reconcile_and_interrupted_cascade()
    {
        using var host = _BuildStoppedHost();
        await host.StartAsync(AbortToken);

        try
        {
            var store =
                (JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>)
                    host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var pruned = new List<Guid>();
            store.OnPrunedRowsSkipped = ids => pruned.AddRange(ids);

            var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
            var rootId = Guid.NewGuid();
            var childId = Guid.NewGuid();
            var grandchildId = Guid.NewGuid();

            await store.AddTimeJobsAsync(
                [
                    new TimeJobEntity
                    {
                        Id = rootId,
                        Function = DecisionTestModule.FunctionName,
                        Status = JobStatus.Skipped,
                        SkippedReason = ChainRunConditionRules.DecisionPathNotSelectedReason,
                        ExecutedAt = now,
                    },
                ],
                AbortToken
            );
            await store.AddTimeJobsAsync(
                [
                    new TimeJobEntity
                    {
                        Id = childId,
                        ParentId = rootId,
                        Function = DecisionTestModule.FunctionName,
                        Status = JobStatus.Idle,
                    },
                ],
                AbortToken
            );
            await store.AddTimeJobsAsync(
                [
                    new TimeJobEntity
                    {
                        Id = grandchildId,
                        ParentId = childId,
                        Function = DecisionTestModule.FunctionName,
                        Status = JobStatus.Idle,
                    },
                ],
                AbortToken
            );

            (await store.FinishInterruptedSkipCascadesAsync(maxBatchSize: 10, AbortToken)).Should().Be(2);
            pruned.Should().BeEquivalentTo([childId, grandchildId]);

            // Eviction + re-index check: once a Skipped parent is evicted because its only child is ungated timed,
            // editing that child into a gated RunCondition must re-index the Skipped parent so the next sweep finds it.
            var evictedParentId = Guid.NewGuid();
            var editedChildId = Guid.NewGuid();
            await store.AddTimeJobsAsync(
                [
                    new TimeJobEntity
                    {
                        Id = evictedParentId,
                        Function = DecisionTestModule.FunctionName,
                        Status = JobStatus.Skipped,
                        SkippedReason = ChainRunConditionRules.DecisionPathNotSelectedReason,
                        ExecutedAt = now,
                    },
                ],
                AbortToken
            );
            await store.AddTimeJobsAsync(
                [
                    new TimeJobEntity
                    {
                        Id = editedChildId,
                        ParentId = evictedParentId,
                        Function = DecisionTestModule.FunctionName,
                        Status = JobStatus.Idle,
                        ExecutionTime = now.UtcDateTime.AddHours(1),
                        RunCondition = null,
                    },
                ],
                AbortToken
            );

            // First pass sees only the ungated timed child and evicts evictedParentId from _skippedCascadeParents.
            (await store.FinishInterruptedSkipCascadesAsync(maxBatchSize: 10, AbortToken)).Should().Be(0);

            // Editing the child to RunCondition.OnSuccess re-indexes evictedParentId so the next sweep prunes it.
            var toEdit = (await store.GetTimeJobByIdAsync(editedChildId, AbortToken))!;
            toEdit.RunCondition = RunCondition.OnSuccess;
            (await store.UpdateTimeJobsAsync([toEdit], AbortToken)).Should().Be(1);

            pruned.Clear();
            (await store.FinishInterruptedSkipCascadesAsync(maxBatchSize: 10, AbortToken)).Should().Be(1);
            pruned.Should().Equal(editedChildId);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private async Task _RunLiveAsync(Func<IServiceProvider, CancellationToken, Task> scenario)
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddJobStateObserver();
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<DecisionTestModule>();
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
        using var host = _BuildStoppedHost();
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

    private static IHost _BuildStoppedHost() =>
        new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<DecisionTestModule>();
                    jobs.ConfigureScheduler(scheduler => scheduler.LeaseDuration = TimeSpan.FromMilliseconds(150));
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
}
