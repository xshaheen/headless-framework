// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_record_only_what_its_delivery_needs_of_the_module(bool jobsDelivery)
    {
        // given what each call records for the package's module
        var jobs = _Registrations(
            new ServiceCollection().ConfigureJobs(static jobs => jobs.AddModule<NotificationsModule>())
        );
        var recorded = new ServiceCollection();
        GeneratedConsumers.Record<NotificationsModule>(recorded);
        var consumers = _Registrations(recorded);
        var needed = jobsDelivery ? jobs : [.. jobs, .. consumers];
        var everythingElse = _Registrations(new ServiceCollection().AddModule<NotificationsModule>())
            .Except(needed)
            .ToArray();

        // when
        var services = new ServiceCollection();
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            _ = jobsDelivery ? setup.UseJobsDelivery() : setup.UseMessagingDelivery();
        });

        // then
        everythingElse.Should().NotBeEmpty("adding the whole module leaves a mark of its own");
        _Registrations(services).Should().Contain(needed).And.NotIntersectWith(everythingElse);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_fail_the_start_naming_the_call_to_add_when_the_host_has_no_jobs_setup(bool jobsDelivery)
    {
        // given either delivery, because the sweep always runs through Jobs
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            _ = jobsDelivery ? setup.UseJobsDelivery() : setup.UseMessagingDelivery();
        });
        await using var provider = services.BuildServiceProvider();

        // when every host's start runs this validator first
        var start = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        (await start.Should().ThrowAsync<OptionsValidationException>()).WithMessage(
            "*Headless.Notifications.NotificationsModule*AddHeadlessJobs*"
        );
    }

    /// <summary>What a setup registers, without how often.</summary>
    private static string[] _Registrations(IServiceCollection services) =>
        [
            .. services
                .Select(static descriptor =>
                    $"{descriptor.ServiceType}: {descriptor.ImplementationType ?? descriptor.ImplementationInstance?.GetType()}"
                )
                .Distinct(StringComparer.Ordinal),
        ];
}
