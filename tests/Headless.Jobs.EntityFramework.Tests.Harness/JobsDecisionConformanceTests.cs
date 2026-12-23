// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Jobs.Internal;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Provider-neutral relational conformance suite for workflow decider steps, <see cref="RunCondition.OnDecision"/>
/// gates (native SQL and portable EF CAS), ordinal path comparison, durable subtree pruning, stranded-child recovery,
/// and bounded interrupted-cascade recovery. Runs on PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// </summary>
public abstract class JobsDecisionConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual async Task untimed_decision_paths_run_selected_prune_rejected_and_expose_dashboard_fields()
    {
        await using var host = await _StartLiveHostAsync("dec-untimed", AbortToken);
        await JobsDecisionScenarios.UntimedDecisionPathsRunSelectedPruneRejectedAndExposeDashboardFieldsAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task timed_decision_paths_gate_and_prune_subtree()
    {
        await using var host = await _StartLiveHostAsync("dec-timed", AbortToken);
        await JobsDecisionScenarios.TimedDecisionPathsGateAndPruneSubtreeAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task empty_decision_path_prunes_all_other_paths_and_succeeds()
    {
        await using var host = await _StartLiveHostAsync("dec-empty", AbortToken);
        await JobsDecisionScenarios.EmptyDecisionPathPrunesAllOtherPathsAndSucceedsAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task rejected_path_with_fan_out_and_join_prunes_all_branches_join_and_descendants()
    {
        await using var host = await _StartLiveHostAsync("dec-join", AbortToken);
        await JobsDecisionScenarios.RejectedPathWithFanOutAndJoinPrunesAllBranchesJoinAndDescendantsAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task nested_deciders_work_and_outer_rejection_prunes_inner_decider()
    {
        await using var host = await _StartLiveHostAsync("dec-nested", AbortToken);
        await JobsDecisionScenarios.NestedDecidersWorkAndOuterRejectionPrunesInnerDeciderAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task runtime_validation_rejects_invalid_missing_conflicting_and_handles_terminate_and_catch()
    {
        await using var host = await _StartLiveHostAsync("dec-invalid", AbortToken);
        await JobsDecisionScenarios.RuntimeValidationRejectsInvalidMissingConflictingAndHandlesTerminateAndCatchAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task ordinal_decision_path_comparison_distinguishes_case()
    {
        await using var host = await _StartLiveHostAsync("dec-ordinal", AbortToken);
        await JobsDecisionScenarios.OrdinalDecisionPathComparisonDistinguishesCaseAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task stranded_untimed_decision_children_recover_after_lease_lapse()
    {
        await using var host = await _StartStoppedHostAsync(
            "dec-stranded",
            AbortToken,
            leaseDuration: TimeSpan.FromSeconds(5)
        );
        await JobsDecisionScenarios.StrandedUntimedDecisionChildrenRecoverAfterLeaseLapseAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task bounded_interrupted_skip_cascade_sweep_finishes_crash_interrupted_prunes()
    {
        await using var host = await _StartStoppedHostAsync("dec-cascade", AbortToken);
        await JobsDecisionScenarios.BoundedInterruptedSkipCascadeSweepFinishesCrashInterruptedPrunesAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task native_sql_on_decision_gate_matches_shared_rules_including_ordinal_case()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("dec-sql-gate", ct);
        var pastDue = host.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime.AddMinutes(-5);

        JobStatus[] statuses =
        [
            JobStatus.Succeeded,
            JobStatus.DueDone,
            JobStatus.Failed,
            JobStatus.Cancelled,
            JobStatus.Skipped,
            JobStatus.Queued,
        ];
        (string? Selected, string? Declared)[] pairs =
        [
            ("approve", "approve"),
            ("approve", "review"),
            ("approve", "Approve"),
            (null, "approve"),
            ("approve", null),
            (null, null),
        ];

        var seed = new List<TimeJobEntity>();
        var expectedClaimed = new Dictionary<Guid, bool>();
        foreach (var status in statuses)
        {
            foreach (var (selected, declared) in pairs)
            {
                var parent = new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = DecisionTestModule.FunctionName,
                    Status = status,
                    SelectedDecisionPath = selected,
                };
                var child = new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    ParentId = parent.Id,
                    Function = DecisionTestModule.FunctionName,
                    Status = JobStatus.Idle,
                    ExecutionTime = pastDue,
                    RunCondition = RunCondition.OnDecision,
                    DecisionPath = declared,
                };
                seed.Add(parent);
                seed.Add(child);

                expectedClaimed[child.Id] = ChainRunConditionRules.ParentTerminalMatches(
                    RunCondition.OnDecision,
                    status,
                    selected,
                    declared
                );
            }
        }

        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            await db.Set<TimeJobEntity>().AddRangeAsync(seed, ct);
            await db.SaveChangesAsync(ct);
        }

        var claimedIds = (await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct))
            .Select(static x => x.Id)
            .ToHashSet();

        foreach (var (childId, expected) in expectedClaimed)
        {
            claimedIds.Contains(childId).Should().Be(expected, "native-SQL OnDecision gate parity for {0}", childId);
        }
    }

    [Fact]
    public virtual async Task portable_ef_core_cas_claim_strategy_enforces_on_decision_gate()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("dec-ef-cas", ct);
        var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;

        var parentId = Guid.NewGuid();
        var matchingChildId = Guid.NewGuid();
        var mismatchChildId = Guid.NewGuid();
        var caseMismatchChildId = Guid.NewGuid();

        var parent = new TimeJobEntity
        {
            Id = parentId,
            Function = DecisionTestModule.FunctionName,
            Status = JobStatus.Succeeded,
            SelectedDecisionPath = "approve",
        };
        var matchingChild = new TimeJobEntity
        {
            Id = matchingChildId,
            ParentId = parentId,
            Function = DecisionTestModule.FunctionName,
            Status = JobStatus.Idle,
            ExecutionTime = now,
            RunCondition = RunCondition.OnDecision,
            DecisionPath = "approve",
        };
        var mismatchChild = new TimeJobEntity
        {
            Id = mismatchChildId,
            ParentId = parentId,
            Function = DecisionTestModule.FunctionName,
            Status = JobStatus.Idle,
            ExecutionTime = now,
            RunCondition = RunCondition.OnDecision,
            DecisionPath = "review",
        };
        var caseMismatchChild = new TimeJobEntity
        {
            Id = caseMismatchChildId,
            ParentId = parentId,
            Function = DecisionTestModule.FunctionName,
            Status = JobStatus.Idle,
            ExecutionTime = now,
            RunCondition = RunCondition.OnDecision,
            DecisionPath = "Approve",
        };

        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            await db.Set<TimeJobEntity>().AddRangeAsync([parent, matchingChild, mismatchChild, caseMismatchChild], ct);
            await db.SaveChangesAsync(ct);
        }

        var candidates = new[]
        {
            (await host.Persistence.GetTimeJobByIdAsync(matchingChildId, ct))!,
            (await host.Persistence.GetTimeJobByIdAsync(mismatchChildId, ct))!,
            (await host.Persistence.GetTimeJobByIdAsync(caseMismatchChildId, ct))!,
        };

        var strategy = new EfCoreCasJobsClaimStrategy<JobsDbContext, TimeJobEntity, CronJobEntity>(
            host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>(),
            host.Services.GetRequiredService<TimeProvider>(),
            host.Services.GetRequiredService<IGuidGenerator>(),
            new HarnessFixedOwnerIdentity("dec-ef-cas"),
            host.Services.GetRequiredService<SchedulerOptionsBuilder>()
        );

        var claimed = await strategy.ClaimTimeJobsAsync(candidates, ct).ToArrayAsync(ct);
        claimed.Select(static x => x.Id).Should().Equal(matchingChildId);
    }

    [Fact]
    public virtual async Task pruning_hook_fires_inside_relational_pruning_transactions()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("dec-hook", ct);
        var provider = (BasePersistenceProvider<JobsDbContext, TimeJobEntity, CronJobEntity>)host.Persistence;
        var pruned = new List<Guid>();
        provider.OnPrunedRowsSkipped = (ids, _) =>
        {
            pruned.AddRange(ids);
            return Task.CompletedTask;
        };

        var rootId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var grandchildId = Guid.NewGuid();

        await host.Persistence.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = rootId,
                    Function = DecisionTestModule.FunctionName,
                    Status = JobStatus.Skipped,
                    SkippedReason = ChainRunConditionRules.DecisionPathNotSelectedReason,
                    ExecutedAt = host.Services.GetRequiredService<TimeProvider>().GetUtcNow(),
                },
            ],
            ct
        );
        await host.Persistence.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = childId,
                    ParentId = rootId,
                    Function = DecisionTestModule.FunctionName,
                    Status = JobStatus.Idle,
                },
            ],
            ct
        );
        await host.Persistence.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = grandchildId,
                    ParentId = childId,
                    Function = DecisionTestModule.FunctionName,
                    Status = JobStatus.Idle,
                },
            ],
            ct
        );

        // A non-transient exception thrown inside OnPrunedRowsSkippedAsync must roll back the entire sweep
        // transaction so the attempted rows remain Idle in an independent context.
        provider.OnPrunedRowsSkipped = static (_, _) =>
            throw new InvalidOperationException("Simulated transactional pruning hook failure.");
        var failSweep = () => host.Persistence.FinishInterruptedSkipCascadesAsync(maxBatchSize: 10, ct);
        await failSweep.Should().ThrowAsync<InvalidOperationException>();
        (await host.Persistence.GetTimeJobByIdAsync(childId, ct))!.Status.Should().Be(JobStatus.Idle);
        (await host.Persistence.GetTimeJobByIdAsync(grandchildId, ct))!.Status.Should().Be(JobStatus.Idle);

        // Restoring the recording hook lets the retry commit cleanly and emit the exact skipped IDs.
        provider.OnPrunedRowsSkipped = (ids, _) =>
        {
            pruned.AddRange(ids);
            return Task.CompletedTask;
        };
        (await host.Persistence.FinishInterruptedSkipCascadesAsync(maxBatchSize: 10, ct)).Should().Be(2);
        pruned.Should().BeEquivalentTo([childId, grandchildId]);

        // Cancelling an Idle decider via RequestTimeJobCancellationAsync also runs OnPrunedRowsSkippedAsync inside
        // the cancel transaction: a hook failure rolls back both the decider cancel and its descendant skips.
        pruned.Clear();
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var futureAt = host.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddHours(1);
        var wfBuilder = JobWorkflow
            .Named("cancel-decider-hook")
            .Start(new DecisionArgs("cancel-hook", "choose-approve"), futureAt);
        wfBuilder
            .Root.Named("decider")
            .Decide(paths =>
            {
                paths
                    .Path(JobsDecisionScenarios.Approve, p =>
                        p.Then(new DecisionArgs("cancel-hook", "a1"))
                            .Named("a1")
                            .Then(new DecisionArgs("cancel-hook", "a2"))
                            .Named("a2")
                    )
                    .Path(JobsDecisionScenarios.Review, p => p.Then(new DecisionArgs("cancel-hook", "r1")).Named("r1"));
            });
        var cancelWfId = await scheduler.EnqueueAsync(wfBuilder.Build(), ct);

        provider.OnPrunedRowsSkipped = static (_, _) =>
            throw new InvalidOperationException("Simulated transactional cancel hook failure.");
        var failCancel = () => host.Persistence.RequestTimeJobCancellationAsync(cancelWfId, ct);
        await failCancel.Should().ThrowAsync<InvalidOperationException>();
        (await host.Persistence.GetTimeJobByIdAsync(cancelWfId, ct))!.Status.Should().Be(JobStatus.Idle);

        provider.OnPrunedRowsSkipped = (ids, _) =>
        {
            pruned.AddRange(ids);
            return Task.CompletedTask;
        };
        (await host.Persistence.RequestTimeJobCancellationAsync(cancelWfId, ct)).Should().BeTrue();
        pruned.Should().HaveCount(3);
    }

    [Fact]
    public virtual async Task relational_metadata_only_write_does_not_persist_selected_decision_path()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("dec-meta-write", ct);
        var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();

        var jobId = Guid.NewGuid();
        await host.Persistence.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = jobId,
                Name = "rel-meta-only-write",
                RootFunction = DecisionTestModule.FunctionName,
                Status = JobWorkflowStatus.Running,
            },
            new TimeJobEntity
            {
                Id = jobId,
                WorkflowId = jobId,
                Function = DecisionTestModule.FunctionName,
                Status = JobStatus.Idle,
                ExecutionTime = now.UtcDateTime.AddSeconds(-1),
                DeclaredDecisionPaths = ["approve"],
            },
            new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                WorkflowId = jobId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Idle,
            },
            [],
            deadlineDuration: null,
            seeder: null,
            ct
        );

        var claimed = (await host.Persistence.AcquireImmediateTimeJobsAsync([jobId], ct)).Single();
        var state = new JobExecutionState
        {
            JobId = claimed.Id,
            FunctionName = claimed.Function,
            Type = JobType.TimeJob,
            ClaimGeneration = claimed.Lease.Generation,
            ClaimOwner = claimed.Lease.Holder,
            Status = JobStatus.Succeeded,
        };
        state.SetProperty(static x => x.SelectedDecisionPath, "approve");

        (await host.Persistence.UpdateTimeJobAsync(state, ct)).Should().Be(1);
        var stored = await host.Persistence.GetTimeJobByIdAsync(jobId, ct);
        stored!.Status.Should().Be(JobStatus.InProgress);
        stored.SelectedDecisionPath.Should().BeNull();
    }

    private Task<StartedJobsHost> _StartLiveHostAsync(string nodeId, CancellationToken ct) =>
        fixture.StartHostAsync(
            nodeId,
            configureServices: static services => services.AddJobStateObserver(),
            configureJobs: static jobs =>
            {
                jobs.AddModule<DecisionTestModule>();
                jobs.ConfigureScheduler(scheduler =>
                {
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(150);
                    scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                });
            },
            runBackgroundServices: true,
            cancellationToken: ct
        );

    // The default lease outlasts any stall between a claim and its completion; only a test that waits for the lapse
    // passes a short one.
    private Task<StartedJobsHost> _StartStoppedHostAsync(
        string nodeId,
        CancellationToken ct,
        TimeSpan? leaseDuration = null
    ) =>
        fixture.StartHostAsync(
            nodeId,
            waitForStampOwner: true,
            configureJobs: static jobs =>
            {
                jobs.AddModule<DecisionTestModule>();
            },
            leaseDuration: leaseDuration,
            runBackgroundServices: false,
            cancellationToken: ct
        );
}
