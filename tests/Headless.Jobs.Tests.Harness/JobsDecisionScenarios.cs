// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-store conformance scenarios for workflow decider steps, <see cref="RunCondition.OnDecision"/> gating,
/// durable subtree pruning (including joins), ordinal path comparison, stranded-child recovery, and bounded
/// interrupted-cascade recovery. Runs identically on InMemory, PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// </summary>
public static class JobsDecisionScenarios
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);

    public static readonly JobDecisionPath Approve = new("approve");
    public static readonly JobDecisionPath ApproveUpper = new("Approve");
    public static readonly JobDecisionPath Review = new("review");
    public static readonly JobDecisionPath Done = new("done");
    public static readonly JobDecisionPath Unknown = new("unknown-path");
    public static readonly JobDecisionPath InnerFast = new("inner-fast");
    public static readonly JobDecisionPath InnerSlow = new("inner-slow");

    public static async Task UntimedDecisionPathsRunSelectedPruneRejectedAndExposeDashboardFieldsAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var correlation = Guid.NewGuid().ToString("N");
        var probe = DecisionTestModule.RegisterRun(correlation);

        var builder = JobWorkflow.Named("decision-untimed").Start(new DecisionArgs(correlation, "choose-approve"));
        builder
            .Root.Named("decider")
            .Decide(paths =>
            {
                paths
                    .Path(Approve, p =>
                        p.Then(new DecisionArgs(correlation, "approve-step-1"))
                            .Named("approve-1")
                            .Then(new DecisionArgs(correlation, "approve-step-2"))
                            .Named("approve-2")
                    )
                    .Path(Review, p =>
                        p.Then(new DecisionArgs(correlation, "review-step-1"))
                            .Named("review-1")
                            .Then(new DecisionArgs(correlation, "review-step-2"))
                            .Named("review-2")
                    );
            });

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var completed = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            scheduler,
            workflowId,
            _WaitBudget,
            ct
        );

        completed.Status.Should().Be(JobWorkflowStatus.Succeeded);
        probe.Executed.Should().Equal("choose-approve", "approve-step-1", "approve-step-2");

        var steps = await _LoadWorkflowStepsAsync(store, workflowId, ct);
        var decider = steps.Single(s => string.Equals(s.StepName, "decider", StringComparison.Ordinal));
        decider.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
        decider.SelectedDecisionPath.Should().Be("approve");
        decider.DeclaredDecisionPaths.Should().Equal("approve", "review");

        var approve1 = steps.Single(s => string.Equals(s.StepName, "approve-1", StringComparison.Ordinal));
        approve1.DecisionPath.Should().Be("approve");
        approve1.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);

        var review1 = steps.Single(s => string.Equals(s.StepName, "review-1", StringComparison.Ordinal));
        review1.Status.Should().Be(JobStatus.Skipped);
        review1.DecisionPath.Should().Be("review");
        review1.SkippedReason.Should().Be(ChainRunConditionRules.DecisionPathNotSelectedReason);

        var review2 = steps.Single(s => string.Equals(s.StepName, "review-2", StringComparison.Ordinal));
        review2.Status.Should().Be(JobStatus.Skipped);
        review2.SkippedReason.Should().Be(ChainRunConditionRules.DecisionDescendantSkippedReason);

        // Dashboard read projections expose SelectedDecisionPath on decider and DecisionPath + SkippedReason on pruned step.
        var deciderRun = await store.GetJobRunAsync(decider.Id, ct);
        deciderRun.Should().NotBeNull();
        deciderRun!.SelectedDecisionPath.Should().Be("approve");

        var reviewRun = await store.GetJobRunAsync(review1.Id, ct);
        reviewRun.Should().NotBeNull();
        reviewRun!.DecisionPath.Should().Be("review");
        reviewRun.SkippedReason.Should().Be(ChainRunConditionRules.DecisionPathNotSelectedReason);
    }

    public static async Task TimedDecisionPathsGateAndPruneSubtreeAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var timeProvider = services.GetRequiredService<TimeProvider>();
        var correlation = Guid.NewGuid().ToString("N");
        var probe = DecisionTestModule.RegisterRun(correlation);

        var dueSoon = timeProvider.GetUtcNow().AddMilliseconds(150);
        var futureRejected = timeProvider.GetUtcNow().AddHours(1);

        var builder = JobWorkflow.Named("decision-timed").Start(new DecisionArgs(correlation, "choose-approve"));
        builder
            .Root.Named("decider")
            .Decide(paths =>
            {
                paths
                    .Path(Approve, p =>
                        p.Then(new DecisionArgs(correlation, "timed-approve-root"), dueSoon)
                            .Named("approve-root")
                            .Then(new DecisionArgs(correlation, "timed-approve-child"))
                            .Named("approve-child")
                    )
                    .Path(Review, p =>
                        p.Then(new DecisionArgs(correlation, "timed-review-root"), futureRejected)
                            .Named("review-root")
                            .Then(new DecisionArgs(correlation, "timed-review-child"), futureRejected)
                            .Named("review-child")
                    );
            });

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var completed = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            scheduler,
            workflowId,
            _WaitBudget,
            ct
        );

        completed.Status.Should().Be(JobWorkflowStatus.Succeeded);
        probe.Executed.Should().Equal("choose-approve", "timed-approve-root", "timed-approve-child");

        var steps = await _LoadWorkflowStepsAsync(store, workflowId, ct);
        var reviewRoot = steps.Single(s => string.Equals(s.StepName, "review-root", StringComparison.Ordinal));
        reviewRoot.Status.Should().Be(JobStatus.Skipped);
        reviewRoot.SkippedReason.Should().Be(ChainRunConditionRules.DecisionPathNotSelectedReason);

        var reviewChild = steps.Single(s => string.Equals(s.StepName, "review-child", StringComparison.Ordinal));
        reviewChild.Status.Should().Be(JobStatus.Skipped);
        reviewChild.SkippedReason.Should().Be(ChainRunConditionRules.DecisionDescendantSkippedReason);
    }

    public static async Task EmptyDecisionPathPrunesAllOtherPathsAndSucceedsAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var correlation = Guid.NewGuid().ToString("N");
        var probe = DecisionTestModule.RegisterRun(correlation);

        var builder = JobWorkflow.Named("decision-empty").Start(new DecisionArgs(correlation, "choose-done"));
        builder
            .Root.Named("decider")
            .Decide(paths =>
            {
                paths
                    .Path(Approve, p =>
                        p.Then(new DecisionArgs(correlation, "approve-1"))
                            .Named("approve-1")
                            .Then(new DecisionArgs(correlation, "approve-2"))
                            .Named("approve-2")
                    )
                    .Path(Done);
            });

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var completed = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            scheduler,
            workflowId,
            _WaitBudget,
            ct
        );

        completed.Status.Should().Be(JobWorkflowStatus.Succeeded);
        probe.Executed.Should().Equal("choose-done");

        var steps = await _LoadWorkflowStepsAsync(store, workflowId, ct);
        steps
            .Single(s => string.Equals(s.StepName, "decider", StringComparison.Ordinal))
            .SelectedDecisionPath.Should()
            .Be("done");
        steps
            .Single(s => string.Equals(s.StepName, "approve-1", StringComparison.Ordinal))
            .Status.Should()
            .Be(JobStatus.Skipped);
        steps
            .Single(s => string.Equals(s.StepName, "approve-2", StringComparison.Ordinal))
            .Status.Should()
            .Be(JobStatus.Skipped);
    }

    public static async Task RejectedPathWithFanOutAndJoinPrunesAllBranchesJoinAndDescendantsAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var correlation = Guid.NewGuid().ToString("N");
        var probe = DecisionTestModule.RegisterRun(correlation);

        var builder = JobWorkflow.Named("decision-prune-join").Start(new DecisionArgs(correlation, "choose-approve"));
        builder
            .Root.Named("decider")
            .Decide(paths =>
            {
                paths
                    .Path(Approve, p => p.Then(new DecisionArgs(correlation, "approve-leaf")).Named("approve-leaf"))
                    .Path(Review, p =>
                        p.Then(new DecisionArgs(correlation, "review-prep"))
                            .Named("review-prep")
                            .FanOut(b =>
                                b.Add(new DecisionArgs(correlation, "branch-1"), n => n.Named("branch-1"))
                                    .Add(new DecisionArgs(correlation, "branch-2"), n => n.Named("branch-2"))
                                    .Add(new DecisionArgs(correlation, "branch-3"), n => n.Named("branch-3"))
                            )
                            .Join(new DecisionArgs(correlation, "review-join"), JoinPolicy.AllSucceeded)
                            .Named("review-join")
                            .Then(new DecisionArgs(correlation, "after-join"))
                            .Named("after-join")
                    );
            });

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var completed = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            scheduler,
            workflowId,
            _WaitBudget,
            ct
        );

        completed.Status.Should().Be(JobWorkflowStatus.Succeeded);
        probe.Executed.Should().Equal("choose-approve", "approve-leaf");

        var steps = await _LoadWorkflowStepsAsync(store, workflowId, ct);
        foreach (var label in new[] { "review-prep", "branch-1", "branch-2", "branch-3", "review-join", "after-join" })
        {
            var step = steps.Single(s => string.Equals(s.StepName, label, StringComparison.Ordinal));
            step.Status.Should().Be(JobStatus.Skipped, "rejected fan-out/join descendant '{0}' must be skipped", label);
            step.SkippedReason.Should().NotBeNullOrWhiteSpace();
        }
    }

    public static async Task NestedDecidersWorkAndOuterRejectionPrunesInnerDeciderAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // Case 1: Outer chooses Approve -> inner decider chooses InnerFast -> InnerSlow pruned.
        var corr1 = Guid.NewGuid().ToString("N");
        var probe1 = DecisionTestModule.RegisterRun(corr1);
        var wf1 = _BuildNestedDecisionWorkflow(corr1, outerAction: "choose-approve", innerAction: "choose-inner-fast");
        var wf1Id = await scheduler.EnqueueAsync(wf1, ct);
        var done1 = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(scheduler, wf1Id, _WaitBudget, ct);
        done1.Status.Should().Be(JobWorkflowStatus.Succeeded);
        probe1.Executed.Should().Equal("choose-approve", "choose-inner-fast", "inner-fast-leaf");

        var steps1 = await _LoadWorkflowStepsAsync(store, wf1Id, ct);
        steps1
            .Single(s => string.Equals(s.StepName, "inner-slow", StringComparison.Ordinal))
            .Status.Should()
            .Be(JobStatus.Skipped);
        steps1
            .Single(s => string.Equals(s.StepName, "review-leaf", StringComparison.Ordinal))
            .Status.Should()
            .Be(JobStatus.Skipped);

        // Case 2: Outer chooses Review -> inner decider and all of its paths are pruned without running.
        var corr2 = Guid.NewGuid().ToString("N");
        var probe2 = DecisionTestModule.RegisterRun(corr2);
        var wf2 = _BuildNestedDecisionWorkflow(corr2, outerAction: "choose-review", innerAction: "choose-inner-fast");
        var wf2Id = await scheduler.EnqueueAsync(wf2, ct);
        var done2 = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(scheduler, wf2Id, _WaitBudget, ct);
        done2.Status.Should().Be(JobWorkflowStatus.Succeeded);
        probe2.Executed.Should().Equal("choose-review", "review-leaf");

        var steps2 = await _LoadWorkflowStepsAsync(store, wf2Id, ct);
        foreach (var label in new[] { "inner-decider", "inner-fast", "inner-slow" })
        {
            var step = steps2.Single(s => string.Equals(s.StepName, label, StringComparison.Ordinal));
            step.Status.Should().Be(JobStatus.Skipped);
            step.SkippedReason.Should().NotBeNullOrWhiteSpace();
        }
    }

    public static async Task RuntimeValidationRejectsInvalidMissingConflictingAndHandlesTerminateAndCatchAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var withRetries = new JobOptions { Retries = 3 };

        // 1. Unknown choice -> fails fatally (InvalidDecision) without retrying; Catch handles it; paths pruned.
        await _AssertInvalidDecisionFailsWithoutRetryAsync(scheduler, store, "choose-unknown", withRetries, ct);

        // 2. Conflicting choices -> fails fatally (InvalidDecision) without retrying.
        await _AssertInvalidDecisionFailsWithoutRetryAsync(scheduler, store, "choose-conflicting", withRetries, ct);

        // 3. Returning without choosing -> fails fatally (InvalidDecision) without retrying.
        await _AssertInvalidDecisionFailsWithoutRetryAsync(scheduler, store, "choose-none", withRetries, ct);

        // 4. TerminateExecutionException(Succeeded) without choosing -> fails fatally (InvalidDecision) without retrying.
        await _AssertInvalidDecisionFailsWithoutRetryAsync(
            scheduler,
            store,
            "terminate-succeeded-without-decision",
            withRetries,
            ct
        );

        // 5. Idempotent repeat of same choice -> succeeds cleanly.
        {
            var corr = Guid.NewGuid().ToString("N");
            var probe = DecisionTestModule.RegisterRun(corr);
            var builder = JobWorkflow
                .Named("decision-idempotent")
                .Start(new DecisionArgs(corr, "choose-approve-twice"));
            builder
                .Root.Named("decider")
                .Decide(paths =>
                {
                    paths
                        .Path(Approve, p => p.Then(new DecisionArgs(corr, "approve-leaf")).Named("approve"))
                        .Path(Review, p => p.Then(new DecisionArgs(corr, "review-leaf")).Named("review"));
                });
            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Succeeded);
            probe.Executed.Should().Equal("choose-approve-twice", "approve-leaf");
        }

        // 6. TerminateExecutionException(Succeeded) AFTER calling Decide -> persists SelectedDecisionPath and runs path.
        {
            var corr = Guid.NewGuid().ToString("N");
            var probe = DecisionTestModule.RegisterRun(corr);
            var builder = JobWorkflow
                .Named("decision-terminate-after-choice")
                .Start(new DecisionArgs(corr, "decide-then-terminate-succeeded"));
            builder
                .Root.Named("decider")
                .Decide(paths =>
                {
                    paths
                        .Path(Approve, p => p.Then(new DecisionArgs(corr, "approve-leaf")).Named("approve"))
                        .Path(Review, p => p.Then(new DecisionArgs(corr, "review-leaf")).Named("review"));
                });
            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Succeeded);
            probe.Executed.Should().Equal("decide-then-terminate-succeeded", "approve-leaf");

            var decider = (await _LoadWorkflowStepsAsync(store, wfId, ct)).Single(s =>
                string.Equals(s.StepName, "decider", StringComparison.Ordinal)
            );
            decider.SelectedDecisionPath.Should().Be("approve");
        }
    }

    public static async Task OrdinalDecisionPathComparisonDistinguishesCaseAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var timeProvider = services.GetRequiredService<TimeProvider>();
        var correlation = Guid.NewGuid().ToString("N");
        var probe = DecisionTestModule.RegisterRun(correlation);
        var dueNow = timeProvider.GetUtcNow().AddMilliseconds(50);

        // Timed roots exercise SQL/EF/InMemory ordinal comparison directly on DecisionPath == SelectedDecisionPath.
        var builder = JobWorkflow.Named("decision-ordinal").Start(new DecisionArgs(correlation, "choose-approve"));
        builder
            .Root.Named("decider")
            .Decide(paths =>
            {
                paths
                    .Path(Approve, p => p.Then(new DecisionArgs(correlation, "lower-approve"), dueNow).Named("lower"))
                    .Path(ApproveUpper, p =>
                        p.Then(new DecisionArgs(correlation, "upper-approve"), dueNow).Named("upper")
                    );
            });

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var completed = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            scheduler,
            workflowId,
            _WaitBudget,
            ct
        );

        completed.Status.Should().Be(JobWorkflowStatus.Succeeded);
        probe.Executed.Should().Equal("choose-approve", "lower-approve");

        var steps = await _LoadWorkflowStepsAsync(store, workflowId, ct);
        steps
            .Single(s => string.Equals(s.StepName, "lower", StringComparison.Ordinal))
            .Status.Should()
            .BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
        var upper = steps.Single(s => string.Equals(s.StepName, "upper", StringComparison.Ordinal));
        upper.Status.Should().Be(JobStatus.Skipped);
        upper.SkippedReason.Should().Be(ChainRunConditionRules.DecisionPathNotSelectedReason);
    }

    public static async Task StrandedUntimedDecisionChildrenRecoverAfterLeaseLapseAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var correlation = Guid.NewGuid().ToString("N");

        var builder = JobWorkflow.Named("decision-stranded").Start(new DecisionArgs(correlation, "choose-approve"));
        builder
            .Root.Named("decider")
            .Decide(paths =>
            {
                paths
                    .Path(Approve, p => p.Then(new DecisionArgs(correlation, "approve-step")).Named("match-child"))
                    .Path(Review, p =>
                        p.Then(new DecisionArgs(correlation, "review-step"))
                            .Named("mismatch-child")
                            .Then(new DecisionArgs(correlation, "review-grandchild"))
                            .Named("mismatch-grandchild")
                    );
            });

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
        // Load the root directly rather than through GetEarliestTimeJobsAsync, whose 1-second peek lower bound drops
        // due rows that age past 1s on a slow database before the claim runs.
        var rootCandidate = (await store.GetTimeJobByIdAsync(workflowId, ct))!;

        // Claim the decider (and its untimed OnDecision children under the root's lease).
        var claimed = (await store.QueueTimeJobsAsync([rootCandidate], ct).ToArrayAsync(ct)).Single();

        // Settle ONLY the decider with SelectedDecisionPath="approve", then simulate a worker crash before the
        // executor touches any untimed child.
        var settle = new JobExecutionState
        {
            JobId = claimed.Id,
            FunctionName = claimed.Function,
            Type = JobType.TimeJob,
            ClaimGeneration = claimed.Lease.Generation,
            ClaimOwner = claimed.Lease.Holder,
        };
        settle.SetProperty(static x => x.Status, JobStatus.Succeeded);
        settle.SetProperty(static x => x.SelectedDecisionPath, "approve");
        settle.SetProperty(static x => x.ExecutedAt, services.GetRequiredService<TimeProvider>().GetUtcNow());
        (await store.UpdateTimeJobAsync(settle, ct)).Should().Be(1);

        // Before reclaim runs, a standalone AcquireImmediateTimeJobsAsync call targeting the rejected untimed
        // OnDecision child must refuse to acquire it and leave it Idle for pruning.
        var preReclaimSteps = await _LoadWorkflowStepsAsync(store, workflowId, ct);
        var preReclaimMismatch = preReclaimSteps.Single(s =>
            string.Equals(s.StepName, "mismatch-child", StringComparison.Ordinal)
        );
        var immediateMismatch = await store.AcquireImmediateTimeJobsAsync([preReclaimMismatch.Id], ct);
        immediateMismatch
            .Should()
            .BeEmpty("untimed OnDecision children must still honor the decision gate on immediate acquire");
        (await JobsScenarioReads.ReadAsync(store, preReclaimMismatch.Id, ct))!.Status.Should().Be(JobStatus.Idle);

        // Poll stalled reclaim until the stopped host's short LeaseDuration lapses on the store clock and
        // promotes the stranded untimed OnDecision children to timed children with abandoned leases.
        using var reclaimBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reclaimBudget.CancelAfter(TimeSpan.FromSeconds(30));
        TimeJobEntity matchChild;
        TimeJobEntity mismatchChild;
        TimeJobEntity mismatchGrandchild;
        while (true)
        {
            await store.ReclaimStalledTimeJobsAsync(reclaimBudget.Token);
            var stepsAfterReclaim = await _LoadWorkflowStepsAsync(store, workflowId, reclaimBudget.Token);
            matchChild = stepsAfterReclaim.Single(s =>
                string.Equals(s.StepName, "match-child", StringComparison.Ordinal)
            );
            mismatchChild = stepsAfterReclaim.Single(s =>
                string.Equals(s.StepName, "mismatch-child", StringComparison.Ordinal)
            );
            mismatchGrandchild = stepsAfterReclaim.Single(s =>
                string.Equals(s.StepName, "mismatch-grandchild", StringComparison.Ordinal)
            );

            if (matchChild.ExecutionTime is not null && mismatchChild.ExecutionTime is not null)
            {
                break;
            }

            // real-wait: EF lease deadlines are evaluated by the database server clock.
            await Task.Delay(TimeSpan.FromMilliseconds(100), reclaimBudget.Token);
        }

        matchChild.ExecutionTime.Should().NotBeNull();
        matchChild.Status.Should().Be(JobStatus.Idle);

        // 2. Parent-terminal reconcile releases matching child and prunes mismatched child + grandchild.
        await store.ApplyParentTerminalRunConditionsAsync(workflowId, ct);

        var afterMatch = await JobsScenarioReads.ReadAsync(store, matchChild.Id, ct);
        afterMatch!.Status.Should().Be(JobStatus.Idle);
        afterMatch.ExecutionTime.Should().NotBeNull();

        var afterMismatch = await JobsScenarioReads.ReadAsync(store, mismatchChild.Id, ct);
        afterMismatch!.Status.Should().Be(JobStatus.Skipped);
        afterMismatch.SkippedReason.Should().Be(ChainRunConditionRules.DecisionPathNotSelectedReason);

        var afterGrandchild = await JobsScenarioReads.ReadAsync(store, mismatchGrandchild.Id, ct);
        afterGrandchild!.Status.Should().Be(JobStatus.Skipped);
        afterGrandchild.SkippedReason.Should().Be(ChainRunConditionRules.DecisionDescendantSkippedReason);
    }

    public static async Task BoundedInterruptedSkipCascadeSweepFinishesCrashInterruptedPrunesAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();

        // Simulate a crash mid-cascade inside a workflow: root is already Skipped, while 5 Idle descendants across
        // 3 levels (both timed and untimed) were never marked Skipped.
        var rootId = Guid.NewGuid();
        var level1A = Guid.NewGuid();
        var level1B = Guid.NewGuid();
        var level2A = Guid.NewGuid();
        var level2B = Guid.NewGuid();
        var level3A = Guid.NewGuid();

        var row3A = new TimeJobEntity
        {
            Id = level3A,
            WorkflowId = rootId,
            ParentId = level2A,
            Function = DecisionTestModule.FunctionName,
            Status = JobStatus.Idle,
            ExecutionTime = null,
            RunCondition = RunCondition.OnSuccess,
        };
        var row2A = new TimeJobEntity
        {
            Id = level2A,
            WorkflowId = rootId,
            ParentId = level1A,
            Function = DecisionTestModule.FunctionName,
            Status = JobStatus.Idle,
            ExecutionTime = null,
            RunCondition = RunCondition.OnSuccess,
            Children = [row3A],
        };
        var row2B = new TimeJobEntity
        {
            Id = level2B,
            WorkflowId = rootId,
            ParentId = level1B,
            Function = DecisionTestModule.FunctionName,
            Status = JobStatus.Idle,
            ExecutionTime = now.UtcDateTime.AddHours(2),
            RunCondition = RunCondition.OnSuccess,
        };
        var row1A = new TimeJobEntity
        {
            Id = level1A,
            WorkflowId = rootId,
            ParentId = rootId,
            Function = DecisionTestModule.FunctionName,
            Status = JobStatus.Idle,
            ExecutionTime = null,
            RunCondition = RunCondition.OnSuccess,
            Children = [row2A],
        };
        var row1B = new TimeJobEntity
        {
            Id = level1B,
            WorkflowId = rootId,
            ParentId = rootId,
            Function = DecisionTestModule.FunctionName,
            Status = JobStatus.Idle,
            ExecutionTime = now.UtcDateTime.AddHours(1),
            RunCondition = RunCondition.OnSuccess,
            Children = [row2B],
        };
        var root = new TimeJobEntity
        {
            Id = rootId,
            WorkflowId = rootId,
            Function = DecisionTestModule.FunctionName,
            Status = JobStatus.Skipped,
            SkippedReason = ChainRunConditionRules.DecisionPathNotSelectedReason,
            ExecutedAt = now.AddMinutes(-5),
            Children = [row1A, row1B],
        };
        var completion = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            WorkflowId = rootId,
            Function = JobContract.WorkflowCompletionFunction,
            Status = JobStatus.Idle,
        };
        var wfInstance = new JobWorkflowInstanceEntity
        {
            Id = rootId,
            Name = "interrupted-cascade-sweep",
            RootFunction = DecisionTestModule.FunctionName,
            Status = JobWorkflowStatus.Running,
        };

        await store.AddWorkflowAsync(wfInstance, root, completion, [], deadlineDuration: null, seeder: null, ct);

        // SkipStrandedTimedChildrenAsync and all-parents ApplyParentTerminalRunConditionsAsync must leave workflow
        // children of already-Skipped parents to the bounded recovery pass instead of expanding an unbounded cascade.
        (await store.SkipStrandedTimedChildrenAsync(ct)).Should().Be(0);
        await store.ApplyParentTerminalRunConditionsAsync(parentId: null, ct);
        (await store.GetTimeJobByIdAsync(level1B, ct))!.Status.Should().Be(JobStatus.Idle);

        // Bounded sweep with maxBatchSize = 2 drains monotonically across passes until 0 remain.
        var pass1 = await store.FinishInterruptedSkipCascadesAsync(maxBatchSize: 2, ct);
        pass1.Should().Be(2);

        var pass2 = await store.FinishInterruptedSkipCascadesAsync(maxBatchSize: 2, ct);
        pass2.Should().Be(2);

        var pass3 = await store.FinishInterruptedSkipCascadesAsync(maxBatchSize: 2, ct);
        pass3.Should().Be(1);

        var pass4 = await store.FinishInterruptedSkipCascadesAsync(maxBatchSize: 2, ct);
        pass4.Should().Be(0);

        foreach (var id in new[] { level1A, level1B, level2A, level2B, level3A })
        {
            var row = await store.GetTimeJobByIdAsync(id, ct);
            row!.Status.Should().Be(JobStatus.Skipped);
            row.SkippedReason.Should().Be(ChainRunConditionRules.InterruptedCascadeSkippedReason);
        }

        // Verify IInternalJobManager.ReclaimStalledResources also drives the bounded sweep for orphaned descendants.
        var manager = services.GetRequiredService<IInternalJobManager>();
        var reclaimRootId = Guid.NewGuid();
        var reclaimChildId = Guid.NewGuid();
        await store.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = reclaimRootId,
                    Function = DecisionTestModule.FunctionName,
                    Status = JobStatus.Skipped,
                    SkippedReason = ChainRunConditionRules.DecisionPathNotSelectedReason,
                    ExecutedAt = now.AddMinutes(-5),
                },
            ],
            ct
        );
        await store.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = reclaimChildId,
                    ParentId = reclaimRootId,
                    Function = DecisionTestModule.FunctionName,
                    Status = JobStatus.Idle,
                    ExecutionTime = null,
                    RunCondition = RunCondition.OnSuccess,
                },
            ],
            ct
        );
        await manager.ReclaimStalledResources(ct);
        var reclaimedChild = await store.GetTimeJobByIdAsync(reclaimChildId, ct);
        reclaimedChild!.Status.Should().Be(JobStatus.Skipped);
        reclaimedChild.SkippedReason.Should().Be(ChainRunConditionRules.InterruptedCascadeSkippedReason);

        // Verify direct AddWorkflowAsync persistence boundary rejects empty DeclaredDecisionPaths uniformly across stores.
        var badWfId = Guid.NewGuid();
        var badInstance = new JobWorkflowInstanceEntity
        {
            Id = badWfId,
            Name = "bad-empty-declared",
            RootFunction = DecisionTestModule.FunctionName,
            Status = JobWorkflowStatus.Running,
        };
        var badRoot = new TimeJobEntity
        {
            Id = badWfId,
            WorkflowId = badWfId,
            Function = DecisionTestModule.FunctionName,
            DeclaredDecisionPaths = [],
        };
        var badCompletion = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            WorkflowId = badWfId,
            Function = JobContract.WorkflowCompletionFunction,
        };
        var addBad = () =>
            store.AddWorkflowAsync(badInstance, badRoot, badCompletion, [], deadlineDuration: null, seeder: null, ct);
        await addBad.Should().ThrowAsync<InvalidOperationException>();

        // Verify ungated timed children (RunCondition null or InProgress) and live-leased children under a Skipped
        // parent are NEVER skipped by FinishInterruptedSkipCascadesAsync.
        var skippedParentId = Guid.NewGuid();
        var ungatedNullId = Guid.NewGuid();
        var ungatedInProgressId = Guid.NewGuid();
        var liveLeasedChildId = Guid.NewGuid();

        await store.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = skippedParentId,
                    Function = DecisionTestModule.FunctionName,
                    Status = JobStatus.Skipped,
                    SkippedReason = ChainRunConditionRules.DecisionPathNotSelectedReason,
                    ExecutedAt = now,
                },
            ],
            ct
        );
        await store.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = ungatedNullId,
                    ParentId = skippedParentId,
                    Function = DecisionTestModule.FunctionName,
                    Status = JobStatus.Idle,
                    ExecutionTime = now.UtcDateTime.AddHours(1),
                    RunCondition = null,
                },
                new TimeJobEntity
                {
                    Id = ungatedInProgressId,
                    ParentId = skippedParentId,
                    Function = DecisionTestModule.FunctionName,
                    Status = JobStatus.Idle,
                    ExecutionTime = now.UtcDateTime.AddHours(1),
                    RunCondition = RunCondition.InProgress,
                },
                new TimeJobEntity
                {
                    Id = liveLeasedChildId,
                    ParentId = skippedParentId,
                    Function = DecisionTestModule.FunctionName,
                    Status = JobStatus.Idle,
                    ExecutionTime = null,
                    RunCondition = RunCondition.OnSuccess,
                    Lease = new RowLeaseSnapshot(
                        Generation: 1,
                        RowLeaseState.Active,
                        now.AddMinutes(5),
                        Holder: "active-worker",
                        TakeoverCount: 0
                    ),
                },
            ],
            ct
        );

        (await store.FinishInterruptedSkipCascadesAsync(maxBatchSize: 10, ct)).Should().Be(0);
        (await store.GetTimeJobByIdAsync(ungatedNullId, ct))!.Status.Should().Be(JobStatus.Idle);
        (await store.GetTimeJobByIdAsync(ungatedInProgressId, ct))!.Status.Should().Be(JobStatus.Idle);
        (await store.GetTimeJobByIdAsync(liveLeasedChildId, ct))!.Status.Should().Be(JobStatus.Idle);

        // CascadeSkipDescendantsAsync must also preserve ungated timed children (RunCondition null or InProgress).
        (
            await store.CascadeSkipDescendantsAsync(
                [skippedParentId],
                ChainRunConditionRules.DecisionDescendantSkippedReason,
                ct
            )
        )
            .Should()
            .Be(1, "only the untimed live-leased child is skipped by direct cascade; ungated timed rows stay Idle");
        (await store.GetTimeJobByIdAsync(ungatedNullId, ct))!.Status.Should().Be(JobStatus.Idle);
        (await store.GetTimeJobByIdAsync(ungatedInProgressId, ct))!.Status.Should().Be(JobStatus.Idle);
    }

    private static async Task _AssertInvalidDecisionFailsWithoutRetryAsync(
        IJobScheduler scheduler,
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        string action,
        JobOptions deciderOptions,
        CancellationToken ct
    )
    {
        var corr = Guid.NewGuid().ToString("N");
        var probe = DecisionTestModule.RegisterRun(corr);

        var builder = JobWorkflow
            .Named($"decision-invalid-{action}")
            .Start(new DecisionArgs(corr, action), deciderOptions);
        builder
            .Root.Named("decider")
            .Decide(paths =>
            {
                paths
                    .Path(Approve, p => p.Then(new DecisionArgs(corr, "approve-leaf")).Named("approve"))
                    .Path(Review, p => p.Then(new DecisionArgs(corr, "review-leaf")).Named("review"));
            })
            .Catch(new DecisionArgs(corr, "catch-handler"))
            .Named("catch");

        var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(scheduler, wfId, _WaitBudget, ct);

        // Catch handled the decider failure so the workflow itself finishes Succeeded.
        done.Status.Should().Be(JobWorkflowStatus.Succeeded);
        probe.Executed.Should().Equal(action, "catch-handler");

        var steps = await _LoadWorkflowStepsAsync(store, wfId, ct);
        var decider = steps.Single(s => string.Equals(s.StepName, "decider", StringComparison.Ordinal));
        decider.Status.Should().Be(JobStatus.Failed);
        decider.RetryCount.Should().Be(0, "InvalidDecision for '{0}' must never retry", action);
        decider.FailureFingerprint.Should().Be(JobFailureFingerprints.InvalidDecision);
        decider.SelectedDecisionPath.Should().BeNull();

        foreach (var label in new[] { "approve", "review" })
        {
            var pathRoot = steps.Single(s => string.Equals(s.StepName, label, StringComparison.Ordinal));
            pathRoot.Status.Should().Be(JobStatus.Skipped);
            pathRoot.SkippedReason.Should().Be(ChainRunConditionRules.DecisionPathNotSelectedReason);
        }
    }

    private static JobWorkflow _BuildNestedDecisionWorkflow(string correlation, string outerAction, string innerAction)
    {
        var builder = JobWorkflow.Named("decision-nested").Start(new DecisionArgs(correlation, outerAction));
        builder
            .Root.Named("outer-decider")
            .Decide(outer =>
            {
                outer
                    .Path(Approve, p =>
                        p.Then(new DecisionArgs(correlation, innerAction))
                            .Named("inner-decider")
                            .Decide(inner =>
                            {
                                inner
                                    .Path(InnerFast, ip =>
                                        ip.Then(new DecisionArgs(correlation, "inner-fast-leaf")).Named("inner-fast")
                                    )
                                    .Path(InnerSlow, ip =>
                                        ip.Then(new DecisionArgs(correlation, "inner-slow-leaf")).Named("inner-slow")
                                    );
                            })
                    )
                    .Path(Review, p => p.Then(new DecisionArgs(correlation, "review-leaf")).Named("review-leaf"));
            });

        return builder.Build();
    }

    private static async Task<IReadOnlyList<TimeJobEntity>> _LoadWorkflowStepsAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid workflowId,
        CancellationToken ct
    )
    {
        var roots = await store.GetTimeJobsAsync(x => x.WorkflowId == workflowId, ct);
        var seen = new HashSet<Guid>();
        var list = new List<TimeJobEntity>();
        var pending = new Queue<Guid>();

        foreach (var root in roots)
        {
            pending.Enqueue(root.Id);
        }

        // Reload each node through GetTimeJobByIdAsync so trees deeper than EF's two-level Include are walked in full.
        while (pending.TryDequeue(out var id))
        {
            if (!seen.Add(id))
            {
                continue;
            }

            var node = await JobsScenarioReads.ReadAsync(store, id, ct);
            if (node is null || JobContract.IsWorkflowCompletionFunction(node.Function))
            {
                continue;
            }

            list.Add(node);
            foreach (var child in node.Children)
            {
                pending.Enqueue(child.Id);
            }
        }

        return list;
    }
}

