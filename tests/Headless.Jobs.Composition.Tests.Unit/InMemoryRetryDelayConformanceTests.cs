// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>Runs the retry delay scenario on the in-memory store.</summary>
public sealed class InMemoryRetryDelayConformanceTests : TestBase
{
    [Fact]
    public async Task should_wait_a_sub_second_delay_in_process_and_a_longer_one_in_the_store()
    {
        using var host = new HostBuilder()
            .UseEnvironment(EnvironmentNames.Test)
            .ConfigureServices(services =>
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<AlwaysFailingJobsModule>();
                    jobs.ConfigureScheduler(static scheduler =>
                        scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100)
                    );
                })
            )
            .Build();

        await host.StartAsync(AbortToken);
        try
        {
            await JobsRetryDelayScenarios.RunWaitsItsDelaysAsync(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}
