// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.JobsThreadPool;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Shutdown must survive disposal racing it. A test host (WebApplicationFactory) starts the application's real
/// entry point, and disposing the factory fires ApplicationStopping, which releases that entry point's
/// <c>RunAsync</c> into its own concurrent host stop-then-dispose while the factory's own dispose sequence runs the
/// same host. The Generic Host does not serialize those sequences: whichever finishes first disposes the service
/// provider — and with it the JobsTaskScheduler's execution lifetime — while the other is still draining in-flight
/// jobs inside StopAsync. Every member here asserts that the losing racer completes without throwing instead of
/// surfacing ObjectDisposedException out of a hosted-service stop.
/// </summary>
public sealed class JobsSchedulerShutdownDisposeRaceTests : TestBase
{
    private static readonly DateTimeOffset _ScheduledAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _waitBudget = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task stop_completes_when_the_scheduler_is_disposed_mid_drain()
    {
        // Dispose-before-StopAsync while a job holds the drain open: StopAsync parks on
        // WaitForRunningTasksAsync, provider disposal disposes the scheduler's shutdown source, and the
        // post-drain cooperative cancel then threw ObjectDisposedException from the disposed source.
        await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        using var service = TestSchedulerService.Create(taskScheduler);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await taskScheduler.QueueAsync(
            async _ =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
            },
            JobPriority.Normal,
            AbortToken
        );
        await started.Task.WaitAsync(_waitBudget, AbortToken);

        var stop = service.StopAsync(CancellationToken.None);

        // StopAsync marks the pool draining and parks on the running job before it returns its task, so the drain is
        // open here; disposing now is what a concurrent host dispose does once it wins the race.
        taskScheduler.IsDraining.Should().BeTrue();
        stop.IsCompleted.Should().BeFalse("the drain must still be waiting on the in-flight job");
        await taskScheduler.DisposeAsync();

        release.TrySetResult();
        var act = async () => await stop.WaitAsync(_waitBudget, AbortToken);
        await act.Should().NotThrowAsync("a disposal racing the drain must not turn a graceful stop into a fault");
    }

    [Fact]
    public async Task stop_completes_when_the_scheduler_is_disposed_before_stop()
    {
        // The other interleaving: disposal wins completely before StopAsync runs, so the cooperative cancel and
        // the drain both run against an already-disposed scheduler. StopAsync must still complete gracefully.
        await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        using var service = TestSchedulerService.Create(taskScheduler);

        await service.StartAsync(AbortToken);
        await taskScheduler.DisposeAsync();

        var act = async () => await service.StopAsync(CancellationToken.None).WaitAsync(_waitBudget, AbortToken);
        await act.Should().NotThrowAsync("stopping after disposal must be a no-op, not a fault");
    }

    [Fact]
    public async Task concurrent_host_stop_and_dispose_do_not_fault_the_scheduler_stop()
    {
        // The host-level shape of the same race: a stop that is still draining when the provider is disposed.
        // WebApplicationFactory's dispose and the entry point's RunAsync continuation produce exactly these two
        // concurrent sequences over one host; neither the hosted-service stop nor the dispose may throw.
        var manager = TestSchedulerService.IdleManager();

        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(5));
                services.AddHeadlessJobs();
                services.AddSingleton(manager);
            })
            .Build();
        await host.StartAsync(AbortToken);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var context = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = "dispose-race-drain",
            Type = JobType.TimeJob,
            ScheduledAt = _ScheduledAt,
            RetryDelays = [TimeSpan.Zero],
            Status = JobStatus.Queued,
            RunCondition = RunCondition.OnSuccess,
            CachedDelegate = async (_, _, _) =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);

                return Result.Success;
            },
        };

        await host.Services.GetRequiredService<IJobsDispatcher>().DispatchAsync([context], admitted: null, AbortToken);
        await started.Task.WaitAsync(_waitBudget, AbortToken);

        var stop = host.StopAsync(CancellationToken.None);
        // real-wait: a negative check; nothing signals that the drain reached its wait
        await Task.Delay(200, AbortToken);
        stop.IsCompleted.Should().BeFalse("the drain must still be waiting on the in-flight job");

        // IHost does not declare IAsyncDisposable; the concrete Host does, and RunAsync's finally disposes it
        // through that interface when it wins the race.
        var dispose = ((IAsyncDisposable)host).DisposeAsync().AsTask();

        release.TrySetResult();

        var act = async () =>
        {
            await stop.WaitAsync(_waitBudget, AbortToken);
            await dispose.WaitAsync(_waitBudget, AbortToken);
        };
        await act.Should().NotThrowAsync("a concurrent dispose must not fault the draining stop sequence");
    }

    [Fact]
    public async Task wait_for_running_tasks_stops_when_scheduler_disposal_finishes_with_hung_work()
    {
        var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await taskScheduler.QueueAsync(
            async _ =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
            },
            JobPriority.Normal,
            AbortToken
        );
        await started.Task.WaitAsync(_waitBudget, AbortToken);

        var waitTask = taskScheduler.WaitForRunningTasksAsync(cancellationToken: AbortToken);

        try
        {
            await taskScheduler.DisposeAsync();
            var completed = await waitTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
            completed.Should().BeFalse("disposal ended with hung work still active");
            taskScheduler.ActiveDrainWaiters.Should().Be(0);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task wait_for_running_tasks_stops_when_cancelled_and_stop_async_leaves_no_abandoned_waiters()
    {
        await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        using var service = TestSchedulerService.Create(taskScheduler);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await taskScheduler.QueueAsync(
            async _ =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
            },
            JobPriority.Normal,
            AbortToken
        );
        await started.Task.WaitAsync(_waitBudget, AbortToken);

        try
        {
            using var directCts = new CancellationTokenSource();
            var directWait = taskScheduler.WaitForRunningTasksAsync(cancellationToken: directCts.Token);
            await directCts.CancelAsync();
            var directAct = () => directWait.WaitAsync(_waitBudget, AbortToken);
            await directAct.Should().ThrowAsync<OperationCanceledException>();
            taskScheduler.ActiveDrainWaiters.Should().Be(0);

            using var stopCts = new CancellationTokenSource();
            var stopTask = service.StopAsync(stopCts.Token);
            await stopCts.CancelAsync();
            await stopTask.WaitAsync(_waitBudget, AbortToken);
            taskScheduler
                .ActiveDrainWaiters.Should()
                .Be(0, "a cancelled stop must not leave drain polling loops behind");
        }
        finally
        {
            release.TrySetResult();
        }
    }
}
