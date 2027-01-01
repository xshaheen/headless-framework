// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.JobsThreadPool;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// An app can stop the scheduler and start it again in the same process, through <see cref="IJobsHostScheduler"/> or
/// the dashboard. A stop must leave nothing behind that keeps the next start from running jobs, and a start must not
/// undo a stop that is still draining.
/// </summary>
public sealed class JobsSchedulerRestartTests : TestBase
{
    [Theory]
    [InlineData(JobPriority.Normal)]
    [InlineData(JobPriority.LongRunning)]
    public async Task should_run_work_queued_after_a_stop_and_a_start(JobPriority priority)
    {
        // given
        await using var pool = new JobsTaskScheduler(maxConcurrency: 1, TimeProvider.System);
        using var scheduler = TestSchedulerService.Create(pool);
        await scheduler.StartAsync(AbortToken);
        await scheduler.StopAsync(CancellationToken.None).Bounded();

        // when
        await scheduler.StartAsync(AbortToken);
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await pool.QueueAsync(
            _ =>
            {
                ran.TrySetResult();
                return Task.CompletedTask;
            },
            priority,
            AbortToken
        );

        // then
        await ran.Task.Bounded();
        pool.ExecutionCancellationToken.IsCancellationRequested.Should().BeFalse("the stop ended only its own run");
    }

    [Fact]
    public async Task should_wait_for_a_stop_that_is_still_draining_before_it_starts_again()
    {
        // given: a stop that waits for a running job
        await using var pool = new JobsTaskScheduler(maxConcurrency: 1, TimeProvider.System);
        using var scheduler = TestSchedulerService.Create(pool);
        await scheduler.StartAsync(AbortToken);
        var release = await _RunBlockingWorkAsync(pool);
        var stop = scheduler.StopAsync(CancellationToken.None);

        try
        {
            // when
            var start = scheduler.StartAsync(AbortToken);

            // then
            start.IsCompleted.Should().BeFalse("the rest of the stop would cancel whatever the start had begun");
            scheduler.IsRunning.Should().BeFalse();

            release.TrySetResult();
            await stop.Bounded();
            await start.Bounded();
            scheduler.IsRunning.Should().BeTrue();
            pool.IsDraining.Should().BeFalse();
        }
        finally
        {
            release.TrySetResult();
        }

        (await _RunBlockingWorkAsync(pool)).TrySetResult();
    }

