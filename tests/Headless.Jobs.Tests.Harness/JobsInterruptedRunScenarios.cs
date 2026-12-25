// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;

namespace Tests;

/// <summary>
/// What a store writes when a run ends outside its executor: the node died, the lease lapsed, or the host stopped.
/// Every store must leave the same row behind. Runs on memory, PostgreSQL, and SQL Server.
/// </summary>
public static class JobsInterruptedRunScenarios
{
    private const string _DeadOwner = "interrupted-dead@1";
    private const string _StopReason = "interrupted by host shutdown";

    // Before every clock the scenarios run on, and distinct from the other fixed instants.
    private static readonly DateTimeOffset _FirstEligibleAt = new(2020, 5, 4, 3, 2, 1, TimeSpan.Zero);

    /// <summary>
    /// A run with an attempt in flight ends by its node-death policy, and the row, its lease, and its attempt record
    /// say the same thing on every store.
    /// </summary>
    public static async Task InterruptedRunEndsByItsPolicyAsync(
        IChainReclaimScenarioBackend backend,
        ChainRootEndPath path,
        NodeDeathPolicy policy,
        CancellationToken cancellationToken
    )
    {
        // given: a claimed job whose handler was invoked
        var job = _NewJob("interrupted-run", policy);
        await backend.DeadNode.AddTimeJobsAsync([job], cancellationToken);
        var claimed = await _StartAsync(backend.DeadNode, job.Id, cancellationToken);
        var row = JobsLeaseTables.TimeJob(job.Id, claimed.Lease.Generation);
        (
            await backend.DeadNode.OpenTimeJobAttemptAsync(
                row,
                claimed.Lease.Holder!,
                FixedInstants.LongPastUtc,
                cancellationToken
            )
        )
            .Should()
            .BeTrue();

        // when: the run ends outside the executor
        await _EndAsync(backend, path, row, claimed.Lease.Holder!, cancellationToken);

        // then: the row ends as the policy says
        var reason = path switch
        {
            ChainRootEndPath.DeadNode => "Node is not alive!",
            ChainRootEndPath.StalledLease => "Lease lapsed while running!",
            _ => _StopReason,
        };
        var fingerprint = path switch
        {
            ChainRootEndPath.DeadNode => JobFailureFingerprints.NodeNotAlive,
            ChainRootEndPath.StalledLease => JobFailureFingerprints.LeaseLapsed,
            _ => JobFailureFingerprints.InterruptedByShutdown,
        };
        var stored = await _ReadAsync(backend, job.Id, cancellationToken);
        stored
            .Status.Should()
            .Be(
                policy switch
                {
                    NodeDeathPolicy.MarkFailed => JobStatus.Failed,
                    NodeDeathPolicy.Skip => JobStatus.Skipped,
                    _ => JobStatus.Idle,
                }
            );
        stored.ExceptionMessage.Should().Be(policy == NodeDeathPolicy.MarkFailed ? reason : null);
        stored.SkippedReason.Should().Be(policy == NodeDeathPolicy.Skip ? reason : null);
        stored.FailureFingerprint.Should().Be(policy == NodeDeathPolicy.MarkFailed ? fingerprint : null);
        stored.AttemptStartedAt.Should().BeNull("no attempt runs once the run ended");
        stored
            .RetryCount.Should()
            .Be(
                policy == NodeDeathPolicy.Retry && path != ChainRootEndPath.GracefulStop ? 1 : 0,
                "only an attempt lost to a crash and run again spends the budget"
            );

        // and its lease says who ended it
        stored
            .Lease.State.Should()
            .Be(
                path switch
                {
                    ChainRootEndPath.DeadNode => RowLeaseState.Revoked,
                    ChainRootEndPath.StalledLease => RowLeaseState.Abandoned,
                    _ => policy == NodeDeathPolicy.Retry ? RowLeaseState.Released : RowLeaseState.Settled,
                }
            );
        stored.Lease.TakeoverCount.Should().Be(path == ChainRootEndPath.StalledLease ? 1 : 0);

        // and the attempt closed with the run
        var attempt = (await backend.LiveNode.GetTimeJobAttemptsAsync(job.Id, cancellationToken))
            .Should()
            .ContainSingle()
            .Subject;
        attempt.EndedAt.Should().NotBeNull();
        attempt.ExceptionMessage.Should().Be(reason);
        attempt
            .Outcome.Should()
            .Be(
                policy switch
                {
                    NodeDeathPolicy.MarkFailed => JobAttemptOutcome.Failed,
                    NodeDeathPolicy.Skip => JobAttemptOutcome.Skipped,
                    _ when path == ChainRootEndPath.GracefulStop => JobAttemptOutcome.Released,
                    _ => JobAttemptOutcome.Lost,
                }
            );
    }

