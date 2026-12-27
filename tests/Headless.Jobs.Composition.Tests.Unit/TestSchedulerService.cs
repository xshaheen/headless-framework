// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.JobsThreadPool;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

internal static class TestSchedulerService
{
    /// <summary>
    /// The scheduler service over <paramref name="taskScheduler"/>, for tests that drive its start and stop without a
    /// host. Its loop finds no due job unless <paramref name="manager"/> returns one.
    /// </summary>
    public static JobsSchedulerBackgroundService Create(
        JobsTaskScheduler taskScheduler,
        IInternalJobManager? manager = null,
        IHostApplicationLifetime? hostLifetime = null,
        IJobFunctionConcurrencyGate? concurrencyGate = null,
        JobFunctionRegistry? functionRegistry = null
    )
    {
        manager ??= IdleManager();
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        var serviceProvider = services.BuildServiceProvider();
        var registry = functionRegistry ?? JobFunctionRegistryBuilder.Build([], [], []);

        var handler = new JobsExecutionTaskHandler(
            serviceProvider,
            TimeProvider.System,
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

        return new JobsSchedulerBackgroundService(
            new JobsExecutionContext(),
            registry,
            handler,
            taskScheduler,
            manager,
            concurrencyGate ?? new JobFunctionConcurrencyGate(),
            TimeProvider.System,
            ownerIdentity,
            new SchedulerOptionsBuilder(),
            TestActivationBarrier.Opened(),
            NullLogger<JobsSchedulerBackgroundService>.Instance,
            hostLifetime
        );
    }

    /// <summary>A manager that finds nothing due and lets every job a test dispatches run to its end.</summary>
    public static IInternalJobManager IdleManager()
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
            .SetTickersInProgress(Arg.Any<JobExecutionState[]>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(call.Arg<JobExecutionState[]>()));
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
            .UpdateTickerAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1));

        return manager;
    }
}
