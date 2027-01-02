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
        var store = provider.GetRequiredService<IJobPersistenceProvider>();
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
    [InlineData("acme")]
    [InlineData(null)]
    public async Task should_enqueue_a_delivery_without_the_application_wide_maximum_lateness(string? tenantId)
    {
        // given a host that bounds the lateness of every job
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.ConfigureDefaults(static defaults => defaults.WithMaxLateness(TimeSpan.FromMinutes(5)));
        });
        services.AddHeadlessNotifications(setup => setup.UseInMemory().UseJobsDelivery());
        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().ToArray();

        foreach (var service in hosted)
        {
            await service.StartAsync(AbortToken);
        }

        var delivery = provider.GetRequiredService<INotificationDelivery>();
        var scheduler = provider.GetRequiredService<IJobScheduler>();
        var store = provider.GetRequiredService<IJobPersistenceProvider>();

        // when
        await delivery.EnqueueAsync(
            new NotificationDispatchMessage { SendId = Guid.NewGuid(), TenantId = tenantId },
            correlationId: null,
            scheduledAt: null,
            unitOfWork: null,
            AbortToken
        );
        var control = await scheduler.EnqueueAsync(
            new NotificationDispatchMessage { SendId = Guid.NewGuid() },
            AbortToken
        );

        // then the delivery opts out, while an ordinary enqueue of the same job takes the default
        var bounded = (await store.GetTimeJobByIdAsync(control, AbortToken))!;
        bounded.MaxLatenessTicks.Should().Be(TimeSpan.FromMinutes(5).Ticks);
        var delivered = (await store.GetTimeJobsAsync(x => x.Id != control, AbortToken))
            .Should()
            .ContainSingle(x => x.Function == bounded.Function)
            .Subject;
        delivered.MaxLatenessTicks.Should().BeNull();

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
