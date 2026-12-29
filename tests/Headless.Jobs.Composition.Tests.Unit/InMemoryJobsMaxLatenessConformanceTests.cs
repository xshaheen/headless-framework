// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>Runs the maximum lateness scenarios on the in-memory store.</summary>
public sealed class InMemoryJobsMaxLatenessConformanceTests : TestBase
{
    [Fact]
    public async Task max_lateness_scenarios()
    {
        using var host = new HostBuilder()
            .UseEnvironment(EnvironmentNames.Test)
            .ConfigureServices(services =>
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<MaxLatenessTestModule>();
                    jobs.ConfigureScheduler(static scheduler =>
                        scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100)
                    );
                })
            )
            .Build();

        await host.StartAsync(AbortToken);
        try
        {
            await JobsMaxLatenessScenarios.MaxLatenessConformanceScenariosAsync(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task max_lateness_store_protocol()
    {
        using var host = new HostBuilder()
            .UseEnvironment(EnvironmentNames.Test)
            .ConfigureServices(services =>
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<MaxLatenessTestModule>();
                    jobs.DisableBackgroundServices();
                })
            )
            .Build();

        await host.StartAsync(AbortToken);
        try
        {
            await JobsMaxLatenessScenarios.StoreProtocolScenariosAsync(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task max_lateness_reclaim()
    {
        using var host = new HostBuilder()
            .UseEnvironment(EnvironmentNames.Test)
            .ConfigureServices(services =>
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<MaxLatenessTestModule>();
                    jobs.ConfigureScheduler(static scheduler => scheduler.LeaseDuration = TimeSpan.FromSeconds(3));
                    jobs.DisableBackgroundServices();
                })
            )
            .Build();

        await host.StartAsync(AbortToken);
        try
        {
            await JobsMaxLatenessScenarios.ReclaimScenariosAsync(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}