    /// <summary>
    /// A member that was claimed but never started has been waiting since its first stamp, so releasing it from a dead
    /// node keeps that stamp and the dispatch grace keeps running.
    /// </summary>
    public static async Task DeadNodeReleaseKeepsAQueuedMembersEligibleAtAsync(
        IChainReclaimScenarioBackend backend,
        CancellationToken cancellationToken
    )
    {
        var root = _NewEndedRoot("queued-member-root");
        var member = _NewMember("queued-member", root);
        member.Status = JobStatus.Queued;
        member.ExecutionTime = FixedInstants.LongPastUtc;
        member.EligibleAt = _FirstEligibleAt;
        member.Lease = _Lease(FixedInstants.FarFuture);
        await _AddWorkflowAsync(backend, root, cancellationToken);

        (await backend.LiveNode.ReleaseDeadNodeTimeJobResourcesAsync(_DeadOwner, cancellationToken))
            .Released.Should()
            .Be(1);

        var stored = await _ReadAsync(backend, member.Id, cancellationToken);
        stored.Status.Should().Be(JobStatus.Idle);
        stored.Lease.State.Should().Be(RowLeaseState.Revoked);
        stored.EligibleAt.Should().Be(_FirstEligibleAt, "the member has been runnable since its first stamp");
    }

    /// <summary>
    /// A dead node held an untimed child whose parent still runs elsewhere. The child cannot run yet, so its release
    /// stamps no eligibility, the dispatch-grace sweep leaves it alone, and the parent's end stamps it.
    /// </summary>
    public static async Task DeadNodeReleaseLeavesABlockedChildIneligibleAsync(
        IChainReclaimScenarioBackend backend,
        CancellationToken cancellationToken
    )
    {
        const string liveOwner = "interrupted-live@1";
        var root = _NewJob("blocked-child-root", NodeDeathPolicy.Retry);
        root.Status = JobStatus.InProgress;
        root.AttemptStartedAt = FixedInstants.LongPast;
        root.Lease = _Lease(FixedInstants.FarFuture) with { Holder = liveOwner };
        var child = _NewMember("blocked-child", root);
        child.Lease = _Lease(FixedInstants.FarFuture);
        await _AddWorkflowAsync(backend, root, cancellationToken);

        (await backend.LiveNode.ReleaseDeadNodeTimeJobResourcesAsync(_DeadOwner, cancellationToken))
            .Released.Should()
            .Be(1);

        var released = await _ReadAsync(backend, child.Id, cancellationToken);
        released.Status.Should().Be(JobStatus.Idle);
        released.ExecutionTime.Should().NotBeNull("no claim selects an untimed descendant again");
        released.EligibleAt.Should().BeNull("the parent still runs, so the child is not runnable");

        var sweep = await backend.LiveNode.SweepExpiredWorkflowDispatchGraceAsync(
            TimeSpan.Zero,
            maxBatchSize: 50,
            cancellationToken
        );
        sweep.FailedMemberIds.Should().NotContain(child.Id);

        // when: the parent ends
        (await _WriteStatusAsync(backend.LiveNode, root, JobStatus.Succeeded, cancellationToken)).Should().Be(1);
        await backend.LiveNode.ApplyParentTerminalRunConditionsAsync(root.Id, cancellationToken);

        // then: the child is runnable from now on
        var runnable = await _ReadAsync(backend, child.Id, cancellationToken);
        runnable.Status.Should().Be(JobStatus.Idle);
        runnable.EligibleAt.Should().NotBeNull();
    }

    /// <summary>A reclaimed member of a cancelled workflow ends cancelled with no attempt start, started or not.</summary>
    public static async Task CancelledMemberEndsWithoutAnAttemptStartAsync(
        IChainReclaimScenarioBackend backend,
        ChainRootEndPath path,
        CancellationToken cancellationToken
    )
    {
        var root = _NewEndedRoot("cancelled-member-root");
        var running = _NewMember("cancelled-running", root);
        running.Status = JobStatus.InProgress;
        var queued = _NewMember("cancelled-queued", root);
        queued.Status = JobStatus.Queued;
        foreach (var member in (TimeJobEntity[])[running, queued])
        {
            member.CancelRequested = true;
            member.ExecutionTime = FixedInstants.LongPastUtc;
            member.AttemptStartedAt = FixedInstants.LongPast;
            member.Lease = _Lease(FixedInstants.LongPast);
        }

        await _AddWorkflowAsync(backend, root, cancellationToken);

        (await _ReclaimAsync(backend, path, cancellationToken)).Cancelled.Should().Be(2);

        foreach (var id in (Guid[])[running.Id, queued.Id])
        {
            var stored = await _ReadAsync(backend, id, cancellationToken);
            stored.Status.Should().Be(JobStatus.Cancelled);
            stored.AttemptStartedAt.Should().BeNull("no attempt runs once the member ended");
        }
    }

