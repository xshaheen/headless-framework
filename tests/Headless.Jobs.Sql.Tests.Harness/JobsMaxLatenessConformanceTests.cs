// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>Provider-neutral relational conformance suite for the maximum lateness of a job.</summary>
public abstract class JobsMaxLatenessConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual async Task max_lateness_scenarios()
    {
        await using var host = await _StartHostAsync("lateness");

        await JobsMaxLatenessScenarios.MaxLatenessConformanceScenariosAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task max_lateness_store_protocol()
    {
        await using var host = await _StartHostAsync("lateness-protocol", runBackgroundServices: false);

        await JobsMaxLatenessScenarios.StoreProtocolScenariosAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task max_lateness_reclaim()
    {
        await using var host = await _StartHostAsync(
            "lateness-reclaim",
            runBackgroundServices: false,
            leaseDuration: TimeSpan.FromSeconds(3)
        );

        await JobsMaxLatenessScenarios.ReclaimScenariosAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task slow_worker_clock_does_not_hide_lateness()
    {
        var clock = new BehindStoreTimeProvider(TimeSpan.FromHours(-1));
        await using var host = await _StartHostAsync("lateness-slow", timeProvider: clock);

        await JobsMaxLatenessScenarios.SlowWorkerClockScenarioAsync(host.Services, AbortToken);
    }

    private Task<StartedJobsHost> _StartHostAsync(
        string nodeId,
        bool runBackgroundServices = true,
        TimeProvider? timeProvider = null,
        TimeSpan? leaseDuration = null
    ) =>
        fixture.StartHostAsync(
            nodeId,
            timeProvider: timeProvider,
            leaseDuration: leaseDuration,
            configureJobs: static jobs =>
            {
                jobs.AddModule<MaxLatenessTestModule>();
                jobs.ConfigureScheduler(static scheduler =>
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100)
                );
            },
            runBackgroundServices: runBackgroundServices,
            cancellationToken: AbortToken
        );
}
