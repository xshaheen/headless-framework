// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Internal;
using Headless.Jobs.JobsThreadPool;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// One clock domain for the wake/restart path (#818). Every due instant the scheduler arbitrates is a STORE instant;
/// the calling node's clock only measures how long to sleep, and it enters at exactly one place.
/// </summary>
/// <remarks>
/// The defect these pin: a store-derived duration folded into a node-domain deadline. On a node whose clock lags the
/// store by an hour, a 12:30 wake was recorded as 11:30, so a job enqueued for 12:05 looked LATER than the planned
/// wake and did not interrupt the sleep — it ran late or fell into misfire recovery instead. Fixing only the duration
/// or only the seeding leaves the mismatch reachable, which is why both land together.
/// </remarks>
public sealed class JobsWakeClockDomainTests : TestBase
{
    // The node lags the store by one hour. Every assertion below fails under node-clock arithmetic by exactly that.
    private static readonly DateTimeOffset _StoreNow = new(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _NodeNow = new(2026, 8, 15, 11, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(30, 30)] // store due in 30s -> sleeps 30s, not 1h30s
    [InlineData(-1, 0)] // overdue on store -> wakes immediately even though node puts it 59m in the future
    public async Task time_job_wake_is_measured_against_the_store_clock_not_a_lagging_node(
        int dueOffsetSeconds,
        int expectedRemainingSeconds
    )
    {
        var (manager, provider) = _CreateManager();
        await provider.AddTimeJobsAsync([_TimeJob(_StoreNow.AddSeconds(dueOffsetSeconds))], AbortToken);

        var (wake, _) = await manager.GetNextJobs(AbortToken);

        wake.StoreNow.Should().Be(_StoreNow);
        wake.Remaining.Should().Be(TimeSpan.FromSeconds(expectedRemainingSeconds));
        if (dueOffsetSeconds > 0)
        {
            wake.WakeAtStore.Should().Be(_StoreNow.AddSeconds(dueOffsetSeconds));
        }
    }

    [Fact]
    public async Task a_time_job_due_in_ten_minutes_sets_the_wake_and_stays_unclaimed()
    {
        // A claim taken at the peek would hold a lease for ten minutes of nothing running; the scheduler claims when
        // it wakes instead.
        var (manager, provider) = _CreateManager();
        var future = _TimeJob(_StoreNow.AddMinutes(10));
        await provider.AddTimeJobsAsync([future], AbortToken);

        var (wake, functions) = await manager.GetNextJobs(AbortToken);

        functions.Should().BeEmpty();
        wake.WakeAtStore.Should().Be(future.ScheduledAt);
        var stored = (await provider.GetTimeJobByIdAsync(future.Id, AbortToken))!;
        stored.Status.Should().Be(JobStatus.Idle);
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    [Fact]
    public async Task a_due_time_job_is_dispatched_by_one_poll_only()
    {
        // The row stays Queued under this node until a worker starts it; a second poll in that gap must not hand it to
        // the pool again.
        var (manager, provider) = _CreateManager();
        var due = _TimeJob(_StoreNow);
        await provider.AddTimeJobsAsync([due], AbortToken);

        var (firstWake, firstFunctions) = await manager.GetNextJobs(AbortToken);
        var (_, secondFunctions) = await manager.GetNextJobs(AbortToken);

        firstFunctions.Select(x => x.JobId).Should().Equal(due.Id);
        firstWake.Remaining.Should().Be(TimeSpan.Zero);
        secondFunctions.Should().BeEmpty();
    }

    [Fact]
    public async Task complete_workflow_wakes_scheduler_unconditionally_instead_of_using_node_clock()
    {
        var aheadNodeTime = new FakeTimeProvider(_StoreNow.AddHours(1));
        var scheduler = Substitute.For<IJobsHostScheduler>();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(aheadNodeTime);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "ahead-node" });
        services.AddSingleton(scheduler);
        await using var serviceProvider = services.BuildServiceProvider();

        var persistence = Substitute.For<IJobPersistenceProvider>();
        var workflowId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        persistence
            .CompleteWorkflowAsync(Arg.Any<FencedRow<Guid>>(), workflowId, AbortToken)
            .Returns(
                Task.FromResult(
                    new WorkflowCompletionResult
                    {
                        Settled = false,
                        WorkflowChanged = true,
                        PublishedCompensationRound = 1,
                        WakeScheduler = true,
                    }
                )
            );
        var manager = new InternalJobsManager(
            persistence,
            aheadNodeTime,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager>.Instance,
            JobsRequestSerializationOptions.Default,
            serviceProvider.GetRequiredService<IGuidGenerator>(),
            serviceProvider,
            serviceProvider.GetRequiredService<SchedulerOptionsBuilder>()
        );
        var context = new JobExecutionState
        {
            JobId = completionId,
            WorkflowId = workflowId,
            FunctionName = JobContract.WorkflowCompletionFunction,
            Type = JobType.TimeJob,
            ClaimOwner = "ahead-node",
            ClaimGeneration = 1,
        };

        await manager.CompleteWorkflowAsync(context, AbortToken);

        scheduler.Received(1).Restart();
        scheduler.DidNotReceive().RestartIfNeeded(Arg.Any<DateTimeOffset?>());
    }

