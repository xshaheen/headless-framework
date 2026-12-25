// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>Runs the cross-store interrupted-run scenarios on the in-memory store, on a fake clock.</summary>
public sealed class InMemoryInterruptedRunTests : TestBase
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
    public Task interrupted_run_ends_by_its_policy(ChainRootEndPath path, NodeDeathPolicy policy) =>
        JobsInterruptedRunScenarios.InterruptedRunEndsByItsPolicyAsync(new _Backend(), path, policy, AbortToken);

    [Fact]
    public Task dead_node_release_keeps_a_queued_members_eligible_at() =>
        JobsInterruptedRunScenarios.DeadNodeReleaseKeepsAQueuedMembersEligibleAtAsync(new _Backend(), AbortToken);

    [Fact]
    public Task dead_node_release_leaves_a_blocked_child_ineligible() =>
        JobsInterruptedRunScenarios.DeadNodeReleaseLeavesABlockedChildIneligibleAsync(new _Backend(), AbortToken);

    [Theory]
    [InlineData(ChainRootEndPath.DeadNode)]
    [InlineData(ChainRootEndPath.StalledLease)]
    public Task cancelled_member_ends_without_an_attempt_start(ChainRootEndPath path) =>
        JobsInterruptedRunScenarios.CancelledMemberEndsWithoutAnAttemptStartAsync(new _Backend(), path, AbortToken);

    [Theory]
    [InlineData(NodeDeathPolicy.Retry)]
    [InlineData(NodeDeathPolicy.MarkFailed)]
    [InlineData(NodeDeathPolicy.Skip)]
    public Task stalled_reclaim_counts_each_takeover(NodeDeathPolicy policy) =>
        JobsInterruptedRunScenarios.StalledReclaimCountsEachTakeoverAsync(new _Backend(), policy, AbortToken);

    [Theory]
    [InlineData(ChainRootEndPath.DeadNode)]
    [InlineData(ChainRootEndPath.StalledLease)]
    public Task timed_out_undo_spends_its_retry_budget(ChainRootEndPath path) =>
        JobsInterruptedRunScenarios.TimedOutUndoSpendsItsRetryBudgetAsync(new _Backend(), path, AbortToken);

    [Fact]
    public Task released_members_keep_their_first_eligible_at() =>
        JobsInterruptedRunScenarios.ReleasedMembersKeepTheirFirstEligibleAtAsync(new _Backend(), AbortToken);

    [Fact]
    public Task replayed_release_changes_nothing() =>
        JobsInterruptedRunScenarios.ReplayedReleaseChangesNothingAsync(new _Backend(), AbortToken);

    [Fact]
    public Task replayed_occurrence_release_changes_nothing() =>
        JobsInterruptedRunScenarios.ReplayedOccurrenceReleaseChangesNothingAsync(new _Backend(), AbortToken);

    [Theory]
    [InlineData(JobStatus.Idle)]
    [InlineData(JobStatus.Skipped)]
    public Task replayed_batched_end_changes_nothing(JobStatus status) =>
        JobsInterruptedRunScenarios.ReplayedBatchedEndChangesNothingAsync(new _Backend(), status, AbortToken);

    [Fact]
    public Task skipped_stranded_child_counts_its_takeover() =>
        JobsInterruptedRunScenarios.SkippedStrandedChildCountsItsTakeoverAsync(new _Backend(), AbortToken);

    [Fact]
    public Task join_whose_release_was_lost_runs_once() =>
        JobsInterruptedRunScenarios.JoinWhoseReleaseWasLostRunsOnceAsync(new _Backend(), AbortToken);

    [Fact]
    public Task join_with_a_running_branch_stays_blocked() =>
        JobsInterruptedRunScenarios.JoinWithARunningBranchStaysBlockedAsync(new _Backend(), AbortToken);

    // One process is the only node an in-memory store has, so it plays both nodes; advancing its clock lapses every lease.
    private sealed class _Backend : IChainReclaimScenarioBackend
    {
        private static readonly TimeSpan _LeaseDuration = TimeSpan.FromMinutes(5);
        private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 06, 17, 12, 00, 00, TimeSpan.Zero));

        public _Backend()
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddHeadlessGuidGenerator();
            services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a", LeaseDuration = _LeaseDuration });
            DeadNode = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(
                services.BuildServiceProvider()
            );
        }

        public IJobPersistenceProvider<TimeJobEntity, CronJobEntity> DeadNode { get; }

        public IJobPersistenceProvider<TimeJobEntity, CronJobEntity> LiveNode => DeadNode;

        public void Advance(TimeSpan by) => _clock.Advance(by);

        public Task LapseLeasesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
        {
            _clock.Advance(_LeaseDuration + TimeSpan.FromSeconds(1));
            return Task.CompletedTask;
        }
    }
}
