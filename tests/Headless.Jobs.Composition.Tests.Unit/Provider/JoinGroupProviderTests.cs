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

    private static readonly DateTime _Now = new(2026, 06, 17, 12, 00, 00, DateTimeKind.Utc);

    private static JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> _Create()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(_Now, TimeSpan.Zero)));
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
            ExecutionTime = _Now.AddMinutes(-1),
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
            ExecutionTime = _Now,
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
        join.ExecutionTime = _Now.AddMinutes(-2);
        await provider.AddTimeJobsAsync([fanOut, first, second, join], AbortToken);

        await provider.ApplyParentTerminalRunConditionsAsync(fanOut.Id, AbortToken);
        await provider.ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken);

        var stored = await provider.GetTimeJobByIdAsync(join.Id, AbortToken);
        stored!.ExecutionTime.Should().Be(_Now.AddMinutes(-2), "a pending group leaves its join untouched");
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
}
