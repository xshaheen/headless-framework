// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Threading.Channels;
using Headless;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.JobsThreadPool;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.ExceptionExtensions;

namespace Tests;

/// <summary>
/// Pins how often the fallback loop sweeps for stalled work and expired idempotency reservations. While timed-out work
/// drains, the loop spins every 10 ms; neither sweep may ride along on every spin, only once per <see cref="SchedulerOptionsBuilder.FallbackIntervalChecker" />,
/// the same cadence an idle loop already has.
/// </summary>
public sealed class JobsFallbackStallSweepCadenceTests : TestBase
{
    private static readonly TimeSpan _period = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _drainSpin = TimeSpan.FromMilliseconds(10);

    [Fact]
    public async Task should_sweep_stalled_work_before_the_first_timed_out_pass_and_once_per_period_when_idle()
    {
        var manager = _Manager(drainingPasses: 0);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var harness = _Service(manager, clock);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            Received.InOrder(() =>
            {
                _ = manager.ReclaimStalledResources(Arg.Any<CancellationToken>());
                _ = manager.RunTimedOutTickers(Arg.Any<CancellationToken>());
            });

            clock.Advance(_period);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            await manager.Received(2).ReclaimStalledResources(Arg.Any<CancellationToken>());
            await manager.Received(2).RunTimedOutTickers(Arg.Any<CancellationToken>());
            await manager.Received(2).DeleteExpiredIdempotencyReservationsAsync(Arg.Any<CancellationToken>());
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_sweep_stalled_work_once_when_timed_out_work_drains_within_one_period()
    {
        const int drainingPasses = 4;
        var manager = _Manager(drainingPasses);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var harness = _Service(manager, clock);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            for (var pass = 0; pass < drainingPasses; pass++)
            {
                (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_drainSpin);
                clock.Advance(_drainSpin);
            }

            // The pass that finds nothing left parks the loop for a full period.
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            await manager.Received(drainingPasses + 1).RunTimedOutTickers(Arg.Any<CancellationToken>());
            await manager.Received(1).ReclaimStalledResources(Arg.Any<CancellationToken>());
            await manager.Received(1).DeleteExpiredIdempotencyReservationsAsync(Arg.Any<CancellationToken>());
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_sweep_stalled_work_again_when_a_period_elapses_mid_drain()
    {
        const int drainingPasses = 3;
        var manager = _Manager(drainingPasses);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var harness = _Service(manager, clock);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            // Pass 1 sweeps; pass 2, 10 ms later, does not.
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_drainSpin);
            clock.Advance(_drainSpin);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_drainSpin);

            // Pass 3 starts a full period after the first sweep, so it sweeps again.
            clock.Advance(_period);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_drainSpin);
            clock.Advance(_drainSpin);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            await manager.Received(drainingPasses + 1).RunTimedOutTickers(Arg.Any<CancellationToken>());
            await manager.Received(2).ReclaimStalledResources(Arg.Any<CancellationToken>());
            await manager.Received(2).DeleteExpiredIdempotencyReservationsAsync(Arg.Any<CancellationToken>());
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_still_run_timed_out_work_when_the_stall_sweep_fails(bool reclaimFails)
    {
        // given: a job is overdue, and the stall sweep fails in one of its two steps
        var manager = _Manager(drainingPasses: 1);
        var failure = new TimeoutException("store is busy");
        if (reclaimFails)
        {
            manager.ReclaimStalledResources(Arg.Any<CancellationToken>()).ThrowsAsync(failure);
        }
        else
        {
            manager.SweepExpiredDispatchGraceAsync(Arg.Any<CancellationToken>()).ThrowsAsync(failure);
        }

        var clock = new TimerSignalingFakeTimeProvider();
        await using var harness = _Service(manager, clock);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            // then: the same pass claims the overdue job, so the loop drains instead of waiting out its period
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_drainSpin);
            await manager.Received(1).RunTimedOutTickers(Arg.Any<CancellationToken>());