    [Fact]
    public async Task immediate_acquire_takes_only_rows_due_on_the_store_clock()
    {
        // A node whose clock runs ahead of the store believes a row 30 seconds out is due and asks for it at enqueue;
        // the store must still refuse it so the job runs at its scheduled instant, not the node's.
        var (_, provider) = _CreateManager();
        var due = _TimeJob(_StoreNow.AddSeconds(1));
        var future = _TimeJob(_StoreNow.AddSeconds(30));
        await provider.AddTimeJobsAsync([due, future], AbortToken);

        var acquired = await provider.AcquireImmediateTimeJobsAsync([due.Id, future.Id], AbortToken);

        acquired.Select(x => x.Id).Should().Equal(due.Id);
        var stored = (await provider.GetTimeJobByIdAsync(future.Id, AbortToken))!;
        stored.Status.Should().Be(JobStatus.Idle);
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    [Fact]
    public async Task nothing_pending_still_reports_the_store_anchor()
    {
        // The anchor keeps the scheduler's node/store offset fresh, so an empty poll must still carry it.
        var (manager, _) = _CreateManager();

        var (wake, functions) = await manager.GetNextJobs(AbortToken);

        functions.Should().BeEmpty();
        wake.WakeAtStore.Should().BeNull();
        wake.Remaining.Should().Be(Timeout.InfiniteTimeSpan);
        wake.StoreNow.Should().Be(_StoreNow);
    }

    [Fact]
    public async Task peek_skips_a_row_this_node_holds_and_returns_a_row_whose_foreign_lease_lapsed()
    {
        var (_, provider) = _CreateManager();
        var held = _TimeJob(_StoreNow.AddSeconds(2));
        held.Status = JobStatus.Queued;
        held.Lease = TestLeases.Held("node-a", _StoreNow.AddMinutes(5));
        var lapsed = _TimeJob(_StoreNow.AddSeconds(2));
        lapsed.Lease = TestLeases.Held("node-b", _StoreNow.AddMinutes(-1));
        await provider.AddTimeJobsAsync([held, lapsed], AbortToken);

        (await provider.GetEarliestTimeJobsAsync(AbortToken)).Jobs.Select(x => x.Id).Should().Equal(lapsed.Id);
    }

    [Fact]
    public async Task cron_occurrence_peek_skips_an_occurrence_this_node_holds_and_returns_one_whose_foreign_lease_lapsed()
    {
        var (_, provider) = _CreateManager();
        var heldDefinition = _CronDefinition();
        var lapsedDefinition = _CronDefinition();
        await provider.InsertCronJobsAsync([heldDefinition, lapsedDefinition], AbortToken);
        var held = _CronOccurrence(heldDefinition.Id, _StoreNow.AddSeconds(1));
        held.Status = JobStatus.Queued;
        held.Lease = TestLeases.Held("node-a", _StoreNow.AddMinutes(5));
        var lapsed = _CronOccurrence(lapsedDefinition.Id, _StoreNow.AddSeconds(2));
        lapsed.Status = JobStatus.Queued;
        lapsed.Lease = TestLeases.Held("node-b", _StoreNow.AddMinutes(-1));
        await provider.InsertCronJobOccurrencesAsync([held, lapsed], AbortToken);

        var peek = await provider.GetEarliestAvailableCronOccurrenceAsync([], AbortToken);

        peek.Should().NotBeNull();
        peek.Id.Should().Be(lapsed.Id);
    }

    [Fact]
    public async Task the_planned_wake_is_recorded_in_the_store_domain()
    {
        await using var rig = SchedulerRig.Sleeping(_StoreNow, _StoreNow.AddMinutes(30));

        var planned = await rig.WaitForPlannedWakeAsync();

        planned.Should().Be(_StoreNow.AddMinutes(30));
        planned.Should().NotBe(_NodeNow.AddMinutes(30), "a node-domain deadline is the defect this closes");
    }

    [Theory]
    [InlineData(5 * 60, true)] // 12:05 is 25m earlier than 12:30 planned wake -> interrupts
    [InlineData(1, true)] // 12:00:01 is already/near-due in store domain -> interrupts despite lagging node
    [InlineData(45 * 60, false)] // 12:45 is after 12:30 planned wake -> does not interrupt
    public async Task restart_if_needed_compares_due_time_against_the_store_domain_planned_wake(
        int dueOffsetSeconds,
        bool expectedRepoll
    )
    {
        await using var rig = SchedulerRig.Sleeping(_StoreNow, _StoreNow.AddMinutes(30));
        await rig.WaitForPlannedWakeAsync();

        rig.Service.RestartIfNeeded(_StoreNow.AddSeconds(dueOffsetSeconds));

        (await rig.WaitForRepollAsync()).Should().Be(expectedRepoll);
    }

    [Fact]
    public async Task a_restart_polls_again_at_once_when_the_store_reports_the_cancelled_poll_as_its_own_error()
    {
        // given: a first poll in flight that answers its cancellation the way SQL Server does, with a store error
        await using var rig = SchedulerRig.Polling(
            async (poll, cancellationToken) =>
            {
                if (poll == 1)
                {
                    try
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                    }
                    catch (OperationCanceledException exception)
                    {
                        throw new InvalidOperationException("Operation cancelled by user.", exception);
                    }
                }

                return new JobsWakeSchedule(_StoreNow, _StoreNow.AddMinutes(30));
            }
        );
        await rig.WaitForFirstPollAsync();

        // when
        rig.Service.RestartIfNeeded(_NodeNow);

        // then: the debounce and the release delay together stay inside the peek window
        (await rig.WaitForRepollAsync(TimeSpan.FromMilliseconds(500))).Should().BeTrue();
    }

