// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Fencing;
using Headless.Jobs;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-store workflow instance conformance scenarios: lifecycle, outcome rules, cancellation, release/reclaim cancel
/// settlement, immutability, visibility, retention stamping, tenant scope, and completion-handler resilience. Runs
/// against memory, PostgreSQL, SQL Server, and SQL Server with read-committed snapshot.
/// </summary>
public static class JobsWorkflowInstanceScenarios
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);

    public static async Task NamedWorkflowSucceedsAndCompletionRowIsInvisibleAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = _Store(services);
        var correlation = Guid.NewGuid().ToString("N");

        var builder = JobWorkflow
            .Named("order-fulfilment")
            .Start(new WorkflowStepArgs(correlation, "root"), new JobOptions { CorrelationId = correlation });
        builder.Root.Then(new WorkflowStepArgs(correlation, "ship"));

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);

        var completed = await WaitForWorkflowTerminalAsync(scheduler, workflowId, _WaitBudget, ct);
        completed.Id.Should().Be(workflowId);
        completed.Name.Should().Be("order-fulfilment");
        completed.RootFunction.Should().Be(WorkflowInstanceTestModule.StepFunction);
        completed.Status.Should().Be(JobWorkflowStatus.Succeeded);
        completed.CorrelationId.Should().Be(correlation);
        completed.CancelRequested.Should().BeFalse();
        completed.CompletedAt.Should().NotBeNull();
        completed.StepCounts.Values.Sum().Should().Be(2, "completion row must be excluded from step counts");
        completed
            .StepCounts.Where(static kv => kv.Key is JobStatus.Succeeded or JobStatus.DueDone)
            .Sum(static kv => kv.Value)
            .Should()
            .Be(2);

        // Visibility: completion row must never appear in public, dashboard, or change-feed reads.
        var roots = await store.GetTimeJobsAsync(x => x.WorkflowId == workflowId, ct);
        roots.Should().ContainSingle().Which.Id.Should().Be(workflowId);
        roots.Should().NotContain(x => JobContract.IsWorkflowCompletionFunction(x.Function));

        var runPage = await store.ListJobRunsAsync(
            new JobRunQuery { Kind = JobRunKind.TimeJob, CorrelationId = correlation },
            after: null,
            pageSize: 50,
            ct
        );
        runPage.Runs.Should().HaveCount(2);
        runPage.Runs.Should().OnlyContain(x => x.WorkflowId == workflowId);
        runPage.Runs.Should().NotContain(x => JobContract.IsWorkflowCompletionFunction(x.Function));

        var changes = await store.ReadChangedRowsAsync(
            JobChangeKind.TimeJob,
            DateTimeOffset.UnixEpoch,
            new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero),
            resumeAfter: null,
            maxCount: 200,
            ct
        );
        var visibleIds = runPage.Runs.Select(x => x.Id).ToHashSet();
        var workflowChangedIds = changes.Select(x => x.Id).ToHashSet();
        workflowChangedIds.Should().Contain(workflowId);
        foreach (var changedId in workflowChangedIds)
        {
            if (visibleIds.Contains(changedId))
            {
                continue;
            }

            var lookup = await store.GetTimeJobByIdAsync(changedId, ct);
            if (lookup is not null)
            {
                JobContract.IsWorkflowCompletionFunction(lookup.Function).Should().BeFalse();
            }
        }
    }

    public static async Task CatchAndTransitiveCatchRecoveryEndWorkflowSucceededAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();

        // Failed root -> failed catch -> succeeded catch => Succeeded
        var recoveredCorrelation = Guid.NewGuid().ToString("N");
        var recovered = JobWorkflow.Start(new WorkflowFailingStepArgs(recoveredCorrelation, "root"));
        recovered
            .Root.Catch(new WorkflowFailingStepArgs(recoveredCorrelation, "catch-1"))
            .Catch(new WorkflowStepArgs(recoveredCorrelation, "catch-2"));

        var recoveredId = await scheduler.EnqueueAsync(recovered.Build(), ct);
        (await WaitForWorkflowTerminalAsync(scheduler, recoveredId, _WaitBudget, ct))
            .Status.Should()
            .Be(JobWorkflowStatus.Succeeded);

        // Unhandled failure => Failed
        var failedCorrelation = Guid.NewGuid().ToString("N");
        var failed = JobWorkflow.Start(new WorkflowFailingStepArgs(failedCorrelation, "root"));
        failed.Root.Then(new WorkflowStepArgs(failedCorrelation, "never-runs"));

        var failedId = await scheduler.EnqueueAsync(failed.Build(), ct);
        (await WaitForWorkflowTerminalAsync(scheduler, failedId, _WaitBudget, ct))
            .Status.Should()
            .Be(JobWorkflowStatus.Failed);
    }

    public static async Task FanOutJoinOutcomesEndWorkflowCorrectlyAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();

        // 1. AllCompleted join runs after a failed branch and covers it -> Succeeded.
        var allCompletedCorrelation = Guid.NewGuid().ToString("N");
        var allCompleted = JobWorkflow.Start(new WorkflowStepArgs(allCompletedCorrelation, "start"));
        allCompleted
            .Root.FanOut(branches =>
                branches
                    .Add(new WorkflowStepArgs(allCompletedCorrelation, "ok"))
                    .Add(new WorkflowFailingStepArgs(allCompletedCorrelation, "fail"))
            )
            .Join(new WorkflowJoinArgs(allCompletedCorrelation, "join"), JoinPolicy.AllCompleted);

        var allCompletedId = await scheduler.EnqueueAsync(allCompleted.Build(), ct);
        (await WaitForWorkflowTerminalAsync(scheduler, allCompletedId, _WaitBudget, ct))
            .Status.Should()
            .Be(JobWorkflowStatus.Succeeded);

        // 2. AllSucceeded join fails on a failed branch, handled by Catch -> Succeeded.
        var caughtJoinCorrelation = Guid.NewGuid().ToString("N");
        var caughtJoin = JobWorkflow.Start(new WorkflowStepArgs(caughtJoinCorrelation, "start"));
        caughtJoin
            .Root.FanOut(branches =>
                branches
                    .Add(new WorkflowStepArgs(caughtJoinCorrelation, "ok"))
                    .Add(new WorkflowFailingStepArgs(caughtJoinCorrelation, "fail"))
            )
            .Join(new WorkflowJoinArgs(caughtJoinCorrelation, "join"), JoinPolicy.AllSucceeded)
            .Catch(new WorkflowStepArgs(caughtJoinCorrelation, "compensate"));

        var caughtJoinId = await scheduler.EnqueueAsync(caughtJoin.Build(), ct);
        (await WaitForWorkflowTerminalAsync(scheduler, caughtJoinId, _WaitBudget, ct))
            .Status.Should()
            .Be(JobWorkflowStatus.Succeeded);

        // 3. Group cancel after a branch failed -> Cancelled (join speaks for group).
        var groupCancelCorrelation = Guid.NewGuid().ToString("N");
        var run = WorkflowInstanceTestModule.Track(groupCancelCorrelation);
        try
        {
            var groupCancel = JobWorkflow.Start(new WorkflowStepArgs(groupCancelCorrelation, "start"));
            groupCancel
                .Root.FanOut(branches =>
                    branches
                        .Add(new WorkflowFailingStepArgs(groupCancelCorrelation, "fail"))
                        .Add(new WorkflowHeldStepArgs(groupCancelCorrelation, "held"))
                )
                .Join(new WorkflowJoinArgs(groupCancelCorrelation, "join"), JoinPolicy.AllSucceeded);

            var groupCancelId = await scheduler.EnqueueAsync(groupCancel.Build(), ct);
            await run.HeldStarted.Task.WaitAsync(_WaitBudget, ct);
            // Wait until the failing branch finishes before cancelling the group.
            await Eventually.UntilAsync(
                probeCt => scheduler.GetWorkflowAsync(groupCancelId, probeCt),
                wf => wf is not null && wf.StepCounts.GetValueOrDefault(JobStatus.Failed) >= 1,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(50),
                cancellationToken: ct
            );

            (await scheduler.CancelAsync(groupCancelId, ct)).Should().BeTrue("group cancel on succeeded fan-out");
            var finalRun = await WaitForWorkflowTerminalAsync(scheduler, groupCancelId, _WaitBudget, ct);
            finalRun.Status.Should().Be(JobWorkflowStatus.Cancelled);
        }
        finally
        {
            run.ReleaseHeld.TrySetResult();
            WorkflowInstanceTestModule.Forget(groupCancelCorrelation);
        }
    }

    public static async Task CancelWorkflowStopsRunningStepAndCancelsIdleDescendantsAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var correlation = Guid.NewGuid().ToString("N");
        var run = WorkflowInstanceTestModule.Track(correlation);

        try
        {
            var builder = JobWorkflow.Start(new WorkflowHeldStepArgs(correlation, "held-root"));
            builder.Root.Then(new WorkflowStepArgs(correlation, "after-root"));

            var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await run.HeldStarted.Task.WaitAsync(_WaitBudget, ct);

            (await scheduler.CancelWorkflowAsync(workflowId, ct)).Should().BeTrue();
            // Second cancel on already-cancelling workflow returns false.
            (await scheduler.CancelWorkflowAsync(workflowId, ct)).Should().BeFalse();

            var finished = await WaitForWorkflowTerminalAsync(scheduler, workflowId, _WaitBudget, ct);
            finished.Status.Should().Be(JobWorkflowStatus.Cancelled);
            finished.CancelRequested.Should().BeTrue();
            run.ExecutedTags.Should().NotContain("after-root");
        }
        finally
        {
            run.ReleaseHeld.TrySetResult();
            WorkflowInstanceTestModule.Forget(correlation);
        }
    }

    public static async Task CancelWorkflowAgainstStubbornHandlerStillEndsWorkflowCancelledAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var correlation = Guid.NewGuid().ToString("N");
        var run = WorkflowInstanceTestModule.Track(correlation);

        try
        {
            var builder = JobWorkflow.Start(new WorkflowStubbornStepArgs(correlation, "stubborn"));
            var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);

            await run.HeldStarted.Task.WaitAsync(_WaitBudget, ct);
            (await scheduler.CancelWorkflowAsync(workflowId, ct)).Should().BeTrue();
            // Handler ignores cancellation and completes normally.
            run.ReleaseHeld.TrySetResult();

            var finished = await WaitForWorkflowTerminalAsync(scheduler, workflowId, _WaitBudget, ct);
            finished.Status.Should().Be(JobWorkflowStatus.Cancelled);
            finished.CancelRequested.Should().BeTrue();
            finished
                .StepCounts.Where(static kv => JobsScenarioReads.Success.Contains(kv.Key))
                .Sum(static kv => kv.Value)
                .Should()
                .Be(1);
        }
        finally
        {
            run.ReleaseHeld.TrySetResult();
            WorkflowInstanceTestModule.Forget(correlation);
        }
    }

    public static async Task FrozenWorkflowRefusesEditsAttachesRequeueForceDeleteAndRunningDeleteAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var manager = services.GetRequiredService<ITimeJobManager>();
        var store = _Store(services);
        var farFuture = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var builder = JobWorkflow.Start(new WorkflowStepArgs("frozen", "root"), scheduledAt: farFuture);
        builder.Root.Then(new WorkflowStepArgs("frozen", "child"));
        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);

        var root = (await store.GetTimeJobByIdAsync(workflowId, ct))!;
        var child = root.Children.Single();

        // 1. Ordinary edit on workflow root and child refused
        root.Description = "mutated";
        (await manager.UpdateAsync(root, ct)).IsSucceeded.Should().BeFalse();

        // 2. Attaching a new child under a workflow member refused (both via UpdateAsync graph and via direct store add)
        var attach = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = WorkflowInstanceTestModule.StepFunction,
            RunCondition = RunCondition.OnSuccess,
            ScheduledAt = farFuture,
        };
        typeof(TimeJobEntity).GetProperty(nameof(TimeJobEntity.ParentId))!.SetValue(attach, root.Id);
        var attachAct = () => store.AddTimeJobsAsync([attach], ct);
        await attachAct.Should().ThrowAsync<InvalidOperationException>();

        var rootWithNewChild = (await store.GetTimeJobByIdAsync(workflowId, ct))!;
        rootWithNewChild.Children.Add(
            new TimeJobEntity
            {
                Function = WorkflowInstanceTestModule.StepFunction,
                RunCondition = RunCondition.OnSuccess,
                ScheduledAt = farFuture,
            }
        );
        (await manager.UpdateAsync(rootWithNewChild, ct)).IsSucceeded.Should().BeFalse();

        // 2b. Rewriting an editable ordinary job's ParentId to point into a frozen workflow via UpdateTimeJobsAsync is refused.
        var ordinaryId = await scheduler.ScheduleAsync(new WorkflowStepArgs("ordinary-reparent", "o"), farFuture, ct);
        var reparentAttempt = (await store.GetTimeJobByIdAsync(child.Id, ct))!;
        reparentAttempt.Id = ordinaryId;
        typeof(TimeJobEntity).GetProperty(nameof(TimeJobEntity.WorkflowId))!.SetValue(reparentAttempt, null);
        reparentAttempt.Description = "reparented-to-workflow";
        var reparentAct = () => store.UpdateTimeJobsAsync([reparentAttempt], ct);
        await reparentAct.Should().ThrowAsync<InvalidOperationException>();
        (await store.GetTimeJobByIdAsync(ordinaryId, ct))!.ParentId.Should().BeNull();
        (await manager.DeleteAsync(ordinaryId, ct)).IsSucceeded.Should().BeTrue();

        // 3. Caller-supplied WorkflowId refused
        var callerWorkflowId = new TimeJobEntity
        {
            Function = WorkflowInstanceTestModule.StepFunction,
            ScheduledAt = farFuture,
        };
        typeof(TimeJobEntity).GetProperty(nameof(TimeJobEntity.WorkflowId))!.SetValue(callerWorkflowId, Guid.NewGuid());
        var callerWfAct = () => manager.AddAsync(callerWorkflowId, ct);
        await callerWfAct.Should().ThrowAsync<InvalidOperationException>();

        // 4. Caller-supplied completion function refused
        var callerCompletion = new TimeJobEntity
        {
            Function = JobContract.WorkflowCompletionFunction,
            ScheduledAt = farFuture,
        };
        var callerCompAct = () => manager.AddAsync(callerCompletion, ct);
        await callerCompAct.Should().ThrowAsync<Exception>();

        // 5. Single-member delete refused
        (await manager.DeleteAsync(child.Id, ct)).IsSucceeded.Should().BeFalse();

        // 6. Deleting root while workflow is Running refused (both direct and guarded)
        (await manager.DeleteAsync(root.Id, ct)).IsSucceeded.Should().BeFalse();
        (await store.RemoveTimeJobIfUnchangedAsync(root.Id, root.ChangedAt, ct)).Should().BeFalse();

        // 7. Single-step workflow root requeue refused even once terminal; force delete refused
        var singleBuilder = JobWorkflow.Start(new WorkflowStepArgs("single-frozen", "only"), scheduledAt: farFuture);
        var singleId = await scheduler.EnqueueAsync(singleBuilder.Build(), ct);
        (await scheduler.CancelWorkflowAsync(singleId, ct)).Should().BeTrue();
        var singleFinished = await WaitForWorkflowTerminalAsync(scheduler, singleId, _WaitBudget, ct);
        singleFinished.Status.Should().Be(JobWorkflowStatus.Cancelled);

        (await scheduler.RequeueAsync(singleId, ct)).Should().Be(JobRequeueOutcome.ChainMember);
        (await store.RemoveCancelRequestedTimeJobAsync(singleId, ct)).Should().BeFalse();

        // 8. Deleting finished workflow root succeeds and removes members + instance
        (await manager.DeleteAsync(singleId, ct)).IsSucceeded.Should().BeTrue();
        (await scheduler.GetWorkflowAsync(singleId, ct)).Should().BeNull();
        (await store.GetTimeJobByIdAsync(singleId, ct)).Should().BeNull();

        // Clean up the future workflow by cancelling and letting it finish
        (await scheduler.CancelWorkflowAsync(workflowId, ct)).Should().BeTrue();
        await WaitForWorkflowTerminalAsync(scheduler, workflowId, _WaitBudget, ct);
        (await manager.DeleteAsync(workflowId, ct)).IsSucceeded.Should().BeTrue();
        (await scheduler.GetWorkflowAsync(workflowId, ct)).Should().BeNull();
    }

    public static async Task CancelBeforeFutureRootWithoutReleaseCompletesPromptlyAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = _Store(services);
        var farFuture = new DateTimeOffset(2099, 6, 1, 0, 0, 0, TimeSpan.Zero);

        var builder = JobWorkflow.Start(new WorkflowStepArgs("future-cancel", "root"), scheduledAt: farFuture);
        builder.Root.Then(new WorkflowStepArgs("future-cancel", "child"));
        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);

        // Call store CancelWorkflowAsync directly WITHOUT calling ReleaseWorkflowCompletionAsync (simulating a crash
        // right after the cancel transaction commits and before the post-commit release runs).
        var cancelResult = await store.CancelWorkflowAsync(
            workflowId,
            callerTenantId: null,
            rejectCrossTenant: false,
            ct
        );
        cancelResult.Accepted.Should().BeTrue();

        // Because CancelWorkflowAsync brought the future completion row forward inside its own transaction, the
        // running scheduler claims and completes it promptly rather than waiting until 2099.
        var finished = await WaitForWorkflowTerminalAsync(scheduler, workflowId, _WaitBudget, ct);
        finished.Status.Should().Be(JobWorkflowStatus.Cancelled);
        finished.CancelRequested.Should().BeTrue();
    }

    public static async Task CancelAfterAllMembersFinishedReturnsFalseAndPreservesRealOutcomeAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        // Requires a host with background services disabled so the completion row does not run before our cancel call.
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = _Store(services);
        var workflowId = await scheduler.EnqueueAsync(
            JobWorkflow.Start(new WorkflowStepArgs("late-cancel", "root")).Build(),
            ct
        );

        var acquired = await store.AcquireImmediateTimeJobsAsync([workflowId], ct);
        var root = acquired.Single(x => x.Id == workflowId);
        var done = new JobExecutionState
        {
            JobId = root.Id,
            FunctionName = root.Function,
            ClaimOwner = root.Lease.Holder!,
            ClaimGeneration = root.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);
        (await store.UpdateTimeJobAsync(done, ct)).Should().Be(1);

        // All members are now terminal; CancelWorkflowAsync locks 0 unfinished members and refuses, and reads must not advertise Cancel.
        (await scheduler.CancelWorkflowAsync(workflowId, ct)).Should().BeFalse();

        var beforeComplete = await scheduler.GetWorkflowAsync(workflowId, ct);
        beforeComplete!.Status.Should().Be(JobWorkflowStatus.Running);
        beforeComplete.CancelRequested.Should().BeFalse();
        beforeComplete.AvailableActions.Should().NotHaveFlag(JobWorkflowActions.Cancel);

        // Now release + claim + run completion row -> real outcome (Succeeded) stands.
        await store.ReleaseWorkflowCompletionAsync(workflowId, ct);
        var completionRow = await JobsScenarioClaims.ClaimDueAsync(
            store,
            x => x.WorkflowId == workflowId && JobContract.IsWorkflowCompletionFunction(x.Function),
            ct
        );
        var completed = await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(completionRow.Id, completionRow.Lease.Generation),
            workflowId,
            ct
        );
        completed.InstanceTransitioned.Should().BeTrue();
        completed.FinalStatus.Should().Be(JobWorkflowStatus.Succeeded);

        var finalRun = await scheduler.GetWorkflowAsync(workflowId, ct);
        finalRun!.Status.Should().Be(JobWorkflowStatus.Succeeded);
    }

    public static async Task CancelSettlementCoversEveryReleasePathForWorkflowMembersAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        // Background services disabled so we deterministically drive each release path under lease fences.
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = _Store(services);

        // 1. ReleaseAcquiredTimeJobsAsync (Queued -> Cancelled)
        var wf1 = await scheduler.EnqueueAsync(JobWorkflow.Start(new WorkflowStepArgs("rel-acq", "r")).Build(), ct);
        var queued1 = await JobsScenarioClaims.ClaimDueAsync(store, x => x.Id == wf1, ct);
        (await scheduler.CancelWorkflowAsync(wf1, ct)).Should().BeTrue();
        var cancelledReleased = await store.ReleaseAcquiredTimeJobsAsync(
            [JobsLeaseTables.TimeJob(queued1.Id, queued1.Lease.Generation)],
            queued1.Lease.Holder!,
            ct
        );
        cancelledReleased.Should().ContainSingle(x => x.Id == wf1 && x.WorkflowId == wf1);
        (await store.GetTimeJobByIdAsync(wf1, ct))!.Status.Should().Be(JobStatus.Cancelled);

        // 2. ReleaseInProgressTimeJobAsync (InProgress -> Cancelled)
        var wf2 = await scheduler.EnqueueAsync(JobWorkflow.Start(new WorkflowStepArgs("rel-ip", "r")).Build(), ct);
        var ip2 = (await store.AcquireImmediateTimeJobsAsync([wf2], ct)).Single();
        (await scheduler.CancelWorkflowAsync(wf2, ct)).Should().BeTrue();
        (await store.ReleaseInProgressTimeJobAsync(JobsLeaseTables.TimeJob(ip2.Id, ip2.Lease.Generation), ct))
            .Should()
            .Be(JobStatus.Cancelled);
        (await store.GetTimeJobByIdAsync(wf2, ct))!.Status.Should().Be(JobStatus.Cancelled);

        // 3. SettleInterruptedTimeJobAsync under Retry, MarkFailed, and Skip -> all settle Cancelled!
        foreach (var policy in new[] { NodeDeathPolicy.Retry, NodeDeathPolicy.MarkFailed, NodeDeathPolicy.Skip })
        {
            var wfPolicy = await scheduler.EnqueueAsync(
                JobWorkflow
                    .Start(new WorkflowStepArgs($"shutdown-{policy}", "r"), new JobOptions { OnNodeDeath = policy })
                    .Build(),
                ct
            );
            var ipPolicy = (await store.AcquireImmediateTimeJobsAsync([wfPolicy], ct)).Single();
            (await scheduler.CancelWorkflowAsync(wfPolicy, ct)).Should().BeTrue();
            (
                await store.SettleInterruptedTimeJobAsync(
                    JobsLeaseTables.TimeJob(ipPolicy.Id, ipPolicy.Lease.Generation),
                    "host shutdown",
                    retryAfter: TimeSpan.FromSeconds(5),
                    ct
                )
            )
                .Should()
                .Be(JobStatus.Cancelled);
            (await store.GetTimeJobByIdAsync(wfPolicy, ct))!.Status.Should().Be(JobStatus.Cancelled);
        }

        // 4. RescheduleTimeJobRetryAsync (deferred retry -> settles Cancelled!)
        var wfRetry = await scheduler.EnqueueAsync(
            JobWorkflow.Start(new WorkflowStepArgs("deferred-retry", "r"), new JobOptions { Retries = 3 }).Build(),
            ct
        );
        var ipRetry = (await store.AcquireImmediateTimeJobsAsync([wfRetry], ct)).Single();
        (await scheduler.CancelWorkflowAsync(wfRetry, ct)).Should().BeTrue();
        (
            await store.RescheduleTimeJobRetryAsync(
                JobsLeaseTables.TimeJob(ipRetry.Id, ipRetry.Lease.Generation),
                retryCount: 1,
                retryAfter: TimeSpan.FromSeconds(30),
                ct
            )
        )
            .Should()
            .Be(JobStatus.Cancelled);
        (await store.GetTimeJobByIdAsync(wfRetry, ct))!.Status.Should().Be(JobStatus.Cancelled);

        // 5. Exhaustion write with RequireNotCancelRequested = true is refused when CancelRequested = true
        var wfExhaust = await scheduler.EnqueueAsync(
            JobWorkflow.Start(new WorkflowStepArgs("exhaust", "r"), new JobOptions { Retries = 0 }).Build(),
            ct
        );
        var ipExhaust = (await store.AcquireImmediateTimeJobsAsync([wfExhaust], ct)).Single();
        (await scheduler.CancelWorkflowAsync(wfExhaust, ct)).Should().BeTrue();
        var exhaustionWrite = new JobExecutionState
        {
            JobId = ipExhaust.Id,
            FunctionName = ipExhaust.Function,
            ClaimOwner = ipExhaust.Lease.Holder!,
            ClaimGeneration = ipExhaust.Lease.Generation,
            Type = JobType.TimeJob,
            WorkflowId = wfExhaust,
            RequireNotCancelRequested = true,
        }.SetProperty(x => x.Status, JobStatus.Failed);
        (await store.UpdateTimeJobAsync(exhaustionWrite, ct))
            .Should()
            .Be(0, "exhaustion write must be refused once CancelRequested is set");
        (await store.GetTimeJobByIdAsync(wfExhaust, ct))!.Status.Should().Be(JobStatus.InProgress);

        // Executor then settles Cancelled under the same fence.
        var cancelSettle = new JobExecutionState
        {
            JobId = ipExhaust.Id,
            FunctionName = ipExhaust.Function,
            ClaimOwner = ipExhaust.Lease.Holder!,
            ClaimGeneration = ipExhaust.Lease.Generation,
            Type = JobType.TimeJob,
            WorkflowId = wfExhaust,
        }.SetProperty(x => x.Status, JobStatus.Cancelled);
        (await store.UpdateTimeJobAsync(cancelSettle, ct)).Should().Be(1);
        (await store.GetTimeJobByIdAsync(wfExhaust, ct))!.Status.Should().Be(JobStatus.Cancelled);
    }

    public static async Task TenantAccessRulesApplyToGetAndCancelWorkflowAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var currentTenant = services.GetRequiredService<ICurrentTenant>();
        var farFuture = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Enqueue one system workflow and one tenant-a workflow from system scope.
        var systemWfId = await scheduler.EnqueueAsync(
            JobWorkflow
                .Start(new WorkflowStepArgs("sys", "r"), farFuture, new JobOptions { IsSystemJob = true })
                .Build(),
            ct
        );
        var tenantAWfId = await scheduler.EnqueueAsync(
            JobWorkflow
                .Start(new WorkflowStepArgs("ta", "r"), farFuture, new JobOptions { TenantId = "tenant-a" })
                .Build(),
            ct
        );

        // Inside tenant-a: can see tenant-a, CANNOT see or cancel system workflow.
        using (currentTenant.Change("tenant-a"))
        {
            (await scheduler.GetWorkflowAsync(tenantAWfId, ct)).Should().NotBeNull();
            (await scheduler.GetWorkflowAsync(systemWfId, ct)).Should().BeNull();
            (await scheduler.CancelWorkflowAsync(systemWfId, ct)).Should().BeFalse();
        }

        // Inside tenant-b (with RejectCrossTenantEnqueue enabled on the test host): refused for both tenant-a and system.
        using (currentTenant.Change("tenant-b"))
        {
            (await scheduler.GetWorkflowAsync(tenantAWfId, ct)).Should().BeNull();
            (await scheduler.CancelWorkflowAsync(tenantAWfId, ct)).Should().BeFalse();
            (await scheduler.GetWorkflowAsync(systemWfId, ct)).Should().BeNull();
            (await scheduler.CancelWorkflowAsync(systemWfId, ct)).Should().BeFalse();
        }

        // System scope can access and cancel both.
        (await scheduler.GetWorkflowAsync(systemWfId, ct)).Should().NotBeNull();
        (await scheduler.GetWorkflowAsync(tenantAWfId, ct)).Should().NotBeNull();
        (await scheduler.CancelWorkflowAsync(systemWfId, ct)).Should().BeTrue();
        (await scheduler.CancelWorkflowAsync(tenantAWfId, ct)).Should().BeTrue();
    }

    public static async Task<JobWorkflowRun> WaitForWorkflowTerminalAsync(
        IJobScheduler scheduler,
        Guid workflowId,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        var result = await Eventually.UntilAsync(
            probeCt => scheduler.GetWorkflowAsync(workflowId, probeCt),
            wf => wf is not null && wf.Status != JobWorkflowStatus.Running,
            timeout: timeout,
            interval: TimeSpan.FromMilliseconds(50),
            cancellationToken: ct
        );

        return result ?? throw new InvalidOperationException($"Workflow {workflowId} was not found.");
    }

    private static IJobPersistenceProvider _Store(IServiceProvider services) =>
        services.GetRequiredService<IJobPersistenceProvider>();
}

