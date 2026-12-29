// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// Pins the release contract: release is scoped to THIS owner's listed Queued (claimed-but-not-started) rows, while an
/// empty list validates its arguments and releases nothing. It must never sweep foreign or unowned rows and must never
/// strip Idle owned rows, which are a running chain's claimed descendants.
/// </summary>
public sealed class ReleaseAcquiredResourcesProviderTests : TestBase
{
    private sealed class FakeTimeJob : TimeJobEntity<FakeTimeJob>;

    private sealed class FakeCronJob : CronJobEntity;

    private const string _NodeA = "node-a";
    private const string _NodeB = "node-b";
    private static readonly DateTimeOffset _Now = new(2026, 06, 17, 12, 00, 00, TimeSpan.Zero);
    private static readonly TimeSpan _Lease = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task release_empty_list_validates_arguments_and_leaves_queued_time_jobs_leased()
    {
        var (provider, _) = _Create();
        var mineQueued = _TimeJob(JobStatus.Queued, _NodeA, _Now.Add(_Lease));
        var mineInProgress = _TimeJob(JobStatus.InProgress, _NodeA, _Now.Add(_Lease));
        var mineIdleDescendant = _TimeJob(JobStatus.Idle, _NodeA, _Now.Add(_Lease));
        var foreignQueued = _TimeJob(JobStatus.Queued, _NodeB, _Now.Add(_Lease));
        var unownedIdle = _TimeJob(JobStatus.Idle, owner: null, lockedUntil: null);
        await provider.AddTimeJobsAsync(
            [mineQueued, mineInProgress, mineIdleDescendant, foreignQueued, unownedIdle],
            AbortToken
        );
        var unownedBefore = await provider.GetTimeJobByIdAsync(unownedIdle.Id, AbortToken);

        var nullRows = () => provider.ReleaseAcquiredTimeJobsAsync(null!, _NodeA, AbortToken);
        var emptyOwner = () => provider.ReleaseAcquiredTimeJobsAsync([], "", AbortToken);
        await nullRows.Should().ThrowAsync<ArgumentNullException>();
        await emptyOwner.Should().ThrowAsync<ArgumentException>();

        var cancelled = await provider.ReleaseAcquiredTimeJobsAsync([], _NodeA, AbortToken);
        cancelled.Should().BeEmpty();

        var keptQueued = await provider.GetTimeJobByIdAsync(mineQueued.Id, AbortToken);
        keptQueued!.Status.Should().Be(JobStatus.Queued);
        keptQueued.Lease.State.Should().Be(RowLeaseState.Active);
        keptQueued.Lease.Holder.Should().Be(_NodeA);

        (await provider.GetTimeJobByIdAsync(mineInProgress.Id, AbortToken))!
            .Status.Should()
            .Be(JobStatus.InProgress, "running work is never released");
        var descendant = await provider.GetTimeJobByIdAsync(mineIdleDescendant.Id, AbortToken);
        descendant!.Lease.Holder.Should().Be(_NodeA, "Idle owned rows are a running chain's claimed descendants");
        var foreign = await provider.GetTimeJobByIdAsync(foreignQueued.Id, AbortToken);
        foreign!.Lease.Holder.Should().Be(_NodeB, "a release must never touch another node's claim");
        foreign.Status.Should().Be(JobStatus.Queued);
        var unownedAfter = await provider.GetTimeJobByIdAsync(unownedIdle.Id, AbortToken);
        unownedAfter!
            .UpdatedAt.Should()
            .Be(unownedBefore!.UpdatedAt, "an unowned row must not have its CAS token bumped by a release");
    }

    [Fact]
    public async Task release_with_ids_releases_only_listed_queued_rows_of_this_owner()
    {
        var (provider, _) = _Create();
        var listedMine = _TimeJob(JobStatus.Queued, _NodeA, _Now.Add(_Lease));
        var unlistedMine = _TimeJob(JobStatus.Queued, _NodeA, _Now.Add(_Lease));
        var listedForeign = _TimeJob(JobStatus.Queued, _NodeB, _Now.Add(_Lease));
        await provider.AddTimeJobsAsync([listedMine, unlistedMine, listedForeign], AbortToken);

        await provider.ReleaseAcquiredTimeJobsAsync(
            [
                JobsLeaseTables.TimeJob(listedMine.Id, listedMine.Lease.Generation),
                JobsLeaseTables.TimeJob(listedForeign.Id, listedForeign.Lease.Generation),
            ],
            _NodeA,
            AbortToken
        );

        (await provider.GetTimeJobByIdAsync(listedMine.Id, AbortToken))!.Status.Should().Be(JobStatus.Idle);
        (await provider.GetTimeJobByIdAsync(unlistedMine.Id, AbortToken))!.Status.Should().Be(JobStatus.Queued);
        var foreign = await provider.GetTimeJobByIdAsync(listedForeign.Id, AbortToken);
        foreign!.Status.Should().Be(JobStatus.Queued);
        foreign.Lease.Holder.Should().Be(_NodeB);
    }

