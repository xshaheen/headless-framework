// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Threading.Channels;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.JobsThreadPool;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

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
                .PurgeFinishedJobsAsync(
                    succeededRetention: null,
                    failedRetention: null,
                    cronOccurrenceSucceededRetention: null,
                    cronOccurrenceFailedRetention: null,
                    AbortToken
                );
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
                _retention.Succeeded,
                _retention.Failed,
                _retention.CronOccurrenceSucceeded,
                _retention.CronOccurrenceFailed,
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
                    _retention.Succeeded,
                    _retention.Failed,
                    _retention.CronOccurrenceSucceeded,
                    _retention.CronOccurrenceFailed,
                    Arg.Any<CancellationToken>()
                );

            clock.Advance(_period);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
            await manager
                .Received(2)
                .PurgeFinishedJobsAsync(
                    _retention.Succeeded,
                    _retention.Failed,
                    _retention.CronOccurrenceSucceeded,
                    _retention.CronOccurrenceFailed,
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
            .PurgeFinishedJobsAsync(
                _retention.Succeeded,
                _retention.Failed,
                _retention.CronOccurrenceSucceeded,
                _retention.CronOccurrenceFailed,
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException<FinishedJobPurgeResult>(new TimeoutException("store is busy")));
        var clock = new TimerSignalingFakeTimeProvider();
        await using var harness = _Service(manager, clock, _retention);
        await harness.Service.StartAsync(AbortToken);

        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            await manager
                .Received(1)
                .PurgeFinishedJobsAsync(
                    _retention.Succeeded,
                    _retention.Failed,
                    _retention.CronOccurrenceSucceeded,
                    _retention.CronOccurrenceFailed,
                    Arg.Any<CancellationToken>()
                );
            await manager.Received(1).RunTimedOutTickers(Arg.Any<CancellationToken>());
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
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

    private static FallbackServiceHarness _Service(
        IInternalJobManager manager,
        TimeProvider clock,
        JobsRetentionOptions? retention = null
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

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            await taskScheduler.DisposeAsync().ConfigureAwait(false);
            await serviceProvider.DisposeAsync().ConfigureAwait(false);
        }
    }
}
