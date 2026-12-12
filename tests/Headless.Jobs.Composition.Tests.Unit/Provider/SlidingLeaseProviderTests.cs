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
/// Deterministic in-memory coverage for the #316 sliding execution lease: renewal, the renewal loss
/// detector, stalled-job reclaim, the node-death sweep's lease deferral, and the claim→start
/// ownership recheck. The real transactional behavior is proved cross-provider in the EF harness.
/// </summary>
public sealed class SlidingLeaseProviderTests : TestBase
{
    private sealed class FakeTimeJob : TimeJobEntity<FakeTimeJob>;

    private sealed class FakeCronJob : CronJobEntity;

    private const string _NodeA = "node-a";
    private const string _NodeB = "node-b";
    private static readonly DateTimeOffset _Now = new(2026, 06, 17, 12, 00, 00, TimeSpan.Zero);
    private static readonly TimeSpan _Lease = TimeSpan.FromMinutes(5);

    // The generation this node's claim drew. A row another node holds was granted to it under a later generation, so
    // this node's writes are stale for it.
    private const long _ClaimGeneration = 1;

    private static long _GenerationHeldBy(string? owner) =>
        string.Equals(owner, _NodeB, StringComparison.Ordinal) ? _ClaimGeneration + 1 : _ClaimGeneration;

    private static FencedRow<Guid> _Claimed(FakeTimeJob job) => JobsLeaseTables.TimeJob(job.Id, _ClaimGeneration);

    private static FencedRow<Guid> _ClaimedOccurrence(Guid id) => JobsLeaseTables.CronOccurrence(id, _ClaimGeneration);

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

    private static FakeTimeJob _TimeJob(
        JobStatus status,
        string? owner,
        DateTime? lockedUntil,
        NodeDeathPolicy policy = NodeDeathPolicy.Retry
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Status = status,
            Lease = TestLeases.Held(owner, lockedUntil, _GenerationHeldBy(owner)),
            OnNodeDeath = policy,
            ExecutionTime = _Now.UtcDateTime.AddMinutes(-2),
        };

    private static FakeTimeJob _Child(
        Guid parentId,
        int retryCount = 0,
        RunCondition runCondition = RunCondition.OnSuccess
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Status = JobStatus.Idle,
            ParentId = parentId,
            ExecutionTime = null,
            RetryCount = retryCount,
            RunCondition = runCondition,
            OnNodeDeath = NodeDeathPolicy.Retry,
            Lease = TestLeases.Held(holder: null, expiresAt: null, _ClaimGeneration),
        };

    private static JobExecutionState _State(
        JobStatus status,
        string claimOwner = _NodeA,
        Guid jobId = default,
        long? generation = null
    ) =>
        new JobExecutionState
        {
            FunctionName = "fn",
            JobId = jobId,
            ClaimOwner = claimOwner,
            ClaimGeneration = generation,
        }.SetProperty(x => x.Status, status);

    private static async Task<CronJobOccurrenceEntity<FakeCronJob>> _SingleOccurrenceAsync(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> provider,
        Guid id
    ) => (await provider.GetAllCronJobOccurrencesAsync(x => x.Id == id, AbortToken)).Should().ContainSingle().Subject;

    // ── Renewal is the loss detector ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task renew_time_job_lease_advances_lease_and_returns_one_for_an_owned_running_row()
    {
        var (provider, time) = _Create();
        // A renewal only extends a live lease, so the deadline lies beyond the point the clock advances to.
        var job = _TimeJob(JobStatus.InProgress, _NodeA, _Now.UtcDateTime.AddMinutes(3));
        await provider.AddTimeJobsAsync([job], AbortToken);

        time.Advance(TimeSpan.FromMinutes(2)); // job runs past part of its lease
        var affected = await provider.RenewTimeJobLeaseAsync(_Claimed(job), _NodeA, cancellationToken: AbortToken);

        affected.Should().Be(JobLeaseRenewalResult.Active);
        var renewed = await provider.GetTimeJobByIdAsync(job.Id, AbortToken);
        renewed!.Lease.ExpiresAt.Should().Be(_Now.AddMinutes(2).Add(_Lease)); // now (T+2m) + LeaseDuration
    }

