// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;

namespace Tests;

/// <summary>
/// One store as two nodes see it. <see cref="DeadNode" /> claims the chain and then stops; <see cref="LiveNode" />
/// reclaims and runs what is left. A single-process store passes itself as both.
/// </summary>
public interface IChainReclaimScenarioBackend
{
    /// <summary>The node that claims the chain root and dies mid-chain.</summary>
    IJobPersistenceProvider<TimeJobEntity, CronJobEntity> DeadNode { get; }

    /// <summary>The node that survives, reclaims, and claims the stranded descendant.</summary>
    IJobPersistenceProvider<TimeJobEntity, CronJobEntity> LiveNode { get; }

    /// <summary>Makes each row's lease lapse on the store's own clock, as a node that stopped renewing leaves it.</summary>
    Task LapseLeasesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}

/// <summary>
/// A chain runs on the node that claimed its root, so its untimed descendants hold no claim of their own. When that
/// node dies after the root completed, the reclaim must leave each such descendant runnable on another node, still
/// behind its parent, or settle it. Runs on memory, PostgreSQL, and SQL Server.
/// </summary>
public static class JobsChainReclaimScenarios
{
    private const int _PeekAttempts = 3;

    /// <summary>
    /// The node dies while the root's on-success child runs. The dead-node reclaim leaves the child to another node,
    /// keeps its own child behind it until it succeeds, and skips the root's on-failure child.
    /// </summary>
    public static async Task DeadNodeChildRunsOnAnotherNodeAsync(
        IChainReclaimScenarioBackend backend,
        CancellationToken cancellationToken
    )
    {
        // given: root -> Then(child) -> Then(grandchild), and root -> Catch(refund); the root succeeded and the
        // child is running when the node dies
        var chain = await _StartChildAfterRootSucceedsAsync(backend, cancellationToken);
        await backend.LapseLeasesAsync([chain.Child, chain.Grandchild, chain.Refund], cancellationToken);

        // when: the cluster declares the node dead and reclaims what it held, then reconciles the chain
        var reclaimed = await backend.LiveNode.ReleaseDeadNodeTimeJobResourcesAsync(chain.Owner, cancellationToken);
        await backend.LiveNode.ApplyParentTerminalRunConditionsAsync(parentId: null, cancellationToken);

        // then: the running child and the two waiting descendants go back, the child with a due time of its own
        reclaimed.Released.Should().Be(3);
        var child = await _ReadAsync(backend, chain.Child, cancellationToken);
        child.Status.Should().Be(JobStatus.Idle);
        child.ExecutionTime.Should().NotBeNull("a reclaimed descendant needs a due time for a claim to select it");

        // and the root's on-failure child is skipped, because the root succeeded
        var refund = await _ReadAsync(backend, chain.Refund, cancellationToken);
        refund.Status.Should().Be(JobStatus.Skipped);

        // and the grandchild cannot run before its parent does
        (await backend.LiveNode.AcquireImmediateTimeJobsAsync([chain.Grandchild], cancellationToken))
            .Should()
            .BeEmpty("a descendant never runs before its parent succeeds");

        // and another node claims the child through the scheduler's timed claim, and runs it
        var claimedChild = await _ClaimThroughPeekAsync(backend.LiveNode, chain.Root, chain.Child, cancellationToken);
        claimedChild.Children.Should().BeEmpty("the grandchild is no longer run in-tree under the child's claim");
        await _SettleAsync(backend.LiveNode, claimedChild, JobStatus.Succeeded, cancellationToken);

        // and the grandchild follows once the child succeeded
        var claimedGrandchild = await _ClaimThroughPeekAsync(
            backend.LiveNode,
            chain.Child,
            chain.Grandchild,
            cancellationToken
        );
        await _SettleAsync(backend.LiveNode, claimedGrandchild, JobStatus.Succeeded, cancellationToken);
        (await _ReadAsync(backend, chain.Grandchild, cancellationToken)).Status.Should().Be(JobStatus.Succeeded);
    }

