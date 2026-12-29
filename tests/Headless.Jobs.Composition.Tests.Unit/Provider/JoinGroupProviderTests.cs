// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// The in-memory store holds a join until every branch of its group has ended, on every claim path, releases it after
/// the last branch, and keeps a stored group whole.
/// </summary>
public sealed class JoinGroupProviderTests : TestBase
{
    private sealed class FakeTimeJob : TimeJobEntity<FakeTimeJob>;

    private sealed class FakeCronJob : CronJobEntity;

    private static readonly DateTimeOffset _Now = new(2026, 06, 17, 12, 00, 00, TimeSpan.Zero);

    private static JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> _Create()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(
            new SchedulerOptionsBuilder { NodeId = "node-a", LeaseDuration = TimeSpan.FromMinutes(5) }
        );

        return new JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob>(services.BuildServiceProvider());
    }

    // A succeeded fan-out node with two due branches and a due join, as the manager links them at enqueue.
    private static (FakeTimeJob FanOut, FakeTimeJob First, FakeTimeJob Second, FakeTimeJob Join) _Group(
        JobStatus firstStatus,
        JobStatus secondStatus
    )
    {
        var fanOut = new FakeTimeJob
        {
            Id = Guid.NewGuid(),
            Function = "fan-out",
            Status = JobStatus.Succeeded,
            ScheduledAt = _Now.AddMinutes(-1),
        };
        var join = _Child(fanOut.Id, "join", JobStatus.Idle);
        join.JoinPolicy = JoinPolicy.AllSucceeded;
        var first = _Child(fanOut.Id, "first", firstStatus);
        first.JoinId = join.Id;
        var second = _Child(fanOut.Id, "second", secondStatus);
        second.JoinId = join.Id;

        return (fanOut, first, second, join);
    }

    private static FakeTimeJob _Child(Guid parentId, string function, JobStatus status) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = function,
            Status = status,
            ParentId = parentId,
            RunCondition = RunCondition.OnSuccess,
            ScheduledAt = _Now,
        };

    [Fact]
    public async Task join_is_not_claimable_on_any_path_while_a_branch_is_pending()
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(JobStatus.Failed, JobStatus.Idle);
        await provider.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);

        (await provider.GetEarliestTimeJobsAsync(AbortToken)).Jobs.Should().NotContain(x => x.Id == join.Id);
        (await provider.AcquireImmediateTimeJobsAsync([join.Id], AbortToken)).Should().BeEmpty();
        (await provider.QueueTimedOutTimeJobsAsync(AbortToken).ToListAsync(AbortToken))
            .Should()
            .NotContain(x => x.Id == join.Id);
        (await provider.ReleaseCompletedJoinAsync(fanOut.Id, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task join_is_released_and_reads_each_branch_once_the_group_has_ended()
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(JobStatus.Failed, JobStatus.Succeeded);
        await provider.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);

        (await provider.ReleaseCompletedJoinAsync(fanOut.Id, AbortToken)).Should().NotBeNull();
        (await provider.GetEarliestTimeJobsAsync(AbortToken)).Jobs.Should().Contain(x => x.Id == join.Id);
        (await provider.GetJoinBranchesAsync(join.Id, AbortToken))
            .Should()
            .BeEquivalentTo([
                new JobJoinBranch(first.Id, "first", JobStatus.Failed),
                new JobJoinBranch(second.Id, "second", JobStatus.Succeeded),
            ]);
    }

    [Fact]
    public async Task reconcile_does_not_release_a_join_whose_group_is_pending()
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(JobStatus.Succeeded, JobStatus.InProgress);
        join.ScheduledAt = _Now.AddMinutes(-2);
        await provider.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);

        await provider.ApplyParentTerminalRunConditionsAsync(fanOut.Id, AbortToken);
        await provider.ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken);

        var stored = await provider.GetTimeJobByIdAsync(join.Id, AbortToken);
        stored!.ScheduledAt.Should().Be(_Now.AddMinutes(-2), "a pending group leaves its join untouched");
        stored.Status.Should().Be(JobStatus.Idle);
    }

    [Fact]
    public async Task a_row_cannot_be_added_under_a_stored_branch()
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(JobStatus.Idle, JobStatus.Idle);
        await provider.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);

        var attached = _Child(first.Id, "attached", JobStatus.Idle);
        var act = async () => await provider.AddTimeJobsAsync([attached], AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await provider.GetTimeJobByIdAsync(attached.Id, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task a_branch_cannot_be_deleted_without_its_fan_out_node()
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(JobStatus.Idle, JobStatus.Idle);
        await provider.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);

        var act = async () => await provider.RemoveTimeJobsAsync([first.Id], AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await provider.GetTimeJobByIdAsync(first.Id, AbortToken)).Should().NotBeNull();
        (await provider.RemoveTimeJobsAsync([fanOut.Id], AbortToken)).Should().Be(4);
    }

    [Fact]
    public async Task cancelling_a_succeeded_fan_out_cancels_waiting_rows_and_flags_running_ones()
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(JobStatus.Idle, JobStatus.InProgress);
        var afterJoin = _Child(join.Id, "after-join", JobStatus.Idle);
        afterJoin.ScheduledAt = null;
        await provider.AddTimeJobsAsync([fanOut, first, second, join, afterJoin], AbortToken);

        var result = await provider.RequestJoinGroupCancellationAsync(fanOut.Id, AbortToken);

        result.Accepted.Should().BeTrue();
        result.CancelledIds.Should().BeEquivalentTo([join.Id, first.Id]);
        var storedJoin = (await provider.GetTimeJobByIdAsync(join.Id, AbortToken))!;
        storedJoin.Status.Should().Be(JobStatus.Cancelled);
        (await provider.GetTimeJobByIdAsync(first.Id, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
        var running = (await provider.GetTimeJobByIdAsync(second.Id, AbortToken))!;
        running.Status.Should().Be(JobStatus.InProgress, "a running branch is cancelled cooperatively");
        running.CancelRequested.Should().BeTrue();
        (await provider.GetTimeJobByIdAsync(afterJoin.Id, AbortToken))!
            .Status.Should()
            .Be(JobStatus.Skipped, "an on-success continuation of a cancelled join never runs");
        (await provider.GetTimeJobByIdAsync(fanOut.Id, AbortToken))!.Status.Should().Be(JobStatus.Succeeded);

        (await provider.RequestJoinGroupCancellationAsync(fanOut.Id, AbortToken))
            .Accepted.Should()
            .BeFalse("a second cancel finds nothing left to record");
    }

    [Fact]
    public async Task group_cancel_records_a_request_on_a_join_a_node_already_claimed()
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(JobStatus.Succeeded, JobStatus.Succeeded);
        join.Status = JobStatus.Queued;
        join.Lease = TestLeases.Held("node-b", _Now.AddMinutes(5));
        await provider.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);

        var result = await provider.RequestJoinGroupCancellationAsync(fanOut.Id, AbortToken);

        result.Accepted.Should().BeTrue();
        result.CancelledIds.Should().BeEmpty("the claimed join ends when its executor reads the request");
        var stored = (await provider.GetTimeJobByIdAsync(join.Id, AbortToken))!;
        stored.Status.Should().Be(JobStatus.Queued);
        stored.CancelRequested.Should().BeTrue();
    }

    [Fact]
    public async Task an_overdue_join_whose_release_was_lost_is_taken_by_the_fallback_claim()
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(JobStatus.Succeeded, JobStatus.Failed);
        join.ScheduledAt = _Now.AddMinutes(-2);
        await provider.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);

        // No release ran after the last branch, as after a crash right after its terminal write.
        var claimed = await provider.QueueTimedOutTimeJobsAsync(AbortToken).ToListAsync(AbortToken);

        claimed.Should().Contain(x => x.Id == join.Id);
    }

    [Theory]
    [InlineData(JobStatus.Failed)]
    [InlineData(JobStatus.InProgress)]
    public async Task group_cancel_refuses_a_fan_out_that_did_not_succeed(JobStatus fanOutStatus)
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(JobStatus.Idle, JobStatus.Idle);
        fanOut.Status = fanOutStatus;
        await provider.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);

        (await provider.RequestJoinGroupCancellationAsync(fanOut.Id, AbortToken)).Accepted.Should().BeFalse();
        (await provider.GetTimeJobByIdAsync(join.Id, AbortToken))!.Status.Should().Be(JobStatus.Idle);
    }

    [Fact]
    public async Task group_cancel_refuses_a_group_whose_join_already_ended()
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(JobStatus.Succeeded, JobStatus.Succeeded);
        join.Status = JobStatus.Succeeded;
        await provider.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);

        (await provider.RequestJoinGroupCancellationAsync(fanOut.Id, AbortToken)).Accepted.Should().BeFalse();
    }

    [Theory]
    [InlineData(NodeDeathPolicy.Retry)]
    [InlineData(NodeDeathPolicy.MarkFailed)]
    public async Task stalled_reclaim_ends_a_cancel_requested_join_cancelled(NodeDeathPolicy policy)
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(JobStatus.Succeeded, JobStatus.Succeeded);
        join.Status = JobStatus.InProgress;
        join.CancelRequested = true;
        join.OnNodeDeath = policy;
        join.Lease = TestLeases.Held("node-b", _Now.AddMinutes(-1));
        var unrelated = _Child(fanOut.Id, "unrelated", JobStatus.InProgress);
        unrelated.CancelRequested = true;
        unrelated.OnNodeDeath = NodeDeathPolicy.Retry;
        unrelated.Lease = TestLeases.Held("node-b", _Now.AddMinutes(-1));
        await provider.AddTimeJobsAsync([fanOut, first, second, join, unrelated], AbortToken);

        var counts = await provider.ReclaimStalledTimeJobsAsync(AbortToken);

        counts.Cancelled.Should().Be(1);
        counts.Released.Should().Be(1, "a row outside a group keeps its node-death policy");
        (await provider.GetTimeJobByIdAsync(join.Id, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
        (await provider.GetTimeJobByIdAsync(unrelated.Id, AbortToken))!.Status.Should().Be(JobStatus.Idle);
    }

    [Fact]
    public async Task dead_node_reclaim_ends_a_cancel_requested_branch_cancelled()
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(JobStatus.Queued, JobStatus.Succeeded);
        first.CancelRequested = true;
        first.Lease = TestLeases.Held("node-b", _Now.AddMinutes(5));
        await provider.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);

        var counts = await provider.ReleaseDeadNodeTimeJobResourcesAsync("node-b", AbortToken);

        counts.Cancelled.Should().Be(1);
        (await provider.GetTimeJobByIdAsync(first.Id, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task expired_queued_cancel_requested_group_member_is_not_reclaimed_and_settles_cancelled(
        bool targetJoin
    )
    {
        var provider = _Create();
        var (fanOut, first, second, join) = _Group(
            targetJoin ? JobStatus.Succeeded : JobStatus.Queued,
            JobStatus.Succeeded
        );
        var target = targetJoin ? join : first;
        target.Status = JobStatus.Queued;
        target.CancelRequested = true;
        target.CancelRequestedAt = _Now.AddMinutes(-2);
        target.ScheduledAt = _Now;
        target.Lease = TestLeases.Held("node-b", _Now.AddMinutes(-1));
        await provider.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);

        var storedTarget = (await provider.GetTimeJobByIdAsync(target.Id, AbortToken))!;
        var candidate = new TimeJobEntity
        {
            Id = storedTarget.Id,
            Function = storedTarget.Function,
            UpdatedAt = storedTarget.UpdatedAt,
            ScheduledAt = storedTarget.ScheduledAt,
            Status = storedTarget.Status,
            CancelRequested = storedTarget.CancelRequested,
            JoinId = storedTarget.JoinId,
            JoinPolicy = storedTarget.JoinPolicy,
        };
        (await provider.GetEarliestTimeJobsAsync(AbortToken)).Jobs.Should().NotContain(x => x.Id == target.Id);
        (await provider.QueueTimeJobsAsync([candidate], AbortToken).ToListAsync(AbortToken)).Should().BeEmpty();
        (await provider.AcquireImmediateTimeJobsAsync([target.Id], AbortToken)).Should().BeEmpty();

        target.ScheduledAt = _Now.AddMinutes(-2);
        var providerOverdue = _Create();
        await providerOverdue.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);
        (await providerOverdue.QueueTimedOutTimeJobsAsync(AbortToken).ToListAsync(AbortToken))
            .Should()
            .NotContain(x => x.Id == target.Id);

        var counts = await providerOverdue.ReclaimStalledTimeJobsAsync(AbortToken);
        counts.Cancelled.Should().Be(1);
        (await providerOverdue.GetTimeJobByIdAsync(target.Id, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
    }
}
