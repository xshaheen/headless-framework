// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Emails;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Notifications;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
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

    protected abstract void ConfigureContext(DbContextOptionsBuilder options);

    protected abstract void ConfigureJobsStore(
        JobsOptionsBuilder<TimeJobEntity, CronJobEntity> jobs,
        Action<CoordinationOptions> configureCoordination
    );

    [Fact]
    public async Task should_send_a_committed_dispatch_and_leave_nothing_of_a_rolled_back_one()
    {
        using var host = _BuildHost();
        await _CreateJobsTablesAsync(host.Services);
        await host.StartAsync(AbortToken);

        try
        {
            var inspector = host.Services.GetRequiredService<INotificationLedgerInspector>();

            var rolledBackId = await _DispatchAsync(host.Services, commit: false);
            (await inspector.GetByIdAsync(rolledBackId, AbortToken)).Should().BeNull();
            (await _CountJobsAsync(host.Services)).Should().Be(0);

            var committedId = await _DispatchAsync(host.Services, commit: true);
            (await _CountJobsAsync(host.Services)).Should().Be(1);

            // The background scheduler runs the job on its own loop, so observe the row until the send settles.
            var record = await Eventually.UntilAsync(
                async ct => await inspector.GetByIdAsync(committedId, ct),
                static x => x is { SendStatus: NotificationSendStatus.Sent },
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMilliseconds(100),
                cancellationToken: AbortToken
            );

            record!.TenantId.Should().Be("acme");
            record.ProviderMessageId.Should().Be("resolved:ada@example.com");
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
        builder.Services.AddDbContext<NotificationJobsDbContext>(ConfigureContext);
        builder.Services.AddUnitOfWork();
        builder.Services.AddHeadlessJobs(jobs =>
            ConfigureJobsStore(jobs, static coordination => coordination.ClusterName = "notification-jobs")
        );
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

    // The container database already exists, which makes EnsureCreated a no-op.
    private async Task _CreateJobsTablesAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NotificationJobsDbContext>();
        await context.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(AbortToken);
    }

    private async Task<int> _CountJobsAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NotificationJobsDbContext>();

        return await context.Set<TimeJobEntity>().CountAsync(AbortToken);
    }

    private async Task<Guid> _DispatchAsync(IServiceProvider services, bool commit)
    {
        var (unit, connection) = await Fixture.BeginEnlistableUnitAsync(
            services.GetRequiredService<IUnitOfWorkFactory>(),
            AbortToken
        );
        await using (connection)
        await using (unit)
        {
            var result = await unit.Notifications.DispatchAsync(
                new NotificationRequest
                {
                    EventId = $"evt-job-{Guid.NewGuid():N}",
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    TenantId = "acme",
                    Channels = [NotificationChannels.Email],
                    Recipients = [new NotificationRecipient { Kind = "user", Id = "ada" }],
                },
                AbortToken
            );

            if (commit)
            {
                await unit.CompleteAsync(AbortToken);
            }
            else
            {
                await unit.RollbackAsync();
            }

            return result.Entries.Single().SendId!.Value;
        }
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
        public ValueTask<RenderedNotification> RenderAsync(
            NotificationRenderContext context,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult(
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

/// <summary>The application context that holds the Jobs tables.</summary>
public sealed class NotificationJobsDbContext(DbContextOptions<NotificationJobsDbContext> options) : DbContext(options);
