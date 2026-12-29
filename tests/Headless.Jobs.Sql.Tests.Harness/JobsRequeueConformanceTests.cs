// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Cross-provider conformance for requeuing a failed, cancelled, or skipped time job or cron occurrence: the transition
/// is one conditional write from those states, refusals leave the row unchanged, a time job is re-stamped to the database clock so the
/// main peek claims it, and an occurrence keeps its instant and is checked for overlap under the definition row lock.
/// </summary>
public abstract class JobsRequeueConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    // SQL Server stamps a requeue with a coarser clock than the one the fixture reads. The scheduler's peek reaches back one
    // second, so a due time this far off is still one the peek claims.
    private static readonly TimeSpan _ClockTolerance = TimeSpan.FromMilliseconds(500);

    /// <summary>A failed standalone time job returns to Idle due now and can be claimed.</summary>
    [Fact]
    public virtual async Task failed_time_job_returns_to_idle_due_now_and_is_claimed()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("requeue-time", ct);
        var persistence = host.Persistence;
        var job = _FailedJob();
        await persistence.AddTimeJobsAsync([job], ct);
        (await persistence.GetEarliestTimeJobsAsync(ct)).Jobs.Should().BeEmpty("a failed row is not claimable");

        var requeued = await _RequeueDueNowAsync(persistence, job.Id, ct);

        requeued.Status.Should().Be(JobStatus.Idle);
        requeued.RetryCount.Should().Be(0);
        requeued.ExceptionMessage.Should().BeNull();
        // The failed run's ended lease cannot write, and the requeue never hands it a live one.
        requeued.Lease.State.Should().NotBe(RowLeaseState.Active);
        requeued.ExecutedAt.Should().BeNull();
        requeued.ElapsedMilliseconds.Should().Be(0);
        requeued.Retries.Should().Be(3, "the stored retry budget is kept");
        requeued
            .RetryDelays.Should()
            .Equal(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20));

        await JobsScenarioClaims.ClaimDueAsync(persistence, x => x.Id == job.Id, ct);
    }

    /// <summary>The due time comes from the database clock, so a node whose clock runs ahead does not delay the run.</summary>
    [Fact]
    public virtual async Task time_job_requeue_stamps_the_database_clock_not_the_node_clock()
    {
        var ct = AbortToken;
        var skewed = await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromHours(2), ct);
        await using var host = await fixture.StartHostAsync(
            "requeue-skew",
            start: false,
            timeProvider: skewed,
            cancellationToken: ct
        );
        var persistence = host.Persistence;
        var job = _FailedJob();
        await persistence.AddTimeJobsAsync([job], ct);

        await _RequeueDueNowAsync(persistence, job.Id, ct);
    }

    /// <summary>A row that is not Failed is refused and left unchanged; an unknown id is not found.</summary>
    [Fact]
    public virtual async Task time_job_that_is_not_failed_is_refused_and_unchanged()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("requeue-not-failed", ct);
        var persistence = host.Persistence;

        JobStatus[] statuses = [JobStatus.Succeeded, JobStatus.InProgress, JobStatus.Idle];
        foreach (var status in statuses)
        {
            var job = _FailedJob();
            job.Status = status;
            await persistence.AddTimeJobsAsync([job], ct);
            var before = (await persistence.GetTimeJobByIdAsync(job.Id, ct))!;

            (await persistence.RequeueTimeJobAsync(job.Id, traceParent: null, ct))
                .Should()
                .Be(JobRequeueOutcome.NotFailed);

            var after = (await persistence.GetTimeJobByIdAsync(job.Id, ct))!;
            after.Status.Should().Be(status);
            after.UpdatedAt.Should().Be(before.UpdatedAt);
            after.ScheduledAt.Should().Be(before.ScheduledAt);
        }

        (await persistence.RequeueTimeJobAsync(Guid.NewGuid(), traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.NotFound);
    }

    /// <summary>A chain parent and a chain child are refused.</summary>
    [Fact]
    public virtual async Task chain_parent_and_chain_child_are_refused()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("requeue-chain", ct);
        var persistence = host.Persistence;
        var child = _FailedJob();
        child.ScheduledAt = null;
        var parent = _FailedJob();
        parent.Children = [child];
        await persistence.AddTimeJobsAsync([parent], ct);

        (await persistence.RequeueTimeJobAsync(parent.Id, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.ChainMember);
        (await persistence.RequeueTimeJobAsync(child.Id, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.ChainMember);

        (await persistence.GetTimeJobByIdAsync(parent.Id, ct))!.Status.Should().Be(JobStatus.Failed);
        (await persistence.GetTimeJobByIdAsync(child.Id, ct))!.Status.Should().Be(JobStatus.Failed);
    }

    /// <summary>The current keyed generation is requeued; a superseded one is refused.</summary>
    protected async Task VerifyCurrentKeyedGenerationIsRequeuedAndASupersededOneIsRefusedAsync()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("requeue-keyed", ct);
        var persistence = host.Persistence;
        var key = new JobKey("requeue-key");

        var first = await persistence.ScheduleKeyedTimeJobAsync(key, _KeyedCandidate(), cancellationToken: ct);
        var second = await persistence.ScheduleKeyedTimeJobAsync(key, _KeyedCandidate(), 1, ct);
        second.Disposition.Should().Be(JobScheduleDisposition.Replaced);
        await _MarkTimeJobFailedAsync(first.RunId!.Value, ct);
        await _MarkTimeJobFailedAsync(second.RunId!.Value, ct);

        (await persistence.RequeueTimeJobAsync(first.RunId.Value, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.SupersededGeneration);
        (await persistence.GetTimeJobByIdAsync(first.RunId.Value, ct))!.Status.Should().Be(JobStatus.Failed);

        (await persistence.RequeueTimeJobAsync(second.RunId.Value, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.Requeued);
        var requeued = (await persistence.GetTimeJobByIdAsync(second.RunId.Value, ct))!;
        requeued.Status.Should().Be(JobStatus.Idle);
        requeued.IsCurrentGeneration.Should().BeTrue();
    }

    /// <summary>Concurrent requeues of one time job move it exactly once.</summary>
    [Fact]
    public virtual async Task concurrent_time_job_requeues_move_the_row_once()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("requeue-race", ct);
        var job = _FailedJob();
        await host.Persistence.AddTimeJobsAsync([job], ct);

        await _AssertSingleConcurrentRequeueAsync(() => host.Persistence.RequeueTimeJobAsync(job.Id, null, ct), ct);
    }

    /// <summary>A failed occurrence returns to Idle, keeps its instant, and the fallback claims it.</summary>
    [Fact]
    public virtual async Task failed_occurrence_returns_to_idle_keeps_its_instant_and_is_claimed_by_the_fallback()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("requeue-occurrence", ct);
        var persistence = host.Persistence;
        var cronId = await _SeedDefinitionAsync("requeue-occurrence", CronOverlapPolicy.Allow, ct);
        var instant = _Instant(-2);
        var failedId = await _SeedOccurrenceAsync(cronId, JobStatus.Failed, instant, ct);
        (await persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct))
            .Should()
            .BeEmpty("a failed occurrence is not claimable");

        (await persistence.RequeueCronJobOccurrenceAsync(failedId, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.Requeued);

        var requeued = (await persistence.GetAllCronJobOccurrencesAsync(x => x.Id == failedId, ct)).Single();
        requeued.Status.Should().Be(JobStatus.Idle);
        requeued.RetryCount.Should().Be(0);
        requeued.ExceptionMessage.Should().BeNull();
        // The failed run's ended lease cannot write, and the requeue never hands it a live one.
        requeued.Lease.State.Should().NotBe(RowLeaseState.Active);
        requeued.ExecutedAt.Should().BeNull();
        requeued.ScheduledAt.Should().BeCloseTo(instant, TimeSpan.FromMilliseconds(1), "the instant is kept");

        var claimed = await persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);
        claimed.Select(x => x.Id).Should().Equal(failedId);
    }

    /// <summary>
    /// A cancelled or skipped time job and occurrence are requeued, through the plain write and the Operation's
    /// compare-and-set alike, and none of them is an actionable failure.
    /// </summary>
    [Fact]
    public virtual async Task cancelled_and_skipped_runs_are_requeued_but_are_not_actionable_failures()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("requeue-cancelled-skipped", ct);
        var persistence = host.Persistence;
        var cancelled = _FailedJob();
        cancelled.Status = JobStatus.Cancelled;
        cancelled.CancelRequested = true;
        cancelled.CancelRequestedAt = FixedInstants.LongPast;
        var skipped = _FailedJob();
        skipped.Status = JobStatus.Skipped;
        await persistence.AddTimeJobsAsync([cancelled, skipped], ct);
        var cronId = await _SeedDefinitionAsync("requeue-cancelled-skipped", CronOverlapPolicy.Allow, ct);
        var cancelledOccurrence = await _SeedOccurrenceAsync(cronId, JobStatus.Cancelled, _Instant(-3), ct);
        var skippedOccurrence = await _SeedOccurrenceAsync(cronId, JobStatus.Skipped, _Instant(-2), ct);

        (await persistence.GetJobFailureGroupsAsync(FixedInstants.LongPast.AddHours(-1), cancellationToken: ct))
            .Should()
            .BeEmpty("a cancelled or skipped run asks nothing of an operator");

        (await persistence.RequeueTimeJobAsync(cancelled.Id, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.Requeued);
        (await persistence.RequeueCronJobOccurrenceAsync(cancelledOccurrence, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.Requeued);

        var skippedMarker = (await persistence.GetJobRunAsync(skipped.Id, ct))!.ChangedAt;
        var skippedOccurrenceMarker = (await persistence.GetJobRunAsync(skippedOccurrence, ct))!.ChangedAt;
        (await persistence.RequeueTimeJobIfUnchangedAsync(skipped.Id, skippedMarker, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.Requeued);
        (
            await persistence.RequeueCronJobOccurrenceIfUnchangedAsync(
                skippedOccurrence,
                skippedOccurrenceMarker,
                traceParent: null,
                ct
            )
        )
            .Should()
            .Be(JobRequeueOutcome.Requeued);

        Guid[] ids = [cancelled.Id, skipped.Id, cancelledOccurrence, skippedOccurrence];
        foreach (var id in ids)
        {
            (await persistence.GetJobRunAsync(id, ct))!.Status.Should().Be(JobStatus.Idle);
        }

        var requeuedCancelled = (await persistence.GetTimeJobByIdAsync(cancelled.Id, ct))!;
        requeuedCancelled.CancelRequested.Should().BeFalse();
        requeuedCancelled.CancelRequestedAt.Should().BeNull();
    }

    /// <summary>An occurrence that is not Failed is refused; an unknown id is not found.</summary>
    [Fact]
    public virtual async Task occurrence_that_is_not_failed_is_refused()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("requeue-occurrence-not-failed", ct);
        var persistence = host.Persistence;
        var cronId = await _SeedDefinitionAsync("requeue-occurrence-not-failed", CronOverlapPolicy.Allow, ct);
        var succeededId = await _SeedOccurrenceAsync(cronId, JobStatus.Succeeded, _Instant(-3), ct);
        var runningId = await _SeedOccurrenceAsync(cronId, JobStatus.InProgress, _Instant(-2), ct);

        (await persistence.RequeueCronJobOccurrenceAsync(succeededId, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.NotFailed);
        (await persistence.RequeueCronJobOccurrenceAsync(runningId, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.NotFailed);
        (await persistence.RequeueCronJobOccurrenceAsync(Guid.NewGuid(), traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.NotFound);
    }

    /// <summary>Skip overlap refuses while another occurrence runs; Allow requeues beside it.</summary>
    [Fact]
    public virtual async Task overlap_policy_decides_a_requeue_next_to_a_running_occurrence()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("requeue-overlap", ct);
        var persistence = host.Persistence;

        var skipId = await _SeedDefinitionAsync("requeue-overlap-skip", CronOverlapPolicy.Skip, ct);
        var skipFailed = await _SeedOccurrenceAsync(skipId, JobStatus.Failed, _Instant(-3), ct);
        await _SeedOccurrenceAsync(skipId, JobStatus.InProgress, _Instant(-2), ct);
        var allowId = await _SeedDefinitionAsync("requeue-overlap-allow", CronOverlapPolicy.Allow, ct);
        var allowFailed = await _SeedOccurrenceAsync(allowId, JobStatus.Failed, _Instant(-3), ct);
        await _SeedOccurrenceAsync(allowId, JobStatus.InProgress, _Instant(-2), ct);

        (await persistence.RequeueCronJobOccurrenceAsync(skipFailed, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.Overlap);
        (await persistence.GetAllCronJobOccurrencesAsync(x => x.Id == skipFailed, ct))
            .Single()
            .Status.Should()
            .Be(JobStatus.Failed);
        (await persistence.RequeueCronJobOccurrenceAsync(allowFailed, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.Requeued);
    }

    /// <summary>Skip overlap accepts the requeue once no other occurrence is unfinished.</summary>
    [Fact]
    public virtual async Task skip_overlap_requeues_when_no_other_occurrence_is_unfinished()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("requeue-overlap-finished", ct);
        var cronId = await _SeedDefinitionAsync("requeue-overlap-finished", CronOverlapPolicy.Skip, ct);
        var failed = await _SeedOccurrenceAsync(cronId, JobStatus.Failed, _Instant(-3), ct);
        await _SeedOccurrenceAsync(cronId, JobStatus.Succeeded, _Instant(-2), ct);

        (await host.Persistence.RequeueCronJobOccurrenceAsync(failed, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.Requeued);
    }

    /// <summary>A live row already holding the occurrence's instant refuses the requeue instead of violating the index.</summary>
    [Fact]
    public virtual async Task occurrence_whose_instant_is_held_by_a_live_row_is_refused()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("requeue-instant", ct);
        var persistence = host.Persistence;
        var cronId = await _SeedDefinitionAsync("requeue-instant", CronOverlapPolicy.Allow, ct);
        var instant = _Instant(-2);
        var failed = await _SeedOccurrenceAsync(cronId, JobStatus.Failed, instant, ct);
        await _SeedOccurrenceAsync(cronId, JobStatus.Idle, instant, ct);

        (await persistence.RequeueCronJobOccurrenceAsync(failed, traceParent: null, ct))
            .Should()
            .Be(JobRequeueOutcome.Conflict);
        (await persistence.GetAllCronJobOccurrencesAsync(x => x.Id == failed, ct))
            .Single()
            .Status.Should()
            .Be(JobStatus.Failed);
    }

    /// <summary>Concurrent requeues of one occurrence move it exactly once.</summary>
    [Fact]
    public virtual async Task concurrent_occurrence_requeues_move_the_row_once()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("requeue-occurrence-race", ct);
        var cronId = await _SeedDefinitionAsync("requeue-occurrence-race", CronOverlapPolicy.Skip, ct);
        var failed = await _SeedOccurrenceAsync(cronId, JobStatus.Failed, _Instant(-2), ct);

        await _AssertSingleConcurrentRequeueAsync(
            () => host.Persistence.RequeueCronJobOccurrenceAsync(failed, null, ct),
            ct
        );
    }

    private Task<StartedJobsHost> _PrepareAsync(string nodeId, CancellationToken cancellationToken) =>
        fixture.StartHostAsync(nodeId, start: false, cancellationToken: cancellationToken);

    /// <summary>Requeues a failed time job and checks that its due time is the store's clock at the requeue.</summary>
    private async Task<TimeJobEntity> _RequeueDueNowAsync(
        IJobPersistenceProvider persistence,
        Guid jobId,
        CancellationToken cancellationToken
    )
    {
        var before = await fixture.ReadStoreUtcNowAsync(cancellationToken);
        (await persistence.RequeueTimeJobAsync(jobId, traceParent: null, cancellationToken))
            .Should()
            .Be(JobRequeueOutcome.Requeued);
        var after = await fixture.ReadStoreUtcNowAsync(cancellationToken);

        var requeued = (await persistence.GetTimeJobByIdAsync(jobId, cancellationToken))!;
        requeued
            .ScheduledAt.Should()
            .BeOnOrAfter(before - _ClockTolerance, "the scheduler's peek leaves out a job due over a second ago")
            .And.BeOnOrBefore(after + _ClockTolerance, "a requeued job is due at once, whatever the node's clock says");

        return requeued;
    }

    private static async Task _AssertSingleConcurrentRequeueAsync(
        Func<Task<JobRequeueOutcome>> requeue,
        CancellationToken cancellationToken
    )
    {
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(requeue, cancellationToken)));
        outcomes.Count(x => x == JobRequeueOutcome.Requeued).Should().Be(1);
        outcomes
            .Where(x => x != JobRequeueOutcome.Requeued)
            .Should()
            .OnlyContain(x => x == JobRequeueOutcome.NotFailed || x == JobRequeueOutcome.Conflict);
    }

    private static TimeJobEntity _FailedJob() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "requeue",
            Status = JobStatus.Failed,
            // The failed run settled its lease; the holder stays on the ended lease.
            Lease = new RowLeaseSnapshot(
                1,
                RowLeaseState.Settled,
                FixedInstants.LongPast.AddMinutes(-30),
                "node-b@1",
                0
            ),
            ScheduledAt = FixedInstants.LongPast.AddHours(-1),
            ExecutedAt = FixedInstants.LongPast.AddMinutes(-59),
            ElapsedMilliseconds = 3000,
            ExceptionMessage = "boom",
            Retries = 3,
            RetryCount = 3,
            RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)],
        };

    private static TimeJobEntity _KeyedCandidate() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "requeue-keyed",
            ContractVersion = "1",
            ScheduledAt = FixedInstants.FarFuture,
            Request = [1, 2, 3],
        };

    // A keyed row reaches Failed only by executing, which a storage test does not drive; set it directly instead.
    private async Task _MarkTimeJobFailedAsync(Guid id, CancellationToken cancellationToken) =>
        (
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = @status, \"ExceptionMessage\" = 'boom' WHERE \"Id\" = @id;",
                cancellationToken,
                ("@status", nameof(JobStatus.Failed)),
                ("@id", id)
            )
        )
            .Should()
            .Be(1);

    private async Task<Guid> _SeedDefinitionAsync(
        string function,
        CronOverlapPolicy policy,
        CancellationToken cancellationToken
    )
    {
        var id = Guid.NewGuid();
        await fixture.SeedCronJobAsync(
            id,
            function,
            "0 0 * * * *",
            NodeDeathPolicy.Retry,
            cancellationToken,
            reconciledThroughOffsetSeconds: -3600,
            nextDueOffsetSeconds: 3600,
            onOverlap: policy
        );
        return id;
    }

    private async Task<Guid> _SeedOccurrenceAsync(
        Guid cronId,
        JobStatus status,
        DateTimeOffset instant,
        CancellationToken cancellationToken
    )
    {
        var id = Guid.NewGuid();
        var claimed = status is JobStatus.Queued or JobStatus.InProgress or JobStatus.Failed;
        await fixture.SeedCronOccurrenceAsync(
            id,
            cronId,
            (int)status,
            claimed ? "node-b@1" : null,
            NodeDeathPolicy.Retry,
            claimed ? FixedInstants.FarFuture : null,
            instant,
            cancellationToken
        );

        if (status == JobStatus.Failed)
        {
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedCronJobOccurrencesTable} SET \"ExceptionMessage\" = 'boom', "
                    + "\"RetryCount\" = 2, \"ElapsedMilliseconds\" = 3000 WHERE \"Id\" = @id;",
                cancellationToken,
                ("@id", id)
            );

            // The failed run settled its lease; the holder stays on the ended lease.
            await fixture.OverwriteLeaseAsync(
                fixture.QualifiedCronJobOccurrencesTable,
                id,
                new RowLeaseSnapshot(1, RowLeaseState.Settled, FixedInstants.LongPast.AddMinutes(-30), "node-b@1", 0),
                cancellationToken
            );
        }

        return id;
    }

    // Whole hours around one fixed instant, so a value survives both providers' timestamp precision.
    private static DateTimeOffset _Instant(int hoursFromAnchor) => FixedInstants.LongPast.AddHours(hoursFromAnchor);
}

/// <summary>
/// The requeue facts that need keyed jobs, which only server backends support.
/// </summary>
public abstract class JobsServerRequeueConformanceTests<TFixture>(TFixture fixture)
    : JobsRequeueConformanceTests<TFixture>(fixture)
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual Task current_keyed_generation_is_requeued_and_a_superseded_one_is_refused() =>
        VerifyCurrentKeyedGenerationIsRequeuedAndASupersededOneIsRefusedAsync();
}
