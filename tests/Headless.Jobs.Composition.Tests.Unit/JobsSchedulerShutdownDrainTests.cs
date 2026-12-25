// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.JobsThreadPool;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

public sealed class JobsSchedulerShutdownDrainTests : TestBase
{
    private static readonly DateTimeOffset _ScheduledAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _waitBudget = TimeSpan.FromSeconds(10);

    // Fixed store anchor for the stubbed wake schedules below; only the distance to the wake matters here.
    private static readonly DateTimeOffset _StoreNow = new(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task stop_waits_for_in_flight_work_to_complete_within_the_shutdown_budget()
    {
        // A clean stop must drain: previously StopAsync froze the pool and cancelled every in-flight job with no
        // terminal write, so a routine deploy was indistinguishable from node death.
        await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        using var service = _Service(taskScheduler);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = false;
        await taskScheduler.QueueAsync(
            async _ =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
                completed = true;
            },
            JobPriority.Normal,
            AbortToken
        );
        await started.Task.WaitAsync(_waitBudget, AbortToken);

        var stop = service.StopAsync(CancellationToken.None);

        // StopAsync marks the pool draining and parks on the running job before it returns its task, so a stop that
        // abandoned the job (freeze, cancel, return) would already be complete or have cancelled it here.
        taskScheduler.IsDraining.Should().BeTrue();
        taskScheduler.ExecutionCancellationToken.IsCancellationRequested.Should().BeFalse();
        stop.IsCompleted.Should().BeFalse("stop must wait for in-flight work, not freeze-and-abandon it");

        release.TrySetResult();
        await stop.WaitAsync(_waitBudget, AbortToken);

        completed.Should().BeTrue("the drained job ran to completion instead of being cancelled");
    }

    [Fact]
    public async Task stop_returns_after_the_shutdown_budget_when_work_does_not_finish()
    {
        await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        using var service = _Service(taskScheduler);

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

        using var shutdownBudget = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        await service.StopAsync(shutdownBudget.Token).WaitAsync(_waitBudget, AbortToken);

        release.TrySetResult();
    }

    [Fact]
    public async Task generic_host_drains_immediate_work_before_cancelling_its_execution_lifetime()
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult((JobsWakeSchedule.Idle, Array.Empty<JobExecutionState>())));
        manager
            .RunTimedOutTickers(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Array.Empty<JobExecutionState>()));
        manager
            .ReclaimStalledResources(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(default(JobReclaimCounts)));
        manager
            .RenewLeaseAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(JobLeaseRenewalResult.Active));
        manager
            .IsTimeJobCancellationRequestedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<bool?>(false));
        manager
            .RebaseStaleFingerprintsAsync(
                Arg.Any<int>(),
                Arg.Any<Guid?>(),
                Arg.Any<Guid?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new CronFingerprintSweepResult
                {
                    Scanned = 0,
                    Rebased = 0,
                    Deferred = 0,
                    LostFence = 0,
                    HasMore = false,
                }
            );

        manager
            .SetTickersInProgress(Arg.Any<JobExecutionState[]>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(call.Arg<JobExecutionState[]>()));
        JobStatus? persistedStatus = null;
        manager
            .UpdateTickerAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                persistedStatus = callInfo.Arg<JobExecutionState>().Status;
                return Task.FromResult(1);
            });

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
        var executionTokenWasCancelled = false;

        var context = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = "immediate-drain",
            Type = JobType.TimeJob,
            ScheduledAt = _ScheduledAt,
            RetryDelays = [TimeSpan.Zero],
            Status = JobStatus.Queued,
            RunCondition = RunCondition.OnSuccess,
            CachedDelegate = async (_, _, cancellationToken) =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
                executionTokenWasCancelled = cancellationToken.IsCancellationRequested;
            },
        };

        await host.Services.GetRequiredService<IJobsDispatcher>().DispatchAsync([context], admitted: null, AbortToken);
        await started.Task.WaitAsync(_waitBudget, AbortToken);

        var applicationStopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var stoppingRegistration = host
            .Services.GetRequiredService<IHostApplicationLifetime>()
            .ApplicationStopping.Register(() => applicationStopping.TrySetResult());
        var stop = host.StopAsync(AbortToken);
        await applicationStopping.Task.WaitAsync(_waitBudget, AbortToken);

        stop.IsCompleted.Should().BeFalse("the Generic Host must allow immediate work to use its drain budget");
        executionTokenWasCancelled.Should().BeFalse("ApplicationStopping must not cancel immediate work before drain");

        release.TrySetResult();
        await stop.WaitAsync(_waitBudget, AbortToken);

        executionTokenWasCancelled.Should().BeFalse();
        context.Status.Should().Be(JobStatus.Succeeded);
        persistedStatus.Should().Be(JobStatus.Succeeded, "terminal status must be written during graceful drain");
    }

    [Fact]
    public async Task drain_does_not_route_the_live_loop_into_the_release_everything_fault_path()
    {
        // StopAsync freezes the pool, then drains while ExecuteAsync is still running. Previously the live
        // loop's next QueueAsync threw "Scheduler is frozen" into the catch-all, whose empty-form release
        // un-claimed every Queued row this owner holds — the very backlog the drain was waiting beside — once
        // per second for the whole drain window. The loop must idle behind the frozen guard instead, releasing
        // only its own parked claims by explicit id.
        await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    (
                        new JobsWakeSchedule(_StoreNow, _StoreNow.AddMilliseconds(100)),
                        new[] { new JobExecutionState { FunctionName = "drain-probe" } }
                    )
                )
            );
        using var service = _Service(taskScheduler, manager);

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

        await service.StartAsync(AbortToken);
        var stop = service.StopAsync(CancellationToken.None);

        try
        {
            // Hold the drain open long enough for the pre-fix loop to hit the frozen throw and enter its fault
            // path. The one-second delay happens only after that path has already released the owner's rows.
            // real-wait: a negative check; nothing signals that the drain reached its wait
            await Task.Delay(700, AbortToken);
            stop.IsCompleted.Should().BeFalse("the drain must still be waiting on the in-flight job");

            await manager
                .DidNotReceive()
                .ReleaseAcquiredResources(
                    Arg.Is<JobExecutionState[]>(x => x.Length == 0),
                    Arg.Any<CancellationToken>()
                );
        }
        finally
        {
            release.TrySetResult();
            await stop.WaitAsync(_waitBudget, AbortToken);
        }
    }

    private static JobsSchedulerBackgroundService _Service(
        JobsTaskScheduler taskScheduler,
        IInternalJobManager? manager = null
    )
    {
        manager ??= Substitute.For<IInternalJobManager>();
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        var serviceProvider = services.BuildServiceProvider();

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

        return new JobsSchedulerBackgroundService(
            new JobsExecutionContext(),
            JobFunctionRegistryBuilder.Build([], [], []),
            handler,
            taskScheduler,
            manager,
            new JobFunctionConcurrencyGate(),
            TimeProvider.System,
            ownerIdentity,
            new SchedulerOptionsBuilder(),
            TestActivationBarrier.Opened(),
            NullLogger<JobsSchedulerBackgroundService>.Instance
        );
    }
}