            // and: the failed sweep waits for its own period, so the drain does not repeat it
            clock.Advance(_drainSpin);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
            await manager.Received(2).RunTimedOutTickers(Arg.Any<CancellationToken>());
            await manager.Received(1).ReclaimStalledResources(Arg.Any<CancellationToken>());
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_run_timed_out_work_when_the_scheduler_requests_a_pass_after_a_failed_one()
    {
        // given: the first pass cannot claim the timed-out work
        var manager = _Manager(drainingPasses: 0);
        var passes = 0;
        manager
            .RunTimedOutTickers(Arg.Any<CancellationToken>())
            .Returns(_ =>
                Interlocked.Increment(ref passes) == 1
                    ? Task.FromException<JobExecutionState[]>(new TimeoutException("store is busy"))
                    : Task.FromResult<JobExecutionState[]>([])
            );
        var clock = new TimerSignalingFakeTimeProvider();
        var wake = new JobsFallbackWake();
        await using var harness = _Service(manager, clock, wake: wake);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
            await manager.Received(1).RunTimedOutTickers(Arg.Any<CancellationToken>());

            // when: the scheduler requests a pass, and the clock does not move
            wake.Request();

            // then: the pass runs the timed-out work now, and the stall sweep still waits for its own period
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
            await manager.Received(2).RunTimedOutTickers(Arg.Any<CancellationToken>());
            await manager.Received(1).ReclaimStalledResources(Arg.Any<CancellationToken>());
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_wait_for_a_request_when_the_long_running_backlog_refused_the_whole_pass()
    {
        // given: the only slot is busy and both waiting places are taken, and the timed-out job is long-running
        var manager = _Manager(drainingPasses: 0);
        manager
            .RunTimedOutTickers(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<JobExecutionState[]>([_LongRunningJob()]));
        var clock = new TimerSignalingFakeTimeProvider();
        var wake = new JobsFallbackWake();
        await using var harness = _Service(manager, clock, wake: wake);
        var release = await _FillLongRunningBacklogAsync(harness.TaskScheduler);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            // when, then: the pass hands the job back and waits a whole period instead of claiming it again at once
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
            await manager.Received(1).RunTimedOutTickers(Arg.Any<CancellationToken>());
            await manager
                .Received(1)
                .ReleaseAcquiredResources(Arg.Any<JobExecutionState[]?>(), Arg.Any<CancellationToken>());

            // and: a request starts one more pass
            wake.Request();
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
            await manager.Received(2).RunTimedOutTickers(Arg.Any<CancellationToken>());
        }
        finally
        {
            release.SetResult();
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_keep_draining_ordinary_work_when_the_same_pass_had_a_refused_long_running_job()
    {
        var manager = _Manager(drainingPasses: 0);
        manager
            .RunTimedOutTickers(Arg.Any<CancellationToken>())
            .Returns(_ =>
                Task.FromResult<JobExecutionState[]>([
                    _LongRunningJob(),
                    new JobExecutionState { JobId = Guid.NewGuid(), FunctionName = "timed-out" },
                ])
            );
        var clock = new TimerSignalingFakeTimeProvider();
        await using var harness = _Service(manager, clock);
        var release = await _FillLongRunningBacklogAsync(harness.TaskScheduler);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_drainSpin);
        }
        finally
        {
            release.SetResult();
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_not_purge_finished_jobs_unless_a_retention_window_is_set()
    {
        var manager = _Manager(drainingPasses: 0);
        var clock = new TimerSignalingFakeTimeProvider();
        await using var harness = _Service(manager, clock);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            await manager
                .DidNotReceiveWithAnyArgs()
                .PurgeFinishedJobsAsync(Arg.Any<FinishedJobPurgeRequest>(), AbortToken);
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_purge_finished_jobs_once_per_period()
    {
        var manager = _Manager(drainingPasses: 1);
        manager
            .PurgeFinishedJobsAsync(
                Arg.Is<FinishedJobPurgeRequest>(r =>
                    r.SucceededRetention == _retention.Succeeded
                    && r.FailedRetention == _retention.Failed
                    && r.CronOccurrenceSucceededRetention == _retention.CronOccurrenceSucceeded
                    && r.CronOccurrenceFailedRetention == _retention.CronOccurrenceFailed
                    && r.MaxBatchSize == _retention.BatchSize
                    && r.MaxBatches == _retention.MaxBatchesPerRun
                ),
                Arg.Any<CancellationToken>()
            )
            .Returns(new FinishedJobPurgeResult { PurgedTimeJobs = 500, PurgedCronJobOccurrences = 3 });
        var clock = new TimerSignalingFakeTimeProvider();
        await using var harness = _Service(manager, clock, _retention);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            // The first pass sweeps; the drain spin after it does not sweep again.
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_drainSpin);
            clock.Advance(_drainSpin);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
            await manager
                .Received(1)
                .PurgeFinishedJobsAsync(
                    Arg.Is<FinishedJobPurgeRequest>(r =>
                        r.SucceededRetention == _retention.Succeeded
                        && r.FailedRetention == _retention.Failed
                        && r.CronOccurrenceSucceededRetention == _retention.CronOccurrenceSucceeded
                        && r.CronOccurrenceFailedRetention == _retention.CronOccurrenceFailed
                        && r.MaxBatchSize == _retention.BatchSize
                        && r.MaxBatches == _retention.MaxBatchesPerRun
                    ),
                    Arg.Any<CancellationToken>()
                );

            clock.Advance(_period);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
            await manager
                .Received(2)
                .PurgeFinishedJobsAsync(
                    Arg.Is<FinishedJobPurgeRequest>(r =>
                        r.SucceededRetention == _retention.Succeeded
                        && r.FailedRetention == _retention.Failed
                        && r.CronOccurrenceSucceededRetention == _retention.CronOccurrenceSucceeded
                        && r.CronOccurrenceFailedRetention == _retention.CronOccurrenceFailed
                        && r.MaxBatchSize == _retention.BatchSize
                        && r.MaxBatches == _retention.MaxBatchesPerRun
                    ),
                    Arg.Any<CancellationToken>()
                );
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_still_run_timed_out_work_when_the_purge_fails()
    {
        var manager = _Manager(drainingPasses: 0);
        manager
            .PurgeFinishedJobsAsync(Arg.Any<FinishedJobPurgeRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<FinishedJobPurgeResult>(new TimeoutException("store is busy")));
        var clock = new TimerSignalingFakeTimeProvider();
        await using var harness = _Service(manager, clock, _retention);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            await manager
                .Received(1)
                .PurgeFinishedJobsAsync(Arg.Any<FinishedJobPurgeRequest>(), Arg.Any<CancellationToken>());
            await manager.Received(1).PurgeExpiredWorkflowsAsync(Arg.Any<CancellationToken>());
            await manager.Received(1).RunTimedOutTickers(Arg.Any<CancellationToken>());
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_still_run_finished_job_purge_and_timed_out_work_when_workflow_purge_fails()
    {
        var manager = _Manager(drainingPasses: 0);
        manager
            .PurgeExpiredWorkflowsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WorkflowPurgeResult>(new TimeoutException("workflow store is busy")));
        var clock = new TimerSignalingFakeTimeProvider();
        await using var harness = _Service(manager, clock, _retention);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            await manager
                .Received(1)
                .PurgeFinishedJobsAsync(Arg.Any<FinishedJobPurgeRequest>(), Arg.Any<CancellationToken>());
            await manager.Received(1).PurgeExpiredWorkflowsAsync(Arg.Any<CancellationToken>());
            await manager.Received(1).RunTimedOutTickers(Arg.Any<CancellationToken>());
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_still_run_the_purges_and_timed_out_work_when_the_expired_key_cleanup_fails(
        bool reservationsFail
    )
    {
        // given: every pass fails to delete expired keys, on either of the two stores the cleanup sweeps
        var manager = _Manager(drainingPasses: 0);
        var failure = new TimeoutException("key store is busy");
        if (reservationsFail)
        {
            manager.DeleteExpiredIdempotencyReservationsAsync(Arg.Any<CancellationToken>()).ThrowsAsync(failure);
        }
        else
        {
            manager.SweepExpiredSignalKeysAsync(Arg.Any<CancellationToken>()).ThrowsAsync(failure);
        }

        var clock = new TimerSignalingFakeTimeProvider();
        await using var harness = _Service(manager, clock);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            // when
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
            clock.Advance(_period);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            // then
            await manager.Received(2).DeleteExpiredIdempotencyReservationsAsync(Arg.Any<CancellationToken>());
            await manager.Received(2).PurgeExpiredWorkflowsAsync(Arg.Any<CancellationToken>());
            await manager.Received(2).RunTimedOutTickers(Arg.Any<CancellationToken>());
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_stop_workflow_purge_pass_when_time_budget_elapses()
    {
        var manager = _Manager(drainingPasses: 0);
        var clock = new TimerSignalingFakeTimeProvider();
        manager
            .PurgeExpiredWorkflowsAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // Simulate a slow batch consuming the 5-second pass budget; a second batch must not run in this pass.
                clock.Advance(TimeSpan.FromSeconds(6));
                return Task.FromResult(new WorkflowPurgeResult { PurgedCount = 100 });
            });
        await using var harness = _Service(manager, clock);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            await manager.Received(1).PurgeExpiredWorkflowsAsync(Arg.Any<CancellationToken>());
            await manager.Received(1).RunTimedOutTickers(Arg.Any<CancellationToken>());
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_purge_expired_workflows_once_per_period_on_fake_clock_and_drain_batches_across_passes()
    {
        // given a real in-memory store with 505 expired final workflows (> 500 per pass), one unexpired workflow, one
        // workflow without retention configured, and one workflow in CompensationFailed
        var start = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new TimerSignalingFakeTimeProvider();
        clock.Advance(start - clock.GetUtcNow());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessGuidGenerator();
        var schedulerOptions = new SchedulerOptionsBuilder
        {
            NodeId = "node-a",
            FallbackIntervalChecker = _period,
            // Deliberately leave WorkflowRetentionSeconds null on this worker host to prove it still sweeps
            // workflows stamped with PurgeAfter by another host.
        };
        services.AddSingleton(schedulerOptions);
        var serviceProvider = services.BuildServiceProvider();
        var store = new JobsInMemoryPersistenceProvider(serviceProvider);

        var expiredIds = new Guid[505];
        for (var i = 0; i < expiredIds.Length; i++)
        {
            expiredIds[i] = await _SeedCompletedWorkflowAsync(
                store,
                clock.GetUtcNow(),
                retentionSeconds: 3600,
                purgeAfter: clock.GetUtcNow().AddMinutes(10).AddSeconds(i),
                AbortToken
            );
        }

        var unexpiredId = await _SeedCompletedWorkflowAsync(
            store,
            clock.GetUtcNow(),
            retentionSeconds: 86_400,
            purgeAfter: clock.GetUtcNow().AddHours(24),
            AbortToken
        );
        var noRetentionId = await _SeedCompletedWorkflowAsync(
            store,
            clock.GetUtcNow(),
            retentionSeconds: null,
            purgeAfter: null,
            AbortToken
        );

        var manager = _RealInternalManager(store, clock, schedulerOptions, serviceProvider);
        await using var harness = _Service(manager, clock);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            // Pass 1 at t=0: nothing is expired yet, so every workflow stays.
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
            (await store.GetWorkflowAsync(expiredIds[0], AbortToken)).Should().NotBeNull();
            (await store.GetWorkflowAsync(noRetentionId, AbortToken)).Should().NotBeNull();

            // Advance fake clock past the 505 workflows' PurgeAfter (but still before unexpiredId's 24h window).
            clock.Advance(TimeSpan.FromHours(1));
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            // Pass 2 deletes the first bounded batch (500 oldest) and leaves the remaining 5 for pass 3.
            (await store.GetWorkflowAsync(expiredIds[0], AbortToken)).Should().BeNull();
            (await store.GetWorkflowAsync(expiredIds[499], AbortToken)).Should().BeNull();
            (await store.GetWorkflowAsync(expiredIds[500], AbortToken)).Should().NotBeNull();
            (await store.GetWorkflowAsync(unexpiredId, AbortToken)).Should().NotBeNull();
            (await store.GetWorkflowAsync(noRetentionId, AbortToken)).Should().NotBeNull();

            // Pass 3 (one FallbackIntervalChecker later) deletes the remaining 5 expired workflows.
            clock.Advance(_period);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            (await store.GetWorkflowAsync(expiredIds[500], AbortToken)).Should().BeNull();
            (await store.GetWorkflowAsync(expiredIds[504], AbortToken)).Should().BeNull();
            (await store.GetWorkflowAsync(unexpiredId, AbortToken)).Should().NotBeNull();
            (await store.GetWorkflowAsync(noRetentionId, AbortToken)).Should().NotBeNull();
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
            await serviceProvider.DisposeAsync();
        }
    }

    private static async Task<Guid> _SeedCompletedWorkflowAsync(
        JobsInMemoryPersistenceProvider store,
        DateTimeOffset now,
        int? retentionSeconds,
        DateTimeOffset? purgeAfter,
        CancellationToken ct
    )
    {
        var workflowId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var instance = new JobWorkflowInstanceEntity
        {
            Id = workflowId,
            Name = "wf-bg-sweep",
            RootFunction = "orders.start",
            Status = JobWorkflowStatus.Running,
            RetentionSeconds = retentionSeconds,
            CreatedAt = now,
        };
        var root = new TimeJobEntity
        {
            Id = workflowId,
            WorkflowId = workflowId,
            Function = "orders.start",
            Status = JobStatus.Idle,
            ScheduledAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = workflowId,
            Function = JobContract.WorkflowCompletionFunction,
            Status = JobStatus.Idle,
            ScheduledAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await store.AddWorkflowAsync(instance, root, completion, [], deadlineDuration: null, seeder: null, ct);

        var claimed = (await store.AcquireImmediateTimeJobsAsync([workflowId], ct)).Single();
        var done = new JobExecutionState
        {
            JobId = claimed.Id,
            FunctionName = claimed.Function,
            ClaimOwner = claimed.Lease.Holder!,
            ClaimGeneration = claimed.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);
        await store.UpdateTimeJobAsync(done, ct);

        var comp = (await store.AcquireImmediateTimeJobsAsync([completionId], ct)).Single();
        await store.CompleteWorkflowAsync(JobsLeaseTables.TimeJob(comp.Id, comp.Lease.Generation), workflowId, ct);

        if (purgeAfter is not null)
        {
            store.SetWorkflowPurgeAfterForTest(workflowId, purgeAfter);
        }

        return workflowId;
    }

    private static InternalJobsManager _RealInternalManager(
        JobsInMemoryPersistenceProvider store,
        TimeProvider clock,
        SchedulerOptionsBuilder schedulerOptions,
        IServiceProvider serviceProvider
    )
    {
        var ownerIdentity = Substitute.For<IJobsOwnerIdentity>();
        ownerIdentity.DisplayOwner.Returns("node-a");
        ownerIdentity.MembershipLostToken.Returns(CancellationToken.None);
        ownerIdentity
            .TryGetStampOwner(out Arg.Any<string?>())
            .Returns(call =>
            {
                call[0] = "node-a";
                return true;
            });

        return new InternalJobsManager(
            store,
            clock,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager>.Instance,
            JobsRequestSerializationOptions.Default,
            serviceProvider.GetRequiredService<IGuidGenerator>(),
            serviceProvider,
            schedulerOptions
        );
    }

    private static readonly JobsRetentionOptions _retention = new()
    {
        Succeeded = TimeSpan.FromHours(24),
        Failed = TimeSpan.FromDays(15),
        CronOccurrenceSucceeded = TimeSpan.FromDays(20),
        CronOccurrenceFailed = TimeSpan.FromDays(30),
    };

    // Returns one timed-out job for the first drainingPasses passes, then nothing. The admission claim reports the
    // job as taken by another node, so the queued work item ends without executing anything.
    private static IInternalJobManager _Manager(int drainingPasses)
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .ReclaimStalledResources(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(default(JobReclaimCounts)));
        var passes = 0;
        manager
            .RunTimedOutTickers(Arg.Any<CancellationToken>())
            .Returns(_ =>
                Task.FromResult<JobExecutionState[]>(
                    Interlocked.Increment(ref passes) <= drainingPasses
                        ? [new JobExecutionState { JobId = Guid.NewGuid(), FunctionName = "timed-out" }]
                        : []
                )
            );
        manager
            .SetTickersInProgress(Arg.Any<JobExecutionState[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Array.Empty<JobExecutionState>()));

        return manager;
    }

    private static JobExecutionState _LongRunningJob() =>
        new()
        {
            JobId = Guid.NewGuid(),
            FunctionName = "timed-out-long-running",
            CachedPriority = JobPriority.LongRunning,
        };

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
        await started.Task.WaitAsync(AbortToken);
        await taskScheduler.QueueAsync(_ => release.Task, JobPriority.LongRunning, AbortToken);
        await taskScheduler.QueueAsync(_ => release.Task, JobPriority.LongRunning, AbortToken);

        return release;
    }

    private static FallbackServiceHarness _Service(
        IInternalJobManager manager,
        TimeProvider clock,
        JobsRetentionOptions? retention = null,
        JobsFallbackWake? wake = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        var serviceProvider = services.BuildServiceProvider();
        var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        var handler = new JobsExecutionTaskHandler(
            serviceProvider,
            TimeProvider.System,
            Substitute.For<IJobsInstrumentation>(),
            manager,
            JobFunctionRegistryBuilder.Build([], [], []),
            new JobsExecutionCancellationRegistry(),
            new SchedulerOptionsBuilder(),
            NullLogger<JobsExecutionTaskHandler>.Instance,
            new JobsFunctionTagBound(JobFunctionRegistryBuilder.Build([], [], []))
        );

        var ownerIdentity = Substitute.For<IJobsOwnerIdentity>();
        ownerIdentity.MembershipLostToken.Returns(CancellationToken.None);

        return new FallbackServiceHarness(
            new JobsFallbackBackgroundService(
                manager,
                new SchedulerOptionsBuilder { FallbackIntervalChecker = _period },
                handler,
                taskScheduler,
                new JobFunctionConcurrencyGate(),
                JobFunctionRegistryBuilder.Build([], [], []),
                clock,
                ownerIdentity,
                TestActivationBarrier.Opened(),
                NullLogger<JobsFallbackBackgroundService>.Instance,
                wake: wake,
                retentionOptions: retention is null ? null : Options.Create(retention)
            ),
            taskScheduler,
            serviceProvider
        );
    }

    private sealed class FallbackServiceHarness(
        JobsFallbackBackgroundService service,
        JobsTaskScheduler taskScheduler,
        ServiceProvider serviceProvider
    ) : IAsyncDisposable
    {
        public JobsFallbackBackgroundService Service { get; } = service;

        public JobsTaskScheduler TaskScheduler { get; } = taskScheduler;

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            await TaskScheduler.DisposeAsync().ConfigureAwait(false);
            await serviceProvider.DisposeAsync().ConfigureAwait(false);
        }
    }
}