    [Theory]
    [InlineData(JobStatus.InProgress, _NodeB)] // owned by another node -> cancel-on-loss
    [InlineData(JobStatus.Succeeded, _NodeA)] // terminalized
    [InlineData(JobStatus.Queued, _NodeA)] // #13: renewal slides a RUNNING lease only
    public async Task renew_time_job_lease_returns_zero_when_row_is_not_owned_and_running(
        JobStatus status,
        string owner
    )
    {
        var (provider, _) = _Create();
        var job = _TimeJob(status, owner, _Now.UtcDateTime.AddMinutes(1));
        await provider.AddTimeJobsAsync([job], AbortToken);

        (await provider.RenewTimeJobLeaseAsync(_Claimed(job), _NodeA, cancellationToken: AbortToken))
            .Should()
            .Be(JobLeaseRenewalResult.Lost);
    }

    [Fact]
    public async Task renew_time_job_lease_returns_zero_after_a_retry_reclaim_released_the_row()
    {
        // #5 invariant: no reclaim arm leaves (InProgress, Owner==original) true, so renewal can never resurrect a
        // reclaimed lease. After a Retry reclaim the row is Idle + ownerless, so the original owner renews 0 rows.
        var (provider, _) = _Create();
        var job = _TimeJob(JobStatus.InProgress, _NodeA, _Now.UtcDateTime.AddMinutes(-1), NodeDeathPolicy.Retry);
        await provider.AddTimeJobsAsync([job], AbortToken);

        (await provider.ReclaimStalledTimeJobsAsync(AbortToken)).Total.Should().Be(1);
        (await provider.RenewTimeJobLeaseAsync(_Claimed(job), _NodeA, cancellationToken: AbortToken))
            .Should()
            .Be(JobLeaseRenewalResult.Lost);
    }