public sealed record WorkflowStepArgs(string Correlation, string Tag);

public sealed record WorkflowFailingStepArgs(string Correlation, string Tag);

public sealed record WorkflowHeldStepArgs(string Correlation, string Tag);

public sealed record WorkflowStubbornStepArgs(string Correlation, string Tag);

public sealed record WorkflowJoinArgs(string Correlation, string Tag);

/// <summary>Deterministic workflow test module whose held steps synchronize via <see cref="TaskCompletionSource"/>.</summary>
public sealed class WorkflowInstanceTestModule : IJobsModule
{
    public const string StepFunction = "wf_test.step";
    public const string FailingFunction = "wf_test.fail";
    public const string HeldFunction = "wf_test.held";
    public const string StubbornFunction = "wf_test.stubborn";
    public const string JoinFunction = "wf_test.join";
    public const string UnrelatedFunction = "wf_test.unrelated";

    private static readonly ConcurrentDictionary<string, WorkflowRunProbe> _Runs = new(StringComparer.Ordinal);

    private WorkflowInstanceTestModule() { }

    public static WorkflowRunProbe Track(string correlation) =>
        _Runs.GetOrAdd(correlation, static _ => new WorkflowRunProbe());

    public static void Forget(string correlation) => _Runs.TryRemove(correlation, out _);