    [Theory]
    [InlineData(1)] // due now, but later than this node's estimate of store now
    [InlineData(200)]
    public async Task a_job_that_arrives_while_a_poll_runs_shortens_the_sleep_that_follows_it(int dueInMilliseconds)
    {
        // given: the first poll plans an immediate wake, and the second, which misses the job, is still running
        var finishPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = false;
        await using var rig = SchedulerRig.Polling(
            async (poll, cancellationToken) =>
            {
                if (poll == 2)
                {
                    await finishPoll.Task;
                    cancelled = cancellationToken.IsCancellationRequested;
                }

                return new JobsWakeSchedule(_StoreNow, poll == 1 ? _StoreNow : _StoreNow.AddMinutes(30));
            }
        );
        (await rig.WaitForRepollAsync()).Should().BeTrue();

        // when
        rig.Service.RestartIfNeeded(_StoreNow.AddMilliseconds(1 + dueInMilliseconds));
        finishPoll.SetResult();

        // then
        (await rig.WaitForRepollAsync(pollNumber: 3)).Should().BeTrue();
        cancelled.Should().BeFalse();
    }

    [Fact]
    public async Task a_far_future_job_does_not_cancel_a_running_poll()
    {
        // given: a first poll in flight, before any wake was planned
        var finishPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = SchedulerRig.Polling(
            async (_, cancellationToken) =>
            {
                await finishPoll.Task.WaitAsync(cancellationToken);

                return new JobsWakeSchedule(_StoreNow, _StoreNow.AddMinutes(30));
            }
        );
        await rig.WaitForFirstPollAsync();

        // when: an enqueue asks for a wake an hour out, and more time passes than the restart throttle ever waits
        rig.Service.RestartIfNeeded(_StoreNow.AddHours(1));
        rig.AdvanceClock(TimeSpan.FromMilliseconds(300));
        finishPoll.SetResult();

        // then: that same poll completes and plans the wake
        (await rig.WaitForPlannedWakeAsync()).Should().NotBeNull();
        rig.PollCount.Should().Be(1);
    }