    [Fact]
    public async Task release_empty_list_validates_arguments_and_leaves_queued_cron_occurrences_leased()
    {
        var (provider, _) = _Create();
        var mineQueued = _Occurrence(JobStatus.Queued, _NodeA);
        var mineInProgress = _Occurrence(JobStatus.InProgress, _NodeA);
        var foreignQueued = _Occurrence(JobStatus.Queued, _NodeB);
        await provider.InsertCronJobsAsync(
            [
                .. new[] { mineQueued, mineInProgress, foreignQueued }.Select(x => new FakeCronJob
                {
                    Id = x.CronJobId,
                    Function = "fn",
                    Expression = "* * * * *",
                }),
            ],
            AbortToken
        );
        await provider.InsertCronJobOccurrencesAsync([mineQueued, mineInProgress, foreignQueued], AbortToken);

        var nullRows = () => provider.ReleaseAcquiredCronJobOccurrencesAsync(null!, _NodeA, AbortToken);
        var emptyOwner = () => provider.ReleaseAcquiredCronJobOccurrencesAsync([], "", AbortToken);
        await nullRows.Should().ThrowAsync<ArgumentNullException>();
        await emptyOwner.Should().ThrowAsync<ArgumentException>();

        await provider.ReleaseAcquiredCronJobOccurrencesAsync([], _NodeA, AbortToken);

        var all = await provider.GetAllCronJobOccurrencesAsync(predicate: null, AbortToken);
        var keptQueued = all.Single(x => x.Id == mineQueued.Id);
        keptQueued.Status.Should().Be(JobStatus.Queued);
        keptQueued.Lease.State.Should().Be(RowLeaseState.Active);
        keptQueued.Lease.Holder.Should().Be(_NodeA);
        all.Single(x => x.Id == mineInProgress.Id).Status.Should().Be(JobStatus.InProgress);
        var foreign = all.Single(x => x.Id == foreignQueued.Id);
        foreign.Lease.Holder.Should().Be(_NodeB);
        foreign.Status.Should().Be(JobStatus.Queued);
    }

    [Fact]
    public async Task get_active_owner_ids_returns_distinct_owners_of_non_terminal_rows_only()
    {
        var (provider, _) = _Create();
        var mineQueued = _TimeJob(JobStatus.Queued, _NodeA, _Now.AddMinutes(5));
        var mineInProgress = _TimeJob(JobStatus.InProgress, _NodeA, _Now.AddMinutes(5));
        var otherIdle = _TimeJob(JobStatus.Idle, _NodeB, _Now.AddMinutes(5));
        var terminalOwned = _TimeJob(JobStatus.Failed, "gone@1", lockedUntil: null);
        // A finished run settles its lease, which keeps the holder it ended under.
        terminalOwned.Lease = terminalOwned.Lease with { State = RowLeaseState.Settled };
        var unowned = _TimeJob(JobStatus.Idle, owner: null, lockedUntil: null);
        await provider.AddTimeJobsAsync([mineQueued, mineInProgress, otherIdle, terminalOwned, unowned], AbortToken);
        var cronOwned = _Occurrence(JobStatus.InProgress, "cron-owner@9");
        await provider.InsertCronJobsAsync(
            [
                new FakeCronJob
                {
                    Id = cronOwned.CronJobId,
                    Function = "fn",
                    Expression = "* * * * *",
                },
            ],
            AbortToken
        );
        await provider.InsertCronJobOccurrencesAsync([cronOwned], AbortToken);

        var owners = await provider.GetActiveOwnerIdsAsync(AbortToken);

        owners
            .Should()
            .BeEquivalentTo(
                [_NodeA, _NodeB, "cron-owner@9"],
                "terminal and unowned rows carry no reclaimable ownership"
            );
    }

    [Fact]
    public async Task remove_time_jobs_removes_the_whole_descendant_subtree()
    {
        // One-level removal orphaned grandchildren whose parent-gate lookup could never resolve again —
        // stranded Idle forever.
        var (provider, _) = _Create();
        var root = _TimeJob(JobStatus.Idle, owner: null, lockedUntil: null);
        var child = _TimeJob(JobStatus.Idle, owner: null, lockedUntil: null);
        child.ParentId = root.Id;
        var grandChild = _TimeJob(JobStatus.Idle, owner: null, lockedUntil: null);
        grandChild.ParentId = child.Id;
        var greatGrandChild = _TimeJob(JobStatus.Idle, owner: null, lockedUntil: null);
        greatGrandChild.ParentId = grandChild.Id;
        await provider.AddTimeJobsAsync([root, child, grandChild, greatGrandChild], AbortToken);

        var removed = await provider.RemoveTimeJobsAsync([root.Id], AbortToken);

        removed.Should().Be(4, "the whole subtree is deleted, not just root and direct children");
        (await provider.GetTimeJobByIdAsync(grandChild.Id, AbortToken)).Should().BeNull();
        (await provider.GetTimeJobByIdAsync(greatGrandChild.Id, AbortToken)).Should().BeNull();
    }

    private static (JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> Provider, FakeTimeProvider Time) _Create(
        string nodeId = _NodeA
    )
    {
        var time = new FakeTimeProvider(_Now);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = nodeId, LeaseDuration = _Lease });
        var sp = services.BuildServiceProvider();
        return (new JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob>(sp), time);
    }

    private static FakeTimeJob _TimeJob(JobStatus status, string? owner, DateTimeOffset? lockedUntil)
    {
        return new FakeTimeJob
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Status = status,
            Lease = TestLeases.Held(owner, lockedUntil),
            OnNodeDeath = NodeDeathPolicy.Retry,
            ScheduledAt = _Now.AddMinutes(-2),
        };
    }

    private static CronJobOccurrenceEntity<FakeCronJob> _Occurrence(JobStatus status, string? owner)
    {
        return new CronJobOccurrenceEntity<FakeCronJob>
        {
            Id = Guid.NewGuid(),
            Status = status,
            Lease = TestLeases.Held(owner, _Now.Add(_Lease)),
            OnNodeDeath = NodeDeathPolicy.Retry,
            ScheduledAt = _Now.AddMinutes(-1),
            CronJobId = Guid.NewGuid(),
            CronJob = new FakeCronJob { Function = "fn", Expression = "* * * * *" },
        };
    }
}
