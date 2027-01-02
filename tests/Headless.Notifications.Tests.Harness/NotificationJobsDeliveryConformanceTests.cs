// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Coordination;
using Headless.Emails;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Jobs;
using Headless.Notifications;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// Proves on each database engine that <c>UseJobsDelivery()</c> writes the job in the unit's transaction and that a
/// running host then sends the notification.
/// </summary>
public abstract class NotificationJobsDeliveryConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, INotificationLedgerFixture
{
    protected TFixture Fixture { get; } = fixture;

    protected abstract void ConfigureCoordination(HeadlessCoordinationSetupBuilder coordination);

    protected abstract void ConfigureJobsStore(JobsOptionsBuilder jobs);

    // The host scope runs as a system job. Each send fails its first attempt, so Jobs has to run it again.
    [Theory]
    [InlineData("acme")]
    [InlineData(null)]
    public async Task should_send_a_committed_dispatch_and_leave_nothing_of_a_rolled_back_one(string? tenantId)
    {
        using var host = _BuildHost();
        // The job count below reads the store before the host start would provision it.
        await new SchemaRunner(host.Services.GetServices<SchemaContribution>()).ApplyAsync(AbortToken);
        var jobs = await _CountJobsAsync(host.Services);
        await host.StartAsync(AbortToken);

        try
        {
            var inspector = host.Services.GetRequiredService<INotificationLedgerInspector>();

            var rolledBackId = await _DispatchAsync(host.Services, tenantId, commit: false);
            (await inspector.GetByIdAsync(rolledBackId, AbortToken)).Should().BeNull();
            (await _CountJobsAsync(host.Services)).Should().Be(jobs);

            var committedId = await _DispatchAsync(host.Services, tenantId, commit: true);
            (await _CountJobsAsync(host.Services)).Should().Be(jobs + 1);

            var plannedFor = new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var rolledBackPlanId = await _DispatchAsync(host.Services, tenantId, commit: false, plannedFor);
            (await inspector.GetByIdAsync(rolledBackPlanId, AbortToken)).Should().BeNull();
            (await _CountJobsAsync(host.Services)).Should().Be(jobs + 1);

            var plannedJobs = await _CountJobsAsync(host.Services, plannedFor);
            var plannedId = await _DispatchAsync(host.Services, tenantId, commit: true, plannedFor);
            (await _CountJobsAsync(host.Services)).Should().Be(jobs + 2);
            (await _CountJobsAsync(host.Services, plannedFor)).Should().Be(plannedJobs + 1, "the job has the time too");
            (await inspector.GetByIdAsync(plannedId, AbortToken))!.DueAt.Should().Be(plannedFor);

            // The background scheduler runs the job on its own loop, so observe the row until the send settles.
            var record = await Eventually.UntilAsync(
                async ct => await inspector.GetByIdAsync(committedId, ct),
                static x => x is { SendStatus: NotificationSendStatus.Sent },
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMilliseconds(100),
                cancellationToken: AbortToken
            );

            record!.TenantId.Should().Be(tenantId ?? string.Empty);
            record.AttemptCount.Should().Be(2);
            record.ProviderMessageId.Should().Be("resolved:ada@example.com");
            (await inspector.GetByIdAsync(plannedId, AbortToken))!
                .SendStatus.Should()
                .Be(NotificationSendStatus.Pending, "its job waits for the planned time");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private IHost _BuildHost()
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddUnitOfWork();
        builder.Services.AddHeadlessCoordination(coordination =>
        {
            coordination.ConfigureOptions(options => options.ClusterName = "notification-jobs");
            ConfigureCoordination(coordination);
        });
        builder.Services.AddHeadlessJobs(ConfigureJobsStore);
        builder.Services.AddHeadlessNotifications(setup =>
        {
            Fixture.ConfigureNotifications(setup);
            setup
                .UseJobsDelivery()
                .UseRecipientResolver<StubRecipientResolver>()
                .UseRenderer<StubRenderer>()
                .AddChannelSender<StubEmailSender>();
        });
        builder.Services.AddDeployStepsOnStartup();

        return builder.Build();
    }

    private async Task<int> _CountJobsAsync(IServiceProvider services, DateTimeOffset? scheduledFrom = null)
    {
        var count = await services
            .GetRequiredService<IJobInspector>()
            .CountRunsAsync(
                new JobRunQuery { Kind = JobRunKind.TimeJob, ScheduledFrom = scheduledFrom },
                cancellationToken: AbortToken
            );

        return count.Count;
    }

    private async Task<Guid> _DispatchAsync(
        IServiceProvider services,
        string? tenantId,
        bool commit,
        DateTimeOffset? sendAt = null
    )
    {
        var sendId = Guid.Empty;
        await Fixture.RunEnlistableAsync(
            services.GetRequiredService<IUnitOfWorkFactory>(),
            async unit =>
            {
                var result = await unit.Notifications.DispatchAsync(
                    new NotificationRequest
                    {
                        EventId = $"evt-job-{Guid.NewGuid():N}",
                        NotificationType = "orders.shipped",
                        TemplateCode = "order_shipped",
                        TenantId = tenantId,
                        SendAt = sendAt,
                        Channels = [NotificationChannels.Email],
                        Recipients = [new NotificationRecipient { Kind = "user", Id = "ada" }],
                    },
                    AbortToken
                );
                sendId = result.Entries.Single().SendId!.Value;

                if (!commit)
                {
                    await unit.RollbackAsync();
                }
            },
            AbortToken
        );

        return sendId;
    }

    private sealed class StubRecipientResolver : INotificationRecipientResolver
    {
        public ValueTask<NotificationDestination?> ResolveAsync(
            NotificationRecipientContext context,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult<NotificationDestination?>(
                new NotificationDestination { Email = $"{context.RecipientId}@example.com" }
            );
    }

    private sealed class StubRenderer : INotificationRenderer
    {
        private static readonly ConcurrentDictionary<Guid, byte> _Attempted = new();

        public ValueTask<RenderedNotification> RenderAsync(
            NotificationRenderContext context,
            CancellationToken cancellationToken
        )
        {
            if (_Attempted.TryAdd(context.SendId, 0))
            {
                throw new InvalidOperationException("The template store is unavailable.");
            }

            return ValueTask.FromResult(
                RenderedNotification.ForEmail(
                    new SendSingleEmailRequest
                    {
                        From = "noreply@example.com",
                        Destination = new EmailRequestDestination
                        {
                            ToAddresses = [new EmailRequestAddress(context.Destination!.Email!)],
                        },
                        Subject = "Subject",
                        MessageText = "Body",
                    }
                )
            );
        }
    }

    private sealed class StubEmailSender : INotificationChannelSender
    {
        public string Channel => NotificationChannels.Email;

        public ValueTask<NotificationChannelSendResult> SendAsync(
            NotificationRenderContext context,
            RenderedNotification rendered,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(NotificationChannelSendResult.Sent($"resolved:{context.Destination!.Email}"));
    }
}
