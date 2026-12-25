// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Runs <see cref="JobsInterruptedRunScenarios"/> on a relational store: a run that ends outside its executor leaves the
/// row the in-memory store leaves.
/// </summary>
public abstract class JobsInterruptedRunConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    [Theory]
    [InlineData(ChainRootEndPath.DeadNode, NodeDeathPolicy.Retry)]
    [InlineData(ChainRootEndPath.DeadNode, NodeDeathPolicy.MarkFailed)]
    [InlineData(ChainRootEndPath.DeadNode, NodeDeathPolicy.Skip)]
    [InlineData(ChainRootEndPath.StalledLease, NodeDeathPolicy.Retry)]
    [InlineData(ChainRootEndPath.StalledLease, NodeDeathPolicy.MarkFailed)]
    [InlineData(ChainRootEndPath.StalledLease, NodeDeathPolicy.Skip)]
    [InlineData(ChainRootEndPath.GracefulStop, NodeDeathPolicy.Retry)]
    [InlineData(ChainRootEndPath.GracefulStop, NodeDeathPolicy.MarkFailed)]
    [InlineData(ChainRootEndPath.GracefulStop, NodeDeathPolicy.Skip)]
    public virtual Task interrupted_run_ends_by_its_policy(ChainRootEndPath path, NodeDeathPolicy policy) =>
        _RunAsync(backend =>
            JobsInterruptedRunScenarios.InterruptedRunEndsByItsPolicyAsync(backend, path, policy, AbortToken)
        );

    [Fact]
    public virtual Task dead_node_release_keeps_a_queued_members_eligible_at() =>
        _RunAsync(backend =>
            JobsInterruptedRunScenarios.DeadNodeReleaseKeepsAQueuedMembersEligibleAtAsync(backend, AbortToken)
        );

    [Fact]
    public virtual Task dead_node_release_leaves_a_blocked_child_ineligible() =>
        _RunAsync(backend =>
            JobsInterruptedRunScenarios.DeadNodeReleaseLeavesABlockedChildIneligibleAsync(backend, AbortToken)
        );

    [Theory]
    [InlineData(ChainRootEndPath.DeadNode)]
    [InlineData(ChainRootEndPath.StalledLease)]
    public virtual Task cancelled_member_ends_without_an_attempt_start(ChainRootEndPath path) =>
        _RunAsync(backend =>
            JobsInterruptedRunScenarios.CancelledMemberEndsWithoutAnAttemptStartAsync(backend, path, AbortToken)
        );

    [Theory]
    [InlineData(NodeDeathPolicy.Retry)]
    [InlineData(NodeDeathPolicy.MarkFailed)]
    [InlineData(NodeDeathPolicy.Skip)]
    public virtual Task stalled_reclaim_counts_each_takeover(NodeDeathPolicy policy) =>
        _RunAsync(backend =>
            JobsInterruptedRunScenarios.StalledReclaimCountsEachTakeoverAsync(backend, policy, AbortToken)
        );

    [Theory]
    [InlineData(ChainRootEndPath.DeadNode)]
    [InlineData(ChainRootEndPath.StalledLease)]
    public virtual Task timed_out_undo_spends_its_retry_budget(ChainRootEndPath path) =>
        _RunAsync(backend =>
            JobsInterruptedRunScenarios.TimedOutUndoSpendsItsRetryBudgetAsync(backend, path, AbortToken)
        );

    [Fact]
    public virtual Task released_members_keep_their_first_eligible_at() =>
        _RunAsync(backend =>
            JobsInterruptedRunScenarios.ReleasedMembersKeepTheirFirstEligibleAtAsync(backend, AbortToken)
        );

    [Fact]
    public virtual Task replayed_release_changes_nothing() =>
        _RunAsync(backend => JobsInterruptedRunScenarios.ReplayedReleaseChangesNothingAsync(backend, AbortToken));

    [Fact]
    public virtual Task replayed_occurrence_release_changes_nothing() =>
        _RunAsync(backend =>
            JobsInterruptedRunScenarios.ReplayedOccurrenceReleaseChangesNothingAsync(backend, AbortToken)
        );

    [Theory]
    [InlineData(JobStatus.Idle)]
    [InlineData(JobStatus.Skipped)]
    public virtual Task replayed_batched_end_changes_nothing(JobStatus status) =>
        _RunAsync(backend =>
            JobsInterruptedRunScenarios.ReplayedBatchedEndChangesNothingAsync(backend, status, AbortToken)
        );

    [Fact]
    public virtual Task skipped_stranded_child_counts_its_takeover() =>
        _RunAsync(backend =>
            JobsInterruptedRunScenarios.SkippedStrandedChildCountsItsTakeoverAsync(backend, AbortToken)
        );

    [Fact]
    public virtual Task join_whose_release_was_lost_runs_once() =>
        _RunAsync(backend => JobsInterruptedRunScenarios.JoinWhoseReleaseWasLostRunsOnceAsync(backend, AbortToken));

    [Fact]
    public virtual Task join_with_a_running_branch_stays_blocked() =>
        _RunAsync(backend => JobsInterruptedRunScenarios.JoinWithARunningBranchStaysBlockedAsync(backend, AbortToken));

    private async Task _RunAsync(Func<IChainReclaimScenarioBackend, Task> scenario)
    {
        await using var deadHost = await fixture.StartHostAsync(
            "interrupted-a",
            waitForStampOwner: true,
            cancellationToken: AbortToken
        );
        await using var liveHost = await fixture.StartPeerHostAsync(
            "interrupted-b",
            waitForStampOwner: true,
            cancellationToken: AbortToken
        );

        await scenario(new ChainReclaimBackend<TFixture>(fixture, deadHost, liveHost));
    }
}