public sealed record DecisionArgs(string Correlation, string Action);

public sealed class DecisionRunProbe
{
    private readonly ConcurrentQueue<string> _executed = new();

    public IReadOnlyList<string> Executed => [.. _executed];

    public void Record(string action) => _executed.Enqueue(action);
}

public sealed class DecisionTestModule : IJobsModule
{
    public const string FunctionName = "tests.decision.step";

    private static readonly ConcurrentDictionary<string, DecisionRunProbe> _Probes = new(StringComparer.Ordinal);

    public static DecisionRunProbe RegisterRun(string correlation)
    {
        var probe = new DecisionRunProbe();
        _Probes[correlation] = probe;
        return probe;
    }

    public static void Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [FunctionName] = new()
                {
                    CronExpression = string.Empty,
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    JobType = typeof(DecisionStepJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<DecisionArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        if (_Probes.TryGetValue(args.Correlation, out var probe))
                        {
                            probe.Record(args.Action);
                        }

                        switch (args.Action)
                        {
                            case "choose-approve":
                                ctx.Decide(JobsDecisionScenarios.Approve);
                                break;
                            case "choose-review":
                                ctx.Decide(JobsDecisionScenarios.Review);
                                break;
                            case "choose-done":
                                ctx.Decide(JobsDecisionScenarios.Done);
                                break;
                            case "choose-inner-fast":
                                ctx.Decide(JobsDecisionScenarios.InnerFast);
                                break;
                            case "choose-approve-twice":
                                ctx.Decide(JobsDecisionScenarios.Approve);
                                ctx.Decide(new JobDecisionPath("approve"));
                                break;
                            case "choose-unknown":
                                ctx.Decide(JobsDecisionScenarios.Unknown);
                                break;
                            case "choose-conflicting":
                                ctx.Decide(JobsDecisionScenarios.Approve);
                                ctx.Decide(JobsDecisionScenarios.Review);
                                break;
                            case "choose-none":
                                break;
                            case "terminate-succeeded-without-decision":
                                throw new TerminateExecutionException(
                                    JobStatus.Succeeded,
                                    "early exit without decision"
                                );
                            case "decide-then-terminate-succeeded":
                                ctx.Decide(JobsDecisionScenarios.Approve);
                                throw new TerminateExecutionException(JobStatus.Succeeded, "early exit after decision");
                        }
                    },
                },
            }
        );

        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [FunctionName] = new(FunctionName, typeof(DecisionArgs), string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    public sealed class DecisionStepJob : IJob<DecisionArgs>
    {
        public ValueTask ExecuteAsync(JobContext<DecisionArgs> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