    static void IJobsModule.Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [StepFunction] = new JobFunctionRegistration
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<WorkflowStepArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        if (_Runs.TryGetValue(args.Correlation, out var probe))
                        {
                            probe.ExecutedTags.Add(args.Tag);
                        }

                        return Result.Success;
                    },
                    MaxConcurrency = 0,
                    JobType = typeof(StepJob),
                },
                [FailingFunction] = new JobFunctionRegistration
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider
                                .GetRequestAsync<WorkflowFailingStepArgs>(ctx, ct)
                                .ConfigureAwait(false)
                        )!;
                        if (_Runs.TryGetValue(args.Correlation, out var probe))
                        {
                            probe.ExecutedTags.Add(args.Tag);
                        }

                        throw new InvalidOperationException($"Workflow step '{args.Tag}' failed.");
                    },
                    MaxConcurrency = 0,
                    JobType = typeof(FailingStepJob),
                },
                [HeldFunction] = new JobFunctionRegistration
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider
                                .GetRequestAsync<WorkflowHeldStepArgs>(ctx, ct)
                                .ConfigureAwait(false)
                        )!;
                        if (_Runs.TryGetValue(args.Correlation, out var probe))
                        {
                            probe.ExecutedTags.Add(args.Tag);
                            probe.HeldStarted.TrySetResult();
                            await probe.ReleaseHeld.Task.WaitAsync(ct).ConfigureAwait(false);
                        }

                        return Result.Success;
                    },
                    MaxConcurrency = 0,
                    JobType = typeof(HeldStepJob),
                },
                [StubbornFunction] = new JobFunctionRegistration
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider
                                .GetRequestAsync<WorkflowStubbornStepArgs>(ctx, ct)
                                .ConfigureAwait(false)
                        )!;
                        if (_Runs.TryGetValue(args.Correlation, out var probe))
                        {
                            probe.ExecutedTags.Add(args.Tag);
                            probe.HeldStarted.TrySetResult();
                            // Intentionally ignores CancellationToken and completes normally once released.
                            await probe.ReleaseHeld.Task.ConfigureAwait(false);
                        }

                        return Result.Success;
                    },
                    MaxConcurrency = 0,
                    JobType = typeof(StubbornStepJob),
                },
                [JoinFunction] = new JobFunctionRegistration
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<WorkflowJoinArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        var branches = await ctx.GetJoinBranchesAsync(ct).ConfigureAwait(false);
                        if (_Runs.TryGetValue(args.Correlation, out var probe))
                        {
                            probe.ExecutedTags.Add(args.Tag);
                            probe.JoinBranches = branches;
                        }

                        return Result.Success;
                    },
                    MaxConcurrency = 0,
                    JobType = typeof(JoinJob),
                },
                [UnrelatedFunction] = new JobFunctionRegistration
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    Delegate = static (_, _, _) => Task.FromResult(Result.Success),
                    MaxConcurrency = 0,
                    JobType = typeof(UnrelatedJob),
                },
            }
        );

        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [StepFunction] = new(StepFunction, typeof(WorkflowStepArgs), string.Empty, JobPriority.Normal, 0),
                [FailingFunction] = new(
                    FailingFunction,
                    typeof(WorkflowFailingStepArgs),
                    string.Empty,
                    JobPriority.Normal,
                    0
                ),
                [HeldFunction] = new(HeldFunction, typeof(WorkflowHeldStepArgs), string.Empty, JobPriority.Normal, 0),
                [StubbornFunction] = new(
                    StubbornFunction,
                    typeof(WorkflowStubbornStepArgs),
                    string.Empty,
                    JobPriority.Normal,
                    0
                ),
                [JoinFunction] = new(JoinFunction, typeof(WorkflowJoinArgs), string.Empty, JobPriority.Normal, 0),
                [UnrelatedFunction] = new(UnrelatedFunction, null, string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    public sealed class StepJob : IJob<WorkflowStepArgs>
    {
        public ValueTask<Result> ExecuteAsync(
            JobContext<WorkflowStepArgs> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    public sealed class FailingStepJob : IJob<WorkflowFailingStepArgs>
    {
        public ValueTask<Result> ExecuteAsync(
            JobContext<WorkflowFailingStepArgs> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    public sealed class HeldStepJob : IJob<WorkflowHeldStepArgs>
    {
        public ValueTask<Result> ExecuteAsync(
            JobContext<WorkflowHeldStepArgs> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    public sealed class StubbornStepJob : IJob<WorkflowStubbornStepArgs>
    {
        public ValueTask<Result> ExecuteAsync(
            JobContext<WorkflowStubbornStepArgs> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    public sealed class JoinJob : IJob<WorkflowJoinArgs>
    {
        public ValueTask<Result> ExecuteAsync(
            JobContext<WorkflowJoinArgs> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    public sealed class UnrelatedJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}

public sealed class WorkflowRunProbe
{
    public ConcurrentBag<string> ExecutedTags { get; } = [];

    public TaskCompletionSource HeldStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource ReleaseHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<JobJoinBranch> JoinBranches { get; set; } = [];
}
