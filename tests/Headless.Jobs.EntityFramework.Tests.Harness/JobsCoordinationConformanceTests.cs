// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-provider Jobs+Coordination conformance scenarios that must hold identically on every backend:
/// <list type="bullet">
/// <item>A durable node stamps work with its <c>node@incarnation</c> coordination owner.</item>
/// <item>The strict reclaim predicate touches only the dead incarnation's non-terminal rows.</item>
/// <item>reclaim is idempotent (a second pass affects zero rows).</item>
/// <item>A surviving node recovers a crashed node's work end-to-end via the coordination
/// <c>NodeLeft</c> event, with no Redis in the wiring.</item>
/// </list>
/// Each leaf derives a sealed class with <c>[Collection&lt;TFixture&gt;]</c> and re-declares the methods with
/// <c>[Fact]</c> so the runner discovers them per provider.
/// </summary>
public abstract partial class JobsCoordinationConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    protected TFixture Fixture => fixture;

    [Fact]
    public virtual async Task time_job_cancellation_is_atomic_durable_and_preserves_rejected_audit_state()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("cancellation-node", ct);
        var owner = host.OwnerTag;
        var persistence = host.Persistence;
        var (idleId, queuedId, inProgressId, terminalId) = (
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid()
        );
        var lockedUntil = FixedInstants.FarFutureUtc;

        await fixture.SeedTimeJobAsync(idleId, "cancel-idle", (int)JobStatus.Idle, owner, ct, lockedUntil: lockedUntil);
        await fixture.SeedTimeJobAsync(
            queuedId,
            "cancel-queued",
            (int)JobStatus.Queued,
            owner,
            ct,
            lockedUntil: lockedUntil
        );
        await fixture.SeedTimeJobAsync(
            inProgressId,
            "cancel-running",
            (int)JobStatus.InProgress,
            owner,
            ct,
            lockedUntil: lockedUntil
        );
        await fixture.SeedTimeJobAsync(
            terminalId,
            "cancel-terminal",
            (int)JobStatus.Succeeded,
            owner,
            ct,
            lockedUntil: lockedUntil
        );
        var terminalBefore = await persistence.GetTimeJobByIdAsync(terminalId, ct);

        (await persistence.IsTimeJobCancellationRequestedAsync(inProgressId, ct)).Should().BeFalse();
        (await persistence.IsTimeJobCancellationRequestedAsync(queuedId, ct)).Should().BeNull();
        (await persistence.RequestTimeJobCancellationAsync(idleId, ct)).Should().BeTrue();
        var queuedRequests = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => persistence.RequestTimeJobCancellationAsync(queuedId, ct))
        );
        (await persistence.RequestTimeJobCancellationAsync(inProgressId, ct)).Should().BeTrue();

        queuedRequests.Count(static accepted => accepted).Should().Be(1);
        (await persistence.RequestTimeJobCancellationAsync(queuedId, ct)).Should().BeFalse();
        (await persistence.RequestTimeJobCancellationAsync(terminalId, ct)).Should().BeFalse();
        (await persistence.RequestTimeJobCancellationAsync(Guid.NewGuid(), ct)).Should().BeFalse();
        (await persistence.IsTimeJobCancellationRequestedAsync(inProgressId, ct)).Should().BeTrue();
        (await persistence.IsTimeJobCancellationRequestedAsync(terminalId, ct)).Should().BeNull();

        var idle = await persistence.GetTimeJobByIdAsync(idleId, ct);
        idle!.Status.Should().Be(JobStatus.Cancelled);
        idle.CancelRequested.Should().BeTrue();
        idle.ExecutedAt.Should().NotBeNull();
        // Cancelling an idle row ends any lease it carried, so no holder can still write to it.
        idle.Lease.State.Should().Be(RowLeaseState.Revoked);

        foreach (
            var (id, expectedStatus) in new[] { (queuedId, JobStatus.Queued), (inProgressId, JobStatus.InProgress) }
        )
        {
            var active = (await persistence.GetTimeJobByIdAsync(id, ct))!;
            active.Status.Should().Be(expectedStatus);
            active.CancelRequested.Should().BeTrue();
            active.ExecutedAt.Should().BeNull();
            active.Lease.State.Should().Be(RowLeaseState.Active);
            active.Lease.Holder.Should().Be(owner);
            active.Lease.ExpiresAt.Should().NotBeNull();
        }

        var terminalAfter = await persistence.GetTimeJobByIdAsync(terminalId, ct);
        terminalAfter!.Status.Should().Be(JobStatus.Succeeded);
        terminalAfter.CancelRequested.Should().BeFalse();
        terminalAfter.Lease.Should().Be(terminalBefore!.Lease);
        terminalAfter.UpdatedAt.Should().Be(terminalBefore.UpdatedAt);
    }

    [Fact]
    public virtual async Task idle_parent_cancellation_applies_terminal_run_conditions_in_one_transaction()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("cancellation-chain", ct);
        var persistence = host.Persistence;
        var eligible = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "eligible-child",
            RunCondition = RunCondition.OnCancelled,
        };
        var rejectedGrandchild = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "rejected-grandchild",
            RunCondition = RunCondition.OnCancelled,
        };
        var rejected = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "rejected-child",
            RunCondition = RunCondition.OnSuccess,
            Children = [rejectedGrandchild],
        };
        var root = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cancelled-root",
            ExecutionTime = FixedInstants.FarFutureUtc,
            Children = [eligible, rejected],
        };
        (await persistence.AddTimeJobsAsync([root], ct)).Should().Be(4);
        (await persistence.RequestTimeJobCancellationAsync(root.Id, ct)).Should().BeTrue();

        (await persistence.GetTimeJobByIdAsync(root.Id, ct))!.Status.Should().Be(JobStatus.Cancelled);

        var released = (await persistence.GetTimeJobByIdAsync(eligible.Id, ct))!;
        released.Status.Should().Be(JobStatus.Idle);
        released.ExecutionTime.Should().NotBeNull();

        foreach (var skippedId in new[] { rejected.Id, rejectedGrandchild.Id })
        {
            var skipped = (await persistence.GetTimeJobByIdAsync(skippedId, ct))!;
            skipped.Status.Should().Be(JobStatus.Skipped);
            skipped.ExecutedAt.Should().NotBeNull();
        }
    }

    [Fact]
    public virtual async Task queued_job_is_stamped_with_the_node_incarnation_owner()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);

        // The gate registers during StartingAsync, which completes before StartAsync returns.
        host.Membership.Identity.Should().NotBeNull();
        var owner = host.OwnerTag;
        owner.Should().Contain("/node-a@");

        var jobId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(jobId, "Stamp_Sample", (int)JobStatus.Idle, ownerId: null, ct);

        // Fetch the row with its current UpdatedAt (QueueTimeJobsAsync uses optimistic concurrency on it), then stamp.
        var idle = await host.Persistence.GetTimeJobsAsync(x => x.Id == jobId, ct);
        idle.Should().ContainSingle();
        (await host.Persistence.QueueTimeJobsAsync(idle, ct).ToListAsync(ct)).Should().ContainSingle();

        (await fixture.ReadTimeJobAsync(jobId, ct)).Should().Be(((int)JobStatus.Queued, owner));
    }

    /// <summary>
    /// #469: relational claims stamp their lease from the database clock inside the claim statement. A node whose
    /// application clock is one hour slow must still persist a lease approximately one LeaseDuration ahead of DB time.
    /// </summary>
    [Fact]
    public virtual async Task queued_job_lease_uses_the_db_clock_not_a_skewed_claimant_clock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "node-skew",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromHours(-1), ct),
            cancellationToken: ct
        );
        var id = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(id, "DbClockClaim", (int)JobStatus.Idle, ownerId: null, ct);
        var idle = await host.Persistence.GetTimeJobsAsync(x => x.Id == id, ct);

        var beforeClaim = new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(ct));
        (await host.Persistence.QueueTimeJobsAsync(idle, ct).ToListAsync(ct)).Should().ContainSingle();
        var afterClaim = new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(ct));

        var lockedUntil = (await fixture.ReadTimeJobDetailAsync(id, ct)).Lease.ExpiresAt;
        lockedUntil.Should().NotBeNull();
        lockedUntil!.Value.Should().BeAfter(beforeClaim.AddMinutes(4));
        lockedUntil.Value.Should().BeBefore(afterClaim.AddMinutes(6));
    }

    /// <summary>
    /// Portable EF claims must return the exact timestamps stamped by the database, even when the application clock is
    /// skewed. The mixed new/existing cron batch also pins input-order preservation after new occurrences are claimed in
    /// one database update.
    /// </summary>
    [Fact]
    public virtual async Task portable_claim_results_return_database_timestamps_and_batch_new_crons()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "portable-skew",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromHours(-1), ct),
            useNativeClaims: false,
            cancellationToken: ct
        );
        var persistence = host.Persistence;

        var directTimeJobId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(directTimeJobId, "PortableDirectTime", (int)JobStatus.Idle, ownerId: null, ct);
        var directCandidate = await persistence.GetTimeJobsAsync(x => x.Id == directTimeJobId, ct);
        var directTimeClaim = (await persistence.QueueTimeJobsAsync(directCandidate, ct).ToArrayAsync(ct))
            .Should()
            .ContainSingle()
            .Which;
        _AssertClaimTimestamps(
            directTimeClaim.Lease.ExpiresAt,
            directTimeClaim.UpdatedAt,
            await fixture.ReadTimeJobClaimTimestampsAsync(directTimeJobId, ct)
        );

        var fallbackTimeJob = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "PortableFallbackTime",
            ExecutionTime = FixedInstants.LongPastUtc,
        };
        await persistence.AddTimeJobsAsync([fallbackTimeJob], ct);
        var fallbackTimeClaim = (await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct))
            .Should()
            .ContainSingle()
            .Which;
        _AssertClaimTimestamps(
            fallbackTimeClaim.Lease.ExpiresAt,
            fallbackTimeClaim.UpdatedAt,
            await fixture.ReadTimeJobClaimTimestampsAsync(fallbackTimeJob.Id, ct)
        );

        var executionTime = (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(1);
        var (newCronId1, existingCronId, newCronId2) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedCronJobAsync(newCronId1, "PortableNewCron1", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronJobAsync(existingCronId, "PortableExistingCron", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronJobAsync(newCronId2, "PortableNewCron2", "* * * * *", NodeDeathPolicy.Retry, ct);

        var existingOccurrenceId = Guid.NewGuid();
        var existingCreatedAt = FixedInstants.LongPast;
        await fixture.SeedCronOccurrenceAsync(
            existingOccurrenceId,
            existingCronId,
            (int)JobStatus.Idle,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            executionTime,
            ct
        );

        JobManagerDispatchContext[] cronContexts =
        [
            new(newCronId1) { FunctionName = "PortableNewCron1", Expression = "* * * * *" },
            new(existingCronId)
            {
                FunctionName = "PortableExistingCron",
                Expression = "* * * * *",
                NextCronOccurrence = new NextCronOccurrence(existingOccurrenceId, existingCreatedAt),
            },
            new(newCronId2) { FunctionName = "PortableNewCron2", Expression = "* * * * *" },
        ];
        var directCronClaims = await persistence
            .QueueCronJobOccurrencesAsync((executionTime, cronContexts), ct)
            .ToArrayAsync(ct);

        directCronClaims.Select(x => x.CronJobId).Should().Equal(newCronId1, existingCronId, newCronId2);
        foreach (var claim in directCronClaims)
        {
            _AssertClaimTimestamps(
                claim.Lease.ExpiresAt,
                claim.UpdatedAt,
                await fixture.ReadCronOccurrenceClaimTimestampsAsync(claim.Id, ct)
            );
        }

        var (fallbackCronId, fallbackOccurrenceId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedCronJobAsync(fallbackCronId, "PortableFallbackCron", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            fallbackOccurrenceId,
            fallbackCronId,
            (int)JobStatus.Idle,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            FixedInstants.LongPastUtc,
            ct
        );
        var fallbackCronClaim = (await persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct))
            .Should()
            .ContainSingle()
            .Which;
        _AssertClaimTimestamps(
            fallbackCronClaim.Lease.ExpiresAt,
            fallbackCronClaim.UpdatedAt,
            await fixture.ReadCronOccurrenceClaimTimestampsAsync(fallbackOccurrenceId, ct)
        );

        var storeNow = new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(ct));
        directTimeClaim.UpdatedAt.Should().BeAfter(storeNow.AddMinutes(-1));
        directTimeClaim.Lease.ExpiresAt.Should().BeAfter(storeNow.AddMinutes(4));
    }

    /// <summary>
    /// #469: a fast application clock must not make a still-valid foreign lease eligible in either native fallback
    /// time-job claiming or native existing-cron claiming. Both predicates are evaluated against the database clock.
    /// </summary>
    [Fact]
    public virtual async Task native_claim_eligibility_uses_the_db_clock_not_a_fast_application_clock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "node-fast",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromHours(1), ct),
            cancellationToken: ct
        );
        var validUntil = (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(30);
        var timeJobId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(
            timeJobId,
            "DbClockFallbackEligibility",
            (int)JobStatus.Queued,
            "foreign@1",
            ct,
            lockedUntil: validUntil
        );

        var (cronId, occurrenceId) = (Guid.NewGuid(), Guid.NewGuid());
        var executionTime = FixedInstants.LongPastUtc;
        await fixture.SeedCronJobAsync(cronId, "DbClockCronEligibility", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.Queued,
            "foreign@2",
            NodeDeathPolicy.Retry,
            validUntil,
            executionTime,
            ct
        );

        var persistence = host.Persistence;
        (await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct)).Should().BeEmpty();

        var cronContext = new JobManagerDispatchContext(cronId)
        {
            FunctionName = "DbClockCronEligibility",
            Expression = "* * * * *",
            OnNodeDeath = NodeDeathPolicy.Retry,
            NextCronOccurrence = new NextCronOccurrence(occurrenceId, FixedInstants.LongPast),
        };
        (await persistence.QueueCronJobOccurrencesAsync((executionTime, [cronContext]), ct).ToArrayAsync(ct))
            .Should()
            .BeEmpty();

        (await fixture.ReadTimeJobAsync(timeJobId, ct)).ActiveHolder.Should().Be("foreign@1");
        (await fixture.ReadCronOccurrenceAsync(occurrenceId, ct)).ActiveHolder.Should().Be("foreign@2");
    }

    [Fact]
    public virtual async Task reclaim_touches_only_the_dead_incarnations_non_terminal_rows()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        const string dead = "node-a@5";

        var reclaimedId = Guid.NewGuid(); // dead owner, Queued (Retry) -> released back to Idle
        var retryInFlightId = Guid.NewGuid(); // dead owner, InProgress + Retry -> released back to Idle (#315)
        var terminalId = Guid.NewGuid(); // dead owner, Succeeded -> untouched (terminal)
        var unownedId = Guid.NewGuid(); // no owner, Idle -> untouched
        var otherIncarnationId = Guid.NewGuid(); // node-a@6, Queued -> untouched (different incarnation)

        await fixture.SeedTimeJobAsync(reclaimedId, "Reclaimed", (int)JobStatus.Queued, dead, ct);
        // #316: a dead node's InProgress row is reclaimed by the sweep only once its lease has lapsed.
        await fixture.SeedTimeJobAsync(
            retryInFlightId,
            "RetryInFlight",
            (int)JobStatus.InProgress,
            dead,
            ct,
            lockedUntil: FixedInstants.LongPastUtc
        );
        await fixture.SeedTimeJobAsync(terminalId, "Terminal", (int)JobStatus.Succeeded, dead, ct);
        await fixture.SeedTimeJobAsync(unownedId, "Unowned", (int)JobStatus.Idle, ownerId: null, ct);
        await fixture.SeedTimeJobAsync(otherIncarnationId, "Other", (int)JobStatus.Queued, "node-a@6", ct);

        // One Queued row + one InProgress-Retry row, both released back to Idle (default policy is Retry).
        (await host.Persistence.ReleaseDeadNodeTimeJobResourcesAsync(dead, ct))
            .Should()
            .Be(new JobReclaimCounts { Released = 2 });

        (await fixture.ReadTimeJobAsync(reclaimedId, ct)).Should().Be(((int)JobStatus.Idle, null));
        (await fixture.ReadTimeJobAsync(retryInFlightId, ct)).Should().Be(((int)JobStatus.Idle, null));
        // The settled row keeps the lease its run ended: same state, same holder.
        var (terminalStatus, terminalLease, _, _) = await fixture.ReadTimeJobDetailAsync(terminalId, ct);
        terminalStatus.Should().Be((int)JobStatus.Succeeded);
        terminalLease.State.Should().Be(RowLeaseState.Settled);
        terminalLease.Holder.Should().Be(dead);
        (await fixture.ReadTimeJobAsync(unownedId, ct)).Should().Be(((int)JobStatus.Idle, null));
        (await fixture.ReadTimeJobAsync(otherIncarnationId, ct)).Should().Be(((int)JobStatus.Queued, "node-a@6"));
    }

    [Theory]
    [InlineData(NodeDeathPolicy.MarkFailed, JobStatus.Failed)]
    [InlineData(NodeDeathPolicy.Skip, JobStatus.Skipped)]
    public virtual async Task dead_node_terminal_policy_transitions_in_flight_row(
        NodeDeathPolicy policy,
        JobStatus expectedStatus
    )
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        const string dead = "node-a@5";
        var id = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(
            id,
            policy.ToString(),
            (int)JobStatus.InProgress,
            dead,
            ct,
            policy,
            lockedUntil: FixedInstants.LongPastUtc
        );

        var affected = await host.Persistence.ReleaseDeadNodeTimeJobResourcesAsync(dead, ct);

        // Terminal policy transitions the in-flight row without retrying, retaining owner for audit, ending the lease,
        // and stamping the node-death reason in ExceptionMessage (MarkFailed) or SkippedReason (Skip).
        var expectedCounts =
            policy == NodeDeathPolicy.MarkFailed
                ? new JobReclaimCounts { MarkedFailed = 1 }
                : new JobReclaimCounts { Skipped = 1 };
        affected.Should().Be(expectedCounts);

        var (status, lease, exceptionMessage, skippedReason) = await fixture.ReadTimeJobDetailAsync(id, ct);
        status.Should().Be((int)expectedStatus);
        lease.Holder.Should().Be(dead);
        lease.State.Should().NotBe(RowLeaseState.Active);
        (policy == NodeDeathPolicy.MarkFailed ? exceptionMessage : skippedReason).Should().Be("Node is not alive!");
    }

    /// <summary>
    /// #5 completion fence: a completion write must touch only a non-terminal row still owned by the writer.
    /// Protects against a falsely-dead-but-alive node clobbering the dead-node sweep's terminal transition
    /// (owner retained on MarkFailed/Skip) or completing a row the sweep released and another node re-claimed.
    /// </summary>
    [Fact]
    public virtual async Task completion_is_fenced_on_ownership_and_non_terminal_status()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        var persistence = host.Persistence;

        // (a) Non-terminal row a different owner took over at the next generation — a late completion from the
        // writer, still on the earlier generation, must not win.
        var foreignId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(foreignId, "foreign", (int)JobStatus.InProgress, "other-node@9", ct);
        await fixture.OverwriteLeaseAsync(
            fixture.QualifiedTimeJobsTable,
            foreignId,
            new RowLeaseSnapshot(2, RowLeaseState.Active, FixedInstants.FarFuture, "other-node@9", 1),
            ct
        );

        // (b) Already-terminal row (e.g. swept to Failed) — a late completion must not resurrect/overwrite it.
        var terminalId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(terminalId, "terminal", (int)JobStatus.Failed, "node-a@5", ct);
        // A sweep revokes the lease it ends. A settled lease would not do here: a retried settlement of the same
        // generation reports success, so only a lease something else ended refuses the late completion.
        await fixture.OverwriteLeaseAsync(
            fixture.QualifiedTimeJobsTable,
            terminalId,
            new RowLeaseSnapshot(1, RowLeaseState.Revoked, FixedInstants.LongPast, "node-a@5", 0),
            ct
        );

        // Both completions claim as "node-a@5" at generation 1: the foreign row fails the generation arm, the
        // terminal row the lease-state arm (the sweep ended its lease).
        (await persistence.UpdateTimeJobAsync(_CompletionState(foreignId, "foreign", "node-a@5"), ct)).Should().Be(0);
        (await persistence.UpdateTimeJobAsync(_CompletionState(terminalId, "terminal", "node-a@5"), ct)).Should().Be(0);

        // Neither row was mutated by the fenced completion.
        (await fixture.ReadTimeJobAsync(foreignId, ct)).Should().Be(((int)JobStatus.InProgress, "other-node@9"));
        var (terminalStatus, terminalLease, _, _) = await fixture.ReadTimeJobDetailAsync(terminalId, ct);
        terminalStatus.Should().Be((int)JobStatus.Failed);
        terminalLease.Holder.Should().Be("node-a@5");
    }

    /// <summary>
    /// #315 cron propagation: a cron job's node-death policy must flow onto every generated occurrence. The
    /// manager carries the policy on the queue context; the provider stamps and persists it on the new occurrence.
    /// </summary>
    [Fact]
    public virtual async Task cron_occurrence_is_stamped_with_the_node_death_policy()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "cron-skip", "* * * * *", NodeDeathPolicy.Skip, ct);

        // The context mirrors what the manager builds from the cron entity (OnNodeDeath copied off the cron).
        var context = new JobManagerDispatchContext(cronId)
        {
            FunctionName = "cron-skip",
            Expression = "* * * * *",
            OnNodeDeath = NodeDeathPolicy.Skip,
        };

        var occurrences = await host
            .Persistence.QueueCronJobOccurrencesAsync((FixedInstants.FarFutureUtc, [context]), ct)
            .ToListAsync(ct);

        occurrences.Should().ContainSingle().Which.OnNodeDeath.Should().Be(NodeDeathPolicy.Skip);
    }

    [Fact]
    public virtual async Task reclaim_is_idempotent_a_second_pass_affects_zero_rows()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        const string dead = "node-a@5";
        await fixture.SeedTimeJobAsync(Guid.NewGuid(), "A", (int)JobStatus.Queued, dead, ct);
        // #316: InProgress reclaim defers to the lease — seed a lapsed lease so the row is swept this pass.
        await fixture.SeedTimeJobAsync(
            Guid.NewGuid(),
            "B",
            (int)JobStatus.InProgress,
            dead,
            ct,
            lockedUntil: FixedInstants.LongPastUtc
        );

        (await host.Persistence.ReleaseDeadNodeTimeJobResourcesAsync(dead, ct)).Total.Should().Be(2);
        (await host.Persistence.ReleaseDeadNodeTimeJobResourcesAsync(dead, ct)).Total.Should().Be(0);
    }

    [Fact]
    public virtual async Task surviving_node_recovers_a_crashed_nodes_work_via_node_left_event()
    {
        var ct = AbortToken;
        // Two nodes in one cluster. No Redis anywhere in the wiring — recovery flows purely through the
        // coordination NodeLeft event into the Jobs MembershipRecoveryBridge.
        await using var hostA = await fixture.StartHostAsync("node-a", fastMembership: true, cancellationToken: ct);
        await using var hostB = await fixture.StartPeerHostAsync("node-b", fastMembership: true, cancellationToken: ct);

        // A row A is mid-flight on when it crashes.
        var jobId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(jobId, "InFlight", (int)JobStatus.Queued, hostA.OwnerTag, ct);

        // Crash A: stopping the host ages out its liveness, so B classifies A as dead and emits NodeLeft(A).
        await hostA.StopAsync(ct);
        await hostA.DisposeAsync();

        // B's bridge should reclaim A's Queued row back to Idle. NodeLeft fires shortly after DeadThreshold.
        await Eventually.UntilAsync(
            probeCt => fixture.ReadTimeJobAsync(jobId, probeCt),
            row => row == ((int)JobStatus.Idle, null),
            timeout: TimeSpan.FromSeconds(20),
            interval: TimeSpan.FromMilliseconds(250),
            cancellationToken: ct
        );
    }

    /// <summary>
    /// #316: a running job slides its own lease forward, fenced on ownership + non-terminal status. A row
    /// owned by another node renews zero rows (the cancel-on-loss signal).
    /// </summary>
    [Fact]
    public virtual async Task running_job_renews_its_own_lease_but_a_lost_lease_renews_zero_rows()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        var owner = host.OwnerTag;
        var seededLease = (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(1);
        var (ownedId, foreignId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedTimeJobAsync(
            ownedId,
            "Owned",
            (int)JobStatus.InProgress,
            owner,
            ct,
            lockedUntil: seededLease
        );
        await fixture.SeedTimeJobAsync(
            foreignId,
            "Foreign",
            (int)JobStatus.InProgress,
            "other-node@9",
            ct,
            lockedUntil: seededLease
        );
        // The fence is the generation, so the other node holds the row at a later one than this run's claim.
        await fixture.OverwriteLeaseAsync(
            fixture.QualifiedTimeJobsTable,
            foreignId,
            new RowLeaseSnapshot(
                2,
                RowLeaseState.Active,
                new DateTimeOffset(seededLease, TimeSpan.Zero),
                "other-node@9",
                1
            ),
            ct
        );

        (
            await host.Persistence.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(ownedId, 1),
                owner,
                cancellationToken: ct
            )
        )
            .Should()
            .Be(JobLeaseRenewalResult.Active);
        (
            await host.Persistence.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(foreignId, 1),
                owner,
                cancellationToken: ct
            )
        )
            .Should()
            .Be(JobLeaseRenewalResult.Lost); // lease lost -> cancel-on-loss

        var (ownedStatus, ownedLease, _, _) = await fixture.ReadTimeJobDetailAsync(ownedId, ct);
        ownedStatus.Should().Be((int)JobStatus.InProgress);
        ownedLease.ExpiresAt.Should().NotBeNull();
        ownedLease.ExpiresAt!.Value.Should().BeAfter(new DateTimeOffset(seededLease, TimeSpan.Zero)); // lease slid forward

        // The foreign row was not renewed: its lease is unchanged.
        (await fixture.ReadTimeJobDetailAsync(foreignId, ct))
            .Lease.ExpiresAt.Should()
            .BeCloseTo(new DateTimeOffset(seededLease, TimeSpan.Zero), TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Renewal extends ownership, so a node with no live identity (it left membership or passed its self-fence
    /// deadline) cannot renew even a row still stamped with its claim owner: the renewal reports the lease lost and
    /// touches no row, leaving the row for a peer to reclaim.
    /// </summary>
    [Fact]
    public virtual async Task renewal_is_lost_and_touches_no_row_when_the_node_identity_is_gone()
    {
        var ct = AbortToken;
        // No StartAsync: coordination membership is not established, so the node has no live identity.
        await using var host = await fixture.StartHostAsync("node-a", start: false, cancellationToken: ct);

        const string claimOwner = "node-a@1";
        var lease = FixedInstants.FarFutureUtc;
        var timeJobId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(timeJobId, "Job", (int)JobStatus.InProgress, claimOwner, ct, lockedUntil: lease);

        var (cronId, occurrenceId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedCronJobAsync(cronId, "Cron", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.InProgress,
            claimOwner,
            NodeDeathPolicy.Retry,
            lease,
            FixedInstants.LongPastUtc,
            ct
        );

        (
            await host.Persistence.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(timeJobId, 1),
                claimOwner,
                cancellationToken: ct
            )
        )
            .Should()
            .Be(JobLeaseRenewalResult.Lost);
        (
            await host.Persistence.RenewCronJobOccurrenceLeaseAsync(
                JobsLeaseTables.CronOccurrence(occurrenceId, 1),
                claimOwner,
                ct
            )
        )
            .Should()
            .Be(JobLeaseRenewalResult.Lost);

        var (status, timeJobLease, _, _) = await fixture.ReadTimeJobDetailAsync(timeJobId, ct);
        status.Should().Be((int)JobStatus.InProgress);
        timeJobLease.Holder.Should().Be(claimOwner);
        timeJobLease.ExpiresAt.Should().BeCloseTo(new DateTimeOffset(lease, TimeSpan.Zero), TimeSpan.FromSeconds(5));

        var occurrenceLease = await fixture.ReadCronOccurrenceClaimAsync(occurrenceId, ct);
        occurrenceLease.Holder.Should().Be(claimOwner);
        occurrenceLease.ExpiresAt.Should().BeCloseTo(new DateTimeOffset(lease, TimeSpan.Zero), TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// A restarted process is a new incarnation. Its live identity differs from the owner a predecessor stamped, so
    /// renewing under that older claim owner reports the lease lost and leaves the row as it was, even though the row
    /// still carries the claim owner.
    /// </summary>
    [Fact]
    public virtual async Task renewal_is_lost_when_the_live_identity_is_a_newer_incarnation_than_the_claim_owner()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        const string staleOwner = "node-a@0";
        host.OwnerTag.Should().NotBe(staleOwner);

        var id = Guid.NewGuid();
        var lease = FixedInstants.FarFutureUtc;
        await fixture.SeedTimeJobAsync(id, "Job", (int)JobStatus.InProgress, staleOwner, ct, lockedUntil: lease);

        (
            await host.Persistence.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(id, 1),
                staleOwner,
                cancellationToken: ct
            )
        )
            .Should()
            .Be(JobLeaseRenewalResult.Lost);

        var (status, rowLease, _, _) = await fixture.ReadTimeJobDetailAsync(id, ct);
        status.Should().Be((int)JobStatus.InProgress);
        rowLease.Holder.Should().Be(staleOwner);
        rowLease.ExpiresAt.Should().BeCloseTo(new DateTimeOffset(lease, TimeSpan.Zero), TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// A chain descendant runs under its root's claim. The claim's projection of the descendant carries no owner, so
    /// the descendant settles through the root's claim owner, and its completion persists.
    /// </summary>
    [Fact]
    public virtual async Task chain_child_completion_uses_the_root_claim_owner()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        var manager = host.Services.GetRequiredService<IInternalJobManager>();
        var child = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "child",
            RunCondition = RunCondition.OnSuccess,
        };
        var root = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "root",
            ExecutionTime = FixedInstants.LongPastUtc,
            Children = [child],
        };
        await host.Persistence.AddTimeJobsAsync([root], ct);

        var claimed = await manager.RunTimedOutTickers(ct);

        var rootContext = claimed.Should().ContainSingle(x => x.JobId == root.Id).Subject;
        var childContext = rootContext.TimeJobChildren.Should().ContainSingle().Subject;
        childContext.SetProperty(x => x.Status, JobStatus.Succeeded);

        (await manager.UpdateTickerAsync(childContext, ct)).Should().Be(1);
        (await fixture.ReadTimeJobAsync(child.Id, ct)).Status.Should().Be((int)JobStatus.Succeeded);
    }

    /// <summary>
    /// A run that finishes after its node left membership (or passed its self-fence deadline) still records its
    /// outcome while no peer has reclaimed the row: completion fences on the owner that claimed the row, not on the
    /// node's live identity, which is gone by then.
    /// </summary>
    [Fact]
    public virtual async Task completion_with_the_claim_owner_persists_after_the_node_identity_is_gone()
    {
        var ct = AbortToken;
        // No StartAsync: the node has no live identity, which is the state after LeaveAsync or the self-fence.
        await using var host = await fixture.StartHostAsync("node-a", start: false, cancellationToken: ct);
        const string claimOwner = "node-a@1";
        var persistence = host.Persistence;

        var timeJobId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(
            timeJobId,
            "Job",
            (int)JobStatus.InProgress,
            claimOwner,
            ct,
            lockedUntil: FixedInstants.FarFutureUtc
        );

        var (cronId, occurrenceId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedCronJobAsync(cronId, "Cron", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.InProgress,
            claimOwner,
            NodeDeathPolicy.Retry,
            FixedInstants.FarFutureUtc,
            FixedInstants.LongPastUtc,
            ct
        );

        (await persistence.UpdateTimeJobAsync(_CompletionState(timeJobId, "Job", claimOwner), ct)).Should().Be(1);
        (
            await persistence.UpdateCronJobOccurrenceAsync(
                _CompletionState(occurrenceId, "Cron", claimOwner, JobType.CronJobOccurrence),
                ct
            )
        )
            .Should()
            .Be(1);

        (await fixture.ReadTimeJobAsync(timeJobId, ct)).Status.Should().Be((int)JobStatus.Succeeded);
        (await fixture.ReadCronOccurrenceAsync(occurrenceId, ct)).Status.Should().Be((int)JobStatus.Succeeded);
    }

    /// <summary>
    /// Once a peer reclaimed the row, a late completion from the former owner matches nothing: neither the released
    /// row (owner cleared) nor the row a peer claimed again is touched.
    /// </summary>
    [Fact]
    public virtual async Task completion_with_the_claim_owner_matches_no_row_once_a_peer_reclaimed_it()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", start: false, cancellationToken: ct);
        const string claimOwner = "node-a@1";
        var (releasedId, reclaimedId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedTimeJobAsync(releasedId, "Released", (int)JobStatus.Idle, ownerId: null, ct);
        await fixture.SeedTimeJobAsync(reclaimedId, "Reclaimed", (int)JobStatus.InProgress, "node-b@1", ct);
        // The peer's reclaim drew the next generation; the former owner's attempt held generation 1.
        await fixture.OverwriteLeaseAsync(
            fixture.QualifiedTimeJobsTable,
            reclaimedId,
            new RowLeaseSnapshot(2, RowLeaseState.Active, FixedInstants.FarFuture, "node-b@1", 1),
            ct
        );

        foreach (var id in new[] { releasedId, reclaimedId })
        {
            (await host.Persistence.UpdateTimeJobAsync(_CompletionState(id, "Job", claimOwner), ct)).Should().Be(0);
        }

        (await fixture.ReadTimeJobAsync(releasedId, ct)).Should().Be(((int)JobStatus.Idle, (string?)null));
        (await fixture.ReadTimeJobAsync(reclaimedId, ct)).Should().Be(((int)JobStatus.InProgress, "node-b@1"));
    }

    /// <summary>
    /// Admission (<c>Queued → InProgress</c>) starts ownership, so it needs the live identity to equal the claim
    /// owner. After the node left membership it affects no row and the claim stays <c>Queued</c> for release or
    /// reclaim.
    /// </summary>
    [Fact]
    public virtual async Task admission_affects_no_row_after_the_node_identity_is_gone()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", start: false, cancellationToken: ct);
        const string claimOwner = "node-a@1";
        var persistence = host.Persistence;

        var timeJobId = Guid.NewGuid();
        // A live lease, so the identity check alone is what refuses the admission.
        await fixture.SeedTimeJobAsync(
            timeJobId,
            "Job",
            (int)JobStatus.Queued,
            claimOwner,
            ct,
            lockedUntil: FixedInstants.FarFutureUtc
        );

        var (cronId, occurrenceId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedCronJobAsync(cronId, "Cron", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.Queued,
            claimOwner,
            NodeDeathPolicy.Retry,
            FixedInstants.FarFutureUtc,
            FixedInstants.LongPastUtc,
            ct
        );

        var start = new JobExecutionState { FunctionName = string.Empty, ClaimOwner = claimOwner }.SetProperty(
            x => x.Status,
            JobStatus.InProgress
        );

        (await persistence.UpdateTimeJobsWithUnifiedContextAsync([JobsLeaseTables.TimeJob(timeJobId, 1)], start, ct))
            .Should()
            .BeEmpty();
        (
            await persistence.UpdateCronJobOccurrencesWithUnifiedContextAsync(
                [JobsLeaseTables.CronOccurrence(occurrenceId, 1)],
                start,
                ct
            )
        )
            .Should()
            .BeEmpty();

        (await fixture.ReadTimeJobAsync(timeJobId, ct)).Should().Be(((int)JobStatus.Queued, claimOwner));
        (await fixture.ReadCronOccurrenceAsync(occurrenceId, ct)).Should().Be(((int)JobStatus.Queued, claimOwner));
    }

    /// <summary>
    /// #316: a job stuck InProgress whose lease lapsed is reclaimed per OnNodeDeath, independent of node death.
    /// A healthy (future-lease) row is untouched, and a second pass is idempotent.
    /// </summary>
    [Fact]
    public virtual async Task stalled_lapsed_lease_inprogress_rows_are_reclaimed_per_policy()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        const string owner = "node-a@5"; // still the live node from the sweep's view — only the lease lapsed
        var lapsed = FixedInstants.LongPastUtc;
        var future = FixedInstants.FarFutureUtc;
        var (retryId, failId, skipId, healthyId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await fixture.SeedTimeJobAsync(
            retryId,
            "Retry",
            (int)JobStatus.InProgress,
            owner,
            ct,
            NodeDeathPolicy.Retry,
            lapsed
        );
        await fixture.SeedTimeJobAsync(
            failId,
            "Fail",
            (int)JobStatus.InProgress,
            owner,
            ct,
            NodeDeathPolicy.MarkFailed,
            lapsed
        );
        await fixture.SeedTimeJobAsync(
            skipId,
            "Skip",
            (int)JobStatus.InProgress,
            owner,
            ct,
            NodeDeathPolicy.Skip,
            lapsed
        );
        await fixture.SeedTimeJobAsync(
            healthyId,
            "Healthy",
            (int)JobStatus.InProgress,
            owner,
            ct,
            NodeDeathPolicy.Retry,
            future
        );

        (await host.Persistence.ReclaimStalledTimeJobsAsync(ct))
            .Should()
            .Be(
                new JobReclaimCounts
                {
                    Released = 1,
                    MarkedFailed = 1,
                    Skipped = 1,
                },
                "one row per policy lapsed"
            );

        (await fixture.ReadTimeJobAsync(retryId, ct)).Should().Be(((int)JobStatus.Idle, null));

        // Crash-durable budget: the reclaimed row was a STARTED attempt, so the reclaim consumes one
        // retry-budget unit — without this a host-killing handler re-runs forever with a fresh budget.
        (await fixture.ReadTimeJobRetryCountAsync(retryId, ct))
            .Should()
            .Be(1, "a started attempt lost to a lapsed lease consumes one retry-budget unit");

        var (failStatus, failLease, failExceptionMessage, _) = await fixture.ReadTimeJobDetailAsync(failId, ct);
        failStatus.Should().Be((int)JobStatus.Failed);
        failLease.Holder.Should().Be(owner);
        failLease.State.Should().NotBe(RowLeaseState.Active);
        failExceptionMessage.Should().Be("Lease lapsed while running!");

        var (skipStatus, skipLease, _, skipSkippedReason) = await fixture.ReadTimeJobDetailAsync(skipId, ct);
        skipStatus.Should().Be((int)JobStatus.Skipped);
        skipLease.State.Should().NotBe(RowLeaseState.Active);
        skipSkippedReason.Should().Be("Lease lapsed while running!");

        // Healthy renewing job (future lease) is untouched; second pass is idempotent.
        (await fixture.ReadTimeJobAsync(healthyId, ct)).Should().Be(((int)JobStatus.InProgress, owner));
        (await host.Persistence.ReclaimStalledTimeJobsAsync(ct)).Total.Should().Be(0);
    }

    /// <summary>
    /// #316 clock-skew: the stalled-lease reclaim decides expiry from the DB clock, not the reclaiming node's local
    /// TimeProvider. A node whose clock runs an hour fast must NOT terminalize a lease still valid per the DB clock,
    /// yet must still reclaim a lease genuinely lapsed per the DB clock.
    /// </summary>
    [Fact]
    public virtual async Task stalled_reclaim_uses_the_db_clock_not_a_skewed_reclaimer_clock()
    {
        var ct = AbortToken;
        // Reclaiming node's wall clock is 1 hour ahead of the DB. No StartAsync: direct persistence call.
        await using var host = await fixture.StartHostAsync(
            "node-skew",
            start: false,
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromHours(1), ct),
            cancellationToken: ct
        );
        var (validId, lapsedId) = (Guid.NewGuid(), Guid.NewGuid());

        // Wide margins (+10 min valid / -5 min lapsed) so container/schema-setup latency cannot flip either row.
        await fixture.SeedTimeJobAsync(
            validId,
            "Valid",
            (int)JobStatus.InProgress,
            "node-a@1",
            ct,
            NodeDeathPolicy.MarkFailed,
            (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(10)
        );
        await fixture.SeedTimeJobAsync(
            lapsedId,
            "Lapsed",
            (int)JobStatus.InProgress,
            "node-a@1",
            ct,
            NodeDeathPolicy.Retry,
            FixedInstants.LongPastUtc
        );

        (await host.Persistence.ReclaimStalledTimeJobsAsync(ct)).Total.Should().Be(1);
        (await fixture.ReadTimeJobAsync(validId, ct)).Should().Be(((int)JobStatus.InProgress, "node-a@1"));
        (await fixture.ReadTimeJobAsync(lapsedId, ct)).Should().Be(((int)JobStatus.Idle, null));
    }

    /// <summary>
    /// #316 clock-skew (cron mirror): ReclaimStalledCronJobOccurrencesAsync decides expiry from the DB clock, not the
    /// reclaiming node's TimeProvider, AND terminalizes per the occurrence's OnNodeDeath. A +1h-skewed reclaimer must
    /// not touch a still-valid lease, yet must reclaim genuinely-lapsed occurrences (Retry->Idle, MarkFailed->Failed,
    /// Skip->Skipped).
    /// </summary>
    [Fact]
    public virtual async Task cron_stalled_reclaim_uses_the_db_clock_and_terminalizes_per_policy()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "node-skew",
            start: false,
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromHours(1), ct),
            cancellationToken: ct
        );
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "Cron", "* * * * *", NodeDeathPolicy.Retry, ct);

        var (validId, retryId, failId, skipId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var valid = (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(10);
        var lapsed = FixedInstants.LongPastUtc;
        // Distinct ExecutionTimes: the (CronJobId, ExecutionTime) unique index forbids duplicates.
        var baseTime = FixedInstants.LongPastUtc;

        await fixture.SeedCronOccurrenceAsync(
            validId,
            cronId,
            (int)JobStatus.InProgress,
            "n@1",
            NodeDeathPolicy.MarkFailed,
            valid,
            baseTime,
            ct
        );
        await fixture.SeedCronOccurrenceAsync(
            retryId,
            cronId,
            (int)JobStatus.InProgress,
            "n@1",
            NodeDeathPolicy.Retry,
            lapsed,
            baseTime.AddSeconds(1),
            ct
        );
        await fixture.SeedCronOccurrenceAsync(
            failId,
            cronId,
            (int)JobStatus.InProgress,
            "n@1",
            NodeDeathPolicy.MarkFailed,
            lapsed,
            baseTime.AddSeconds(2),
            ct
        );
        await fixture.SeedCronOccurrenceAsync(
            skipId,
            cronId,
            (int)JobStatus.InProgress,
            "n@1",
            NodeDeathPolicy.Skip,
            lapsed,
            baseTime.AddSeconds(3),
            ct
        );

        (await host.Persistence.ReclaimStalledCronJobOccurrencesAsync(ct))
            .Should()
            .Be(
                new JobReclaimCounts
                {
                    Released = 1,
                    MarkedFailed = 1,
                    Skipped = 1,
                },
                "one occurrence per policy lapsed"
            );

        (await fixture.ReadCronOccurrenceAsync(validId, ct)).Should().Be(((int)JobStatus.InProgress, "n@1"));
        (await fixture.ReadCronOccurrenceAsync(retryId, ct)).Should().Be(((int)JobStatus.Idle, null));
        (await fixture.ReadCronOccurrenceAsync(failId, ct)).Status.Should().Be((int)JobStatus.Failed);
        (await fixture.ReadCronOccurrenceAsync(skipId, ct)).Status.Should().Be((int)JobStatus.Skipped);
    }

    /// <summary>
    /// #316/#13 (cron mirror): a running occurrence slides its own lease, fenced on ownership + InProgress status. A
    /// Queued occurrence (not started) and a foreign-owned occurrence both renew zero rows (the cancel-on-loss signal).
    /// </summary>
    [Fact]
    public virtual async Task cron_running_occurrence_renews_but_queued_or_foreign_renews_zero()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        var owner = host.OwnerTag;
        var lease = (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(1);
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "Cron", "* * * * *", NodeDeathPolicy.Retry, ct);

        var (runningId, queuedId, foreignId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // Distinct ExecutionTimes: the (CronJobId, ExecutionTime) unique index forbids duplicates.
        var baseTime = FixedInstants.LongPastUtc;
        await fixture.SeedCronOccurrenceAsync(
            runningId,
            cronId,
            (int)JobStatus.InProgress,
            owner,
            NodeDeathPolicy.Retry,
            lease,
            baseTime,
            ct
        );
        await fixture.SeedCronOccurrenceAsync(
            queuedId,
            cronId,
            (int)JobStatus.Queued,
            owner,
            NodeDeathPolicy.Retry,
            lease,
            baseTime.AddSeconds(1),
            ct
        );
        await fixture.SeedCronOccurrenceAsync(
            foreignId,
            cronId,
            (int)JobStatus.InProgress,
            "other-node@9",
            NodeDeathPolicy.Retry,
            lease,
            baseTime.AddSeconds(2),
            ct
        );
        // The fence is the generation, so the other node holds the occurrence at a later one than this claim.
        await fixture.OverwriteLeaseAsync(
            fixture.QualifiedCronJobOccurrencesTable,
            foreignId,
            new RowLeaseSnapshot(2, RowLeaseState.Active, new DateTimeOffset(lease, TimeSpan.Zero), "other-node@9", 1),
            ct
        );

        var persistence = host.Persistence;
        (await persistence.RenewCronJobOccurrenceLeaseAsync(JobsLeaseTables.CronOccurrence(runningId, 1), owner, ct))
            .Should()
            .Be(JobLeaseRenewalResult.Active);
        (await persistence.RenewCronJobOccurrenceLeaseAsync(JobsLeaseTables.CronOccurrence(queuedId, 1), owner, ct))
            .Should()
            .Be(JobLeaseRenewalResult.Lost); // not running -> InProgress fence
        (await persistence.RenewCronJobOccurrenceLeaseAsync(JobsLeaseTables.CronOccurrence(foreignId, 1), owner, ct))
            .Should()
            .Be(JobLeaseRenewalResult.Lost); // not ours -> cancel-on-loss
    }

    /// <summary>
    /// #5/#466 (cron mirror): UpdateCronJobOccurrenceAsync is fenced on ownership + non-terminal status and now returns the
    /// affected-row count — 1 when applied, 0 when a foreign or already-terminal occurrence is excluded.
    /// </summary>
    [Fact]
    public virtual async Task cron_completion_is_fenced_on_ownership_and_non_terminal_status()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        var owner = host.OwnerTag;
        var persistence = host.Persistence;
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "Cron", "* * * * *", NodeDeathPolicy.Retry, ct);

        var baseTime = FixedInstants.LongPastUtc;
        var (ownedId, foreignId, terminalId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedCronOccurrenceAsync(
            ownedId,
            cronId,
            (int)JobStatus.InProgress,
            owner,
            NodeDeathPolicy.Retry,
            FixedInstants.FarFutureUtc,
            baseTime,
            ct
        );
        await fixture.SeedCronOccurrenceAsync(
            foreignId,
            cronId,
            (int)JobStatus.InProgress,
            "other-node@9",
            NodeDeathPolicy.Retry,
            null,
            baseTime.AddSeconds(1),
            ct
        );
        // The other owner holds the occurrence at a later generation than the completions below carry.
        await fixture.OverwriteLeaseAsync(
            fixture.QualifiedCronJobOccurrencesTable,
            foreignId,
            new RowLeaseSnapshot(2, RowLeaseState.Active, FixedInstants.FarFuture, "other-node@9", 1),
            ct
        );
        await fixture.SeedCronOccurrenceAsync(
            terminalId,
            cronId,
            (int)JobStatus.Failed,
            "node-a@5",
            NodeDeathPolicy.Retry,
            null,
            baseTime.AddSeconds(2),
            ct
        );
        // Swept to Failed: the sweep revoked the lease. A settled one would accept a retried settlement.
        await fixture.OverwriteLeaseAsync(
            fixture.QualifiedCronJobOccurrencesTable,
            terminalId,
            new RowLeaseSnapshot(1, RowLeaseState.Revoked, FixedInstants.LongPast, "node-a@5", 0),
            ct
        );

        (
            await persistence.UpdateCronJobOccurrenceAsync(
                _CompletionState(ownedId, "Cron", owner, JobType.CronJobOccurrence),
                ct
            )
        )
            .Should()
            .Be(1);
        (
            await persistence.UpdateCronJobOccurrenceAsync(
                _CompletionState(foreignId, "Cron", owner, JobType.CronJobOccurrence),
                ct
            )
        )
            .Should()
            .Be(0);
        (
            await persistence.UpdateCronJobOccurrenceAsync(
                _CompletionState(terminalId, "Cron", "node-a@5", JobType.CronJobOccurrence),
                ct
            )
        )
            .Should()
            .Be(0);

        (await fixture.ReadCronOccurrenceAsync(ownedId, ct)).Status.Should().Be((int)JobStatus.Succeeded);
        (await fixture.ReadCronOccurrenceAsync(foreignId, ct)).Should().Be(((int)JobStatus.InProgress, "other-node@9"));
        (await fixture.ReadCronOccurrenceAsync(terminalId, ct)).Status.Should().Be((int)JobStatus.Failed);
        (await fixture.ReadCronOccurrenceClaimAsync(terminalId, ct)).Holder.Should().Be("node-a@5");
    }

    /// <summary>
    /// #316: the dead-node sweep defers a still-leased InProgress row to the lease (recovered later once the lease
    /// lapses) but reclaims Idle/Queued rows immediately.
    /// </summary>
    [Fact]
    public virtual async Task node_death_sweep_leaves_a_valid_lease_inprogress_row_to_the_lease()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        const string dead = "node-a@5";
        var future = FixedInstants.FarFutureUtc;
        var (validId, idleId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedTimeJobAsync(validId, "Valid", (int)JobStatus.InProgress, dead, ct, lockedUntil: future);
        await fixture.SeedTimeJobAsync(idleId, "Idle", (int)JobStatus.Idle, dead, ct, lockedUntil: future);

        // Only the Idle row is reclaimed now; the valid-lease InProgress row is left to the lease.
        (await host.Persistence.ReleaseDeadNodeTimeJobResourcesAsync(dead, ct)).Total.Should().Be(1);

        (await fixture.ReadTimeJobAsync(validId, ct)).Should().Be(((int)JobStatus.InProgress, dead));
        (await fixture.ReadTimeJobAsync(idleId, ct)).Should().Be(((int)JobStatus.Idle, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task queueing_a_time_job_claims_its_child_tree(bool fallback)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        var owner = host.OwnerTag;
        var persistence = host.Persistence;
        var grandChild = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "grand-child",
            RunCondition = RunCondition.OnSuccess,
        };
        var child = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "child",
            RunCondition = RunCondition.OnSuccess,
            Children = [grandChild],
        };
        var root = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "root",
            // Direct path peeks a future row so it never races the 1-second cutoff, then moves it past due before
            // claiming; fallback takes overdue rows directly.
            ExecutionTime = fallback ? FixedInstants.LongPastUtc : FixedInstants.FarFutureUtc,
            Children = [child],
        };
        await persistence.AddTimeJobsAsync([root], ct);

        List<TimeJobEntity> claimed;
        if (fallback)
        {
            claimed = await persistence.QueueTimedOutTimeJobsAsync(ct).ToListAsync(ct);
        }
        else
        {
            var due = (await persistence.GetEarliestTimeJobsAsync(ct)).Jobs;
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ExecutionTime\" = {fixture.UtcNowOffsetSqlExpression(-10)} WHERE \"Id\" = @id;",
                ct,
                ("@id", root.Id)
            );
            claimed = await persistence.QueueTimeJobsAsync(due, ct).ToListAsync(ct);
        }

        claimed.Should().ContainSingle();
        claimed[0].Status.Should().Be(JobStatus.Queued);
        claimed[0].Children.Should().ContainSingle();
        claimed[0].Children.Single().Children.Should().ContainSingle();
        (await fixture.ReadTimeJobAsync(child.Id, ct)).ActiveHolder.Should().Be(owner);
        (await fixture.ReadTimeJobAsync(grandChild.Id, ct)).ActiveHolder.Should().Be(owner);
    }

    /// <summary>
    /// The manager reads an unspecified-kind execution time as wall-clock time in the scheduler zone. A time job read
    /// back from the store and passed to <c>UpdateAsync</c> must therefore come back as UTC, or every read-update cycle
    /// shifts the job by the zone's offset. A fixed-offset zone with no daylight saving keeps the expected shift exact.
    /// </summary>
    [Fact]
    public virtual async Task time_job_execution_time_survives_read_then_update_under_a_non_utc_scheduler_zone()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "tz-roundtrip",
            configureJobs: options =>
                options.ConfigureScheduler(scheduler =>
                    scheduler.SchedulerTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo")
                ),
            cancellationToken: ct
        );
        var manager = host.TimeJobs;
        var persistence = host.Persistence;
        var executionTime = new DateTime(2035, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var added = await manager.AddAsync(
            new TimeJobEntity
            {
                Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
                ExecutionTime = executionTime,
                Description = "before",
            },
            ct
        );

        var read = await persistence.GetTimeJobByIdAsync(added.Id, ct);
        read.Should().NotBeNull();
        read!.ExecutionTime.Should().Be(executionTime);
        read.ExecutionTime!.Value.Kind.Should().Be(DateTimeKind.Utc);

        read.Description = "after";
        (await manager.UpdateAsync(read, ct)).IsSucceeded.Should().BeTrue();

        var reread = (await persistence.GetTimeJobByIdAsync(added.Id, ct))!;
        reread.Description.Should().Be("after");
        reread.ExecutionTime.Should().Be(executionTime);
        reread.ExecutionTime!.Value.Kind.Should().Be(DateTimeKind.Utc);

        // The lease is stamped by a claim, so claim the row to read back a stored lease expiry (move it due first).
        reread.ExecutionTime = await fixture.ReadStoreUtcNowAsync(ct);
        (await manager.UpdateAsync(reread, ct)).IsSucceeded.Should().BeTrue();
        var due = (await persistence.GetTimeJobByIdAsync(added.Id, ct))!;
        (await persistence.QueueTimeJobsAsync([due], ct).ToArrayAsync(ct)).Should().ContainSingle();
        var leased = (await persistence.GetTimeJobByIdAsync(added.Id, ct))!;
        leased.Lease.ExpiresAt.Should().NotBeNull();
        leased.Lease.ExpiresAt!.Value.Offset.Should().Be(TimeSpan.Zero);
    }

    /// <summary>
    /// #316 (strict Queued→InProgress fence): the unified-context start stamp promotes a Queued row (time job or cron
    /// occurrence) owned by this node to InProgress exactly once. A duplicate same-owner scheduler wrapper cannot
    /// revalidate the now-running row — the second call matches zero rows because the row is no longer Queued.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task unified_context_inprogress_stamp_requires_a_queued_row(bool cronOccurrence)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("node-a", ct);
        var owner = host.OwnerTag;
        var persistence = host.Persistence;
        var id = Guid.NewGuid();
        var start = new JobExecutionState
        {
            FunctionName = cronOccurrence ? "cron-start" : "unified-start",
            ClaimOwner = owner,
        }.SetProperty(x => x.Status, JobStatus.InProgress);

        if (cronOccurrence)
        {
            var cronId = Guid.NewGuid();
            await fixture.SeedCronJobAsync(cronId, "cron-start", "* * * * *", NodeDeathPolicy.Retry, ct);
            await fixture.SeedCronOccurrenceAsync(
                id,
                cronId,
                (int)JobStatus.Queued,
                owner,
                NodeDeathPolicy.Retry,
                FixedInstants.FarFutureUtc,
                FixedInstants.LongPastUtc,
                ct
            );

            (
                await persistence.UpdateCronJobOccurrencesWithUnifiedContextAsync(
                    [JobsLeaseTables.CronOccurrence(id, 1)],
                    start,
                    ct
                )
            )
                .Should()
                .Equal(id);
            (
                await persistence.UpdateCronJobOccurrencesWithUnifiedContextAsync(
                    [JobsLeaseTables.CronOccurrence(id, 1)],
                    start,
                    ct
                )
            )
                .Should()
                .BeEmpty();
            (await fixture.ReadCronOccurrenceAsync(id, ct)).Should().Be(((int)JobStatus.InProgress, owner));
        }
        else
        {
            await fixture.SeedTimeJobAsync(
                id,
                "unified-start",
                (int)JobStatus.Queued,
                owner,
                ct,
                lockedUntil: FixedInstants.FarFutureUtc
            );

            (await persistence.UpdateTimeJobsWithUnifiedContextAsync([JobsLeaseTables.TimeJob(id, 1)], start, ct))
                .Should()
                .Equal(id);
            (await persistence.UpdateTimeJobsWithUnifiedContextAsync([JobsLeaseTables.TimeJob(id, 1)], start, ct))
                .Should()
                .BeEmpty();
            (await fixture.ReadTimeJobAsync(id, ct)).Should().Be(((int)JobStatus.InProgress, owner));
        }
    }

    [Fact]
    public virtual async Task should_pause_skip_pending_preserve_running_and_fence_stale_materialization()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("cron-pause-node", ct);
        var persistence = host.Persistence;
        var operationTime = new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(ct));
        var definition = _CronDefinition(isPaused: false, revision: 3, timeZoneId: "America/New_York");
        var idle = _CronOccurrence(definition.Id, JobStatus.Idle, operationTime.UtcDateTime.AddMinutes(1));
        var queued = _CronOccurrence(definition.Id, JobStatus.Queued, operationTime.UtcDateTime.AddMinutes(2));
        var running = _CronOccurrence(definition.Id, JobStatus.InProgress, operationTime.UtcDateTime.AddMinutes(3));
        running.Lease = new RowLeaseSnapshot(
            1,
            RowLeaseState.Active,
            operationTime.AddMinutes(10),
            "worker-a@incarnation",
            0
        );

        (await persistence.InsertCronJobsAsync([definition], ct)).Should().Be(1);
        (await persistence.InsertCronJobOccurrencesAsync([idle, queued, running], ct)).Should().Be(3);

        var paused = await persistence.PauseCronJobAsync(definition.Id, operationTime, ct);
        paused.Should().NotBeNull();
        paused!.IsPaused.Should().BeTrue();
        paused.ScheduleRevision.Should().Be(4);
        paused.TimeZoneId.Should().Be("America/New_York");
        (await persistence.PauseCronJobAsync(definition.Id, operationTime, ct)).Should().BeNull();

        var occurrences = await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == definition.Id, ct);
        foreach (var pending in occurrences.Where(x => x.Id == idle.Id || x.Id == queued.Id))
        {
            pending.Status.Should().Be(JobStatus.Skipped);
            // Persisted at the storage clock's granularity (PostgreSQL truncates to microseconds).
            pending.ExecutedAt.Should().BeCloseTo(operationTime, TimeSpan.FromMicroseconds(1));
            pending.SkippedReason.Should().Be("Cron definition paused");
            pending.Lease.State.Should().NotBe(RowLeaseState.Active);
        }

        var preserved = occurrences.Single(x => x.Id == running.Id);
        preserved.Status.Should().Be(JobStatus.InProgress);
        preserved.Lease.State.Should().Be(RowLeaseState.Active);
        preserved.Lease.Holder.Should().Be("worker-a@incarnation");
        preserved.Lease.ExpiresAt.Should().BeCloseTo(operationTime.AddMinutes(10), TimeSpan.FromMicroseconds(1));

        var staleProjection = _CronDispatch(definition, revision: 3);
        (
            await persistence
                .QueueCronJobOccurrencesAsync((operationTime.UtcDateTime.AddMinutes(4), [staleProjection]), ct)
                .ToArrayAsync(ct)
        )
            .Should()
            .BeEmpty();
        (await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == definition.Id, ct)).Should().HaveCount(3);
    }

    [Fact]
    public virtual async Task should_create_one_next_utc_occurrence_when_two_nodes_resume_the_same_cron()
    {
        var ct = AbortToken;
        await using var firstHost = await fixture.StartHostAsync("cron-resume-a", ct);
        await using var secondHost = await fixture.StartPeerHostAsync("cron-resume-b", ct);

        var operationTime = new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(ct));
        var executionTime = operationTime.UtcDateTime.AddMinutes(15);
        var definition = _CronDefinition(isPaused: true, revision: 7, timeZoneId: "America/New_York");
        (await firstHost.Persistence.InsertCronJobsAsync([definition], ct)).Should().Be(1);

        var attempts = await Task.WhenAll(
            firstHost.Persistence.ResumeCronJobAsync(
                definition.Id,
                expectedScheduleRevision: 7,
                _ => _CronOccurrence(definition.Id, JobStatus.Idle, executionTime),
                operationTime,
                ct
            ),
            secondHost.Persistence.ResumeCronJobAsync(
                definition.Id,
                expectedScheduleRevision: 7,
                _ => _CronOccurrence(definition.Id, JobStatus.Idle, executionTime),
                operationTime,
                ct
            )
        );

        var winner = attempts.Should().ContainSingle(x => x != null).Subject!;
        winner.ScheduleRevision.Should().Be(8);
        winner.IsPaused.Should().BeFalse();
        var occurrence = (
            await firstHost.Persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == definition.Id, ct)
        )
            .Should()
            .ContainSingle()
            .Subject;
        occurrence.Status.Should().Be(JobStatus.Idle);
        // ExecutionTime is materialized at the storage clock's granularity (PostgreSQL truncates to microseconds).
        occurrence.ExecutionTime.Should().BeCloseTo(executionTime, TimeSpan.FromMicroseconds(1));
        occurrence.ExecutionTime.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public virtual async Task should_persist_the_store_anchor_used_for_resume_and_schedule_edit_under_node_skew()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("cron-control-clock-skew", ct);
        var persistence = host.Persistence;
        var definition = _CronDefinition(isPaused: true, revision: 3, timeZoneId: "Etc/UTC");
        (await persistence.InsertCronJobsAsync([definition], ct)).Should().Be(1);

        DateTime? resumeAnchor = null;
        var resumed = await persistence.ResumeCronJobAsync(
            definition.Id,
            definition.ScheduleRevision,
            anchor =>
            {
                resumeAnchor = anchor;
                return _CronOccurrence(definition.Id, JobStatus.Idle, anchor.AddMinutes(5));
            },
            new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(ct)).AddHours(-12),
            ct
        );

        resumed.Should().NotBeNull();
        resumeAnchor.Should().NotBeNull();
        resumed!.ReconciledThroughUtc.Should().BeCloseTo(resumeAnchor!.Value, TimeSpan.FromMicroseconds(1));
        resumed.NextDueUtc.Should().BeCloseTo(resumeAnchor.Value.AddMinutes(5), TimeSpan.FromMicroseconds(1));

        DateTime? editAnchor = null;
        resumed.Expression = "0 */10 * * * *";
        var edited = await persistence.UpdateCronJobsAtomicallyAsync(
            [new CronJobAtomicUpdate<CronJobEntity>(resumed, resumed.ScheduleRevision, anchor =>
                {
                    editAnchor = anchor;
                    return _CronOccurrence(definition.Id, JobStatus.Idle, anchor.AddMinutes(10));
                })],
            new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(ct)).AddHours(12),
            ct
        );

        edited.Should().NotBeNull();
        editAnchor.Should().NotBeNull();
        edited![0].ReconciledThroughUtc.Should().BeCloseTo(editAnchor!.Value, TimeSpan.FromMicroseconds(1));
        edited[0].NextDueUtc.Should().BeCloseTo(editAnchor.Value.AddMinutes(10), TimeSpan.FromMicroseconds(1));
    }

    [Fact]
    public virtual async Task should_preserve_metadata_work_and_replace_pending_work_when_cron_schedule_changes()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("cron-edit-node", ct);
        var persistence = host.Persistence;
        var operationTime = new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(ct));
        var definition = _CronDefinition(isPaused: false, revision: 2, timeZoneId: "America/New_York");
        var pending = _CronOccurrence(definition.Id, JobStatus.Queued, operationTime.UtcDateTime.AddMinutes(1));
        var running = _CronOccurrence(definition.Id, JobStatus.InProgress, operationTime.UtcDateTime.AddMinutes(2));
        (await persistence.InsertCronJobsAsync([definition], ct)).Should().Be(1);
        (await persistence.InsertCronJobOccurrencesAsync([pending, running], ct)).Should().Be(2);

        var metadataEdit = _CronDefinition(isPaused: true, revision: 999, timeZoneId: definition.TimeZoneId);
        metadataEdit.Id = definition.Id;
        metadataEdit.Description = "metadata-only";
        var metadataResult = await persistence.UpdateCronJobsAtomicallyAsync(
            [
                new CronJobAtomicUpdate<CronJobEntity>(
                    metadataEdit,
                    ExpectedScheduleRevision: 2,
                    NextOccurrenceFactory: null
                ),
            ],
            operationTime,
            ct
        );

        metadataResult.Should().NotBeNull();
        metadataResult![0].IsPaused.Should().BeFalse();
        metadataResult[0].ScheduleRevision.Should().Be(2);
        (await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == definition.Id, ct))
            .Single(x => x.Id == pending.Id)
            .Status.Should()
            .Be(JobStatus.Queued);

        var scheduleEdit = _CronDefinition(isPaused: false, revision: 999, timeZoneId: "Etc/UTC");
        scheduleEdit.Id = definition.Id;
        scheduleEdit.Expression = "0 */5 * * * *";
        var replacement = _CronOccurrence(definition.Id, JobStatus.Idle, operationTime.UtcDateTime.AddMinutes(5));
        var scheduleResult = await persistence.UpdateCronJobsAtomicallyAsync(
            [new CronJobAtomicUpdate<CronJobEntity>(scheduleEdit, ExpectedScheduleRevision: 2, _ => replacement)],
            operationTime,
            ct
        );

        scheduleResult.Should().NotBeNull();
        scheduleResult![0].ScheduleRevision.Should().Be(3);
        scheduleResult[0].TimeZoneId.Should().Be("Etc/UTC");
        var afterActiveEdit = await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == definition.Id, ct);
        var retiredByEdit = afterActiveEdit.Single(x => x.Id == pending.Id);
        retiredByEdit.Status.Should().Be(JobStatus.Skipped);
        afterActiveEdit.Single(x => x.Id == running.Id).Status.Should().Be(JobStatus.InProgress);
        afterActiveEdit.Single(x => x.Id == replacement.Id).Status.Should().Be(JobStatus.Idle);

        // KTD1a, writer side. This path writes the SAME SkippedReason the startup seeding migration does and owes
        // the OPPOSITE accounting answer, because it installs the replacement occurrence itself just above.
        // Stamping ReplacementOwed here would re-fire the retired instant and double-run every expression edit.
        retiredByEdit.SkippedReason.Should().Be("Cron definition updated");
        retiredByEdit
            .Disposition.Should()
            .Be(
                CronOccurrenceDisposition.Superseded,
                "the edit created its own replacement, so the retired instant owes nothing further"
            );

        var paused = await persistence.PauseCronJobAsync(definition.Id, operationTime.AddSeconds(1), ct);
        paused.Should().NotBeNull();
        var pausedEdit = _CronDefinition(isPaused: false, revision: 999, timeZoneId: "America/Chicago");
        pausedEdit.Id = definition.Id;
        pausedEdit.Expression = "0 */10 * * * *";
        var pausedResult = await persistence.UpdateCronJobsAtomicallyAsync(
            [
                new CronJobAtomicUpdate<CronJobEntity>(
                    pausedEdit,
                    ExpectedScheduleRevision: paused!.ScheduleRevision,
                    NextOccurrenceFactory: null
                ),
            ],
            operationTime.AddSeconds(2),
            ct
        );

        pausedResult.Should().NotBeNull();
        pausedResult![0].IsPaused.Should().BeTrue();
        pausedResult[0].ScheduleRevision.Should().Be(paused.ScheduleRevision + 1);
        var afterPausedEdit = await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == definition.Id, ct);
        afterPausedEdit.Should().NotContain(x => x.Status == JobStatus.Idle || x.Status == JobStatus.Queued);
        afterPausedEdit.Single(x => x.Id == running.Id).Status.Should().Be(JobStatus.InProgress);
    }

    [Fact]
    public virtual async Task should_preserve_input_order_when_cron_batch_updates_are_applied()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("cron-order-node", ct);
        var persistence = host.Persistence;
        var first = _CronDefinition(isPaused: false, revision: 0, timeZoneId: null);
        first.Id = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        var second = _CronDefinition(isPaused: false, revision: 0, timeZoneId: null);
        second.Id = Guid.Parse("00000000-0000-0000-0000-000000000001");
        (await persistence.InsertCronJobsAsync([first, second], ct)).Should().Be(2);

        first.Description = "first-updated";
        second.Description = "second-updated";
        var result = await persistence.UpdateCronJobsAtomicallyAsync(
            [
                new CronJobAtomicUpdate<CronJobEntity>(first, ExpectedScheduleRevision: 0, NextOccurrenceFactory: null),
                new CronJobAtomicUpdate<CronJobEntity>(
                    second,
                    ExpectedScheduleRevision: 0,
                    NextOccurrenceFactory: null
                ),
            ],
            FixedInstants.LongPast,
            ct
        );

        result.Should().NotBeNull();
        result!.Select(x => x.Id).Should().Equal(first.Id, second.Id);
    }

    [Fact]
    public virtual async Task should_seed_the_declared_time_zone_and_reposition_when_it_changes()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("cron-zone-node", ct);
        var persistence = host.Persistence;

        await persistence.MigrateDefinedCronJobsAsync(
            JobsSeedId.DefaultOwner,
            [_SeedDefinition("billing.close-day", "0 0 0 * * *", timeZoneId: "Africa/Cairo")],
            ct
        );
        var created = (await persistence.GetAllCronJobExpressionsAsync(ct)).Single();
        await persistence.MigrateDefinedCronJobsAsync(
            JobsSeedId.DefaultOwner,
            [_SeedDefinition("billing.close-day", "0 0 0 * * *", timeZoneId: "Africa/Cairo")],
            ct
        );
        var unchanged = (await persistence.GetAllCronJobExpressionsAsync(ct)).Single();
        await persistence.MigrateDefinedCronJobsAsync(
            JobsSeedId.DefaultOwner,
            [_SeedDefinition("billing.close-day", "0 0 0 * * *", timeZoneId: "Europe/London")],
            ct
        );
        var moved = (await persistence.GetAllCronJobExpressionsAsync(ct)).Single();

        created.TimeZoneId.Should().Be("Africa/Cairo");
        unchanged.ScheduleRevision.Should().Be(created.ScheduleRevision);
        moved.TimeZoneId.Should().Be("Europe/London");
        moved.ScheduleRevision.Should().Be(created.ScheduleRevision + 1);
    }

    [Fact]
    public virtual async Task should_retire_pending_seed_work_when_code_defined_expression_changes()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("cron-seed-node", ct);
        var persistence = host.Persistence;

        await persistence.MigrateDefinedCronJobsAsync(
            JobsSeedId.DefaultOwner,
            [_SeedDefinition("seeded", "0 */5 * * * *")],
            ct
        );
        var definition = (await persistence.GetAllCronJobExpressionsAsync(ct)).Single();
        var pending = _CronOccurrence(definition.Id, JobStatus.Queued, FixedInstants.FarFutureUtc);
        (await persistence.InsertCronJobOccurrencesAsync([pending], ct)).Should().Be(1);

        await persistence.MigrateDefinedCronJobsAsync(
            JobsSeedId.DefaultOwner,
            [_SeedDefinition("seeded", "0 */10 * * * *")],
            ct
        );

        var updated = (await persistence.GetAllCronJobExpressionsAsync(ct)).Single();
        updated.Expression.Should().Be("0 */10 * * * *");
        updated.ScheduleRevision.Should().Be(1);
        var retired = (await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == definition.Id, ct))
            .Should()
            .ContainSingle(x =>
                x.Id == pending.Id && x.Status == JobStatus.Skipped && x.SkippedReason == "Cron definition updated"
            )
            .Subject;

        // KTD1a, writer side. Seeding retires the old-expression row and creates NOTHING to take its place, so
        // the instant is still owed a fire. The runtime edit path writes the IDENTICAL SkippedReason and stamps
        // Superseded (asserted in should_preserve_metadata_work_and_replace_pending_work_when_cron_schedule_changes);
        // collapsing the two onto one value would silently break one of them, which no string assertion can see.
        retired
            .Disposition.Should()
            .Be(
                CronOccurrenceDisposition.ReplacementOwed,
                "the seeding migration leaves no replacement behind, so the retired instant is unaccounted for"
            );
    }

    [Fact]
    public virtual async Task should_seed_failure_policy_retries_only_when_the_definition_is_created()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "cron-seed-retries-node",
            start: false,
            cancellationToken: ct
        );
        var persistence = host.Persistence;

        await persistence.MigrateDefinedCronJobsAsync(
            JobsSeedId.DefaultOwner,
            [
                _SeedDefinition(
                    "seeded-retries",
                    "0 */5 * * * *",
                    retries: 5,
                    retryDelays:
                    [
                        TimeSpan.Zero,
                        TimeSpan.Zero,
                        TimeSpan.FromSeconds(30),
                        TimeSpan.FromSeconds(60),
                        TimeSpan.FromSeconds(120),
                    ]
                ),
            ],
            ct
        );
        var created = (await persistence.GetCronJobsAsync(predicate: null, ct)).Single();

        // A redeploy with a changed policy, and one that also moves the schedule, must leave the seeded retries alone.
        await persistence.MigrateDefinedCronJobsAsync(
            JobsSeedId.DefaultOwner,
            [_SeedDefinition("seeded-retries", "0 */5 * * * *", retries: 1, retryDelays: [TimeSpan.FromSeconds(10)])],
            ct
        );
        await persistence.MigrateDefinedCronJobsAsync(
            JobsSeedId.DefaultOwner,
            [_SeedDefinition("seeded-retries", "0 */10 * * * *", retries: 1, retryDelays: [TimeSpan.FromSeconds(10)])],
            ct
        );
        var reseeded = (await persistence.GetCronJobsAsync(predicate: null, ct)).Single();

        created.Retries.Should().Be(5);
        created
            .RetryDelays.Should()
            .Equal(
                TimeSpan.Zero,
                TimeSpan.Zero,
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(120)
            );
        reseeded.Expression.Should().Be("0 */10 * * * *");
        reseeded.Retries.Should().Be(5);
        reseeded
            .RetryDelays.Should()
            .Equal(
                TimeSpan.Zero,
                TimeSpan.Zero,
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(120)
            );
    }

    [Fact]
    public virtual async Task concurrent_seeders_accept_only_the_verified_deterministic_id_winner()
    {
        var ct = AbortToken;
        var insertGate = new ConcurrentCronInsertGate();
        await using var firstHost = await fixture.StartInterceptedHostAsync(
            "cron-seed-race-a",
            insertGate,
            start: false,
            cancellationToken: ct
        );
        await using var secondHost = await fixture.StartInterceptedHostAsync(
            "cron-seed-race-b",
            insertGate,
            resetDatabase: false,
            createSchema: false,
            start: false,
            cancellationToken: ct
        );
        CronSeedDefinition[] definitions = [_SeedDefinition("concurrent-seed", "0 */5 * * * *")];

        await Task.WhenAll(
            firstHost.Persistence.MigrateDefinedCronJobsAsync(JobsSeedId.DefaultOwner, definitions, ct),
            secondHost.Persistence.MigrateDefinedCronJobsAsync(JobsSeedId.DefaultOwner, definitions, ct)
        );

        insertGate.InterceptedCommands.Should().Be(2, "both transactions must reach INSERT before either can win");
        var persisted = (await firstHost.Persistence.GetAllCronJobExpressionsAsync(ct))
            .Should()
            .ContainSingle()
            .Subject;
        persisted.Id.Should().Be(JobsSeedId.ForCronSeed(JobsSeedId.DefaultOwner, "concurrent-seed"));
        persisted.Function.Should().Be("concurrent-seed");
    }

    [Fact]
    public virtual async Task seed_primary_key_conflict_rethrows_when_the_winner_is_not_the_intended_function()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("cron-seed-mismatch", start: false, cancellationToken: ct);
        await fixture.SeedCronJobAsync(
            JobsSeedId.ForCronSeed(JobsSeedId.DefaultOwner, "intended-seed"),
            "different-function",
            "0 */5 * * * *",
            NodeDeathPolicy.Retry,
            ct
        );

        var act = () =>
            host.Persistence.MigrateDefinedCronJobsAsync(
                JobsSeedId.DefaultOwner,
                [_SeedDefinition("intended-seed", "0 */5 * * * *")],
                ct
            );

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    private static void _AssertClaimTimestamps(
        DateTimeOffset? claimedExpiresAt,
        DateTimeOffset claimedUpdatedAt,
        (DateTimeOffset? ExpiresAt, DateTimeOffset UpdatedAt) stored
    )
    {
        claimedExpiresAt.Should().Be(stored.ExpiresAt);
        claimedUpdatedAt.Should().Be(stored.UpdatedAt);
        stored.UpdatedAt.Offset.Should().Be(TimeSpan.Zero);
    }

    private static JobExecutionState _CompletionState(Guid id, string function, string owner, JobType? type = null)
    {
        var state = new JobExecutionState
        {
            FunctionName = function,
            JobId = id,
            ClaimOwner = owner,
            ClaimGeneration = 1,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);

        if (type is { } jobType)
        {
            state.Type = jobType;
        }

        return state;
    }

    private static CronSeedDefinition _SeedDefinition(
        string function,
        string expression,
        string? timeZoneId = null,
        int retries = 0,
        TimeSpan[]? retryDelays = null
    ) =>
        CronSeedDefinition.ForCronFunction(
            JobsSeedId.DefaultOwner,
            function,
            expression,
            MissedRunPolicy.Coalesce,
            JobsRecoveryDefaults.MissedRunGraceSeconds,
            CronOverlapPolicy.Allow,
            timeZoneId: timeZoneId,
            retries: retries,
            retryDelays: retryDelays
        );

    private sealed class ConcurrentCronInsertGate : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _interceptedCommands;

        public int InterceptedCommands => Volatile.Read(ref _interceptedCommands);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            await _WaitForBothInsertsAsync(command, cancellationToken).ConfigureAwait(false);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            await _WaitForBothInsertsAsync(command, cancellationToken).ConfigureAwait(false);
            return result;
        }

        private async Task _WaitForBothInsertsAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (
                !command.CommandText.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
                || !(
                    command.CommandText.Contains("CronJobs", StringComparison.OrdinalIgnoreCase)
                    || command.CommandText.Contains("cron_jobs", StringComparison.Ordinal)
                )
            )
            {
                return;
            }

            if (Interlocked.Increment(ref _interceptedCommands) == 2)
            {
                _release.TrySetResult();
            }

            await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static CronJobEntity _CronDefinition(bool isPaused, long revision, string? timeZoneId) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "cron-control",
            Description = "cron-control",
            Expression = "0 * * * * *",
            TimeZoneId = timeZoneId,
            IsPaused = isPaused,
            ScheduleRevision = revision,
            CreatedAt = FixedInstants.LongPast,
            UpdatedAt = FixedInstants.LongPast,
        };

    private static CronJobOccurrenceEntity<CronJobEntity> _CronOccurrence(
        Guid cronJobId,
        JobStatus status,
        DateTime executionTime
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJobId,
            Status = status,
            ExecutionTime = executionTime,
            CreatedAt = FixedInstants.LongPast,
            UpdatedAt = FixedInstants.LongPast,
        };

    private static JobManagerDispatchContext _CronDispatch(CronJobEntity definition, long revision) =>
        new(definition.Id)
        {
            FunctionName = definition.Function,
            Expression = definition.Expression,
            TimeZoneId = definition.TimeZoneId,
            IsPaused = definition.IsPaused,
            ScheduleRevision = revision,
            OnNodeDeath = definition.OnNodeDeath,
        };
}