    [Fact]
    public async Task store_errors_that_keep_coinciding_with_restarts_are_reported()
    {
        // given: a store that is down, and a wake that arrives during every poll
        SchedulerRig? started = null;
        await using var rig = SchedulerRig.Polling(
            async (poll, cancellationToken) =>
            {
                if (poll > 1)
                {
                    started!.Service.Restart();
                }

                // Only the test thread moves the clock, so the restart lands when it advances to the throttle's timer.
                await Task.Delay(Timeout.Infinite, cancellationToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                throw new InvalidOperationException("the store is down");
            }
        );
        started = rig;
        await rig.WaitForFirstPollAsync();

        // when: the fifth poll starts only after the fourth one failed
        rig.Service.Restart();
        (await rig.WaitForRepollAsync(TimeSpan.FromSeconds(5), pollNumber: 5)).Should().BeTrue();

        // then
        (await rig.WaitForHostErrorAsync()).Should().Contain("the store is down");
    }

    [Fact]
    public async Task a_wake_without_a_due_time_counts_as_late_after_a_slow_poll_moved_the_clock_estimate_ahead()
    {
        // given: the first poll plans a long sleep and reads a store clock that is two seconds ahead of its start
        await using var rig = SchedulerRig.Polling(
            (poll, _) =>
                poll switch
                {
                    1 => Task.FromResult(new JobsWakeSchedule(_NodeNow.AddSeconds(2), _NodeNow.AddMinutes(30))),
                    2 => Task.FromException<JobsWakeSchedule>(new InvalidOperationException("deadlock victim")),
                    _ => Task.FromResult(new JobsWakeSchedule(_NodeNow, _NodeNow.AddMinutes(30))),
                }
        );
        await rig.WaitForPlannedWakeAsync();
        var pass = rig.FallbackWake.WaitAsync(TimeSpan.FromHours(1), new FakeTimeProvider(), AbortToken);

        // when: the poll that wake starts fails, and the next one comes a second later
        rig.Service.Restart();
        (await rig.WaitForRepollAsync(TimeSpan.FromSeconds(3), pollNumber: 3)).Should().BeTrue();

        // then
        await pass.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
    }

    [Fact]
    public async Task claims_a_restart_releases_past_the_peek_window_start_a_fallback_pass()
    {
        // given: the first poll was slow, so the job it claimed was already due for longer than the peek reaches back
        var claimed = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = "slow-claim",
            ScheduledAt = _StoreNow.AddSeconds(-2),
        };
        await using var rig = SchedulerRig.Polling(
            (poll, _) => Task.FromResult(new JobsWakeSchedule(_StoreNow, _StoreNow.AddMinutes(poll))),
            poll => poll == 1 ? [claimed] : []
        );
        await rig.WaitForPlannedWakeAsync();
        var pass = rig.FallbackWake.WaitAsync(TimeSpan.FromHours(1), new FakeTimeProvider(), AbortToken);

        // when: a restart interrupts the loop before it dispatches the claim, which releases it as overdue as it was
        rig.Service.RestartIfNeeded(_StoreNow);
        (await rig.WaitForRepollAsync()).Should().BeTrue();

        // then
        await pass.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
    }

    [Fact]
    public async Task a_restart_does_not_end_the_wait_of_a_claimed_long_running_job()
    {
        // given: a claimed job that waits for the only long-running slot
        var claimed = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = "waits-for-a-slot",
            CachedPriority = JobPriority.LongRunning,
            ClaimGeneration = 1,
        };
        var slotTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = SchedulerRig.Polling(
            async (poll, _) =>
            {
                await slotTaken.Task;
                return new JobsWakeSchedule(_StoreNow, poll == 1 ? _StoreNow : _StoreNow.AddMinutes(30));
            },
            poll => poll == 1 ? [claimed] : []
        );
        await rig.TaskScheduler.QueueAsync(
            _ =>
            {
                slotTaken.SetResult();
                return release.Task;
            },
            JobPriority.LongRunning,
            AbortToken
        );
        (await rig.WaitForRepollAsync()).Should().BeTrue();
        await rig.WaitForNextPlannedWakeAsync();