    /// <summary>
    /// Each lapse a sweep takes over adds one to the row's takeover count, which is how an operator sees a run that
    /// keeps losing its node.
    /// </summary>
    public static async Task StalledReclaimCountsEachTakeoverAsync(
        IChainReclaimScenarioBackend backend,
        NodeDeathPolicy policy,
        CancellationToken cancellationToken
    )
    {
        var lapsed = _Lease(FixedInstants.LongPast) with { Generation = 2, TakeoverCount = 1 };
        var job = _NewJob("takeover-job", policy);
        job.Status = JobStatus.InProgress;
        job.Lease = lapsed;
        await backend.DeadNode.AddTimeJobsAsync([job], cancellationToken);

        var cronJob = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "takeover-cron",
            Expression = "0 0 0 1 1 *",
            OnNodeDeath = policy,
        };
        await backend.DeadNode.InsertCronJobsAsync([cronJob], cancellationToken);
        var occurrence = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJob.Id,
            Function = cronJob.Function,
            ExecutionTime = FixedInstants.LongPastUtc,
            Status = JobStatus.InProgress,
            OnNodeDeath = policy,
            Lease = lapsed,
        };
        await backend.DeadNode.InsertCronJobOccurrencesAsync([occurrence], cancellationToken);

        (await backend.LiveNode.ReclaimStalledTimeJobsAsync(cancellationToken)).Total.Should().Be(1);
        (await backend.LiveNode.ReclaimStalledCronJobOccurrencesAsync(cancellationToken)).Total.Should().Be(1);

        var expected = lapsed with { State = RowLeaseState.Abandoned, TakeoverCount = 2 };
        (await _ReadAsync(backend, job.Id, cancellationToken)).Lease.Should().Be(expected);
        (await _ReadOccurrenceAsync(backend, occurrence.Id, cancellationToken)).Lease.Should().Be(expected);
    }

    /// <summary>
    /// An undo attempt past its attempt timeout spends one retry and waits its delay, or fails when none is left.
    /// </summary>
    public static async Task TimedOutUndoSpendsItsRetryBudgetAsync(
        IChainReclaimScenarioBackend backend,
        ChainRootEndPath path,
        CancellationToken cancellationToken
    )
    {
        var root = _NewEndedRoot("undo-root");
        var retried = _NewUndo("undo-retried", root, retryCount: 0);
        var spent = _NewUndo("undo-spent", root, retryCount: 1);
        var oversized = _NewUndo("undo-oversized", root, retryCount: 0);
        oversized.RetryDelays = [TimeSpan.MaxValue];
        await _AddWorkflowAsync(backend, root, cancellationToken);

        var counts = await _ReclaimAsync(backend, path, cancellationToken);
        counts.Released.Should().Be(2);
        counts.MarkedFailed.Should().Be(1);

        const string reason = "Compensation attempt exceeded its configured attempt timeout.";
        var expectedLease = path == ChainRootEndPath.StalledLease ? RowLeaseState.Abandoned : RowLeaseState.Revoked;

        var storedRetried = await _ReadAsync(backend, retried.Id, cancellationToken);
        storedRetried.Status.Should().Be(JobStatus.Idle);
        storedRetried.RetryCount.Should().Be(1);
        storedRetried.AttemptStartedAt.Should().BeNull();
        storedRetried.ExceptionMessage.Should().Be(reason);
        storedRetried.FailureFingerprint.Should().Be(JobFailureFingerprints.CompensationAttemptTimedOut);
        storedRetried.Lease.State.Should().Be(expectedLease);
        storedRetried.EligibleAt.Should().NotBeNull();
        storedRetried
            .EligibleAt!.Value.UtcDateTime.Should()
            .Be(storedRetried.ExecutionTime!.Value, "the undo becomes runnable when its delay ends");
        (storedRetried.ExecutionTime!.Value - storedRetried.UpdatedAt.UtcDateTime)
            .Should()
            .BeCloseTo(TimeSpan.FromSeconds(600), TimeSpan.FromSeconds(30));

        var storedSpent = await _ReadAsync(backend, spent.Id, cancellationToken);
        storedSpent.Status.Should().Be(JobStatus.Failed);
        storedSpent.RetryCount.Should().Be(1);
        storedSpent.AttemptStartedAt.Should().BeNull();
        storedSpent.ExceptionMessage.Should().Be(reason);
        storedSpent.FailureFingerprint.Should().Be(JobFailureFingerprints.CompensationAttemptTimedOut);
        storedSpent.Lease.State.Should().Be(expectedLease);

        var storedOversized = await _ReadAsync(backend, oversized.Id, cancellationToken);
        storedOversized.Status.Should().Be(JobStatus.Idle);
        (storedOversized.ExecutionTime!.Value - storedOversized.UpdatedAt.UtcDateTime)
            .Should()
            .BeCloseTo(TimeSpan.FromHours(24), TimeSpan.FromSeconds(30), "a stored delay counts as at most 24 hours");
    }

    /// <summary>
    /// A stranded untimed child and a past-due join were runnable since their first stamp, so making them due again
    /// keeps it.
    /// </summary>
    public static async Task ReleasedMembersKeepTheirFirstEligibleAtAsync(
        IChainReclaimScenarioBackend backend,
        CancellationToken cancellationToken
    )
    {
        var strandedRoot = _NewEndedRoot("stranded-root");
        var stranded = _NewMember("stranded-child", strandedRoot);
        stranded.EligibleAt = _FirstEligibleAt;
        stranded.Lease = _Lease(FixedInstants.LongPast);
        await _AddWorkflowAsync(backend, strandedRoot, cancellationToken);

        var fanOut = _NewEndedRoot("join-root");
        var join = _NewMember("join", fanOut);
        join.JoinPolicy = JoinPolicy.AllSucceeded;
        join.ExecutionTime = FixedInstants.LongPastUtc;
        join.EligibleAt = _FirstEligibleAt;
        var branch = _NewMember("branch", fanOut);
        branch.JoinId = join.Id;
        branch.Status = JobStatus.Succeeded;
        branch.ExecutedAt = FixedInstants.LongPast;
        await _AddWorkflowAsync(backend, fanOut, cancellationToken);

        await backend.LiveNode.ReclaimStalledTimeJobsAsync(cancellationToken);
        await backend.LiveNode.ReleaseCompletedJoinAsync(fanOut.Id, cancellationToken);

        var storedChild = await _ReadAsync(backend, stranded.Id, cancellationToken);
        storedChild.ExecutionTime.Should().NotBeNull("the reclaim makes the stranded child due");
        storedChild.EligibleAt.Should().Be(_FirstEligibleAt);

        var storedJoin = await _ReadAsync(backend, join.Id, cancellationToken);
        storedJoin.ExecutionTime.Should().BeAfter(FixedInstants.LongPastUtc, "the completed group makes the join due");
        storedJoin.EligibleAt.Should().Be(_FirstEligibleAt);
    }

    /// <summary>
    /// A run that hands its row back holds no attempt any more, and a release whose answer was lost can be sent again:
    /// the same generation is told it succeeded, an earlier one is refused, and neither changes the row.
    /// </summary>
    public static async Task ReplayedReleaseChangesNothingAsync(
        IChainReclaimScenarioBackend backend,
        CancellationToken cancellationToken
    )
    {
        var store = backend.DeadNode;
        var job = _NewJob("replayed-release", NodeDeathPolicy.Retry);
        // The next claim takes generation 2, so generation 1 stands for an earlier attempt.
        job.Lease = _Lease(FixedInstants.LongPast) with { State = RowLeaseState.Released };
        await store.AddTimeJobsAsync([job], cancellationToken);
        var claimed = await _StartAsync(store, job.Id, cancellationToken);
        (await _ReadAsync(backend, job.Id, cancellationToken)).AttemptStartedAt.Should().NotBeNull();

        (await _WriteStatusAsync(store, claimed, JobStatus.Idle, cancellationToken)).Should().Be(1);

        var released = await _ReadAsync(backend, job.Id, cancellationToken);
        released.Status.Should().Be(JobStatus.Idle);
        released.Lease.State.Should().Be(RowLeaseState.Released);
        released.AttemptStartedAt.Should().BeNull("no attempt runs on a row handed back");

        (await _WriteStatusAsync(store, claimed, JobStatus.Idle, cancellationToken))
            .Should()
            .Be(1, "the generation did release the row");
        (await _WriteLockReleaseAsync(store, claimed, cancellationToken)).Should().Be(1);
        claimed.Lease = claimed.Lease with { Generation = 1 };
        (await _WriteStatusAsync(store, claimed, JobStatus.Idle, cancellationToken))
            .Should()
            .Be(0, "an earlier generation did not release this claim");

        var replayed = await _ReadAsync(backend, job.Id, cancellationToken);
        replayed.ChangedAt.Should().Be(released.ChangedAt, "a replay writes nothing");
        replayed.Lease.Should().Be(released.Lease);
    }

    /// <summary>The cron counterpart of <see cref="ReplayedReleaseChangesNothingAsync"/>.</summary>
    public static async Task ReplayedOccurrenceReleaseChangesNothingAsync(
        IChainReclaimScenarioBackend backend,
        CancellationToken cancellationToken
    )
    {
        var store = backend.DeadNode;
        var cronJob = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "replayed-cron-release",
            Expression = "0 0 0 1 1 *",
        };
        await store.InsertCronJobsAsync([cronJob], cancellationToken);
        var occurrence = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJob.Id,
            Function = cronJob.Function,
            ExecutionTime = FixedInstants.LongPastUtc,
            Status = JobStatus.InProgress,
            Lease = _Lease(FixedInstants.FarFuture) with { Generation = 2 },
        };
        await store.InsertCronJobOccurrencesAsync([occurrence], cancellationToken);

        (await releaseAsync(generation: 2)).Should().Be(1);
        var released = await _ReadOccurrenceAsync(backend, occurrence.Id, cancellationToken);
        released.Status.Should().Be(JobStatus.Idle);
        released.Lease.State.Should().Be(RowLeaseState.Released);

        (await releaseAsync(generation: 2)).Should().Be(1, "the generation did release the row");
        (await releaseAsync(generation: 1)).Should().Be(0, "an earlier generation did not release this claim");

        var replayed = await _ReadOccurrenceAsync(backend, occurrence.Id, cancellationToken);
        replayed.ChangedAt.Should().Be(released.ChangedAt, "a replay writes nothing");
        replayed.Lease.Should().Be(released.Lease);

        Task<int> releaseAsync(long generation) =>
            store.UpdateCronJobOccurrenceAsync(
                new JobExecutionState
                {
                    FunctionName = cronJob.Function,
                    JobId = occurrence.Id,
                    Type = JobType.CronJobOccurrence,
                    ClaimOwner = _DeadOwner,
                    ClaimGeneration = generation,
                }.SetProperty(x => x.Status, JobStatus.Idle),
                cancellationToken
            );
    }

    /// <summary>
    /// A batched write that ends its claims can be sent again too: the generation that ended the row is acknowledged, an
    /// earlier one is refused, and neither changes the row.
    /// </summary>
    public static async Task ReplayedBatchedEndChangesNothingAsync(
        IChainReclaimScenarioBackend backend,
        JobStatus status,
        CancellationToken cancellationToken
    )
    {
        var store = backend.DeadNode;
        var lease = _Lease(FixedInstants.FarFuture) with { Generation = 2 };
        var job = _NewJob("replayed-batch", NodeDeathPolicy.Retry);
        job.Status = JobStatus.InProgress;
        job.Lease = lease;
        await store.AddTimeJobsAsync([job], cancellationToken);
        var cronJob = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "replayed-cron-batch",
            Expression = "0 0 0 1 1 *",
        };
        await store.InsertCronJobsAsync([cronJob], cancellationToken);
        var occurrence = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJob.Id,
            Function = cronJob.Function,
            ExecutionTime = FixedInstants.LongPastUtc,
            Status = JobStatus.InProgress,
            Lease = lease,
        };
        await store.InsertCronJobOccurrencesAsync([occurrence], cancellationToken);

        (await endJobAsync(generation: 2)).Should().Equal(job.Id);
        (await endOccurrenceAsync(generation: 2)).Should().Equal(occurrence.Id);
        var endedJob = await _ReadAsync(backend, job.Id, cancellationToken);
        var endedOccurrence = await _ReadOccurrenceAsync(backend, occurrence.Id, cancellationToken);
        endedJob.Status.Should().Be(status);
        endedOccurrence.Status.Should().Be(status);

        (await endJobAsync(generation: 2)).Should().Equal([job.Id], "the generation did end the claim");
        (await endOccurrenceAsync(generation: 2)).Should().Equal([occurrence.Id], "the generation did end the claim");
        (await endJobAsync(generation: 1)).Should().BeEmpty("an earlier generation did not end this claim");
        (await endOccurrenceAsync(generation: 1)).Should().BeEmpty("an earlier generation did not end this claim");

        var replayedJob = await _ReadAsync(backend, job.Id, cancellationToken);
        replayedJob.ChangedAt.Should().Be(endedJob.ChangedAt, "a replay writes nothing");
        replayedJob.Lease.Should().Be(endedJob.Lease);
        var replayedOccurrence = await _ReadOccurrenceAsync(backend, occurrence.Id, cancellationToken);
        replayedOccurrence.ChangedAt.Should().Be(endedOccurrence.ChangedAt, "a replay writes nothing");
        replayedOccurrence.Lease.Should().Be(endedOccurrence.Lease);

        Task<Guid[]> endJobAsync(long generation) =>
            store.UpdateTimeJobsWithUnifiedContextAsync(
                [JobsLeaseTables.TimeJob(job.Id, generation)],
                state(job.Function, JobType.TimeJob),
                cancellationToken
            );

        Task<Guid[]> endOccurrenceAsync(long generation) =>
            store.UpdateCronJobOccurrencesWithUnifiedContextAsync(
                [JobsLeaseTables.CronOccurrence(occurrence.Id, generation)],
                state(cronJob.Function, JobType.CronJobOccurrence),
                cancellationToken
            );

        JobExecutionState state(string function, JobType type) =>
            new JobExecutionState
            {
                FunctionName = function,
                Type = type,
                ClaimOwner = _DeadOwner,
            }.SetProperty(x => x.Status, status);
    }

    /// <summary>
    /// A lapsed child that had to start while its parent ran is skipped once the parent ended, and the lapse still
    /// counts as a takeover.
    /// </summary>
    public static async Task SkippedStrandedChildCountsItsTakeoverAsync(
        IChainReclaimScenarioBackend backend,
        CancellationToken cancellationToken
    )
    {
        var root = _NewEndedRoot("skipped-stranded-root");
        var child = _NewMember("skipped-stranded-child", root);
        child.RunCondition = RunCondition.InProgress;
        child.Lease = _Lease(FixedInstants.LongPast) with { Generation = 2, TakeoverCount = 1 };
        await _AddWorkflowAsync(backend, root, cancellationToken);

        await backend.LiveNode.ReclaimStalledTimeJobsAsync(cancellationToken);

        var stored = await _ReadAsync(backend, child.Id, cancellationToken);
        stored.Status.Should().Be(JobStatus.Skipped);
        stored.Lease.Should().Be(child.Lease with { State = RowLeaseState.Abandoned, TakeoverCount = 2 });
    }

    /// <summary>
    /// The node that ended a group's last branch died before it released the join. The pass every host repeats over ended
    /// parents makes the join due, and one claim takes it.
    /// </summary>
    public static async Task JoinWhoseReleaseWasLostRunsOnceAsync(
        IChainReclaimScenarioBackend backend,
        CancellationToken cancellationToken
    )
    {
        var (join, branches) = await _AddRunningGroupAsync(backend, cancellationToken);
        foreach (var branch in branches)
        {
            // The end commits on its own; the release that follows it is what the crash loses.
            (await _WriteStatusAsync(backend.DeadNode, branch, JobStatus.Succeeded, cancellationToken)).Should().Be(1);
        }

        (await _ReadAsync(backend, join.Id, cancellationToken)).EligibleAt.Should().BeNull("no release ran");

        await backend.LiveNode.ApplyParentTerminalRunConditionsAsync(parentId: null, cancellationToken);

        var released = await _ReadAsync(backend, join.Id, cancellationToken);
        released.Status.Should().Be(JobStatus.Idle);
        released.EligibleAt.Should().NotBeNull();
        released.ExecutionTime.Should().BeAfter(FixedInstants.LongPastUtc, "the pass makes the past-due join due now");
        await JobsScenarioClaims.ClaimDueAsync(backend.LiveNode, x => x.Id == join.Id, cancellationToken);

        // The pass repeats on every host, so it must not hand out a join that is already claimed.
        await backend.LiveNode.ApplyParentTerminalRunConditionsAsync(parentId: null, cancellationToken);
        (await _ClaimAllDueAsync(backend.LiveNode, cancellationToken)).Should().NotContain(join.Id);
    }

    /// <summary>The same pass leaves a join alone while one of its branches still runs.</summary>
    public static async Task JoinWithARunningBranchStaysBlockedAsync(
        IChainReclaimScenarioBackend backend,
        CancellationToken cancellationToken
    )
    {
        var (join, branches) = await _AddRunningGroupAsync(backend, cancellationToken);
        (await _WriteStatusAsync(backend.DeadNode, branches[0], JobStatus.Succeeded, cancellationToken)).Should().Be(1);

        await backend.LiveNode.ApplyParentTerminalRunConditionsAsync(parentId: null, cancellationToken);

        var stored = await _ReadAsync(backend, join.Id, cancellationToken);
        stored.Status.Should().Be(JobStatus.Idle);
        stored.EligibleAt.Should().BeNull();
        stored.ExecutionTime.Should().Be(FixedInstants.LongPastUtc);
        (await _ClaimAllDueAsync(backend.LiveNode, cancellationToken)).Should().NotContain(join.Id);
    }

    // A fan-out whose two branches run on the dead node, and a join long past its due time.
    private static async Task<(TimeJobEntity Join, TimeJobEntity[] Branches)> _AddRunningGroupAsync(
        IChainReclaimScenarioBackend backend,
        CancellationToken cancellationToken
    )
    {
        var root = _NewEndedRoot("lost-release-root");
        var join = _NewMember("lost-release-join", root);
        join.JoinPolicy = JoinPolicy.AllSucceeded;
        join.ExecutionTime = FixedInstants.LongPastUtc;
        TimeJobEntity[] branches = [newBranch("lost-release-branch-a"), newBranch("lost-release-branch-b")];
        await _AddWorkflowAsync(backend, root, cancellationToken);
        return (join, branches);

        TimeJobEntity newBranch(string function)
        {
            var branch = _NewMember(function, root);
            branch.JoinId = join.Id;
            branch.Status = JobStatus.InProgress;
            branch.AttemptStartedAt = FixedInstants.LongPast;
            branch.Lease = _Lease(FixedInstants.FarFuture);
            return branch;
        }
    }

    // Claims on both paths a host has: what the scheduler's peek offers, and what the overdue sweep takes.
    private static async Task<Guid[]> _ClaimAllDueAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken cancellationToken
    )
    {
        var due = (await store.GetEarliestTimeJobsAsync(cancellationToken)).Jobs;
        var peeked = await store.QueueTimeJobsAsync(due, cancellationToken).ToArrayAsync(cancellationToken);
        var overdue = await store.QueueTimedOutTimeJobsAsync(cancellationToken).ToArrayAsync(cancellationToken);
        return [.. peeked.Concat(overdue).Select(x => x.Id)];
    }

    // Claims and starts a job as the scheduler does: the claim queues the row and the start stamps the attempt.
    private static async Task<TimeJobEntity> _StartAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var row = (await store.GetTimeJobByIdAsync(id, cancellationToken))!;
        var claimed = (await store.QueueTimeJobsAsync([row], cancellationToken).ToArrayAsync(cancellationToken))
            .Should()
            .ContainSingle()
            .Subject;
        (await _WriteStatusAsync(store, claimed, JobStatus.InProgress, cancellationToken)).Should().Be(1);
        return claimed;
    }

    private static async Task _EndAsync(
        IChainReclaimScenarioBackend backend,
        ChainRootEndPath path,
        FencedRow<Guid> row,
        string owner,
        CancellationToken cancellationToken
    )
    {
        switch (path)
        {
            case ChainRootEndPath.DeadNode:
                // A running row is reclaimed once its lease lapses, not the moment its node is declared dead.
                await backend.LapseLeasesAsync([row.Key], cancellationToken);
                await backend.LiveNode.ReleaseDeadNodeTimeJobResourcesAsync(owner, cancellationToken);
                break;
            case ChainRootEndPath.StalledLease:
                await backend.LapseLeasesAsync([row.Key], cancellationToken);
                await backend.LiveNode.ReclaimStalledTimeJobsAsync(cancellationToken);
                break;
            case ChainRootEndPath.GracefulStop:
                (await backend.DeadNode.SettleInterruptedTimeJobAsync(row, _StopReason, null, cancellationToken))
                    .Should()
                    .NotBeNull("the stopping node still holds the run");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(path), path, null);
        }
    }

    private static Task<JobReclaimCounts> _ReclaimAsync(
        IChainReclaimScenarioBackend backend,
        ChainRootEndPath path,
        CancellationToken cancellationToken
    ) =>
        path == ChainRootEndPath.StalledLease
            ? backend.LiveNode.ReclaimStalledTimeJobsAsync(cancellationToken)
            : backend.LiveNode.ReleaseDeadNodeTimeJobResourcesAsync(_DeadOwner, cancellationToken);

    private static Task<int> _WriteStatusAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        TimeJobEntity claimed,
        JobStatus status,
        CancellationToken cancellationToken
    ) => store.UpdateTimeJobAsync(_State(claimed).SetProperty(x => x.Status, status), cancellationToken);

    private static Task<int> _WriteLockReleaseAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        TimeJobEntity claimed,
        CancellationToken cancellationToken
    ) => store.UpdateTimeJobAsync(_State(claimed).SetProperty(x => x.ReleaseLock, true), cancellationToken);

    private static JobExecutionState _State(TimeJobEntity claimed) =>
        new()
        {
            FunctionName = claimed.Function,
            JobId = claimed.Id,
            WorkflowId = claimed.WorkflowId,
            Type = JobType.TimeJob,
            ClaimOwner = claimed.Lease.Holder,
            ClaimGeneration = claimed.Lease.Generation,
        };

    private static async Task<TimeJobEntity> _ReadAsync(
        IChainReclaimScenarioBackend backend,
        Guid id,
        CancellationToken cancellationToken
    ) =>
        await backend.LiveNode.GetTimeJobByIdAsync(id, cancellationToken)
        ?? throw new InvalidOperationException($"Job {id} is missing.");

    private static async Task<CronJobOccurrenceEntity<CronJobEntity>> _ReadOccurrenceAsync(
        IChainReclaimScenarioBackend backend,
        Guid id,
        CancellationToken cancellationToken
    ) =>
        (await backend.LiveNode.GetAllCronJobOccurrencesAsync(x => x.Id == id, cancellationToken))
            .Should()
            .ContainSingle()
            .Subject;

    // Seeds the rows as an earlier node left them; the store keeps every status, stamp, and lease a member carries.
    private static async Task _AddWorkflowAsync(
        IChainReclaimScenarioBackend backend,
        TimeJobEntity root,
        CancellationToken cancellationToken
    )
    {
        root.WorkflowId = root.Id;
        foreach (var child in root.Children)
        {
            child.WorkflowId = root.Id;
        }

        var instance = new JobWorkflowInstanceEntity
        {
            Id = root.Id,
            Name = root.Function,
            RootFunction = root.Function,
            Status = JobWorkflowStatus.Running,
        };
        var completion = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            WorkflowId = root.Id,
            Function = JobContract.WorkflowCompletionFunction,
            Status = JobStatus.Idle,
        };

        await backend.DeadNode.AddWorkflowAsync(
            instance,
            root,
            completion,
            [],
            deadlineDuration: null,
            seeder: null,
            cancellationToken
        );
    }

    private static TimeJobEntity _NewUndo(string function, TimeJobEntity root, int retryCount)
    {
        var undo = _NewMember(function, root);
        undo.CompensationForStepId = root.Id;
        undo.CompensationRound = 1;
        undo.CompensationOrdinal = root.Children.Count;
        undo.CompensationAttemptTimeoutTicks = TimeSpan.FromMinutes(1).Ticks;
        undo.Status = JobStatus.InProgress;
        undo.ExecutionTime = FixedInstants.LongPastUtc;
        undo.AttemptStartedAt = FixedInstants.LongPast;
        undo.RetryCount = retryCount;
        undo.RetryDelays = [TimeSpan.FromSeconds(600)];
        undo.Lease = _Lease(FixedInstants.LongPast);
        return undo;
    }

    private static TimeJobEntity _NewMember(string function, TimeJobEntity root)
    {
        var member = _NewJob(function, NodeDeathPolicy.Retry);
        member.ParentId = root.Id;
        member.RunCondition = RunCondition.OnSuccess;
        root.Children.Add(member);
        return member;
    }

    private static TimeJobEntity _NewEndedRoot(string function)
    {
        var root = _NewJob(function, NodeDeathPolicy.Retry);
        root.Status = JobStatus.Succeeded;
        root.ExecutedAt = FixedInstants.LongPast;
        return root;
    }

    private static TimeJobEntity _NewJob(string function, NodeDeathPolicy policy) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = function,
            Retries = 1,
            RetryDelays = [TimeSpan.Zero],
            OnNodeDeath = policy,
        };

    private static RowLeaseSnapshot _Lease(DateTimeOffset expiresAt) =>
        new(1, RowLeaseState.Active, expiresAt, _DeadOwner, 0);
}
