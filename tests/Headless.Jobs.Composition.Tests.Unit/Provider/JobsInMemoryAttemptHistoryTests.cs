// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// The in-memory store keeps each attempt of a run: the executor opens one per handler invocation, and every write that
/// moves the run out of InProgress closes it with its outcome, or inserts it closed when the open was lost. The
/// relational providers run the same scenarios in the attempt-history conformance suite.
/// </summary>
public sealed class JobsInMemoryAttemptHistoryTests : TestBase
{
    private sealed class FakeTimeJob : TimeJobEntity<FakeTimeJob>;

    private sealed class FakeCronJob : CronJobEntity;

    private const string _Owner = "node-a@1";
    private static readonly DateTimeOffset _Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _time = new(_Now);

    [Fact]
    public async Task should_close_the_attempt_as_failed_with_the_node_not_alive_fingerprint_when_the_store_fails_a_run_of_a_dead_node()
    {
        var store = _Create();
        var job = await _AddRunningTimeJobAsync(store, lapsed: true, NodeDeathPolicy.MarkFailed);
        var occurrence = await _AddRunningOccurrenceAsync(store, lapsed: true, NodeDeathPolicy.MarkFailed);
        (await _OpenTimeJobAsync(store, job.Id)).Should().BeTrue();
        (await _OpenOccurrenceAsync(store, occurrence.Id)).Should().BeTrue();

        (await store.ReleaseDeadNodeTimeJobResourcesAsync(_Owner, AbortToken)).Total.Should().Be(1);
        (await store.ReleaseDeadNodeOccurrenceResourcesAsync(_Owner, AbortToken)).Total.Should().Be(1);

        var attempt = await _OnlyAttemptAsync(store, job.Id);
        attempt.Number.Should().Be(1);
        attempt.OwnerId.Should().Be(_Owner);
        attempt.StartedAt.Should().Be(_Now);
        attempt.Outcome.Should().Be(JobAttemptOutcome.Failed);
        attempt.FailureFingerprint.Should().Be(JobFailureFingerprints.NodeNotAlive);
        attempt.ExceptionMessage.Should().Be("Node is not alive!");

        var occurrenceAttempt = (await store.GetCronJobOccurrenceAttemptsAsync(occurrence.Id, AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        occurrenceAttempt.Outcome.Should().Be(JobAttemptOutcome.Failed);
        occurrenceAttempt.FailureFingerprint.Should().Be(JobFailureFingerprints.NodeNotAlive);
    }

    [Fact]
    public async Task should_close_the_attempt_as_lost_when_a_dead_node_reclaim_hands_the_run_back_and_open_a_new_one_on_the_next_claim()
    {
        var store = _Create();
        var job = await _AddRunningTimeJobAsync(store, lapsed: true, NodeDeathPolicy.Retry);
        (await _OpenTimeJobAsync(store, job.Id)).Should().BeTrue();

        (await store.ReleaseDeadNodeTimeJobResourcesAsync(_Owner, AbortToken)).Total.Should().Be(1);

        var claimed = (await store.AcquireImmediateTimeJobsAsync([job.Id], AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        (await _OpenTimeJobAsync(store, job.Id, claimed.Lease.Generation, claimed.Lease.Holder!)).Should().BeTrue();

        var attempts = await store.GetTimeJobAttemptsAsync(job.Id, AbortToken);
        attempts.Select(x => x.Number).Should().Equal(1, 2);
        attempts[0].Outcome.Should().Be(JobAttemptOutcome.Lost);
        attempts[0].OwnerId.Should().Be(_Owner);
        attempts[0].ExceptionMessage.Should().Be("Node is not alive!");
        attempts[1].Outcome.Should().BeNull("the next claim's attempt is still running");
        attempts[1].EndedAt.Should().BeNull();
        attempts[1].OwnerId.Should().Be(claimed.Lease.Holder);
    }

    [Fact]
    public async Task should_close_the_attempt_with_each_stores_outcome_for_a_skip_reclaim_a_stalled_lease_and_a_shutdown_release()
    {
        var store = _Create();
        var skipped = await _AddRunningTimeJobAsync(store, lapsed: true, NodeDeathPolicy.Skip);
        var stalled = await _AddRunningTimeJobAsync(store, lapsed: true, NodeDeathPolicy.Retry);
        var released = await _AddRunningTimeJobAsync(store, lapsed: false, NodeDeathPolicy.Retry);
        foreach (var id in new[] { skipped.Id, stalled.Id, released.Id })
        {
            (await _OpenTimeJobAsync(store, id)).Should().BeTrue();
        }

        (await store.ReclaimStalledTimeJobsAsync(AbortToken)).Total.Should().Be(2);
        (
            await store.SettleInterruptedTimeJobAsync(
                JobsLeaseTables.TimeJob(released.Id, 1),
                "host stopped",
                null,
                AbortToken
            )
        )
            .Should()
            .Be(JobStatus.Idle);

        (await _OnlyAttemptAsync(store, skipped.Id)).Outcome.Should().Be(JobAttemptOutcome.Skipped);
        var lost = await _OnlyAttemptAsync(store, stalled.Id);
        lost.Outcome.Should().Be(JobAttemptOutcome.Lost);
        lost.ExceptionMessage.Should().Be("Lease lapsed while running!");
        var handedBack = await _OnlyAttemptAsync(store, released.Id);
        handedBack.Outcome.Should().Be(JobAttemptOutcome.Released);
        handedBack.ExceptionMessage.Should().Be("host stopped");
    }

    [Fact]
    public async Task should_not_fabricate_cancelled_attempt_when_graceful_stop_releases_cancelled_member_without_opened_attempt()
    {
        var store = _Create();
        var job = new FakeTimeJob
        {
            Id = Guid.NewGuid(),
            Function = "fanout.step",
            Status = JobStatus.InProgress,
            JoinId = Guid.NewGuid(),
            CancelRequested = true,
            CancelRequestedAt = _Now.AddSeconds(-5),
            Lease = TestLeases.Held(_Owner, _Now.AddMinutes(5)),
            OnNodeDeath = NodeDeathPolicy.Retry,
            ScheduledAt = _Now.AddMinutes(-1),
        };
        await store.AddTimeJobsAsync([job], AbortToken);

        var settled = await store.ReleaseInProgressTimeJobAsync(JobsLeaseTables.TimeJob(job.Id, 1), AbortToken);

        settled.Should().Be(JobStatus.Cancelled);
        (await store.GetTimeJobAttemptsAsync(job.Id, AbortToken))
            .Should()
            .BeEmpty(
                "a graceful-stop release for a cancelled job whose handler never started must not fabricate an attempt"
            );
    }

    [Fact]
    public async Task should_not_fabricate_cancelled_attempt_when_reclaiming_expired_queued_cancelled_member()
    {
        var store = _Create();
        var job = new FakeTimeJob
        {
            Id = Guid.NewGuid(),
            Function = "fanout.queued",
            Status = JobStatus.Queued,
            JoinId = Guid.NewGuid(),
            CancelRequested = true,
            CancelRequestedAt = _Now.AddMinutes(-2),
            Lease = TestLeases.Held(_Owner, _Now.AddMinutes(-1)),
            OnNodeDeath = NodeDeathPolicy.Retry,
            ScheduledAt = _Now.AddMinutes(-2),
        };
        await store.AddTimeJobsAsync([job], AbortToken);

        var counts = await store.ReclaimStalledTimeJobsAsync(AbortToken);

        counts.Cancelled.Should().Be(1);
        (await store.GetTimeJobAttemptsAsync(job.Id, AbortToken))
            .Should()
            .BeEmpty("a Queued row never started and must not receive a fabricated attempt record");
    }

    [Fact]
    public async Task should_insert_cancelled_attempt_when_reschedule_retry_settles_cancelled_member_without_opened_attempt()
    {
        var store = _Create();
        var job = new FakeTimeJob
        {
            Id = Guid.NewGuid(),
            Function = "fanout.retry.cancelled",
            Status = JobStatus.InProgress,
            JoinId = Guid.NewGuid(),
            CancelRequested = true,
            CancelRequestedAt = _Now.AddSeconds(-5),
            Lease = TestLeases.Held(_Owner, _Now.AddMinutes(5)),
            OnNodeDeath = NodeDeathPolicy.Retry,
            ScheduledAt = _Now.AddMinutes(-1),
        };
        await store.AddTimeJobsAsync([job], AbortToken);

        var settled = await store.RescheduleTimeJobRetryAsync(
            JobsLeaseTables.TimeJob(job.Id, 1),
            retryCount: 1,
            retryAfter: TimeSpan.FromSeconds(30),
            AbortToken
        );

        settled.Should().Be(JobStatus.Cancelled);
        var attempt = await _OnlyAttemptAsync(store, job.Id);
        attempt.Outcome.Should().Be(JobAttemptOutcome.Cancelled);
    }

    [Fact]
    public async Task should_insert_one_closed_attempt_with_the_node_and_times_it_knows_when_the_open_was_lost()
    {
        var store = _Create();
        var job = await _AddRunningTimeJobAsync(store, lapsed: false, NodeDeathPolicy.Retry);
        var started = _Now.AddSeconds(-3);
        var success = _State(job.Id)
            .SetProperty(x => x.Status, JobStatus.Succeeded)
            .SetProperty(
                x => x.AttemptEnd,
                new JobAttemptEnd
                {
                    Outcome = JobAttemptOutcome.Succeeded,
                    StartedAt = started,
                    EndedAt = _Now,
                }
            );

        (await store.UpdateTimeJobAsync(success, AbortToken)).Should().Be(1);

        var attempt = await _OnlyAttemptAsync(store, job.Id);
        attempt.Number.Should().Be(1);
        attempt.OwnerId.Should().Be(_Owner);
        attempt.StartedAt.Should().Be(started);
        attempt.EndedAt.Should().Be(_Now);
        attempt.Outcome.Should().Be(JobAttemptOutcome.Succeeded);
    }

    [Fact]
    public async Task should_not_insert_an_attempt_when_a_graceful_stop_hands_back_a_run_that_never_started()
    {
        var store = _Create();
        var job = await _AddRunningTimeJobAsync(store, lapsed: false, NodeDeathPolicy.Retry);

        (await store.ReleaseInProgressTimeJobAsync(JobsLeaseTables.TimeJob(job.Id, 1), AbortToken))
            .Should()
            .Be(JobStatus.Idle);

        (await store.GetTimeJobAttemptsAsync(job.Id, AbortToken)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_close_the_attempt_once_when_the_executor_and_a_sweep_race_to_end_a_run(bool executorFirst)
    {
        var store = _Create();
        var job = await _AddRunningTimeJobAsync(store, lapsed: false, NodeDeathPolicy.MarkFailed);
        (await _OpenTimeJobAsync(store, job.Id)).Should().BeTrue();
        var success = _State(job.Id)
            .SetProperty(x => x.Status, JobStatus.Succeeded)
            .SetProperty(
                x => x.AttemptEnd,
                new JobAttemptEnd { Outcome = JobAttemptOutcome.Succeeded, EndedAt = _Now }
            );

        if (executorFirst)
        {
            (await store.UpdateTimeJobAsync(success, AbortToken)).Should().Be(1);
            _time.Advance(TimeSpan.FromMinutes(10));
            (await store.ReclaimStalledTimeJobsAsync(AbortToken)).Total.Should().Be(0);
        }
        else
        {
            _time.Advance(TimeSpan.FromMinutes(10));
            (await store.ReclaimStalledTimeJobsAsync(AbortToken)).Total.Should().Be(1);
            (await store.UpdateTimeJobAsync(success, AbortToken)).Should().Be(0);
        }

        (await _OnlyAttemptAsync(store, job.Id))
            .Outcome.Should()
            .Be(executorFirst ? JobAttemptOutcome.Succeeded : JobAttemptOutcome.Failed);
    }

    [Fact]
    public async Task should_delete_a_runs_attempts_with_the_run()
    {
        var store = _Create();
        var job = await _AddRunningTimeJobAsync(store, lapsed: true, NodeDeathPolicy.MarkFailed);
        var occurrence = await _AddRunningOccurrenceAsync(store, lapsed: true, NodeDeathPolicy.MarkFailed);
        await _OpenTimeJobAsync(store, job.Id);
        await _OpenOccurrenceAsync(store, occurrence.Id);
        (await store.ReclaimStalledTimeJobsAsync(AbortToken)).Total.Should().Be(1);
        (await store.ReclaimStalledCronJobOccurrencesAsync(AbortToken)).Total.Should().Be(1);

        (await store.RemoveTimeJobsAsync([job.Id], AbortToken)).Should().Be(1);
        (await store.RemoveCronJobOccurrencesAsync([occurrence.Id], AbortToken)).Should().Be(1);

        (await store.GetTimeJobAttemptsAsync(job.Id, AbortToken)).Should().BeEmpty();
        (await store.GetCronJobOccurrenceAttemptsAsync(occurrence.Id, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_open_an_attempt_for_a_run_another_owner_holds_or_that_left_in_progress()
    {
        var store = _Create();
        var job = await _AddRunningTimeJobAsync(store, lapsed: false, NodeDeathPolicy.Retry);

        (await _OpenTimeJobAsync(store, job.Id, owner: "node-b@1")).Should().BeFalse();
        (await store.ReleaseInProgressTimeJobAsync(JobsLeaseTables.TimeJob(job.Id, 1), AbortToken))
            .Should()
            .Be(JobStatus.Idle);
        (await _OpenTimeJobAsync(store, job.Id)).Should().BeFalse();

        (await store.GetTimeJobAttemptsAsync(job.Id, AbortToken)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task should_charge_a_retry_reclaim_only_for_an_attempt_in_flight_when_the_run_lapses_during_an_in_process_retry_wait(
        bool deadNode,
        bool nextAttemptStarted
    )
    {
        var store = _Create();
        var job = await _AddRunningTimeJobAsync(store, lapsed: false, NodeDeathPolicy.Retry);
        var occurrence = await _AddRunningOccurrenceAsync(store, lapsed: false, NodeDeathPolicy.Retry);
        (await _OpenTimeJobAsync(store, job.Id)).Should().BeTrue();
        (await _OpenOccurrenceAsync(store, occurrence.Id)).Should().BeTrue();

        // The executor's in-process retry write charges and closes the failed attempt while keeping the run InProgress.
        (await store.UpdateTimeJobAsync(_RetryWrite(job.Id), AbortToken)).Should().Be(1);
        (await store.UpdateCronJobOccurrenceAsync(_RetryWrite(occurrence.Id), AbortToken)).Should().Be(1);

        if (nextAttemptStarted)
        {
            (await _OpenTimeJobAsync(store, job.Id)).Should().BeTrue();
            (await _OpenOccurrenceAsync(store, occurrence.Id)).Should().BeTrue();
        }

        _time.Advance(TimeSpan.FromMinutes(10));
        if (deadNode)
        {
            (await store.ReleaseDeadNodeTimeJobResourcesAsync(_Owner, AbortToken)).Total.Should().Be(1);
            (await store.ReleaseDeadNodeOccurrenceResourcesAsync(_Owner, AbortToken)).Total.Should().Be(1);
        }
        else
        {
            (await store.ReclaimStalledTimeJobsAsync(AbortToken)).Total.Should().Be(1);
            (await store.ReclaimStalledCronJobOccurrencesAsync(AbortToken)).Total.Should().Be(1);
        }

        var storedJob = (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        storedJob.Status.Should().Be(JobStatus.Idle);
        var storedOccurrence = (await store.GetAllCronJobOccurrencesAsync(predicate: null, AbortToken)).Single(x =>
            x.Id == occurrence.Id
        );
        storedOccurrence.Status.Should().Be(JobStatus.Idle);

        var expectedRetryCount = nextAttemptStarted ? 2 : 1;
        JobAttemptOutcome?[] expectedOutcomes = nextAttemptStarted
            ? [JobAttemptOutcome.Failed, JobAttemptOutcome.Lost]
            : [JobAttemptOutcome.Failed];
        storedJob.RetryCount.Should().Be(expectedRetryCount);
        storedOccurrence.RetryCount.Should().Be(expectedRetryCount);
        (await store.GetTimeJobAttemptsAsync(job.Id, AbortToken))
            .Select(x => x.Outcome)
            .Should()
            .Equal(expectedOutcomes);
        (await store.GetCronJobOccurrenceAttemptsAsync(occurrence.Id, AbortToken))
            .Select(x => x.Outcome)
            .Should()
            .Equal(expectedOutcomes);
    }

    private static Task<bool> _OpenTimeJobAsync(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> store,
        Guid id,
        long generation = 1,
        string owner = _Owner
    ) => store.OpenTimeJobAttemptAsync(JobsLeaseTables.TimeJob(id, generation), owner, _Now, AbortToken);

    private static Task<bool> _OpenOccurrenceAsync(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> store,
        Guid id,
        long generation = 1,
        string owner = _Owner
    ) =>
        store.OpenCronJobOccurrenceAttemptAsync(
            JobsLeaseTables.CronOccurrence(id, generation),
            owner,
            _Now,
            AbortToken
        );

    private async Task<TimeJobAttemptEntity> _OnlyAttemptAsync(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> store,
        Guid id
    )
    {
        var attempts = await store.GetTimeJobAttemptsAsync(id, AbortToken);
        var attempt = attempts.Should().ContainSingle().Subject;
        attempt.EndedAt.Should().NotBeNull("every write that left InProgress closed the attempt");

        return attempt;
    }

    private JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> _Create()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(
            new SchedulerOptionsBuilder { NodeId = "node-a", LeaseDuration = TimeSpan.FromMinutes(5) }
        );

        return new JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob>(services.BuildServiceProvider());
    }

    private async Task<FakeTimeJob> _AddRunningTimeJobAsync(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> store,
        bool lapsed,
        NodeDeathPolicy policy
    )
    {
        var job = new FakeTimeJob
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Status = JobStatus.InProgress,
            Lease = TestLeases.Held(_Owner, lapsed ? _Now.AddMinutes(-1) : _Now.AddMinutes(5)),
            OnNodeDeath = policy,
            Retries = 3,
            ScheduledAt = _Now.AddMinutes(-2),
        };
        await store.AddTimeJobsAsync([job], AbortToken);

        return job;
    }

    private async Task<CronJobOccurrenceEntity<FakeCronJob>> _AddRunningOccurrenceAsync(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> store,
        bool lapsed,
        NodeDeathPolicy policy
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
            Status = JobStatus.InProgress,
            Lease = TestLeases.Held(_Owner, lapsed ? _Now.AddMinutes(-1) : _Now.AddMinutes(5)),
            OnNodeDeath = policy,
            ScheduledAt = _Now.AddMinutes(-1),
            CronJobId = cronJob.Id,
            CronJob = cronJob,
        };
        await store.InsertCronJobsAsync([cronJob], AbortToken);
        await store.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        return occurrence;
    }

    private static JobExecutionState _RetryWrite(Guid id)
    {
        return _State(id)
            .SetProperty(x => x.RetryCount, 1)
            .SetProperty(
                x => x.AttemptEnd,
                new JobAttemptEnd
                {
                    Outcome = JobAttemptOutcome.Failed,
                    StartedAt = _Now,
                    EndedAt = _Now,
                    ExceptionMessage = "transient",
                }
            );
    }

    private static JobExecutionState _State(Guid id)
    {
        return new JobExecutionState
        {
            FunctionName = "fn",
            JobId = id,
            ClaimOwner = _Owner,
            ClaimGeneration = 1,
        };
    }
}