    [Fact]
    public async Task queue_time_jobs_claims_the_job_tree_and_preserves_retry_counts()
    {
        var (provider, _) = _Create();
        var root = _TimeJob(JobStatus.Idle, owner: null, lockedUntil: null);
        root.ExecutionTime = _Now.UtcDateTime.AddMilliseconds(500);
        root.RetryCount = 2;
        var child = _Child(root.Id, retryCount: 3);
        var grandChild = _Child(child.Id, retryCount: 4);
        await provider.AddTimeJobsAsync([root, child, grandChild], AbortToken);
        var roots = (await provider.GetEarliestTimeJobsAsync(AbortToken)).Jobs;

        var claimed = (await provider.QueueTimeJobsAsync(roots, AbortToken).ToListAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Subject;

        claimed.RetryCount.Should().Be(2);
        var claimedChild = claimed.Children.Should().ContainSingle().Subject;
        claimedChild.RetryCount.Should().Be(3);
        claimedChild.Children.Should().ContainSingle().Which.RetryCount.Should().Be(4);

        Guid[] descendants = [child.Id, grandChild.Id];
        foreach (var id in descendants)
        {
            var stored = (await provider.GetTimeJobByIdAsync(id, AbortToken))!;
            stored.Lease.Holder.Should().Be(_NodeA);
            stored.Lease.ExpiresAt.Should().Be(_Now.Add(_Lease));
        }
    }

    [Fact]
    public async Task renewing_a_running_root_keeps_its_claimed_children_writable_past_the_claim_time_lease()
    {
        // A non-timed child waits Idle under the root's claim until the root ends. The root runs longer than one lease,
        // so the child's start and its skip must still find a live lease once the root's renewals carried it past the
        // claim-time deadline.
        var (provider, time) = _Create();
        var root = _TimeJob(JobStatus.Idle, owner: null, lockedUntil: null);
        var onSuccess = _Child(root.Id, runCondition: RunCondition.OnSuccess);
        var onFailure = _Child(root.Id, runCondition: RunCondition.OnFailure);
        var grandChild = _Child(onSuccess.Id);
        await provider.AddTimeJobsAsync([root, onSuccess, onFailure, grandChild], AbortToken);

        var claimed = (await provider.QueueTimedOutTimeJobsAsync(AbortToken).ToListAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        claimed.Id.Should().Be(root.Id);
        var rootRow = JobsLeaseTables.TimeJob(root.Id, claimed.Lease.Generation);
        (await provider.UpdateTimeJobsWithUnifiedContextAsync([rootRow], _State(JobStatus.InProgress), AbortToken))
            .Should()
            .Equal(root.Id);

        // Six minutes of renewals, each well inside the lease, as the executor's renewal loop does.
        for (var minute = 0; minute < 6; minute++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            (await provider.RenewTimeJobLeaseAsync(rootRow, _NodeA, cancellationToken: AbortToken))
                .Should()
                .Be(JobLeaseRenewalResult.Active);
        }

        var renewedRoot = await provider.GetTimeJobByIdAsync(root.Id, AbortToken);
        Guid[] subtreeIds = [onSuccess.Id, onFailure.Id, grandChild.Id];
        foreach (var id in subtreeIds)
        {
            var stored = await provider.GetTimeJobByIdAsync(id, AbortToken);
            stored!.Lease.ExpiresAt.Should().Be(renewedRoot!.Lease.ExpiresAt, "the root's renewal slides its subtree");
        }

        (
            await provider.UpdateTimeJobAsync(
                _State(JobStatus.Succeeded, _NodeA, root.Id, rootRow.Generation),
                AbortToken
            )
        )
            .Should()
            .Be(1);

        var onSuccessLease = (await provider.GetTimeJobByIdAsync(onSuccess.Id, AbortToken))!.Lease;
        var childStart = _State(JobStatus.InProgress, _NodeA, onSuccess.Id, onSuccessLease.Generation);
        (await provider.UpdateTimeJobAsync(childStart, AbortToken))
            .Should()
            .Be(1, "the child's start write must find its lease still current");
        (await provider.RenewTimeJobLeaseAsync(childStart.ClaimedRow!, _NodeA, cancellationToken: AbortToken))
            .Should()
            .Be(JobLeaseRenewalResult.Active);

        var onFailureLease = (await provider.GetTimeJobByIdAsync(onFailure.Id, AbortToken))!.Lease;
        (
            await provider.UpdateTimeJobsWithUnifiedContextAsync(
                [JobsLeaseTables.TimeJob(onFailure.Id, onFailureLease.Generation)],
                _State(JobStatus.Skipped),
                AbortToken
            )
        )
            .Should()
            .Equal([onFailure.Id], "the skip of the unmatched branch must find its lease still current");
    }

    [Fact]
    public async Task queue_timed_out_time_jobs_does_not_steal_a_live_main_scheduler_claim()
    {
        var (provider, time) = _Create();
        var job = _TimeJob(JobStatus.Idle, owner: null, lockedUntil: null);
        await provider.AddTimeJobsAsync([job], AbortToken);
        var stored = await provider.GetTimeJobByIdAsync(job.Id, AbortToken);
        _ = await provider
            .QueueTimeJobsAsync([new TimeJobEntity { Id = job.Id, UpdatedAt = stored!.UpdatedAt }], AbortToken)
            .ToListAsync(AbortToken);

        (await provider.QueueTimedOutTimeJobsAsync(AbortToken).ToListAsync(AbortToken)).Should().BeEmpty();

        time.Advance(_Lease.Add(TimeSpan.FromSeconds(1)));
        (await provider.QueueTimedOutTimeJobsAsync(AbortToken).ToListAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(job.Id);
    }

    // ── Stalled-job reclaim (lapsed-lease InProgress, per policy) ────────────────────────────────────────────

    [Fact]
    public async Task queue_timed_out_time_jobs_claims_the_job_tree()
    {
        var (provider, _) = _Create();
        var root = _TimeJob(JobStatus.Idle, owner: null, lockedUntil: null);
        var child = _Child(root.Id);
        var grandChild = _Child(child.Id);
        await provider.AddTimeJobsAsync([root, child, grandChild], AbortToken);

        var claimed = (await provider.QueueTimedOutTimeJobsAsync(AbortToken).ToListAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Subject;

        claimed.Id.Should().Be(root.Id);
        claimed.Status.Should().Be(JobStatus.Queued);
        var claimedChild = claimed.Children.Should().ContainSingle().Subject;
        claimedChild.Id.Should().Be(child.Id);
        claimedChild.Children.Should().ContainSingle().Which.Id.Should().Be(grandChild.Id);

        Guid[] descendants = [child.Id, grandChild.Id];
        foreach (var id in descendants)
        {
            var stored = (await provider.GetTimeJobByIdAsync(id, AbortToken))!;
            stored.Lease.Holder.Should().Be(_NodeA);
            stored.Lease.ExpiresAt.Should().Be(_Now.Add(_Lease));
        }

        var rootGeneration = (await provider.GetTimeJobByIdAsync(root.Id, AbortToken))!.Lease.Generation;
        (
            await provider.UpdateTimeJobsWithUnifiedContextAsync(
                [JobsLeaseTables.TimeJob(root.Id, rootGeneration)],
                _State(JobStatus.InProgress),
                AbortToken
            )
        )
            .Should()
            .Equal(root.Id);
        (await provider.GetTimeJobByIdAsync(root.Id, AbortToken))!.Status.Should().Be(JobStatus.InProgress);
    }

    [Theory]
    [InlineData(NodeDeathPolicy.Retry, JobStatus.Idle, null, null)]
    [InlineData(NodeDeathPolicy.MarkFailed, JobStatus.Failed, "Lease lapsed while running!", null)]
    [InlineData(NodeDeathPolicy.Skip, JobStatus.Skipped, null, "Lease lapsed while running!")]
    public async Task reclaim_stalled_time_jobs_applies_node_death_policy(
        NodeDeathPolicy policy,
        JobStatus expectedStatus,
        string? expectedException,
        string? expectedSkipReason
    )
    {
        var (provider, _) = _Create();
        var job = _TimeJob(JobStatus.InProgress, _NodeA, _Now.UtcDateTime.AddMinutes(-1), policy);
        await provider.AddTimeJobsAsync([job], AbortToken);

        (await provider.ReclaimStalledTimeJobsAsync(AbortToken)).Total.Should().Be(1);

        var reclaimed = (await provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        reclaimed.Status.Should().Be(expectedStatus);
        reclaimed.Lease.State.Should().NotBe(RowLeaseState.Active);
        if (expectedException is not null)
        {
            reclaimed.ExceptionMessage.Should().Be(expectedException);
        }

        if (expectedSkipReason is not null)
        {
            reclaimed.SkippedReason.Should().Be(expectedSkipReason);
        }
    }

    [Fact]
    public async Task reclaim_stalled_time_jobs_leaves_a_healthy_renewing_job_untouched()
    {
        var (provider, _) = _Create();
        var job = _TimeJob(JobStatus.InProgress, _NodeA, _Now.UtcDateTime.AddMinutes(10)); // valid future lease
        await provider.AddTimeJobsAsync([job], AbortToken);

        (await provider.ReclaimStalledTimeJobsAsync(AbortToken)).Total.Should().Be(0);
        var untouched = (await provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        untouched.Status.Should().Be(JobStatus.InProgress);
        untouched.Lease.Holder.Should().Be(_NodeA);
    }

    [Fact]
    public async Task reclaim_stalled_time_jobs_is_idempotent()
    {
        var (provider, _) = _Create();
        var job = _TimeJob(JobStatus.InProgress, _NodeA, _Now.UtcDateTime.AddMinutes(-1), NodeDeathPolicy.Retry);
        await provider.AddTimeJobsAsync([job], AbortToken);

        (await provider.ReclaimStalledTimeJobsAsync(AbortToken)).Total.Should().Be(1);
        (await provider.ReclaimStalledTimeJobsAsync(AbortToken)).Total.Should().Be(0); // already reclaimed -> no-op
    }

    // ── Node-death sweep defers InProgress to the lease ──────────────────────────────────────────────────────

    [Fact]
    public async Task dead_node_sweep_leaves_a_valid_lease_inprogress_row_to_the_lease()
    {
        var (provider, _) = _Create();
        var job = _TimeJob(JobStatus.InProgress, _NodeA, _Now.UtcDateTime.AddMinutes(10)); // still-valid lease
        await provider.AddTimeJobsAsync([job], AbortToken);

        (await provider.ReleaseDeadNodeTimeJobResourcesAsync(_NodeA, AbortToken)).Total.Should().Be(0);
        var row = (await provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        row.Status.Should().Be(JobStatus.InProgress);
        row.Lease.Holder.Should().Be(_NodeA);
    }

    [Fact]
    public async Task dead_node_sweep_reclaims_a_lapsed_lease_inprogress_row_per_policy()
    {
        var (provider, _) = _Create();
        var job = _TimeJob(JobStatus.InProgress, _NodeA, _Now.UtcDateTime.AddMinutes(-1), NodeDeathPolicy.Retry);
        await provider.AddTimeJobsAsync([job], AbortToken);

        (await provider.ReleaseDeadNodeTimeJobResourcesAsync(_NodeA, AbortToken)).Total.Should().Be(1);
        var row = (await provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        row.Status.Should().Be(JobStatus.Idle);
        row.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    [Fact]
    public async Task dead_node_sweep_reclaims_idle_and_queued_immediately_regardless_of_lease()
    {
        var (provider, _) = _Create();
        var idle = _TimeJob(JobStatus.Idle, _NodeA, _Now.UtcDateTime.AddMinutes(10));
        var queued = _TimeJob(JobStatus.Queued, _NodeA, _Now.UtcDateTime.AddMinutes(10));
        await provider.AddTimeJobsAsync([idle, queued], AbortToken);

        (await provider.ReleaseDeadNodeTimeJobResourcesAsync(_NodeA, AbortToken)).Total.Should().Be(2);
        (await provider.GetTimeJobByIdAsync(idle.Id, AbortToken))!.Lease.State.Should().NotBe(RowLeaseState.Active);
        (await provider.GetTimeJobByIdAsync(queued.Id, AbortToken))!.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    // ── Claim→start ownership recheck ────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(JobStatus.Queued, _NodeB, _NodeA, false, JobStatus.Queued)] // reclaimed by peer before start
    [InlineData(JobStatus.Queued, _NodeA, _NodeA, true, JobStatus.InProgress)] // still owned by live node
    [InlineData(JobStatus.InProgress, _NodeA, _NodeA, false, JobStatus.InProgress)] // already running
    [InlineData(JobStatus.Queued, "node-a@1", "node-a@1", false, JobStatus.Queued)] // claim owner is no longer live
    public async Task unified_context_update_stamps_inprogress_only_for_live_owned_queued_rows(
        JobStatus initialStatus,
        string rowOwner,
        string callerOwner,
        bool expectedStamped,
        JobStatus expectedStatus
    )
    {
        var (provider, _) = _Create(); // live identity is NodeA
        var job = _TimeJob(initialStatus, rowOwner, _Now.UtcDateTime.AddMinutes(1));
        await provider.AddTimeJobsAsync([job], AbortToken);

        var stampedIds = await provider.UpdateTimeJobsWithUnifiedContextAsync(
            [_Claimed(job)],
            _State(JobStatus.InProgress, callerOwner),
            AbortToken
        );

        if (expectedStamped)
        {
            stampedIds.Should().Equal(job.Id);
        }
        else
        {
            stampedIds.Should().BeEmpty();
        }

        var row = (await provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        row.Status.Should().Be(expectedStatus);
        row.Lease.Holder.Should().Be(rowOwner);
    }

    // ── Settling writes fence on the claim owner ─────────────────────────────────────────────────────────────
    // The in-memory store has no membership; its live identity is the configured node id. A row stamped with an
    // owner other than that id stands in for a run whose node identity is gone (left, fenced, or restarted).

    [Fact]
    public async Task completion_with_the_claim_owner_persists_when_it_is_no_longer_the_live_identity()
    {
        var (provider, _) = _Create(); // live identity is NodeA
        const string claimOwner = "node-a@1";
        var job = _TimeJob(JobStatus.InProgress, claimOwner, _Now.UtcDateTime.AddMinutes(1));
        await provider.AddTimeJobsAsync([job], AbortToken);

        var completion = _State(JobStatus.Succeeded, claimOwner, job.Id, _ClaimGeneration);

        (await provider.UpdateTimeJobAsync(completion, AbortToken)).Should().Be(1);
        (await provider.GetTimeJobByIdAsync(job.Id, AbortToken))!.Status.Should().Be(JobStatus.Succeeded);
    }

    [Fact]
    public async Task completion_with_the_claim_owner_matches_no_row_once_a_peer_reclaimed_it()
    {
        var (provider, _) = _Create();
        var released = _TimeJob(JobStatus.Idle, owner: null, lockedUntil: null);
        var reclaimed = _TimeJob(JobStatus.InProgress, _NodeB, _Now.UtcDateTime.AddMinutes(1));
        await provider.AddTimeJobsAsync([released, reclaimed], AbortToken);

        Guid[] ids = [released.Id, reclaimed.Id];
        foreach (var id in ids)
        {
            (await provider.UpdateTimeJobAsync(_State(JobStatus.Succeeded, _NodeA, id, _ClaimGeneration), AbortToken))
                .Should()
                .Be(0);
        }

        var releasedRow = (await provider.GetTimeJobByIdAsync(released.Id, AbortToken))!;
        releasedRow.Status.Should().Be(JobStatus.Idle);
        releasedRow.Lease.State.Should().NotBe(RowLeaseState.Active);
        var reclaimedRow = (await provider.GetTimeJobByIdAsync(reclaimed.Id, AbortToken))!;
        reclaimedRow.Status.Should().Be(JobStatus.InProgress);
        reclaimedRow.Lease.Holder.Should().Be(_NodeB);
    }

    [Fact]
    public async Task renewal_is_lost_when_the_claim_owner_is_no_longer_the_live_identity()
    {
        var (provider, _) = _Create(); // live identity is NodeA
        const string claimOwner = "node-a@1";
        var lease = _Now.UtcDateTime.AddMinutes(1);
        var job = _TimeJob(JobStatus.InProgress, claimOwner, lease);
        await provider.AddTimeJobsAsync([job], AbortToken);

        (await provider.RenewTimeJobLeaseAsync(_Claimed(job), claimOwner, cancellationToken: AbortToken))
            .Should()
            .Be(JobLeaseRenewalResult.Lost);

        var row = (await provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        row.Lease.ExpiresAt.Should().Be(new DateTimeOffset(lease));
        row.Lease.Holder.Should().Be(claimOwner);
    }

    // ── cron occurrence mirrors (renew + reclaim) ────────────────────────────────────────────────────────────

    private async Task<Guid> _SeedCronOccurrence(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> provider,
        JobStatus status,
        string? owner,
        DateTime? lockedUntil,
        NodeDeathPolicy policy = NodeDeathPolicy.Retry
    )
    {
        var cronJob = new FakeCronJob
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Expression = "* * * * *",
        };
        var occurrence = new CronJobOccurrenceEntity<FakeCronJob>
        {
            Id = Guid.NewGuid(),
            Status = status,
            Lease = TestLeases.Held(owner, lockedUntil, _GenerationHeldBy(owner)),
            OnNodeDeath = policy,
            ExecutionTime = _Now.UtcDateTime.AddMinutes(-2),
            CronJobId = cronJob.Id,
            CronJob = cronJob,
        };
        await provider.InsertCronJobsAsync([cronJob], AbortToken);
        await provider.InsertCronJobOccurrencesAsync([occurrence], AbortToken);
        return occurrence.Id;
    }

    [Fact]
    public async Task queue_timed_out_cron_jobs_does_not_steal_a_live_main_scheduler_claim()
    {
        var (provider, time) = _Create();
        var id = await _SeedCronOccurrence(provider, JobStatus.Queued, _NodeA, _Now.UtcDateTime.Add(_Lease));

        (await provider.QueueTimedOutCronJobOccurrencesAsync(AbortToken).ToListAsync(AbortToken)).Should().BeEmpty();

        time.Advance(_Lease.Add(TimeSpan.FromSeconds(1)));
        var claimed = (await provider.QueueTimedOutCronJobOccurrencesAsync(AbortToken).ToListAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Subject;

        claimed.Id.Should().Be(id);
        claimed.Status.Should().Be(JobStatus.Queued);

        (
            await provider.UpdateCronJobOccurrencesWithUnifiedContextAsync(
                [JobsLeaseTables.CronOccurrence(id, claimed.Lease.Generation)],
                _State(JobStatus.InProgress),
                AbortToken
            )
        )
            .Should()
            .Equal(id);
        (await _SingleOccurrenceAsync(provider, id)).Status.Should().Be(JobStatus.InProgress);
    }

    [Theory]
    [InlineData(JobStatus.InProgress, _NodeB)] // owner changed
    [InlineData(JobStatus.Queued, _NodeA)] // #13 (cron): renewal slides a RUNNING occurrence lease only
    public async Task renew_cron_job_occurrence_lease_returns_zero_when_row_is_not_owned_and_running(
        JobStatus status,
        string owner
    )
    {
        var (provider, _) = _Create();
        var id = await _SeedCronOccurrence(provider, status, owner, _Now.UtcDateTime.AddMinutes(1));

        (await provider.RenewCronJobOccurrenceLeaseAsync(_ClaimedOccurrence(id), _NodeA, AbortToken))
            .Should()
            .Be(JobLeaseRenewalResult.Lost);
    }

    [Fact]
    public async Task renew_time_job_lease_reports_durable_cancellation_in_the_same_call()
    {
        var (provider, time) = _Create();
        var job = _TimeJob(JobStatus.InProgress, _NodeA, _Now.UtcDateTime.AddMinutes(5));
        await provider.AddTimeJobsAsync([job], AbortToken);

        time.Advance(TimeSpan.FromMinutes(1));
        (await provider.RenewTimeJobLeaseAsync(_Claimed(job), _NodeA, slideDescendants: false, AbortToken))
            .Should()
            .Be(JobLeaseRenewalResult.Active);

        (await provider.RequestTimeJobCancellationAsync(job.Id, AbortToken)).Should().BeTrue();

        time.Advance(TimeSpan.FromMinutes(1));
        (await provider.RenewTimeJobLeaseAsync(_Claimed(job), _NodeA, slideDescendants: false, AbortToken))
            .Should()
            .Be(JobLeaseRenewalResult.Cancelled);
    }

    [Fact]
    public async Task renew_time_job_lease_skips_descendant_slide_when_slide_descendants_is_false()
    {
        var (provider, time) = _Create();
        var child = new FakeTimeJob
        {
            Id = Guid.NewGuid(),
            Function = "Child",
            Status = JobStatus.Idle,
            RunCondition = RunCondition.OnSuccess,
        };
        var root = new FakeTimeJob
        {
            Id = Guid.NewGuid(),
            Function = "Root",
            Status = JobStatus.Idle,
            ExecutionTime = _Now.UtcDateTime.AddSeconds(-1),
            Children = [child],
        };
        child.ParentId = root.Id;
        await provider.AddTimeJobsAsync([root], AbortToken);

        var claimed = (await provider.QueueTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        var rootRow = JobsLeaseTables.TimeJob(root.Id, claimed.Lease.Generation);
        var startState = _State(JobStatus.InProgress);
        (await provider.UpdateTimeJobsWithUnifiedContextAsync([rootRow], startState, AbortToken))
            .Should()
            .Equal(root.Id);

        var originalChildDeadline = (await provider.GetTimeJobByIdAsync(child.Id, AbortToken))!.Lease.ExpiresAt;

        time.Advance(TimeSpan.FromMinutes(2));
        (await provider.RenewTimeJobLeaseAsync(rootRow, _NodeA, slideDescendants: false, AbortToken))
            .Should()
            .Be(JobLeaseRenewalResult.Active);

        var rootDeadline = (await provider.GetTimeJobByIdAsync(root.Id, AbortToken))!.Lease.ExpiresAt;
        var childDeadline = (await provider.GetTimeJobByIdAsync(child.Id, AbortToken))!.Lease.ExpiresAt;
        rootDeadline.Should().BeAfter(originalChildDeadline!.Value);
        childDeadline.Should().Be(originalChildDeadline, "slideDescendants=false must skip sliding children");
    }

    [Theory]
    [InlineData(NodeDeathPolicy.Retry, JobStatus.Idle, null, null)]
    [InlineData(NodeDeathPolicy.MarkFailed, JobStatus.Failed, "Lease lapsed while running!", null)]
    [InlineData(NodeDeathPolicy.Skip, JobStatus.Skipped, null, "Lease lapsed while running!")]
    public async Task reclaim_stalled_cron_job_occurrences_applies_node_death_policy(
        NodeDeathPolicy policy,
        JobStatus expectedStatus,
        string? expectedException,
        string? expectedSkipReason
    )
    {
        // #23: cron mirrors of the time-job Retry, MarkFailed, and Skip reclaims.
        var (provider, _) = _Create();
        var id = await _SeedCronOccurrence(
            provider,
            JobStatus.InProgress,
            _NodeA,
            _Now.UtcDateTime.AddMinutes(-1),
            policy
        );

        (await provider.ReclaimStalledCronJobOccurrencesAsync(AbortToken)).Total.Should().Be(1);

        var row = await _SingleOccurrenceAsync(provider, id);
        row.Status.Should().Be(expectedStatus);
        row.Lease.State.Should().NotBe(RowLeaseState.Active);
        if (expectedException is not null)
        {
            row.ExceptionMessage.Should().Be(expectedException);
        }

        if (expectedSkipReason is not null)
        {
            row.SkippedReason.Should().Be(expectedSkipReason);
        }
    }

    [Fact]
    public async Task queue_cron_job_occurrences_re_queue_restamps_on_node_death_from_the_cron_definition()
    {
        // #464: re-queuing an existing occurrence re-stamps OnNodeDeath from the cron def (context), not the stored
        // value, so EF and in-memory agree and a mid-flight policy edit takes effect.
        var (provider, _) = _Create();
        var occId = await _SeedCronOccurrence(
            provider,
            JobStatus.Queued,
            _NodeA,
            _Now.UtcDateTime.AddMinutes(1),
            NodeDeathPolicy.Retry
        );

        var storedBeforeQueue = await _SingleOccurrenceAsync(provider, occId);
        var context = new JobManagerDispatchContext(storedBeforeQueue.CronJobId)
        {
            FunctionName = "fn",
            Expression = "* * * * *",
            OnNodeDeath = NodeDeathPolicy.Skip, // policy changed on the def since the occurrence was created
            NextCronOccurrence = new NextCronOccurrence(occId, _Now),
        };

        var yielded = await provider
            .QueueCronJobOccurrencesAsync((_Now.UtcDateTime.AddMinutes(-2), [context]), AbortToken)
            .ToListAsync(AbortToken);

        yielded.Should().ContainSingle().Which.OnNodeDeath.Should().Be(NodeDeathPolicy.Skip);
        (await _SingleOccurrenceAsync(provider, occId)).OnNodeDeath.Should().Be(NodeDeathPolicy.Skip);
    }

    // ── A lapsed claim that never started is reclaimable under every policy ─────────────────────────────────

    [Theory]
    [InlineData(NodeDeathPolicy.Retry, false)]
    [InlineData(NodeDeathPolicy.MarkFailed, false)]
    [InlineData(NodeDeathPolicy.Skip, false)]
    [InlineData(NodeDeathPolicy.Retry, true)]
    [InlineData(NodeDeathPolicy.MarkFailed, true)]
    [InlineData(NodeDeathPolicy.Skip, true)]
    public async Task lapsed_queued_row_of_another_owner_is_reclaimable_under_every_policy(
        NodeDeathPolicy policy,
        bool viaFallback
    )
    {
        var (provider, _) = _Create();
        var job = _TimeJob(JobStatus.Queued, _NodeB, _Now.UtcDateTime.AddMinutes(-1), policy);
        await provider.AddTimeJobsAsync([job], AbortToken);

        var claimed = viaFallback
            ? await provider.QueueTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken)
            : await provider.AcquireImmediateTimeJobsAsync([job.Id], AbortToken);

        claimed.Should().ContainSingle().Which.Lease.Holder.Should().Be(_NodeA);
    }

    [Theory]
    [InlineData(NodeDeathPolicy.MarkFailed)]
    [InlineData(NodeDeathPolicy.Skip)]
    public async Task acquire_leaves_a_live_queued_row_of_another_owner(NodeDeathPolicy policy)
    {
        var (provider, _) = _Create();
        var job = _TimeJob(JobStatus.Queued, _NodeB, _Now.UtcDateTime.AddMinutes(1), policy);
        await provider.AddTimeJobsAsync([job], AbortToken);

        (await provider.AcquireImmediateTimeJobsAsync([job.Id], AbortToken)).Should().BeEmpty();
    }
}
