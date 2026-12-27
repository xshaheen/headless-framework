// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>The notification jobs state their own failure policies, so a consumer's host starts without naming them.</summary>
public sealed class NotificationJobPolicyTests : TestBase
{
    [Fact]
    public async Task should_start_a_host_that_sets_no_default_failure_policy()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(jobs => jobs.DisableBackgroundServices());
        services.AddHeadlessNotifications(setup => setup.UseInMemory().UseJobsDelivery());
        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().ToArray();

        // when
        foreach (var service in hosted)
        {
            await service.StartAsync(AbortToken);
        }

        // then
        var scheduler = provider.GetRequiredService<IJobScheduler>();
        var store = provider.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var message = new NotificationDispatchMessage { SendId = Guid.NewGuid() };
        var dispatch = await scheduler.EnqueueAsync(message, AbortToken);
        var sweep = await scheduler.EnqueueAsync<NotificationAbandonmentSweepJob>(AbortToken);
        (await store.GetTimeJobByIdAsync(dispatch, AbortToken))!.Retries.Should().BePositive();
        (await store.GetTimeJobByIdAsync(sweep, AbortToken))!.Retries.Should().Be(0);

        foreach (var service in hosted.Reverse())
        {
            await service.StopAsync(AbortToken);
        }
    }
}
