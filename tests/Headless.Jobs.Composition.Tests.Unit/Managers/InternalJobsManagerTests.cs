// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Managers;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Managers;

public sealed class InternalJobsManagerTests : TestBase
{
    private const string _ClaimOwner = "node-a@1";

    // The lease generation the claim drew; the manager must hand it to every fenced write it issues for the row.
    private const long _ClaimGeneration = 1;

    private static readonly DateTimeOffset _StoreNow = new(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task should_notify_and_use_strict_next_utc_occurrence_when_cron_control_is_accepted()
    {
        var now = new DateTimeOffset(2026, 7, 17, 10, 30, 0, TimeSpan.Zero);
        var scheduleAnchor = now.AddHours(2);
        var occurrenceId = Guid.Parse("01981a13-d9c0-7000-8000-000000000001");
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(occurrenceId);
        var sut = _CreateSut(timeProvider: new FakeTimeProvider(now), guidGenerator: guidGenerator);
        var definition = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Expression = "0 * * * * *",
            IsPaused = true,
            ScheduleRevision = 4,
        };
        sut.Provider.PauseCronJobAsync(definition.Id, now, AbortToken).Returns((CronJobEntity?)null);
        sut.Provider.GetCronJobByIdAsync(definition.Id, AbortToken).Returns(definition);
        sut.Provider.ResumeCronJobAsync(
                definition.Id,
                definition.ScheduleRevision,
                Arg.Any<Func<DateTimeOffset, CronJobOccurrenceEntity?>>(),
                now,
                AbortToken
            )
            .Returns(call =>
            {
                var occurrence = call.Arg<Func<DateTimeOffset, CronJobOccurrenceEntity?>>()(scheduleAnchor)!;
                occurrence.Id.Should().Be(occurrenceId);
                occurrence.ScheduledAt.Should().Be(scheduleAnchor.AddMinutes(1));
                occurrence.Status.Should().Be(JobStatus.Idle);
                definition.IsPaused = false;
                return definition;
            });

        (await sut.Manager.PauseCronJobAsync(definition.Id, AbortToken)).Should().BeFalse();
        (await sut.Manager.ResumeCronJobAsync(definition.Id, AbortToken)).Should().BeTrue();

        await sut.Sender.Received(1).UpdateCronJobNotifyAsync(definition);
    }

    [Theory]
    // Each row names the host-tzdata transition it depends on, asserted first so stale tzdata fails as such.
    [InlineData(
        "America/New_York",
        "2026-03-08T07:00:00Z",
        -5,
        -4,
        "2026-03-08T05:00:00Z",
        "0 30 2 * * *",
        "2026-03-08T07:30:00Z"
    )]
    // 01:30 repeats; the first pass (-04:00) is the occurrence.
    [InlineData(
        "America/New_York",
        "2026-11-01T06:00:00Z",
        -4,
        -5,
        "2026-11-01T04:00:00Z",
        "0 30 1 * * *",
        "2026-11-01T05:30:00Z"
    )]
    // Resumed after 23:30's first pass (20:30Z): a fixed time has no second pass, so the next run is the next day's.
    [InlineData(
        "Africa/Cairo",
        "2026-10-29T21:00:00Z",
        3,
        2,
        "2026-10-29T21:10:00Z",
        "0 30 23 * * *",
        "2026-10-30T21:30:00Z"
    )]
    public async Task should_use_definition_iana_timezone_when_resume_crosses_dst_transition(
        string timeZoneId,
        string transitionText,
        int offsetBeforeHours,
        int offsetAfterHours,
        string resumeTimeText,
        string expression,
        string expectedOccurrenceText
    )
    {
        var transition = DateTimeOffset.Parse(transitionText, CultureInfo.InvariantCulture);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var because = $"the host's tzdata must place {timeZoneId}'s transition at {transitionText}";
        zone.GetUtcOffset(transition.AddSeconds(-1)).Should().Be(TimeSpan.FromHours(offsetBeforeHours), because);
        zone.GetUtcOffset(transition).Should().Be(TimeSpan.FromHours(offsetAfterHours), because);

        var resumeTime = DateTimeOffset.Parse(resumeTimeText, CultureInfo.InvariantCulture);
        var expectedOccurrence = DateTimeOffset.Parse(expectedOccurrenceText, CultureInfo.InvariantCulture);
        var sut = _CreateSut(timeProvider: new FakeTimeProvider(resumeTime));
        var definition = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Expression = expression,
            TimeZoneId = timeZoneId,
            IsPaused = true,
            ScheduleRevision = 5,
        };
        sut.Provider.GetCronJobByIdAsync(definition.Id, AbortToken).Returns(definition);
        sut.Provider.ResumeCronJobAsync(
                definition.Id,
                definition.ScheduleRevision,
                Arg.Any<Func<DateTimeOffset, CronJobOccurrenceEntity?>>(),
                resumeTime,
                AbortToken
            )
            .Returns(call =>
            {
                var occurrence = call.Arg<Func<DateTimeOffset, CronJobOccurrenceEntity?>>()(resumeTime)!;
                occurrence.ScheduledAt.Should().Be(expectedOccurrence);
                occurrence.ScheduledAt.Offset.Should().Be(TimeSpan.Zero);
                return definition;
            });