    [Fact]
    public async Task should_keep_running_when_the_token_a_start_was_given_is_cancelled_later()
    {
        // given: a caller whose token ends with its request, as the dashboard's does
        using var polled = new SemaphoreSlim(0);
        var manager = TestSchedulerService.IdleManager();
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                polled.Release();
                return Task.FromResult((JobsWakeSchedule.Idle, Array.Empty<JobExecutionState>()));
            });
        await using var pool = new JobsTaskScheduler(maxConcurrency: 1, TimeProvider.System);
        using var scheduler = TestSchedulerService.Create(pool, manager);
        using var request = new CancellationTokenSource();
        await scheduler.StartAsync(request.Token);
        await polled.WaitAsync(AbortToken).Bounded();

        // when
        await request.CancelAsync();
        scheduler.Restart();

        // then
        await polled.WaitAsync(AbortToken).Bounded();
    }

    [Fact]
    public async Task should_refuse_a_start_whose_token_is_already_cancelled_and_accept_the_next_one()
    {
        // given
        await using var pool = new JobsTaskScheduler(maxConcurrency: 1, TimeProvider.System);
        using var scheduler = TestSchedulerService.Create(pool);

        // when
        var act = () => scheduler.StartAsync(new CancellationToken(canceled: true));

        // then: the scheduler never reports a loop that does not exist
        await act.Should().ThrowAsync<OperationCanceledException>();
        scheduler.IsRunning.Should().BeFalse();

        await scheduler.StartAsync(AbortToken);
        scheduler.IsRunning.Should().BeTrue();
        scheduler.ExecuteTask!.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task should_refuse_a_start_while_the_host_stops()
    {
        // given
        using var stopping = new CancellationTokenSource();
        var hostLifetime = Substitute.For<IHostApplicationLifetime>();
        hostLifetime.ApplicationStopping.Returns(stopping.Token);
        await using var pool = new JobsTaskScheduler(maxConcurrency: 1, TimeProvider.System);
        using var scheduler = TestSchedulerService.Create(pool, hostLifetime: hostLifetime);
        await scheduler.StartAsync(AbortToken);
        await stopping.CancelAsync();
        await scheduler.StopAsync(CancellationToken.None).Bounded();

        // when
        var act = () => scheduler.StartAsync(AbortToken);

        // then: nothing would stop a loop started now
        await act.Should().ThrowAsync<OperationCanceledException>();
        scheduler.IsRunning.Should().BeFalse();
        pool.IsFrozen.Should().BeTrue();
    }

    [Fact]
    public async Task should_cancel_running_jobs_when_a_second_stop_runs_out_of_time_behind_a_draining_one()
    {
        // given: a stop without a deadline of its own that waits for a running job
        await using var pool = new JobsTaskScheduler(maxConcurrency: 1, TimeProvider.System);
        using var scheduler = TestSchedulerService.Create(pool);
        await scheduler.StartAsync(AbortToken);
        var release = await _RunBlockingWorkAsync(pool);
        var first = scheduler.StopAsync(CancellationToken.None);

        try
        {
            // when: the host's stop arrives, and its deadline passes
            using var deadline = new CancellationTokenSource();
            var second = scheduler.StopAsync(deadline.Token);
            await deadline.CancelAsync();
            await second.Bounded();

            // then: jobs run on the pool's token or on the loop's, so both must end
            pool.ExecutionCancellationToken.IsCancellationRequested.Should().BeTrue();
            await scheduler.ExecuteTask!.Bounded();
            first.IsCompleted.Should().BeFalse("the job ignores its cancellation, and the first stop has time left");
        }
        finally
        {
            release.TrySetResult();
            await first.Bounded();
        }
    }

    [Fact]
    public async Task should_keep_parked_long_running_admission_alive_across_scheduler_restart()
    {
        // given: one long-running slot already occupied when the scheduler claims a LongRunning job
        await using var pool = new JobsTaskScheduler(
            maxConcurrency: 1,
            TimeProvider.System,
            maxLongRunningConcurrency: 1
        );
        var blockerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await pool.QueueAsync(
            async _ =>
            {
                blockerStarted.TrySetResult();
                await releaseBlocker.Task.ConfigureAwait(false);
            },
            JobPriority.LongRunning,
            AbortToken
        );
        await blockerStarted.Task.Bounded();

        var longRunningJob = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = "jobs.long-running",
            Type = JobType.TimeJob,
            CachedPriority = JobPriority.LongRunning,
        };
        var registry = JobFunctionRegistryBuilder.Build(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [longRunningJob.FunctionName] = new()
                {
                    CronExpression = string.Empty,
                    Priority = JobPriority.LongRunning,
                    Delegate = (_, _, _) => Task.FromResult(Result.Success),
                    MaxConcurrency = 0,
                },
            },
            [],
            []
        );

        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var dueNow = new JobsWakeSchedule(now, now);
        var pollCount = 0;
        var secondPollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdPollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var longRunningAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = TestSchedulerService.IdleManager();
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var call = Interlocked.Increment(ref pollCount);
                if (call == 1)
                {
                    return Task.FromResult((dueNow, new[] { longRunningJob }));
                }

                if (call == 2)
                {
                    secondPollStarted.TrySetResult();
                }
                else if (call >= 3)
                {
                    thirdPollStarted.TrySetResult();
                }

                return Task.FromResult((JobsWakeSchedule.Idle, Array.Empty<JobExecutionState>()));
            });
        manager
            .SetTickersInProgress(Arg.Any<JobExecutionState[]>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var items = call.Arg<JobExecutionState[]>();
                if (items.Any(x => x.JobId == longRunningJob.JobId))
                {
                    longRunningAdmitted.TrySetResult();
                }

                return Task.FromResult(items);
            });

        using var scheduler = TestSchedulerService.Create(pool, manager, functionRegistry: registry);
        await scheduler.StartAsync(AbortToken);

        try
        {
            // Wait until the first poll returned the LongRunning job, queued its detached admission, and polled again.
            await secondPollStarted.Task.Bounded();

            // when: an unrelated restart cancels and disposes the previous iterationSource.Token
            scheduler.Restart();
            await thirdPollStarted.Task.Bounded();

            // Free the occupied long-running slot; the parked admission must still run.
            releaseBlocker.TrySetResult();

            // then
            await longRunningAdmitted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        }
        finally
        {
            releaseBlocker.TrySetResult();
            await scheduler.StopAsync(CancellationToken.None).Bounded();
        }
    }

    [Fact]
    public async Task should_release_only_unqueued_tail_when_freeze_interrupts_mid_dispatch()
    {
        // given: a batch of two jobs where Freeze() races after jobA is queued and before jobB is queued
        await using var pool = new JobsTaskScheduler(maxConcurrency: 2, TimeProvider.System);
        var jobA = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = "jobs.first",
            Type = JobType.TimeJob,
        };
        var jobB = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = "jobs.second",
            Type = JobType.TimeJob,
        };
        var registry = JobFunctionRegistryBuilder.Build(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [jobA.FunctionName] = new()
                {
                    CronExpression = string.Empty,
                    Priority = JobPriority.High,
                    Delegate = (_, _, _) => Task.FromResult(Result.Success),
                    MaxConcurrency = 0,
                },
                [jobB.FunctionName] = new()
                {
                    CronExpression = string.Empty,
                    Priority = JobPriority.Low,
                    Delegate = (_, _, _) => Task.FromResult(Result.Success),
                    MaxConcurrency = 0,
                },
            },
            [],
            []
        );

        var gate = Substitute.For<IJobFunctionConcurrencyGate>();
        gate.GetSemaphoreOrNull(Arg.Any<string>(), Arg.Any<int>())
            .Returns(call =>
            {
                if (string.Equals(call.Arg<string>(), jobB.FunctionName, StringComparison.Ordinal))
                {
                    pool.Freeze();
                }

                return (SemaphoreSlim?)null;
            });

        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var dueNow = new JobsWakeSchedule(now, now);
        var releasedBatches = new System.Collections.Concurrent.ConcurrentQueue<JobExecutionState[]>();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pollCount = 0;
        var manager = TestSchedulerService.IdleManager();
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref pollCount) == 1)
                {
                    return Task.FromResult((dueNow, new[] { jobA, jobB }));
                }

                return Task.FromResult((JobsWakeSchedule.Idle, Array.Empty<JobExecutionState>()));
            });
        manager
            .ReleaseAcquiredResources(Arg.Any<JobExecutionState[]>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                releasedBatches.Enqueue(call.Arg<JobExecutionState[]>());
                released.TrySetResult();
                return Task.CompletedTask;
            });

        using var scheduler = TestSchedulerService.Create(
            pool,
            manager,
            concurrencyGate: gate,
            functionRegistry: registry
        );
        await scheduler.StartAsync(AbortToken);

        try
        {
            // when
            await released.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            // then: jobA was already queued before Freeze(), so only jobB may be released
            var releasedIds = releasedBatches.SelectMany(batch => batch).Select(x => x.JobId).ToArray();
            releasedIds.Should().Equal(jobB.JobId);
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None).Bounded();
        }
    }

    private static async Task<TaskCompletionSource> _RunBlockingWorkAsync(JobsTaskScheduler pool)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await pool.QueueAsync(
            async _ =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
            },
            JobPriority.Normal,
            AbortToken
        );
        await started.Task.Bounded();

        return release;
    }
}