        // when: an earlier job restarts the loop while the first one still waits
        rig.Service.RestartIfNeeded(_StoreNow);
        (await rig.WaitForRepollAsync(pollNumber: 3)).Should().BeTrue();
        release.SetResult();

        // then
        (await rig.TaskScheduler.WaitForRunningTasksAsync(TimeSpan.FromSeconds(10), AbortToken)).Should().BeTrue();
        await rig
            .Manager.Received(1)
            .SetTickersInProgress(
                Arg.Is<JobExecutionState[]>(x => x.Single().JobId == claimed.JobId),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task a_refused_long_running_job_holds_the_next_poll()
    {
        // given: the first poll claims a job that the full long-running backlog refuses
        var refused = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = "refused",
            CachedPriority = JobPriority.LongRunning,
        };
        var backlogFull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = SchedulerRig.Polling(
            async (poll, _) =>
            {
                await backlogFull.Task;
                return new JobsWakeSchedule(_StoreNow, poll == 1 ? _StoreNow : _StoreNow.AddMinutes(30));
            },
            poll => poll == 1 ? [refused] : []
        );
        var release = await _FillLongRunningBacklogAsync(rig.TaskScheduler);

        // when
        backlogFull.SetResult();
        (await rig.WaitForRepollAsync()).Should().BeTrue();

        // then: an immediate poll would find the job in the peek again and be refused again
        (rig.NodeUtcNow - _NodeNow).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(500));
        await rig
            .Manager.Received(1)
            .ReleaseAcquiredResources(Arg.Any<JobExecutionState[]?>(), Arg.Any<CancellationToken>());
        release.SetResult();
    }

    [Fact]
    public async Task room_for_a_refused_long_running_job_starts_a_poll_and_then_a_fallback_pass()
    {
        // given: a loop asleep until 12:30, and a job the full long-running backlog refused
        await using var rig = SchedulerRig.Sleeping(_StoreNow, _StoreNow.AddMinutes(30));
        await rig.WaitForPlannedWakeAsync();
        var pass = rig.FallbackWake.WaitAsync(TimeSpan.FromHours(1), new FakeTimeProvider(), AbortToken);
        var release = await _FillLongRunningBacklogAsync(rig.TaskScheduler);
        await rig.TaskScheduler.QueueAsync(_ => Task.CompletedTask, JobPriority.LongRunning, AbortToken);
        pass.IsCompleted.Should().BeFalse();

        // when
        release.SetResult();
        (await rig.TaskScheduler.WaitForRunningTasksAsync(TimeSpan.FromSeconds(10), AbortToken)).Should().BeTrue();

        // then: the poll finds a job due within the last second, and the pass finds an older one
        (await rig.WaitForRepollAsync()).Should().BeTrue();
        await pass.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
    }

    // Takes the only long-running slot and both waiting places. All three jobs end when the result is set.
    private static async Task<TaskCompletionSource> _FillLongRunningBacklogAsync(JobsTaskScheduler taskScheduler)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await taskScheduler.QueueAsync(
            _ =>
            {
                started.SetResult();
                return release.Task;
            },
            JobPriority.LongRunning,
            AbortToken
        );
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await taskScheduler.QueueAsync(_ => release.Task, JobPriority.LongRunning, AbortToken);
        await taskScheduler.QueueAsync(_ => release.Task, JobPriority.LongRunning, AbortToken);

        return release;
    }

    [Fact]
    public async Task a_wake_that_arrives_after_its_job_left_the_peek_window_starts_a_fallback_pass()
    {
        // given: a loop asleep until 12:30
        await using var rig = SchedulerRig.Sleeping(_StoreNow, _StoreNow.AddMinutes(30));
        await rig.WaitForPlannedWakeAsync();
        var pass = rig.FallbackWake.WaitAsync(TimeSpan.FromHours(1), new FakeTimeProvider(), AbortToken);

        // when: the commit that released the job was slow, so its wake arrives two seconds after its due time
        rig.Service.RestartIfNeeded(_StoreNow.AddSeconds(-2));
        (await rig.WaitForRepollAsync()).Should().BeTrue();

        // then
        await pass.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
    }

    [Fact]
    public async Task a_wake_for_a_job_the_peek_still_reaches_starts_no_fallback_pass()
    {
        // given
        await using var rig = SchedulerRig.Sleeping(_StoreNow, _StoreNow.AddMinutes(30));
        await rig.WaitForPlannedWakeAsync();
        var pass = rig.FallbackWake.WaitAsync(TimeSpan.FromHours(1), new FakeTimeProvider(), AbortToken);

        // when
        rig.Service.RestartIfNeeded(_StoreNow);
        (await rig.WaitForRepollAsync()).Should().BeTrue();
        await rig.WaitForNextPlannedWakeAsync();

        // then
        pass.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task a_poll_that_follows_a_failed_one_starts_a_fallback_pass()
    {
        // given: the delay after a failure is as long as the peek reaches back, so the rows that wake was for are
        // left to the fallback sweep
        await using var rig = SchedulerRig.Polling(
            (poll, _) =>
                poll == 1
                    ? Task.FromException<JobsWakeSchedule>(new InvalidOperationException("deadlock victim"))
                    : Task.FromResult(new JobsWakeSchedule(_StoreNow, _StoreNow.AddMinutes(30)))
        );
        var pass = rig.FallbackWake.WaitAsync(TimeSpan.FromHours(1), new FakeTimeProvider(), AbortToken);

        // when
        (await rig.WaitForRepollAsync()).Should().BeTrue();

        // then
        await pass.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
    }

    private static (InternalJobsManager Manager, JobsInMemoryPersistenceProvider Provider) _CreateManager()
    {
        // The in-memory provider IS the store, so its TimeProvider is the store clock; the manager gets a separate,
        // lagging node clock. Without that split there is no skew to observe and every assertion here is vacuous.
        var storeTime = new FakeTimeProvider(_StoreNow);
        var nodeTime = new FakeTimeProvider(_NodeNow);

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(storeTime);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a" });
        services.AddSingleton(Substitute.For<IJobsHostScheduler>());
        var serviceProvider = services.BuildServiceProvider();

        var provider = new JobsInMemoryPersistenceProvider(serviceProvider);
        var manager = new InternalJobsManager(
            provider,
            nodeTime,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager>.Instance,
            JobsRequestSerializationOptions.Default,
            serviceProvider.GetRequiredService<IGuidGenerator>(),
            serviceProvider,
            serviceProvider.GetRequiredService<SchedulerOptionsBuilder>()
        );

        return (manager, provider);
    }

    private static TimeJobEntity _TimeJob(DateTimeOffset scheduledAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "wake-domain",
            Status = JobStatus.Idle,
            ScheduledAt = scheduledAt,
            CreatedAt = _StoreNow.AddMinutes(-5),
            UpdatedAt = _StoreNow.AddMinutes(-5),
            Request = [],
        };

    private static CronJobEntity _CronDefinition() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "wake-domain-cron",
            Expression = "0 0 * * * *",
        };

    private static CronJobOccurrenceEntity _CronOccurrence(Guid cronJobId, DateTimeOffset scheduledAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJobId,
            ScheduledAt = scheduledAt,
        };

    /// <summary>
    /// A real <see cref="JobsSchedulerBackgroundService"/> running on a lagging node clock against a stubbed manager
    /// that reports a fixed store-domain wake, driven entirely by a <see cref="FakeTimeProvider"/> and completion
    /// sources — no wall-clock waits decide anything here.
    /// </summary>
    private sealed class SchedulerRig : IAsyncDisposable
    {
        private static readonly TimeSpan _SignalBound = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan _ArmBound = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan _RepollVirtualBudget = TimeSpan.FromSeconds(1);

        private readonly FakeTimeProvider _nodeClock;
        private readonly ObservedNodeClock _serviceClock;
        private readonly ServiceProvider _serviceProvider;
        private readonly CancellationTokenSource _stop = new();

        private readonly TaskCompletionSource<DateTimeOffset?> _firstPlannedWake = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private readonly TaskCompletionSource<string?> _hostError = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private readonly TaskCompletionSource _nextPlannedWake = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private readonly TaskCompletionSource[] _polls =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
        ];

        private int _pollCount;
        private readonly Task _loop;

        public JobsSchedulerBackgroundService Service { get; }

        public JobsFallbackWake FallbackWake { get; } = new();

        public JobsTaskScheduler TaskScheduler { get; }

        public IInternalJobManager Manager { get; } = Substitute.For<IInternalJobManager>();

        public static SchedulerRig Sleeping(DateTimeOffset storeNow, DateTimeOffset wakeAtStore) =>
            new((_, _) => Task.FromResult(new JobsWakeSchedule(storeNow, wakeAtStore)));

        /// <summary>Runs the loop against <paramref name="poll"/>, which receives the poll's number from 1.</summary>
        public static SchedulerRig Polling(
            Func<int, CancellationToken, Task<JobsWakeSchedule>> poll,
            Func<int, JobExecutionState[]>? claims = null
        ) => new(poll, claims);

        private SchedulerRig(
            Func<int, CancellationToken, Task<JobsWakeSchedule>> poll,
            Func<int, JobExecutionState[]>? claims = null
        )
        {
            _nodeClock = new FakeTimeProvider(_NodeNow);
            _serviceClock = new ObservedNodeClock(_nodeClock);
            TaskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: _nodeClock);
            var manager = Manager;
            var executionContext = new JobsExecutionContext
            {
                NotifyCoreAction = (value, type) =>
                {
                    if (type == CoreNotifyActionType.NotifyHostExceptionMessage)
                    {
                        _hostError.TrySetResult((string?)value);
                    }

                    if (type == CoreNotifyActionType.NotifyNextOccurence)
                    {
                        if (!_firstPlannedWake.TrySetResult((DateTimeOffset?)value))
                        {
                            _nextPlannedWake.TrySetResult();
                        }
                    }
                },
            };

            manager
                .GetNextJobs(AbortToken)
                .ReturnsForAnyArgs(call => _PollAsync(poll, claims, call.Arg<CancellationToken>()));
            manager.ReleaseAcquiredResources(default!, AbortToken).ReturnsForAnyArgs(Task.CompletedTask);

            _serviceProvider = new ServiceCollection().AddSingleton(manager).BuildServiceProvider();
            var registry = JobFunctionRegistryBuilder.Build([], [], []);
            var handler = new JobsExecutionTaskHandler(
                _serviceProvider,
                _nodeClock,
                Substitute.For<IJobsInstrumentation>(),
                manager,
                registry,
                new JobsExecutionCancellationRegistry(),
                new SchedulerOptionsBuilder(),
                NullLogger<JobsExecutionTaskHandler>.Instance,
                new JobsFunctionTagBound(registry)
            );
            var ownerIdentity = Substitute.For<IJobsOwnerIdentity>();
            ownerIdentity.MembershipLostToken.Returns(CancellationToken.None);

            // Only the service sees _serviceClock so taskScheduler's idle backoff timers don't skew observation.
            Service = new JobsSchedulerBackgroundService(
                executionContext,
                registry,
                handler,
                TaskScheduler,
                manager,
                new JobFunctionConcurrencyGate(),
                _serviceClock,
                ownerIdentity,
                new SchedulerOptionsBuilder(),
                TestActivationBarrier.Opened(),
                NullLogger<JobsSchedulerBackgroundService>.Instance,
                fallbackWake: FallbackWake
            );
            _loop = Service.StartAsync(_stop.Token);
        }

        public async Task<DateTimeOffset?> WaitForPlannedWakeAsync()
        {
            var planned = await _firstPlannedWake.Task.WaitAsync(_SignalBound, AbortToken);
            // Wait until the loop actually arms its sleep timer before letting callers call RestartIfNeeded.
            await _serviceClock.WaitForAnyArmAsync(_ArmBound, AbortToken);
            return planned;
        }

        private async Task<(JobsWakeSchedule, JobExecutionState[])> _PollAsync(
            Func<int, CancellationToken, Task<JobsWakeSchedule>> poll,
            Func<int, JobExecutionState[]>? claims,
            CancellationToken cancellationToken
        )
        {
            var number = Interlocked.Increment(ref _pollCount);
            if (number <= _polls.Length)
            {
                _polls[number - 1].TrySetResult();
            }

            return (await poll(number, cancellationToken), claims?.Invoke(number) ?? []);
        }

        /// <summary>Waits until a later poll returned and the loop planned its next sleep.</summary>
        public Task WaitForNextPlannedWakeAsync() => _nextPlannedWake.Task.WaitAsync(_SignalBound, AbortToken);

        public int PollCount => Volatile.Read(ref _pollCount);

        public DateTimeOffset NodeUtcNow => _nodeClock.GetUtcNow();

        public void AdvanceClock(TimeSpan by) => _nodeClock.Advance(by);

        public Task<string?> WaitForHostErrorAsync() => _hostError.Task.WaitAsync(_SignalBound, AbortToken);

        public Task WaitForFirstPollAsync() => _polls[0].Task.WaitAsync(_SignalBound, AbortToken);

        public async Task<bool> WaitForRepollAsync(TimeSpan? virtualBudget = null, int pollNumber = 2)
        {
            var budgetEnd = _serviceClock.GetUtcNow() + (virtualBudget ?? _RepollVirtualBudget);
            var polled = _polls[pollNumber - 1].Task;

            while (!polled.IsCompleted)
            {
                // Capture NextArmAsync before inspecting NextDueAt so a racing arm is never missed.
                var armed = _serviceClock.NextArmAsync();
                var dueAt = _serviceClock.NextDueAt(budgetEnd);
                if (dueAt is not null)
                {
                    _nodeClock.SetUtcNow(dueAt.Value);
                    continue;
                }

                try
                {
                    _ = await Task.WhenAny(armed, polled).WaitAsync(_ArmBound, AbortToken);
                }
                catch (TimeoutException)
                {
                    break;
                }
            }

            return polled.IsCompleted;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();

            try
            {
                await Service
                    .StopAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
                // Shutdown raced the cancellation; the assertions already ran.
            }

            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
                // Same.
            }

            Service.Dispose();
            await TaskScheduler.DisposeAsync();
            await _serviceProvider.DisposeAsync();
            _stop.Dispose();
        }

        /// <summary>
        /// Pass-through over <see cref="FakeTimeProvider"/> that records armed timers so virtual time advances only
        /// to timers the scheduler loop has actually scheduled.
        /// </summary>
        // create-timer: tracks rearms and the next live due time, which the shared clock does not expose
        private sealed class ObservedNodeClock(FakeTimeProvider inner) : TimeProvider
        {
            private readonly Lock _gate = new();
            private readonly List<ObservedTimer> _live = [];
            private TaskCompletionSource _armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _armCount;

            public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

            public override long GetTimestamp() => inner.GetTimestamp();

            public override long TimestampFrequency => inner.TimestampFrequency;

            public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                var timer = new ObservedTimer(this, inner.CreateTimer(callback, state, dueTime, period));
                lock (_gate)
                {
                    _live.Add(timer);
                }

                Arm(timer, dueTime);
                return timer;
            }

            public DateTimeOffset? NextDueAt(DateTimeOffset notAfter)
            {
                var now = inner.GetUtcNow();
                DateTimeOffset? earliest = null;

                lock (_gate)
                {
                    foreach (var timer in _live)
                    {
                        if (
                            timer.DueAt is { } dueAt
                            && dueAt > now
                            && dueAt <= notAfter
                            && (earliest is null || dueAt < earliest)
                        )
                        {
                            earliest = dueAt;
                        }
                    }
                }

                return earliest;
            }

            public Task NextArmAsync()
            {
                lock (_gate)
                {
                    return _armed.Task;
                }
            }

            public async Task WaitForAnyArmAsync(TimeSpan timeout, CancellationToken cancellationToken)
            {
                while (true)
                {
                    var armed = NextArmAsync();
                    lock (_gate)
                    {
                        if (_armCount != 0)
                        {
                            return;
                        }
                    }

                    await armed.WaitAsync(timeout, cancellationToken);
                }
            }

            internal void Arm(ObservedTimer timer, TimeSpan dueTime)
            {
                TaskCompletionSource previous;
                lock (_gate)
                {
                    timer.DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : inner.GetUtcNow() + dueTime;
                    _armCount++;
                    previous = _armed;
                    _armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                previous.TrySetResult();
            }

            internal void Forget(ObservedTimer timer)
            {
                lock (_gate)
                {
                    _live.Remove(timer);
                }
            }
        }

        private sealed class ObservedTimer(ObservedNodeClock owner, ITimer inner) : ITimer
        {
            public DateTimeOffset? DueAt { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var changed = inner.Change(dueTime, period);
                owner.Arm(this, dueTime);
                return changed;
            }

            public void Dispose()
            {
                owner.Forget(this);
                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                owner.Forget(this);
                return inner.DisposeAsync();
            }
        }
    }
}