    /// <summary>
    /// The node stops renewing while the root's on-success child runs and is never declared dead. The stalled-lease
    /// reclaim leaves the child to another node.
    /// </summary>
    public static async Task StalledChildRunsOnAnotherNodeAsync(
        IChainReclaimScenarioBackend backend,
        CancellationToken cancellationToken
    )
    {
        // given: the root succeeded and its on-success child is running when its lease lapses
        var chain = await _StartChildAfterRootSucceedsAsync(backend, cancellationToken);
        await backend.LapseLeasesAsync([chain.Child], cancellationToken);

        // when: the stalled-lease sweep reclaims it
        var reclaimed = await backend.LiveNode.ReclaimStalledTimeJobsAsync(cancellationToken);
        await backend.LiveNode.ApplyParentTerminalRunConditionsAsync(parentId: null, cancellationToken);

        // then: the child goes back with a due time and another node runs it
        reclaimed.Released.Should().Be(1);
        var child = await _ReadAsync(backend, chain.Child, cancellationToken);
        child.Status.Should().Be(JobStatus.Idle);
        child.ExecutionTime.Should().NotBeNull("a reclaimed descendant needs a due time for a claim to select it");

        var claimedChild = await _ClaimThroughPeekAsync(backend.LiveNode, chain.Root, chain.Child, cancellationToken);
        await _SettleAsync(backend.LiveNode, claimedChild, JobStatus.Succeeded, cancellationToken);
        (await _ReadAsync(backend, chain.Child, cancellationToken)).Status.Should().Be(JobStatus.Succeeded);
    }

    /// <summary>
    /// The root itself is running when it ends outside the executor: a dead-node or stalled-lease reclaim, or a
    /// graceful stop, applies its <see cref="NodeDeathPolicy.MarkFailed" /> or <see cref="NodeDeathPolicy.Skip" />
    /// policy. Its untimed children had no claim of their own, so the store must hand each one to the run-condition
    /// reconcile or skip it, never leave it idle with no due time.
    /// </summary>
    public static async Task RootEndedOutsideExecutorSettlesUntimedChildrenAsync(
        IChainReclaimScenarioBackend backend,
        ChainRootEndPath path,
        NodeDeathPolicy policy,
        CancellationToken cancellationToken
    )
    {
        // given: root -> Then(child), root -> Catch(refund), and a sidecar that runs only while the root runs; the
        // root is running under its claim
        var child = _NewJob("chain-ended-child", RunCondition.OnSuccess);
        var refund = _NewJob("chain-ended-refund", RunCondition.OnFailure);
        var sidecar = _NewJob("chain-ended-sidecar", RunCondition.InProgress);
        var root = _NewJob("chain-ended-root", runCondition: null, child, refund, sidecar);
        root.OnNodeDeath = policy;
        await backend.DeadNode.AddTimeJobsAsync([root], cancellationToken);

        var acquired = await backend.DeadNode.AcquireImmediateTimeJobsAsync([root.Id], cancellationToken);
        var claimedRoot = acquired.Should().ContainSingle(x => x.Id == root.Id).Subject;
        var owner = claimedRoot.Lease.Holder!;
        (await _ReadAsync(backend, root.Id, cancellationToken))
            .Status.Should()
            .Be(JobStatus.InProgress, "the immediate acquire starts the root it claims");

        // when: the root ends on the given path
        switch (path)
        {
            case ChainRootEndPath.DeadNode:
                await backend.LapseLeasesAsync([root.Id, child.Id, refund.Id, sidecar.Id], cancellationToken);
                await backend.LiveNode.ReleaseDeadNodeTimeJobResourcesAsync(owner, cancellationToken);
                break;
            case ChainRootEndPath.StalledLease:
                await backend.LapseLeasesAsync([root.Id, child.Id, refund.Id, sidecar.Id], cancellationToken);
                await backend.LiveNode.ReclaimStalledTimeJobsAsync(cancellationToken);
                break;
            case ChainRootEndPath.GracefulStop:
                (
                    await backend.DeadNode.SettleInterruptedTimeJobAsync(
                        JobsLeaseTables.TimeJob(root.Id, claimedRoot.Lease.Generation),
                        "interrupted by host shutdown",
                        retryAfter: null,
                        cancellationToken
                    )
                )
                    .Should()
                    .Be(
                        policy == NodeDeathPolicy.MarkFailed ? JobStatus.Failed : JobStatus.Skipped,
                        "the stopping node still holds the root"
                    );
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(path), path, null);
        }

