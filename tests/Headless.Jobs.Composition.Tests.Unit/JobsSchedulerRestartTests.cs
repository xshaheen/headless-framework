// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.JobsThreadPool;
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