        (await sut.Manager.ResumeCronJobAsync(definition.Id, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task request_time_job_cancellation_async_notifies_only_after_the_provider_accepts_the_transition()
    {
        var sut = _CreateSut();
        var acceptedId = Guid.NewGuid();
        var rejectedId = Guid.NewGuid();
        sut.Provider.RequestTimeJobCancellationAsync(acceptedId, AbortToken).Returns(true);
        sut.Provider.RequestTimeJobCancellationAsync(rejectedId, AbortToken).Returns(false);

        (await sut.Manager.RequestTimeJobCancellationAsync(acceptedId, AbortToken)).Should().BeTrue();
        (await sut.Manager.RequestTimeJobCancellationAsync(rejectedId, AbortToken)).Should().BeFalse();

        await sut.Sender.Received(1).CanceledJobNotifyAsync(acceptedId);
        await sut.Sender.DidNotReceive().CanceledJobNotifyAsync(rejectedId);
    }

    [Fact]
    public async Task request_time_job_cancellation_async_remains_accepted_when_notification_fails()
    {
        var sut = _CreateSut();
        var jobId = Guid.NewGuid();
        sut.Provider.RequestTimeJobCancellationAsync(jobId, AbortToken).Returns(true);
        sut.Sender.CanceledJobNotifyAsync(jobId).Returns(_ => throw new InvalidOperationException("offline"));

        (await sut.Manager.RequestTimeJobCancellationAsync(jobId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task set_tickers_in_progress_returns_and_notifies_only_rows_stamped_by_provider()
    {
        var sut = _CreateSut();
        var owned = _ReleaseState(Guid.NewGuid(), JobType.TimeJob, functionName: "owned");
        var lost = _ReleaseState(Guid.NewGuid(), JobType.TimeJob, functionName: "lost");
        sut.Provider.UpdateTimeJobsWithUnifiedContextAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult<Guid[]>([owned.JobId]));
        sut.Sender.UpdateTimeJobFromExecutionState(default!).ReturnsForAnyArgs(Task.CompletedTask);

        var stamped = await sut.Manager.SetTickersInProgress([owned, lost], AbortToken);

        stamped.Should().Equal(owned);
        owned.Status.Should().Be(JobStatus.InProgress);
        lost.Status.Should().Be(JobStatus.Queued);
        await sut.Sender.Received(1).UpdateTimeJobFromExecutionState(owned);
        await sut.Sender.DidNotReceive().UpdateTimeJobFromExecutionState(lost);
    }

    [Fact]
    public async Task set_tickers_in_progress_admits_each_row_under_the_owner_that_claimed_it()
    {
        // A provider admits a row only under the owner stamped on it, so a batch holding claims from two incarnations
        // must reach the store once per claim owner, or the rows of the second owner are never admitted.
        var sut = _CreateSut();
        var first = _ReleaseState(Guid.NewGuid(), JobType.TimeJob);
        var second = _ReleaseState(Guid.NewGuid(), JobType.TimeJob, claimOwner: "node-a@2");
        sut.Provider.UpdateTimeJobsWithUnifiedContextAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var owner = call.Arg<JobExecutionState>().ClaimOwner;
                return Task.FromResult<Guid[]>([
                    .. call.Arg<FencedRow<Guid>[]>()
                        .Select(row => row.Key)
                        .Where(id =>
                            (id == first.JobId && string.Equals(owner, _ClaimOwner, StringComparison.Ordinal))
                            || (id == second.JobId && string.Equals(owner, "node-a@2", StringComparison.Ordinal))
                        ),
                ]);
            });

        var stamped = await sut.Manager.SetTickersInProgress([first, second], AbortToken);

        stamped.Should().Equal(first, second);
    }

    [Fact]
    public async Task run_timed_out_tickers_projects_each_descendant_with_its_own_run_condition()
    {
        var sut = _CreateSut();
        // The grandchild must keep ITS OWN RunCondition; a regression to the parent's value would
        // change when the grandchild runs while every same-RunCondition test still passes.
        var root = _TimeJob(
            "root",
            scheduledAt: _StoreNow,
            children:
            [
                _TimeJob(
                    "child",
                    runCondition: RunCondition.OnSuccess,
                    children: [_TimeJob("grand-child", runCondition: RunCondition.OnCancelled)]
                ),
            ]
        );
        _TimedOutReturns(sut.Provider, timeJobs: [root]);

        var contexts = await sut.Manager.RunTimedOutTickers(AbortToken);

        var childContext = contexts.Should().ContainSingle().Which.TimeJobChildren.Should().ContainSingle().Which;
        childContext.RunCondition.Should().Be(RunCondition.OnSuccess);
        childContext.TimeJobChildren.Should().ContainSingle().Which.RunCondition.Should().Be(RunCondition.OnCancelled);
    }

    [Fact]
    public async Task should_dispatch_cron_claims_when_timed_out_notification_fails()
    {
        var sut = _CreateSut();
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "daily-report",
            Expression = "0 0 5 * * *",
            Retries = 3,
            RetryDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)],
        };
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            CronJob = cron,
            Function = cron.Function,
            ScheduledAt = new DateTimeOffset(2026, 8, 8, 5, 0, 0, TimeSpan.Zero),
            RetryCount = 1,
        };
        var laterOccurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            CronJob = cron,
            Function = cron.Function,
            ScheduledAt = occurrence.ScheduledAt.AddMinutes(1),
        };
        _TimedOutReturns(sut.Provider, occurrences: [occurrence, laterOccurrence]);
        sut.Sender.UpdateCronOccurrenceFromExecutionState(
                Arg.Is<JobExecutionState>(state => state.JobId == occurrence.Id)
            )
            .Returns(_ => throw new InvalidOperationException("hub offline"));

        var contexts = await sut.Manager.RunTimedOutTickers(AbortToken);

        contexts.Select(state => state.JobId).Should().Equal(occurrence.Id, laterOccurrence.Id);
        var context = contexts[0];
        context.JobId.Should().Be(occurrence.Id);
        context.ParentId.Should().Be(cron.Id);
        context.Type.Should().Be(JobType.CronJobOccurrence);
        context.FunctionName.Should().Be("daily-report");
        context.Retries.Should().Be(3);
        context.RetryCount.Should().Be(1);
        context
            .RetryDelays.Should()
            .Equal(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
        context.ScheduledAt.Should().Be(occurrence.ScheduledAt);
        await sut.Sender.Received(2).UpdateCronOccurrenceFromExecutionState(Arg.Any<JobExecutionState>());
        await sut
            .Provider.DidNotReceiveWithAnyArgs()
            .ReleaseAcquiredCronJobOccurrencesAsync(default!, default!, AbortToken);
    }

    /// <summary>
    /// The stranded-timed-child safety net is a last-resort backstop, but it sat on the scheduler's hot
    /// path — <c>GetNextJobs</c> runs it, and the scheduler loop sleeps 1ms whenever work is due, so an unbounded
    /// relational candidate scan ran at up to ~1kHz per node in every deployment. It must run on the fallback
    /// cadence instead, while still running on the first poll after startup so a host that starts with an already
    /// stranded child does not wait a whole interval.
    /// </summary>
    [Fact]
    public async Task should_run_the_stranded_child_safety_net_on_the_fallback_cadence_not_on_every_poll()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 7, 24, 10, 0, 0, TimeSpan.Zero));
        var schedulerOptions = new SchedulerOptionsBuilder();
        var sut = _CreateSut(timeProvider: timeProvider, schedulerOptions: schedulerOptions);
        // Nothing due on either side, so each poll returns right after the safety net and the call count is the only
        // thing under test.
        _PeekReturns(sut.Provider, EarliestTimeJobs.None);

        // First poll runs it: a host that starts with an already-stranded child must not wait out an interval.
        await sut.Manager.GetNextJobs(AbortToken);
        await sut.Provider.Received(1).SkipStrandedTimedChildrenAsync(Arg.Any<CancellationToken>());

        // Back-to-back polls inside the interval must NOT re-run it — this is the 1kHz regression being closed.
        await sut.Manager.GetNextJobs(AbortToken);
        await sut.Manager.GetNextJobs(AbortToken);
        await sut.Provider.Received(1).SkipStrandedTimedChildrenAsync(Arg.Any<CancellationToken>());

        // Once the cadence elapses it runs again, so liveness of the backstop is preserved.
        timeProvider.Advance(schedulerOptions.FallbackIntervalChecker + TimeSpan.FromSeconds(1));
        await sut.Manager.GetNextJobs(AbortToken);
        await sut.Provider.Received(2).SkipStrandedTimedChildrenAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task stranded_child_safety_net_cadence_ignores_wall_clock_jumps()
    {
        var timeProvider = new WallClockJumpableFakeTimeProvider(
            new DateTimeOffset(2026, 7, 24, 10, 0, 0, TimeSpan.Zero)
        );
        var schedulerOptions = new SchedulerOptionsBuilder();
        var sut = _CreateSut(timeProvider: timeProvider, schedulerOptions: schedulerOptions);
        _PeekReturns(sut.Provider, EarliestTimeJobs.None);

        await sut.Manager.GetNextJobs(AbortToken);
        await sut.Provider.Received(1).SkipStrandedTimedChildrenAsync(Arg.Any<CancellationToken>());

        // A backward wall-clock jump must not lock out the sweep once monotonic time elapses.
        timeProvider.JumpWallClock(TimeSpan.FromHours(-1));
        timeProvider.Advance(schedulerOptions.FallbackIntervalChecker + TimeSpan.FromSeconds(1));
        await sut.Manager.GetNextJobs(AbortToken);
        await sut.Provider.Received(2).SkipStrandedTimedChildrenAsync(Arg.Any<CancellationToken>());

        // A forward wall-clock jump with zero monotonic elapsed time must not trigger an early sweep.
        timeProvider.JumpWallClock(TimeSpan.FromHours(1));
        await sut.Manager.GetNextJobs(AbortToken);
        await sut.Provider.Received(2).SkipStrandedTimedChildrenAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task sweep_expired_dispatch_grace_isolates_follow_up_failures_and_surfaces_single_exception()
    {
        var sut = _CreateSut();
        var member1 = Guid.NewGuid();
        var member2 = Guid.NewGuid();
        var fanOutId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var failure = new InvalidOperationException("member1 reconcile failed");

        sut.Provider.SweepExpiredWorkflowDispatchGraceAsync(
                Arg.Any<TimeSpan>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new WorkflowDispatchGraceSweepResult
                {
                    FailedCount = 2,
                    FailedMemberIds = [member1, member2],
                    AffectedJoinFanOutIds = [fanOutId],
                    AffectedWorkflowIds = [workflowId],
                }
            );
        sut.Provider.ApplyParentTerminalRunConditionsAsync(member1, Arg.Any<CancellationToken>())
            .Returns<DateTimeOffset?>(_ => throw failure);

        var act = () => sut.Manager.SweepExpiredDispatchGraceAsync(AbortToken);

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Should().BeSameAs(failure);
        await sut.Provider.Received(1).ApplyParentTerminalRunConditionsAsync(member2, CancellationToken.None);
        await sut.Provider.Received(1).ReleaseCompletedJoinAsync(fanOutId, CancellationToken.None);
        await sut.Provider.Received(1).ReleaseWorkflowCompletionAsync(workflowId, CancellationToken.None);
    }

    [Fact]
    public async Task sweep_expired_dispatch_grace_aggregates_multiple_follow_up_failures()
    {
        var sut = _CreateSut();
        var member1 = Guid.NewGuid();
        var fanOutId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var firstError = new InvalidOperationException("first failed");
        var secondError = new InvalidOperationException("second failed");

        sut.Provider.SweepExpiredWorkflowDispatchGraceAsync(
                Arg.Any<TimeSpan>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new WorkflowDispatchGraceSweepResult
                {
                    FailedCount = 1,
                    FailedMemberIds = [member1],
                    AffectedJoinFanOutIds = [fanOutId],
                    AffectedWorkflowIds = [workflowId],
                }
            );
        sut.Provider.ApplyParentTerminalRunConditionsAsync(member1, Arg.Any<CancellationToken>())
            .Returns<DateTimeOffset?>(_ => throw firstError);
        sut.Provider.ReleaseCompletedJoinAsync(fanOutId, Arg.Any<CancellationToken>())
            .Returns<DateTimeOffset?>(_ => throw secondError);

        var act = () => sut.Manager.SweepExpiredDispatchGraceAsync(AbortToken);

        var thrown = await act.Should().ThrowAsync<AggregateException>();
        thrown.Which.InnerExceptions.Should().ContainInOrder(firstError, secondError);
        await sut.Provider.Received(1).ReleaseWorkflowCompletionAsync(workflowId, CancellationToken.None);
    }

    [Fact]
    public async Task sweep_expired_dispatch_grace_runs_all_follow_ups_when_caller_token_is_cancelled_after_commit()
    {
        var sut = _CreateSut();
        var member1 = Guid.NewGuid();
        var fanOutId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        using var callerCts = new CancellationTokenSource();

        sut.Provider.SweepExpiredWorkflowDispatchGraceAsync(
                Arg.Any<TimeSpan>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async _ =>
            {
                await callerCts.CancelAsync();
                return new WorkflowDispatchGraceSweepResult
                {
                    FailedCount = 1,
                    FailedMemberIds = [member1],
                    AffectedJoinFanOutIds = [fanOutId],
                    AffectedWorkflowIds = [workflowId],
                };
            });

        sut.Provider.ApplyParentTerminalRunConditionsAsync(Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callInfo.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return (DateTimeOffset?)null;
            });
        sut.Provider.ReleaseCompletedJoinAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callInfo.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return (DateTimeOffset?)null;
            });
        sut.Provider.ReleaseWorkflowCompletionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callInfo.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return (DateTimeOffset?)null;
            });

        var count = await sut.Manager.SweepExpiredDispatchGraceAsync(callerCts.Token);

        count.Should().Be(1);
        await sut.Provider.Received(1).ApplyParentTerminalRunConditionsAsync(member1, CancellationToken.None);
        await sut.Provider.Received(1).ReleaseCompletedJoinAsync(fanOutId, CancellationToken.None);
        await sut.Provider.Received(1).ReleaseWorkflowCompletionAsync(workflowId, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task pickup_paths_thread_the_persisted_tenant_at_every_chain_level(bool viaGetNextJobs)
    {
        // #278: the execute middleware restores ICurrentTenant from JobExecutionState.TenantId, which only exists if
        // _BuildQueuedTimeJobContext copies the persisted TenantId at root/child/grandchild on both pickup paths.
        var sut = _CreateSut();
        var root = _TimeJob(
            "root",
            scheduledAt: _StoreNow,
            tenantId: "t-root",
            children: [_TimeJob("child", tenantId: "t-child", children: [_TimeJob("grand-child", tenantId: "t-grand")])]
        );
        JobExecutionState[] contexts;

        if (viaGetNextJobs)
        {
            _PeekReturns(sut.Provider, new EarliestTimeJobs { StoreNow = _StoreNow, Jobs = [root] });
            sut.Provider.QueueTimeJobsAsync(default!, AbortToken).ReturnsForAnyArgs(new[] { root }.ToAsyncEnumerable());
            (_, contexts) = await sut.Manager.GetNextJobs(AbortToken);
        }
        else
        {
            _TimedOutReturns(sut.Provider, timeJobs: [root]);
            contexts = await sut.Manager.RunTimedOutTickers(AbortToken);
        }

        var rootContext = contexts.Should().ContainSingle().Which;
        rootContext.TenantId.Should().Be("t-root");
        var childContext = rootContext.TimeJobChildren.Should().ContainSingle().Which;
        childContext.TenantId.Should().Be("t-child");
        childContext.TimeJobChildren.Should().ContainSingle().Which.TenantId.Should().Be("t-grand");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task release_acquired_resources_null_and_empty_release_nothing(bool useNull, bool hasLiveOwner)
    {
        var sut = _CreateSut(liveOwner: hasLiveOwner ? _ClaimOwner : null);

        await sut.Manager.ReleaseAcquiredResources(useNull ? null : [], AbortToken);

        await sut.Provider.DidNotReceiveWithAnyArgs().ReleaseAcquiredTimeJobsAsync(default!, default!, AbortToken);
        await sut
            .Provider.DidNotReceiveWithAnyArgs()
            .ReleaseAcquiredCronJobOccurrencesAsync(default!, default!, AbortToken);
    }

    [Fact]
    public async Task release_acquired_resources_with_resources_releases_only_the_listed_ids()
    {
        var sut = _CreateSut();
        var timeJobId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();

        await sut.Manager.ReleaseAcquiredResources(
            [_ReleaseState(timeJobId, JobType.TimeJob), _ReleaseState(occurrenceId, JobType.CronJobOccurrence)],
            AbortToken
        );

        await sut
            .Provider.Received(1)
            .ReleaseAcquiredTimeJobsAsync(
                Arg.Is<FencedRow<Guid>[]>(x => x.Single() == JobsLeaseTables.TimeJob(timeJobId, _ClaimGeneration)),
                _ClaimOwner,
                AbortToken
            );
        await sut
            .Provider.Received(1)
            .ReleaseAcquiredCronJobOccurrencesAsync(
                Arg.Is<FencedRow<Guid>[]>(x =>
                    x.Single() == JobsLeaseTables.CronOccurrence(occurrenceId, _ClaimGeneration)
                ),
                _ClaimOwner,
                AbortToken
            );

        sut.Provider.ClearReceivedCalls();

        await sut.Manager.ReleaseAcquiredResources([_ReleaseState(timeJobId, JobType.TimeJob)], AbortToken);

        // A one-type batch must not invoke the other type's provider release method.
        await sut
            .Provider.Received(1)
            .ReleaseAcquiredTimeJobsAsync(
                Arg.Is<FencedRow<Guid>[]>(x => x.Single() == JobsLeaseTables.TimeJob(timeJobId, _ClaimGeneration)),
                _ClaimOwner,
                AbortToken
            );
        await sut
            .Provider.DidNotReceiveWithAnyArgs()
            .ReleaseAcquiredCronJobOccurrencesAsync(default!, default!, AbortToken);
    }

    [Fact]
    public async Task release_acquired_resources_releases_each_row_under_the_owner_that_claimed_it()
    {
        // The release fences on the owner stamped on the row, so a draining node hands back each claim under the
        // owner that took it, whatever its live identity is now.
        var sut = _CreateSut(liveOwner: null);
        var first = _ReleaseState(Guid.NewGuid(), JobType.TimeJob);
        var second = _ReleaseState(Guid.NewGuid(), JobType.TimeJob, claimOwner: "node-a@2");

        await sut.Manager.ReleaseAcquiredResources([first, second], AbortToken);

        await sut
            .Provider.Received(1)
            .ReleaseAcquiredTimeJobsAsync(
                Arg.Is<FencedRow<Guid>[]>(x => x.Single().Key == first.JobId),
                _ClaimOwner,
                AbortToken
            );
        await sut
            .Provider.Received(1)
            .ReleaseAcquiredTimeJobsAsync(
                Arg.Is<FencedRow<Guid>[]>(x => x.Single().Key == second.JobId),
                "node-a@2",
                AbortToken
            );
    }

    [Fact]
    public async Task release_dead_node_resources_batch_attempts_every_owner_and_reconciles_once()
    {
        var sut = _CreateSut();
        sut.Provider.ReleaseDeadNodeTimeJobResourcesAsync(default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(default(JobReclaimCounts)));
        sut.Provider.ReleaseDeadNodeOccurrenceResourcesAsync(default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(default(JobReclaimCounts)));
        sut.Provider.ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult<DateTimeOffset?>(null));

        string[] owners = ["node-a@1", "node-b@1", "node-c@1"];
        await sut.Manager.ReleaseDeadNodeResources(owners, AbortToken);

        foreach (var owner in owners)
        {
            await sut.Provider.Received(1).ReleaseDeadNodeTimeJobResourcesAsync(owner, AbortToken);
            await sut.Provider.Received(1).ReleaseDeadNodeOccurrenceResourcesAsync(owner, AbortToken);
        }

        await sut.Provider.Received(1).ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken);
    }

    [Fact]
    public async Task release_dead_node_resources_batch_carries_the_rows_moved_when_one_owner_fails()
    {
        // given: node-b's time-job sweep fails; every other sweep moves rows
        var sut = _CreateSut();
        sut.Provider.ReleaseDeadNodeTimeJobResourcesAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
                string.Equals(call.Arg<string>(), "node-b@1", StringComparison.Ordinal)
                    ? Task.FromException<JobReclaimCounts>(new InvalidOperationException("store blip"))
                    : Task.FromResult(new JobReclaimCounts { Released = 2 })
            );
        sut.Provider.ReleaseDeadNodeOccurrenceResourcesAsync(default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(new JobReclaimCounts { Skipped = 1 }));
        sut.Provider.ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult<DateTimeOffset?>(null));

        var act = () => sut.Manager.ReleaseDeadNodeResources(["node-a@1", "node-b@1", "node-c@1"], AbortToken);

        var thrown = await act.Should().ThrowAsync<JobReclaimException>();
        thrown.Which.Reclaimed.Should().Be(new JobReclaimCounts { Released = 4, Skipped = 3 });
        thrown.Which.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>();
        await sut.Provider.Received(1).ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task reclaim_stalled_resources_carries_moved_rows_when_one_sweep_is_cancelled(bool otherSweepFails)
    {
        var sut = _CreateSut();
        sut.Provider.ReclaimStalledTimeJobsAsync(AbortToken)
            .ReturnsForAnyArgs(
                otherSweepFails
                    ? Task.FromException<JobReclaimCounts>(new InvalidOperationException("store blip"))
                    : Task.FromResult(new JobReclaimCounts { Released = 2 })
            );
        sut.Provider.ReclaimStalledCronJobOccurrencesAsync(AbortToken)
            .ReturnsForAnyArgs(Task.FromException<JobReclaimCounts>(new OperationCanceledException()));

        var act = () => sut.Manager.ReclaimStalledResources(AbortToken);

        var thrown = await act.Should().ThrowAsync<JobReclaimException>();
        thrown.Which.Reclaimed.Should().Be(new JobReclaimCounts { Released = otherSweepFails ? 0 : 2 });
        thrown.Which.InnerExceptions.OfType<InvalidOperationException>().Should().HaveCount(otherSweepFails ? 1 : 0);
        await sut.Provider.DidNotReceiveWithAnyArgs().ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken);
    }

    [Fact]
    public async Task reclaim_stalled_resources_carries_moved_rows_when_the_reconcile_is_cancelled()
    {
        var sut = _CreateSut();
        sut.Provider.ReclaimStalledTimeJobsAsync(AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(new JobReclaimCounts { Skipped = 1 }));
        sut.Provider.ReclaimStalledCronJobOccurrencesAsync(AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(default(JobReclaimCounts)));
        sut.Provider.ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken)
            .ReturnsForAnyArgs(Task.FromException<DateTimeOffset?>(new OperationCanceledException()));

        var act = () => sut.Manager.ReclaimStalledResources(AbortToken);

        var thrown = await act.Should().ThrowAsync<JobReclaimException>();
        thrown.Which.Reclaimed.Should().Be(new JobReclaimCounts { Skipped = 1 });
    }

    [Fact]
    public async Task release_dead_node_resources_batch_stops_at_a_cancel_and_keeps_the_rows_moved()
    {
        var sut = _CreateSut();
        sut.Provider.ReleaseDeadNodeTimeJobResourcesAsync(default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromException<JobReclaimCounts>(new OperationCanceledException()));
        sut.Provider.ReleaseDeadNodeOccurrenceResourcesAsync(default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(new JobReclaimCounts { Released = 1 }));

        var act = () => sut.Manager.ReleaseDeadNodeResources(["node-a@1", "node-b@1"], AbortToken);

        var thrown = await act.Should().ThrowAsync<JobReclaimException>();
        thrown.Which.Reclaimed.Should().Be(new JobReclaimCounts { Released = 1 });
        await sut.Provider.DidNotReceive().ReleaseDeadNodeTimeJobResourcesAsync("node-b@1", AbortToken);
    }

    [Fact]
    public async Task reclaim_stalled_resources_stays_a_cancellation_when_nothing_moved_or_failed()
    {
        var sut = _CreateSut();
        sut.Provider.ReclaimStalledTimeJobsAsync(AbortToken)
            .ReturnsForAnyArgs(Task.FromException<JobReclaimCounts>(new OperationCanceledException()));
        sut.Provider.ReclaimStalledCronJobOccurrencesAsync(AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(default(JobReclaimCounts)));

        var act = () => sut.Manager.ReclaimStalledResources(AbortToken);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task reclaim_stalled_resources_carries_moved_rows_when_a_phase_fails(bool reconcileFails)
    {
        var sut = _CreateSut();
        if (reconcileFails)
        {
            sut.Provider.ReclaimStalledTimeJobsAsync(AbortToken)
                .ReturnsForAnyArgs(Task.FromResult(new JobReclaimCounts { Skipped = 1 }));
            sut.Provider.ReclaimStalledCronJobOccurrencesAsync(AbortToken)
                .ReturnsForAnyArgs(Task.FromResult(new JobReclaimCounts { Released = 1 }));
            sut.Provider.ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken)
                .ReturnsForAnyArgs(
                    Task.FromException<DateTimeOffset?>(new InvalidOperationException("reconcile failed"))
                );
        }
        else
        {
            sut.Provider.ReclaimStalledTimeJobsAsync(AbortToken)
                .ReturnsForAnyArgs(Task.FromException<JobReclaimCounts>(new InvalidOperationException("store blip")));
            sut.Provider.ReclaimStalledCronJobOccurrencesAsync(AbortToken)
                .ReturnsForAnyArgs(Task.FromResult(new JobReclaimCounts { Released = 1, MarkedFailed = 2 }));
            sut.Provider.ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken)
                .ReturnsForAnyArgs(Task.FromResult<DateTimeOffset?>(null));
        }

        var act = () => sut.Manager.ReclaimStalledResources(AbortToken);

        var thrown = await act.Should().ThrowAsync<JobReclaimException>();
        thrown
            .Which.Reclaimed.Should()
            .Be(
                reconcileFails
                    ? new JobReclaimCounts { Released = 1, Skipped = 1 }
                    : new JobReclaimCounts { Released = 1, MarkedFailed = 2 }
            );
        await sut.Provider.Received(1).ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken);
    }

    /// <summary>
    /// The dashboard notification is awaited INSIDE the claim enumeration. When it threw (SignalR backplane outage,
    /// client backpressure) the exception aborted the enumeration, so rows the claim strategy had already committed
    /// as Queued+leased never reached the scheduler and stayed unclaimable by any node until the lease lapsed — a
    /// pure observability channel degrading core scheduling. It must be best-effort.
    /// </summary>
    [Fact]
    public async Task get_next_jobs_still_dispatches_claimed_jobs_when_the_dashboard_notification_throws()
    {
        var sut = _CreateSut();
        var first = _TimeJob("first", scheduledAt: _StoreNow);
        var second = _TimeJob("second", scheduledAt: _StoreNow);
        _PeekReturns(sut.Provider, new EarliestTimeJobs { StoreNow = _StoreNow, Jobs = [first, second] });
        sut.Provider.QueueTimeJobsAsync(default!, AbortToken)
            .ReturnsForAnyArgs(new[] { first, second }.ToAsyncEnumerable());
        // The FIRST notification fails, so a regression abandons both claims: the throwing row and everything the
        // enumeration would still have yielded after it.
        sut.Sender.UpdateTimeJobNotifyAsync(first).Returns(_ => throw new InvalidOperationException("hub offline"));

        var (_, functions) = await sut.Manager.GetNextJobs(AbortToken);

        functions.Select(x => x.JobId).Should().Equal(first.Id, second.Id);
        // Best-effort means best-effort: the claims stand, so nothing is released back to Idle.
        await sut.Provider.DidNotReceiveWithAnyArgs().ReleaseAcquiredTimeJobsAsync(default!, default!, AbortToken);
    }

    /// <summary>
    /// When the claim enumeration itself aborts, the rows it already yielded are durably Queued+leased but sit in no
    /// execution context, so the scheduler's catch-all cannot return them. They must be released at the source.
    /// </summary>
    [Fact]
    public async Task get_next_jobs_releases_rows_claimed_before_the_claim_enumeration_aborted()
    {
        var sut = _CreateSut();
        var claimed = _TimeJob("claimed", scheduledAt: _StoreNow);
        claimed.Lease = TestLeases.Held(_ClaimOwner, expiresAt: null);
        _PeekReturns(sut.Provider, new EarliestTimeJobs { StoreNow = _StoreNow, Jobs = [claimed] });
        sut.Provider.QueueTimeJobsAsync(default!, AbortToken).ReturnsForAnyArgs(_ClaimThenFail(claimed));

        var act = () => sut.Manager.GetNextJobs(AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await sut
            .Provider.Received(1)
            .ReleaseAcquiredTimeJobsAsync(
                Arg.Is<FencedRow<Guid>[]>(rows =>
                    rows.Single() == JobsLeaseTables.TimeJob(claimed.Id, claimed.Lease.Generation)
                ),
                _ClaimOwner,
                Arg.Any<CancellationToken>()
            );
    }

    /// <summary>
    /// One poll claims cron rows, then time jobs, then expired workflow completions. A restart request can cancel it
    /// between two of those steps, and the rows of the finished steps are then in no execution context either.
    /// </summary>
    [Fact]
    public async Task get_next_jobs_releases_the_rows_of_finished_claim_steps_when_a_later_step_is_cancelled()
    {
        var sut = _CreateSut();
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Expression = "0 * * * * *",
        };
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            CronJob = cron,
            Function = cron.Function,
            ScheduledAt = _StoreNow,
            Lease = TestLeases.Held(_ClaimOwner, expiresAt: null),
        };
        var timeJob = _TimeJob("claimed", scheduledAt: _StoreNow);
        timeJob.Lease = TestLeases.Held(_ClaimOwner, expiresAt: null);
        _PeekReturns(sut.Provider, new EarliestTimeJobs { StoreNow = _StoreNow, Jobs = [timeJob] });
        sut.Provider.GetEarliestAvailableCronOccurrenceAsync(default!, AbortToken).ReturnsForAnyArgs(occurrence);
        sut.Provider.GetNextWorkflowDeadlineAsync(AbortToken)
            .ReturnsForAnyArgs(new WorkflowDeadlinePeek { StoreNow = _StoreNow, HasDueExpired = true });
        sut.Provider.QueueCronJobOccurrencesAsync(default!, AbortToken)
            .ReturnsForAnyArgs(new[] { occurrence }.ToAsyncEnumerable());
        sut.Provider.QueueTimeJobsAsync(default!, AbortToken).ReturnsForAnyArgs(new[] { timeJob }.ToAsyncEnumerable());
        using var poll = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        sut.Provider.ClaimExpiredWorkflowCompletionsAsync(default, AbortToken)
            .ReturnsForAnyArgs(_ => _CancelThenClaim(poll));

        var act = () => sut.Manager.GetNextJobs(poll.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await sut
            .Provider.Received(1)
            .ReleaseAcquiredTimeJobsAsync(
                Arg.Is<FencedRow<Guid>[]>(rows =>
                    rows.Single() == JobsLeaseTables.TimeJob(timeJob.Id, timeJob.Lease.Generation)
                ),
                _ClaimOwner,
                CancellationToken.None
            );
        await sut
            .Provider.Received(1)
            .ReleaseAcquiredCronJobOccurrencesAsync(
                Arg.Is<FencedRow<Guid>[]>(rows =>
                    rows.Single() == JobsLeaseTables.CronOccurrence(occurrence.Id, occurrence.Lease.Generation)
                ),
                _ClaimOwner,
                CancellationToken.None
            );
    }

    /// <summary>
    /// A row that is not due yet only sets the wake. Claiming it at the peek would hold a lease and a cluster slot for
    /// work that is not running, and the store refuses such a claim anyway.
    /// </summary>
    [Fact]
    public async Task get_next_jobs_sleeps_toward_a_future_time_job_without_claiming_it()
    {
        var sut = _CreateSut();
        var future = _TimeJob("future", scheduledAt: _StoreNow.AddSeconds(30));
        _PeekReturns(sut.Provider, new EarliestTimeJobs { StoreNow = _StoreNow, Jobs = [future] });

        var (wake, functions) = await sut.Manager.GetNextJobs(AbortToken);

        functions.Should().BeEmpty();
        wake.WakeAtStore.Should().Be(future.ScheduledAt);
        wake.Remaining.Should().Be(TimeSpan.FromSeconds(30));
        sut.Provider.DidNotReceiveWithAnyArgs().QueueTimeJobsAsync(default!, AbortToken);
    }

    /// <summary>
    /// The peek groups rows by their second. Polled before that second, nothing is claimed, so the store is never asked
    /// for rows it would refuse; at the due poll the earliest row is due and the claim's slack covers the rest of the
    /// second, so both are claimed together.
    /// </summary>
    [Fact]
    public async Task get_next_jobs_claims_a_second_of_time_jobs_only_once_its_earliest_row_is_due()
    {
        var sut = _CreateSut();
        var early = _TimeJob("early", scheduledAt: _StoreNow.AddMilliseconds(100));
        var late = _TimeJob("late", scheduledAt: _StoreNow.AddMilliseconds(900));
        _PeekReturns(
            sut.Provider,
            new EarliestTimeJobs { StoreNow = _StoreNow.AddMilliseconds(-500), Jobs = [early, late] }
        );
        sut.Provider.QueueTimeJobsAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ => new[] { early, late }.ToAsyncEnumerable());

        var (beforeWake, beforeFunctions) = await sut.Manager.GetNextJobs(AbortToken);

        beforeFunctions.Should().BeEmpty();
        beforeWake.Remaining.Should().Be(TimeSpan.FromMilliseconds(600));
        sut.Provider.DidNotReceiveWithAnyArgs().QueueTimeJobsAsync(default!, AbortToken);

        _PeekReturns(sut.Provider, new EarliestTimeJobs { StoreNow = early.ScheduledAt, Jobs = [early, late] });

        var (dueWake, dueFunctions) = await sut.Manager.GetNextJobs(AbortToken);

        dueFunctions.Select(x => x.JobId).Should().Equal(early.Id, late.Id);
        // Returned functions always come with a wake that is due now; nothing claimed is left to sleep on.
        dueWake.Remaining.Should().Be(TimeSpan.Zero);
        sut.Provider.Received(1)
            .QueueTimeJobsAsync(
                Arg.Is<TimeJobEntity[]>(x => x.Length == 2 && x[0] == early && x[1] == late),
                Arg.Any<CancellationToken>()
            );
    }

    /// <summary>
    /// A provider that reports no store instant gives the manager nothing to measure due-ness against, so the claim is
    /// made and the provider's own due filter decides.
    /// </summary>
    [Fact]
    public async Task get_next_jobs_claims_a_time_job_when_the_provider_reports_no_store_anchor()
    {
        var sut = _CreateSut();
        var due = _TimeJob("anchorless", scheduledAt: _StoreNow);
        _PeekReturns(sut.Provider, new EarliestTimeJobs { StoreNow = null, Jobs = [due] });
        sut.Provider.QueueTimeJobsAsync(default!, AbortToken).ReturnsForAnyArgs(new[] { due }.ToAsyncEnumerable());

        var (wake, functions) = await sut.Manager.GetNextJobs(AbortToken);

        functions.Select(x => x.JobId).Should().Equal(due.Id);
        wake.Remaining.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task run_timed_out_tickers_preserves_the_cron_recovery_stamp()
    {
        var sut = _CreateSut();
        var earliestMissed = new DateTimeOffset(2026, 7, 26, 15, 0, 0, TimeSpan.Zero);
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = Guid.NewGuid(),
            ScheduledAt = earliestMissed,
            RecoveredFrom = earliestMissed,
            CronJob = new CronJobEntity { Function = "reclaimed-recovery" },
        };
        _TimedOutReturns(sut.Provider, occurrences: [occurrence]);

        var contexts = await sut.Manager.RunTimedOutTickers(AbortToken);

        var context = contexts.Should().ContainSingle().Which;
        context.JobId.Should().Be(occurrence.Id);
        context.ScheduledAt.Should().Be(earliestMissed);
        context.RecoveredFrom.Should().Be(earliestMissed);
    }

    [Fact]
    public async Task should_wake_the_scheduler_at_most_once_per_second_when_the_stall_pass_keeps_finding_a_due_child()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 17, 10, 0, 0, TimeSpan.Zero));
        var sut = _CreateSut(clock);
        var scheduler = Substitute.For<IJobsHostScheduler>();
        sut.Services.GetService(typeof(IJobsHostScheduler)).Returns(scheduler);
        sut.Provider.ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult<DateTimeOffset?>(_StoreNow));

        await sut.Manager.ReclaimStalledResources(AbortToken);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await sut.Manager.ReclaimStalledResources(AbortToken);

        scheduler.Received(1).RestartIfNeeded(_StoreNow);

        clock.Advance(TimeSpan.FromSeconds(1));
        await sut.Manager.ReclaimStalledResources(AbortToken);

        scheduler.Received(2).RestartIfNeeded(_StoreNow);
    }

    [Fact]
    public async Task should_wake_the_scheduler_at_once_when_the_stall_pass_finds_another_due_time()
    {
        var sut = _CreateSut(new FakeTimeProvider(new DateTimeOffset(2026, 7, 17, 10, 0, 0, TimeSpan.Zero)));
        var scheduler = Substitute.For<IJobsHostScheduler>();
        sut.Services.GetService(typeof(IJobsHostScheduler)).Returns(scheduler);
        var futureChild = _StoreNow.AddHours(1);
        sut.Provider.ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken)
            .ReturnsForAnyArgs(
                Task.FromResult<DateTimeOffset?>(futureChild),
                Task.FromResult<DateTimeOffset?>(_StoreNow)
            );

        await sut.Manager.ReclaimStalledResources(AbortToken);
        await sut.Manager.ReclaimStalledResources(AbortToken);

        scheduler.Received(1).RestartIfNeeded(futureChild);
        scheduler.Received(1).RestartIfNeeded(_StoreNow);
    }

    [Fact]
    public async Task should_purge_each_status_by_its_own_window_in_bounded_batches()
    {
        var sut = _CreateSut();
        var purged = new FinishedJobPurgeResult { PurgedTimeJobs = 3, PurgedCronJobOccurrences = 2 };
        FinishedJobPurgeRequest? request = null;
        sut.Provider.PurgeFinishedJobsAsync(
                Arg.Do<FinishedJobPurgeRequest>(x => request = x),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(purged));

        var result = await sut.Manager.PurgeFinishedJobsAsync(
            new FinishedJobPurgeRequest
            {
                SucceededRetention = TimeSpan.FromHours(24),
                FailedRetention = TimeSpan.FromDays(15),
                CronOccurrenceSucceededRetention = TimeSpan.FromDays(20),
                CronOccurrenceFailedRetention = TimeSpan.FromDays(30),
                MaxBatchSize = 250,
                MaxBatches = 10,
            },
            AbortToken
        );

        result.Should().Be(purged);
        request.Should().NotBeNull();
        request!.SucceededRetention.Should().Be(TimeSpan.FromHours(24));
        request.FailedRetention.Should().Be(TimeSpan.FromDays(15));
        request.CronOccurrenceSucceededRetention.Should().Be(TimeSpan.FromDays(20));
        request.CronOccurrenceFailedRetention.Should().Be(TimeSpan.FromDays(30));
        request.MaxBatchSize.Should().Be(250);
        request.MaxBatches.Should().Be(10);
    }

    [Fact]
    public async Task should_purge_expired_workflows_in_bounded_batches()
    {
        var sut = _CreateSut();
        var purged = new WorkflowPurgeResult { PurgedCount = 4, PurgedWorkflowIds = [Guid.NewGuid()] };
        sut.Provider.PurgeExpiredWorkflowsAsync(100, Arg.Any<CancellationToken>()).Returns(Task.FromResult(purged));

        var result = await sut.Manager.PurgeExpiredWorkflowsAsync(AbortToken);

        result.Should().Be(purged);
        await sut.Provider.Received(1).PurgeExpiredWorkflowsAsync(100, AbortToken);
    }

    private sealed record Sut(
        InternalJobsManager Manager,
        IJobPersistenceProvider Provider,
        IJobsNotificationHubSender Sender,
        IServiceProvider Services
    );

    private static Sut _CreateSut(
        TimeProvider? timeProvider = null,
        IGuidGenerator? guidGenerator = null,
        SchedulerOptionsBuilder? schedulerOptions = null,
        string? liveOwner = null
    )
    {
        var provider = Substitute.For<IJobPersistenceProvider>();
        var sender = Substitute.For<IJobsNotificationHubSender>();
        var services = Substitute.For<IServiceProvider>();
        var ownerIdentity = Substitute.For<IJobsOwnerIdentity>();
        ownerIdentity
            .TryGetStampOwner(out Arg.Any<string?>())
            .Returns(call =>
            {
                call[0] = liveOwner;
                return liveOwner is not null;
            });
        services.GetService(typeof(IJobsOwnerIdentity)).Returns(ownerIdentity);

        var manager = new InternalJobsManager(
            provider,
            timeProvider ?? new FakeTimeProvider(new DateTimeOffset(2026, 7, 17, 10, 0, 0, TimeSpan.Zero)),
            sender,
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager>.Instance,
            JobsRequestSerializationOptions.Default,
            guidGenerator ?? Substitute.For<IGuidGenerator>(),
            services,
            schedulerOptions ?? new SchedulerOptionsBuilder()
        );

        return new Sut(manager, provider, sender, services);
    }

    private static TimeJobEntity _TimeJob(
        string function,
        DateTimeOffset? scheduledAt = null,
        string? tenantId = null,
        RunCondition? runCondition = null,
        TimeJobEntity[]? children = null
    )
    {
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = function,
            ScheduledAt = scheduledAt,
            TenantId = tenantId,
        };
        if (runCondition.HasValue)
        {
            job.RunCondition = runCondition.Value;
        }

        if (children is not null)
        {
            job.Children = [.. children];
        }

        return job;
    }

    private static JobExecutionState _ReleaseState(
        Guid jobId,
        JobType type,
        string functionName = "fn",
        string claimOwner = _ClaimOwner
    )
    {
        return new JobExecutionState
        {
            JobId = jobId,
            FunctionName = functionName,
            Type = type,
            ScheduledAt = _StoreNow,
            RetryDelays = [TimeSpan.Zero],
            Status = JobStatus.Queued,
            RunCondition = RunCondition.OnSuccess,
            ClaimOwner = claimOwner,
            ClaimGeneration = _ClaimGeneration,
        };
    }

    private static void _PeekReturns(IJobPersistenceProvider provider, EarliestTimeJobs peek)
    {
        // Route the cron side to empty so only the time-job pickup flows through GetNextJobs.
        provider.GetEarliestTimeJobsAsync(AbortToken).ReturnsForAnyArgs(peek);
        provider.GetAllCronJobExpressionsAsync(AbortToken).ReturnsForAnyArgs([]);
        provider
            .GetEarliestAvailableCronOccurrenceAsync(default!, AbortToken)
            .ReturnsForAnyArgs((CronJobOccurrenceEntity)null!);
    }

    private static void _TimedOutReturns(
        IJobPersistenceProvider provider,
        TimeJobEntity[]? timeJobs = null,
        CronJobOccurrenceEntity[]? occurrences = null
    )
    {
        provider
            .QueueTimedOutTimeJobsAsync(AbortToken)
            .ReturnsForAnyArgs(
                timeJobs is null ? AsyncEnumerable.Empty<TimeJobEntity>() : timeJobs.ToAsyncEnumerable()
            );
        provider
            .QueueTimedOutCronJobOccurrencesAsync(AbortToken)
            .ReturnsForAnyArgs(
                occurrences is null ? AsyncEnumerable.Empty<CronJobOccurrenceEntity>() : occurrences.ToAsyncEnumerable()
            );
    }

    private static async IAsyncEnumerable<TimeJobEntity> _ClaimThenFail(TimeJobEntity claimed)
    {
        yield return claimed;
        await Task.Yield();

        throw new InvalidOperationException("claim batch failed");
    }

    private static async IAsyncEnumerable<TimeJobEntity> _CancelThenClaim(CancellationTokenSource poll)
    {
        await poll.CancelAsync();
        poll.Token.ThrowIfCancellationRequested();

        yield break;
    }
}