        // and the survivor runs its reconcile and its stranded-child safety net, as after every reclaim
        await backend.LiveNode.ApplyParentTerminalRunConditionsAsync(parentId: null, cancellationToken);
        await backend.LiveNode.SkipStrandedTimedChildrenAsync(cancellationToken);

        // then: the root ended as its policy says
        var expectedRoot = policy == NodeDeathPolicy.MarkFailed ? JobStatus.Failed : JobStatus.Skipped;
        (await _ReadAsync(backend, root.Id, cancellationToken)).Status.Should().Be(expectedRoot);

        // and the children the root's end rejects are skipped
        (await _ReadAsync(backend, child.Id, cancellationToken)).Status.Should().Be(JobStatus.Skipped);
        (await _ReadAsync(backend, sidecar.Id, cancellationToken))
            .Status.Should()
            .Be(JobStatus.Skipped, "a child that runs only beside its parent cannot run after the parent ended");

        if (policy == NodeDeathPolicy.Skip)
        {
            (await _ReadAsync(backend, refund.Id, cancellationToken)).Status.Should().Be(JobStatus.Skipped);

            return;
        }

        // and a failed root's on-failure child runs on another node
        var claimedRefund = await _ClaimThroughPeekAsync(backend.LiveNode, root.Id, refund.Id, cancellationToken);
        await _SettleAsync(backend.LiveNode, claimedRefund, JobStatus.Succeeded, cancellationToken);
        (await _ReadAsync(backend, refund.Id, cancellationToken)).Status.Should().Be(JobStatus.Succeeded);
    }

    /// <summary>
    /// A terminal parent's untimed children can remain <see cref="JobStatus.Idle" /> while the owner host stays alive:
    /// a matching child's start is refused once its lease lapses (<c>StartRejected</c>), a skip write fails after the
    /// parent committed, or a child's lease was released. Stalled-lease reclaim must settle every such stranded
    /// untimed child (lapsed or released) through the existing run-condition rules without touching any live untimed
    /// child claim or its generation fence, and without promoting never-claimed <see cref="RowLeaseState.Idle" /> rows
    /// (such as nodes truncated below <c>MaxChainDepth</c>).
    /// </summary>
    public static async Task StrandedUntimedChildrenSettleWhileOwnerStaysAliveAsync(
        IChainReclaimScenarioBackend backend,
        StrandedUntimedLeasePath leasePath,
        JobStatus parentStatus,
        CancellationToken cancellationToken
    )
    {
        // given: a stranded chain whose root reached a terminal status while its untimed children remain Idle with a
        // lapsed or released lease (owner stays alive — no dead-node reclaim)
        var onSuccessGrandchild = _NewJob("stranded-success-grandchild", RunCondition.OnSuccess);
        var onSuccessChild = _NewJob("stranded-success", RunCondition.OnSuccess, onSuccessGrandchild);
        var onFailureGrandchild = _NewJob("stranded-failure-grandchild", RunCondition.OnSuccess);
        var onFailureChild = _NewJob("stranded-failure", RunCondition.OnFailure, onFailureGrandchild);
        var onCancelledGrandchild = _NewJob("stranded-cancelled-grandchild", RunCondition.OnSuccess);
        var onCancelledChild = _NewJob("stranded-cancelled", RunCondition.OnCancelled, onCancelledGrandchild);
        var sidecarGrandchild = _NewJob("stranded-sidecar-grandchild", RunCondition.OnSuccess);
        var sidecar = _NewJob("stranded-sidecar", RunCondition.InProgress, sidecarGrandchild);
        var ungatedGrandchild = _NewJob("stranded-ungated-grandchild", RunCondition.OnSuccess);
        var ungated = _NewJob("stranded-ungated", runCondition: null, ungatedGrandchild);
        var root = _NewJob(
            "stranded-root",
            runCondition: null,
            onSuccessChild,
            onFailureChild,
            onCancelledChild,
            sidecar,
            ungated
        );
        await backend.DeadNode.AddTimeJobsAsync([root], cancellationToken);

        var claimedRoot = (await backend.DeadNode.AcquireImmediateTimeJobsAsync([root.Id], cancellationToken))
            .Should()
            .ContainSingle(x => x.Id == root.Id)
            .Subject;

        await _WriteAsync(backend.DeadNode, root.Id, claimedRoot.Lease, parentStatus, cancellationToken);

        var (matchingChild, matchingGrandchild, mismatchedIds) = parentStatus switch
        {
            JobStatus.Succeeded => (
                onSuccessChild,
                onSuccessGrandchild,
                new[] { onFailureChild.Id, onFailureGrandchild.Id, onCancelledChild.Id, onCancelledGrandchild.Id }
            ),
            JobStatus.Failed => (
                onFailureChild,
                onFailureGrandchild,
                new[] { onSuccessChild.Id, onSuccessGrandchild.Id, onCancelledChild.Id, onCancelledGrandchild.Id }
            ),
            JobStatus.Cancelled => (
                onCancelledChild,
                onCancelledGrandchild,
                new[] { onSuccessChild.Id, onSuccessGrandchild.Id, onFailureChild.Id, onFailureGrandchild.Id }
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(parentStatus), parentStatus, null),
        };

        var matchingOriginalLease = (await _ReadAsync(backend, matchingChild.Id, cancellationToken)).Lease;
        JobExecutionState? refusedStart = null;
        Guid[] strandedSubtreeIds =
        [
            onSuccessChild.Id,
            onSuccessGrandchild.Id,
            onFailureChild.Id,
            onFailureGrandchild.Id,
            onCancelledChild.Id,
            onCancelledGrandchild.Id,
            sidecar.Id,
            sidecarGrandchild.Id,
            ungated.Id,
            ungatedGrandchild.Id,
        ];

        switch (leasePath)
        {
            case StrandedUntimedLeasePath.LapsedAfterStartRejected:
                await backend.LapseLeasesAsync(strandedSubtreeIds, cancellationToken);

                // The owner tries to start the matching child after its lease lapsed; the store refuses it (StartRejected).
                refusedStart = new JobExecutionState
                {
                    FunctionName = "chain",
                    JobId = matchingChild.Id,
                    Type = JobType.TimeJob,
                    ClaimOwner = matchingOriginalLease.Holder!,
                    ClaimGeneration = matchingOriginalLease.Generation,
                }.SetProperty(x => x.Status, JobStatus.InProgress);
                (await backend.DeadNode.UpdateTimeJobAsync(refusedStart, cancellationToken))
                    .Should()
                    .Be(0, "a child start must be refused once its lease has lapsed");
                break;

            case StrandedUntimedLeasePath.Released:
                foreach (var id in strandedSubtreeIds)
                {
                    var stored = await _ReadAsync(backend, id, cancellationToken);
                    var release = new JobExecutionState
                    {
                        FunctionName = "chain",
                        JobId = id,
                        Type = JobType.TimeJob,
                        ClaimOwner = stored.Lease.Holder!,
                        ClaimGeneration = stored.Lease.Generation,
                    }.SetProperty(x => x.ReleaseLock, true);
                    (await backend.DeadNode.UpdateTimeJobAsync(release, cancellationToken))
                        .Should()
                        .Be(1, "releasing a live child claim transitions its lease to Released");
                    (await _ReadAsync(backend, id, cancellationToken)).Lease.State.Should().Be(RowLeaseState.Released);
                }

                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(leasePath), leasePath, null);
        }

        // and: a chain deeper than DefaultMaxChainDepth claimed after any lapse so depth 1..10 hold live leases while
        // depth 11 was never claimed (RowLeaseState.Idle); reclaim must never promote a never-claimed node past MaxChainDepth.
        var deepLeaf = _NewJob("stranded-beyond-depth", RunCondition.OnSuccess);
        var deepParent = _NewJob("stranded-at-depth-limit", RunCondition.OnSuccess, deepLeaf);
        var deepChainRoot = deepParent;
        for (var level = SchedulerOptionsBuilder.DefaultMaxChainDepth - 1; level >= 1; level--)
        {
            deepChainRoot = _NewJob(
                $"stranded-depth-{level}",
                level == 1 ? null : RunCondition.OnSuccess,
                deepChainRoot
            );
        }

        await backend.DeadNode.AddTimeJobsAsync([deepChainRoot], cancellationToken);
        var claimedDeepRoot = (
            await backend.DeadNode.AcquireImmediateTimeJobsAsync([deepChainRoot.Id], cancellationToken)
        )
            .Should()
            .ContainSingle(x => x.Id == deepChainRoot.Id)
            .Subject;
        await _WriteAsync(
            backend.DeadNode,
            deepChainRoot.Id,
            claimedDeepRoot.Lease,
            JobStatus.Succeeded,
            cancellationToken
        );
        var deepParentLease = (await _ReadAsync(backend, deepParent.Id, cancellationToken)).Lease;
        deepParentLease.State.Should().Be(RowLeaseState.Active, "depth 10 is within DefaultMaxChainDepth");
        (await _ReadAsync(backend, deepLeaf.Id, cancellationToken))
            .Lease.State.Should()
            .Be(RowLeaseState.Idle, "depth 11 is beyond DefaultMaxChainDepth and stays unclaimed");
        await _WriteAsync(backend.DeadNode, deepParent.Id, deepParentLease, JobStatus.Succeeded, cancellationToken);

        // and: a second chain claimed after any lapse so its untimed children still hold LIVE leases under a terminal root
        var liveChild = _NewJob("live-child", RunCondition.OnSuccess);
        var liveRefund = _NewJob("live-refund", RunCondition.OnFailure);
        var liveSidecar = _NewJob("live-sidecar", RunCondition.InProgress);
        var liveRoot = _NewJob("live-root", runCondition: null, liveChild, liveRefund, liveSidecar);
        await backend.DeadNode.AddTimeJobsAsync([liveRoot], cancellationToken);

        var claimedLiveRoot = (await backend.DeadNode.AcquireImmediateTimeJobsAsync([liveRoot.Id], cancellationToken))
            .Should()
            .ContainSingle(x => x.Id == liveRoot.Id)
            .Subject;
        await _WriteAsync(backend.DeadNode, liveRoot.Id, claimedLiveRoot.Lease, JobStatus.Succeeded, cancellationToken);

        var liveChildLease = (await _ReadAsync(backend, liveChild.Id, cancellationToken)).Lease;
        var liveRefundLease = (await _ReadAsync(backend, liveRefund.Id, cancellationToken)).Lease;
        var liveSidecarLease = (await _ReadAsync(backend, liveSidecar.Id, cancellationToken)).Lease;

        // when: only stalled-lease reclaim + terminal-child reconcile runs (owner stays alive; no dead-node reclaim)
        var counts = await backend.LiveNode.ReclaimStalledTimeJobsAsync(cancellationToken);
        await backend.LiveNode.ApplyParentTerminalRunConditionsAsync(parentId: null, cancellationToken);

        // then: settling stranded untimed children does not increment JobReclaimCounts
        counts.Total.Should().Be(0, "settling stranded untimed children does not increment JobReclaimCounts");

        // then: the matching stranded child gets a due time and runs with its grandchild
        var settledChild = await _ReadAsync(backend, matchingChild.Id, cancellationToken);
        settledChild.Status.Should().Be(JobStatus.Idle);
        settledChild
            .ExecutionTime.Should()
            .NotBeNull("reclaim must stamp a due time on a stranded gated untimed child");
        var expectedEndedLease =
            leasePath == StrandedUntimedLeasePath.LapsedAfterStartRejected
                ? RowLeaseState.Abandoned
                : RowLeaseState.Released;
        settledChild.Lease.State.Should().Be(expectedEndedLease);

        if (refusedStart is not null)
        {
            (await backend.DeadNode.UpdateTimeJobAsync(refusedStart, cancellationToken))
                .Should()
                .Be(0, "the abandoned generation stays fenced off");
        }

        var claimedChild = await _ClaimThroughPeekAsync(backend.LiveNode, root.Id, matchingChild.Id, cancellationToken);
        var claimedGrandchild = claimedChild
            .Children.Should()
            .ContainSingle(
                x => x.Id == matchingGrandchild.Id,
                "claiming the child takes its untimed grandchild in-tree"
            )
            .Subject;
        await _SettleAsync(backend.LiveNode, claimedChild, JobStatus.Succeeded, cancellationToken);
        await _SettleAsync(backend.LiveNode, claimedGrandchild, JobStatus.Succeeded, cancellationToken);
        (await _ReadAsync(backend, matchingChild.Id, cancellationToken)).Status.Should().Be(JobStatus.Succeeded);
        (await _ReadAsync(backend, matchingGrandchild.Id, cancellationToken)).Status.Should().Be(JobStatus.Succeeded);

        // and: the mismatched and ungated stranded children and their subtrees are skipped
        foreach (var id in mismatchedIds.Concat([sidecar.Id, sidecarGrandchild.Id, ungated.Id, ungatedGrandchild.Id]))
        {
            (await _ReadAsync(backend, id, cancellationToken))
                .Status.Should()
                .Be(JobStatus.Skipped, "mismatched and ungated stranded children must skip with their subtrees");
        }

        // and: the never-claimed RowLeaseState.Idle child is left untouched (preserves MaxChainDepth truncation)
        var unclaimed = await _ReadAsync(backend, deepLeaf.Id, cancellationToken);
        unclaimed.Status.Should().Be(JobStatus.Idle, "reclaim must never move a never-claimed row");
        unclaimed.ExecutionTime.Should().BeNull("reclaim must never promote a never-claimed row past MaxChainDepth");
        unclaimed.Lease.State.Should().Be(RowLeaseState.Idle);

        // and: the live child claims and their generation fences are left completely intact
        foreach (
            var (id, expectedLease) in new[]
            {
                (liveChild.Id, liveChildLease),
                (liveRefund.Id, liveRefundLease),
                (liveSidecar.Id, liveSidecarLease),
            }
        )
        {
            var live = await _ReadAsync(backend, id, cancellationToken);
            live.Status.Should().Be(JobStatus.Idle, "reclaim must never move a live untimed child claim");
            live.ExecutionTime.Should().BeNull("reclaim must never stamp a due time onto a live untimed child claim");
            live.Lease.Should().Be(expectedLease, "reclaim must keep a live child's lease and generation intact");
        }

        // and the live owner can still start its matching child and skip its mismatched child on the original fences
        await _WriteAsync(backend.DeadNode, liveChild.Id, liveChildLease, JobStatus.InProgress, cancellationToken);
        var skipLiveRefund = new JobExecutionState
        {
            FunctionName = string.Empty,
            ClaimOwner = liveRefundLease.Holder!,
        }.SetProperty(x => x.Status, JobStatus.Skipped);
        (
            await backend.DeadNode.UpdateTimeJobsWithUnifiedContextAsync(
                [JobsLeaseTables.TimeJob(liveRefund.Id, liveRefundLease.Generation)],
                skipLiveRefund,
                cancellationToken
            )
        )
            .Should()
            .Equal(liveRefund.Id);
        (await _ReadAsync(backend, liveChild.Id, cancellationToken)).Status.Should().Be(JobStatus.InProgress);
        (await _ReadAsync(backend, liveRefund.Id, cancellationToken)).Status.Should().Be(JobStatus.Skipped);
    }

    private static async Task<_Chain> _StartChildAfterRootSucceedsAsync(
        IChainReclaimScenarioBackend backend,
        CancellationToken cancellationToken
    )
    {
        var grandchild = _NewJob("chain-reclaim-grandchild", RunCondition.OnSuccess);
        var child = _NewJob("chain-reclaim-child", RunCondition.OnSuccess, grandchild);
        var refund = _NewJob("chain-reclaim-refund", RunCondition.OnFailure);
        var root = _NewJob("chain-reclaim-root", runCondition: null, child, refund);
        await backend.DeadNode.AddTimeJobsAsync([root], cancellationToken);

        // The root has no execution time, so the immediate acquire takes it with its untimed subtree, as a run-now
        // chain is dispatched.
        var acquired = await backend.DeadNode.AcquireImmediateTimeJobsAsync([root.Id], cancellationToken);
        var claimedRoot = acquired.Should().ContainSingle(x => x.Id == root.Id).Subject;
        var owner = claimedRoot.Lease.Holder!;

        var childRow = await _ReadAsync(backend, child.Id, cancellationToken);
        childRow.Lease.Holder.Should().Be(owner, "the child runs under the root's claim");
        childRow.ExecutionTime.Should().BeNull();

        await _WriteAsync(backend.DeadNode, root.Id, claimedRoot.Lease, JobStatus.Succeeded, cancellationToken);
        await _WriteAsync(backend.DeadNode, child.Id, childRow.Lease, JobStatus.InProgress, cancellationToken);

        return new _Chain(root.Id, child.Id, grandchild.Id, refund.Id, owner);
    }

    /// <summary>
    /// The sweep over every ended parent repeats until a released child is claimed. A pass that runs between the
    /// scheduler's peek and its claim leaves the child as the peek saw it, so the claim wins; otherwise a sweep that
    /// repeats faster than a claim completes keeps the child idle forever.
    /// </summary>
    public static async Task RepeatedReconcileLeavesAReleasedChildClaimableAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Action letTimePass,
        CancellationToken cancellationToken
    )
    {
        // An attempt that takes over a second leaves the peek window, where the sweep rightly releases the child again.
        for (var attempt = 1; attempt <= _PeekAttempts; attempt++)
        {
            // given: a succeeded parent and its long-overdue child, released by one pass and seen by the scheduler
            var child = _NewJob("chain-repeat-child", RunCondition.OnSuccess);
            child.ExecutionTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var parent = _NewJob("chain-repeat-parent", runCondition: null, child);
            parent.Status = JobStatus.Succeeded;
            await store.AddTimeJobsAsync([parent], cancellationToken);
            await store.ApplyParentTerminalRunConditionsAsync(parentId: null, cancellationToken);
            var peeked = Array.FindAll((await store.GetEarliestTimeJobsAsync(cancellationToken)).Jobs, x =>
                x.Id == child.Id
            );

            // when: the pass repeats before the scheduler claims
            letTimePass();
            var wake = await store.ApplyParentTerminalRunConditionsAsync(parentId: null, cancellationToken);
            var claimed = await store.QueueTimeJobsAsync(peeked, cancellationToken).ToArrayAsync(cancellationToken);

            // then: the claim still wins, and the pass still reported the child as due
            if (Array.Exists(claimed, x => x.Id == child.Id))
            {
                wake.Should().NotBeNull("an unclaimed due child still needs a scheduler wake");

                return;
            }
        }

        throw new InvalidOperationException("Every claim lost to a repeated reconcile of the same released child.");
    }

    // The scheduler peeks the due rows and claims them; the reconcile it runs after a reclaim and after a parent
    // settles makes a past-due descendant due again, so each attempt repeats it. A peek that keeps missing a row it was
    // just handed is a defect, so the attempts are counted, not timed.
    private static async Task<TimeJobEntity> _ClaimThroughPeekAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid parentId,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; attempt <= _PeekAttempts; attempt++)
        {
            await store.ApplyParentTerminalRunConditionsAsync(parentId, cancellationToken);
            var candidates = (await store.GetEarliestTimeJobsAsync(cancellationToken)).Jobs;

            if (!Array.Exists(candidates, x => x.Id == id))
            {
                continue;
            }

            var claimed = await store
                .QueueTimeJobsAsync(Array.FindAll(candidates, x => x.Id == id), cancellationToken)
                .ToArrayAsync(cancellationToken);
            var match = Array.Find(claimed, x => x.Id == id);

            if (match is not null)
            {
                return match;
            }
        }

        var row = await store.GetTimeJobByIdAsync(id, cancellationToken);

        throw new InvalidOperationException(
            $"Job {id} was not claimed after {_PeekAttempts} peeks: status {row?.Status}, execution time "
                + $"{row?.ExecutionTime:O}, lease {row?.Lease.State} held by {row?.Lease.Holder}."
        );
    }

    private static async Task _SettleAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        TimeJobEntity claimed,
        JobStatus status,
        CancellationToken cancellationToken
    )
    {
        await _WriteAsync(store, claimed.Id, claimed.Lease, JobStatus.InProgress, cancellationToken);
        await _WriteAsync(store, claimed.Id, claimed.Lease, status, cancellationToken);
    }

    // The fenced write the executor issues to start or settle a row it holds.
    private static async Task _WriteAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid id,
        RowLeaseSnapshot claim,
        JobStatus status,
        CancellationToken cancellationToken
    )
    {
        var write = new JobExecutionState
        {
            FunctionName = "chain",
            JobId = id,
            Type = JobType.TimeJob,
            ClaimOwner = claim.Holder!,
            ClaimGeneration = claim.Generation,
        }.SetProperty(x => x.Status, status);

        (await store.UpdateTimeJobAsync(write, cancellationToken))
            .Should()
            .Be(1, $"the claim's {status} write must land on job {id}");
    }

    private static async Task<TimeJobEntity> _ReadAsync(
        IChainReclaimScenarioBackend backend,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var row = await backend.LiveNode.GetTimeJobByIdAsync(id, cancellationToken);

        return row ?? throw new InvalidOperationException($"Job {id} is missing.");
    }

    // The store stamps each child's parent from the nested graph, as the manager's chain add does.
    private static TimeJobEntity _NewJob(string function, RunCondition? runCondition, params TimeJobEntity[] children)
    {
        return new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = function,
            RunCondition = runCondition,
            Retries = 1,
            RetryDelays = [TimeSpan.Zero],
            OnNodeDeath = NodeDeathPolicy.Retry,
            Children = [.. children],
        };
    }

    private sealed record _Chain(Guid Root, Guid Child, Guid Grandchild, Guid Refund, string Owner);
}

/// <summary>How a running chain root ends outside the executor.</summary>
public enum ChainRootEndPath
{
    /// <summary>The cluster declares the root's node dead and reclaims what it held.</summary>
    DeadNode,

    /// <summary>The root's lease lapses and the stalled-lease sweep reclaims it.</summary>
    StalledLease,

    /// <summary>The root's node stops gracefully and settles the run it holds.</summary>
    GracefulStop,
}

/// <summary>How a stranded untimed child's lease lost liveness under a terminal parent.</summary>
public enum StrandedUntimedLeasePath
{
    /// <summary>The child's lease lapsed and its start write was refused (<c>StartRejected</c>).</summary>
    LapsedAfterStartRejected,

    /// <summary>The child's lease was released while the row stayed <c>Idle</c> and untimed.</summary>
    Released,
}
