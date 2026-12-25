// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class NotificationJobsDeliveryTests : TestBase
{
    [Fact]
    public async Task should_enqueue_a_tenant_send_as_an_ordinary_job_of_that_tenant()
    {
        var (scheduler, enqueued) = _CreateScheduler();
        await using var provider = _BuildProvider(scheduler);

        var result = await _DispatchAsync(provider, tenantId: "acme");

        var (message, options) = enqueued.Should().ContainSingle().Subject;
        message.Should().Be(new NotificationDispatchMessage { SendId = _SendId(result), TenantId = "acme" });
        options!.TenantId.Should().Be("acme");
        options.CorrelationId.Should().Be("corr-1");
        options.IsSystemJob.Should().BeFalse();
    }

    // A host-scope send must be a system job to pass RequireTenantOnEnqueue, and a system job captures no culture.
    [Fact]
    public async Task should_enqueue_a_host_send_as_a_system_job_that_keeps_the_ambient_culture()
    {
        var (scheduler, enqueued) = _CreateScheduler();
        await using var provider = _BuildProvider(scheduler);

        NotificationDispatchResult result;
        using (CultureHelper.Use("ar-EG"))
        {
            result = await _DispatchAsync(provider, tenantId: null);
        }

        var (message, options) = enqueued.Should().ContainSingle().Subject;
        message.Should().Be(new NotificationDispatchMessage { SendId = _SendId(result) });
        options!.TenantId.Should().BeNull();
        options.IsSystemJob.Should().BeTrue();
        options.Culture.Should().Be("ar-EG");
        options.UICulture.Should().Be("ar-EG");
    }

    // Each of these would otherwise beat DefaultLocale at render time, or make Jobs refuse the send.
    [Theory]
    [InlineData("en-US", "", true)]
    [InlineData("ar-EG", "ar-EG", false)]
    public async Task should_stamp_no_culture_that_an_ordinary_job_would_leave_out(
        string culture,
        string uiCulture,
        bool propagate
    )
    {
        var (scheduler, enqueued) = _CreateScheduler();
        await using var provider = _BuildProvider(
            scheduler,
            new SchedulerOptionsBuilder { PropagateCulture = propagate }
        );

        using (CultureHelper.Use(culture, uiCulture))
        {
            await _DispatchAsync(provider, tenantId: null);
        }

        var options = enqueued.Should().ContainSingle().Subject.Options!;
        options.Culture.Should().BeNull();
        options.UICulture.Should().BeNull();
    }

    [Fact]
    public async Task should_write_no_row_when_no_scheduler_is_registered()
    {
        await using var provider = _BuildProvider(scheduler: null);

        var act = async () => await _DispatchAsync(provider, tenantId: null);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*AddHeadlessJobs*");
        (
            await provider
                .GetRequiredService<INotificationLedgerInspector>()
                .CountAsync(new NotificationLedgerQuery(), AbortToken)
        )
            .Total.Count.Should()
            .Be(0);
    }

    private static Guid _SendId(NotificationDispatchResult result) => result.Entries.Single().SendId!.Value;

    private ValueTask<NotificationDispatchResult> _DispatchAsync(ServiceProvider provider, string? tenantId) =>
        provider
            .GetRequiredService<INotificationDispatcher>()
            .DispatchAsync(
                new NotificationRequest
                {
                    EventId = "evt-job",
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    TenantId = tenantId,
                    CorrelationId = "corr-1",
                    Channels = [NotificationChannels.Email],
                    Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
                },
                AbortToken
            );

    private static ServiceProvider _BuildProvider(
        IJobScheduler? scheduler,
        SchedulerOptionsBuilder? schedulerOptions = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();

        if (scheduler is not null)
        {
            services.AddSingleton(scheduler);
        }

        if (schedulerOptions is not null)
        {
            services.AddSingleton(schedulerOptions);
        }

        services.AddHeadlessNotifications(setup => setup.UseInMemory().UseJobsDelivery());

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static (
        IJobScheduler Scheduler,
        List<(NotificationDispatchMessage Message, JobOptions? Options)> Enqueued
    ) _CreateScheduler()
    {
        List<(NotificationDispatchMessage, JobOptions?)> enqueued = [];
        var scheduler = Substitute.For<IJobScheduler>();
        scheduler
            .EnqueueAsync(Arg.Any<NotificationDispatchMessage>(), Arg.Any<JobOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                enqueued.Add((call.Arg<NotificationDispatchMessage>(), call.Arg<JobOptions?>()));

                return Task.FromResult(Guid.CreateVersion7());
            });

        return (scheduler, enqueued);
    }
}
