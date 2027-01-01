// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Jobs.Testing;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Notifications.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Simulation;

namespace Tests;

/// <summary>A send a provider asks to delay waits that long under either delivery, each on simulated time.</summary>
public sealed class NotificationRetryAfterDeliveryTests : TestBase
{
    private static readonly TimeSpan _ProviderWait = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task should_wait_as_long_as_the_provider_asks_when_jobs_deliver()
    {
        // given
        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureServices(static services => _AddNotifications(services, static setup => setup.UseJobsDelivery()))
            .Build();
        var sender = harness.Services.GetRequiredService<ThrottledOnceSender>();
        var startedAt = harness.Clock.GetUtcNow();

        // when
        await _DispatchAsync(harness.Services);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        await harness.AdvanceClockAsync(_ProviderWait - TimeSpan.FromSeconds(1), cancellationToken: AbortToken);

        // then
        sender.Attempts.Should().Equal(startedAt);

        await harness.AdvanceClockAsync(TimeSpan.FromSeconds(1), cancellationToken: AbortToken);
        sender.Attempts.Should().Equal(startedAt, startedAt + _ProviderWait);
    }

    [Fact]
    public async Task should_try_again_before_the_send_expires_when_the_provider_asks_for_a_longer_wait()
    {
        // given
        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureServices(static services => _AddNotifications(services, static setup => setup.UseJobsDelivery()))
            .Build();
        var sender = harness.Services.GetRequiredService<ThrottledOnceSender>();
        var startedAt = harness.Clock.GetUtcNow();
        var lifetime = _ProviderWait - TimeSpan.FromSeconds(30);

        // when
        await _DispatchAsync(harness.Services, expiresAt: startedAt + lifetime);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        await harness.AdvanceClockAsync(lifetime / 2, cancellationToken: AbortToken);

        // then
        sender.Attempts.Should().Equal(startedAt, startedAt + (lifetime / 2));
    }

    [Fact]
    public async Task should_wait_as_long_as_the_provider_asks_when_messaging_delivers()
    {
        // given
        await using var host = await SimulationHost.StartAsync(
            static _ => { },
            static services => _AddNotifications(services, static setup => setup.UseMessagingDelivery()),
            cancellationToken: AbortToken
        );
        var sender = host.Services.GetRequiredService<ThrottledOnceSender>();
        var startedAt = host.Clock.GetUtcNow();

        // when
        await _DispatchAsync(host.Services);
        var row = await _WaitForFailedAttemptAsync(host);

        // then the next attempt is stored for the end of the wait, and no immediate retry ran before it
        sender.Attempts.Should().Equal(startedAt);
        row.NextRetryAt.Should().Be(startedAt + _ProviderWait);
    }

    /// <summary>Waits, without moving time, until the delivery stored the outcome of its first attempt.</summary>
    private async Task<MessageView> _WaitForFailedAttemptAsync(SimulationHost host)
    {
        while (true)
        {
            var mark = host.Storage.CallMark;
            var page = await host
                .Storage.GetMonitoringApi()
                .GetMessagesAsync(
                    new MessageQuery
                    {
                        MessageType = MessageType.Subscribe,
                        CurrentPage = 0,
                        PageSize = 10,
                    },
                    AbortToken
                );

            if (page.Items.FirstOrDefault(static row => row.Retries > 0) is { } row)
            {
                return row;
            }

            await host.Storage.WhenCallFinishedAsync(mark, AbortToken).WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        }
    }

    private static void _AddNotifications(
        IServiceCollection services,
        Action<HeadlessNotificationsSetupBuilder> useDelivery
    )
    {
        services.AddSingleton<ThrottledOnceSender>();
        services.AddSingleton<INotificationChannelSender>(static provider =>
            provider.GetRequiredService<ThrottledOnceSender>()
        );
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            useDelivery(setup);
            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer(
                    static (_, _) => ValueTask.FromResult(RenderedNotification.ForCustom("body"))
                )
            );
        });
    }

    private async Task _DispatchAsync(IServiceProvider services, DateTimeOffset? expiresAt = null)
    {
        await using var scope = services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<INotificationDispatcher>()
            .DispatchAsync(
                new NotificationRequest
                {
                    EventId = "evt-throttled",
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    Channels = [NotificationChannels.Email],
                    Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
                    ExpiresAt = expiresAt,
                },
                AbortToken
            );
    }

    /// <summary>Reports "rate limited" with a wait once, then accepts the send.</summary>
    private sealed class ThrottledOnceSender(TimeProvider clock) : INotificationChannelSender
    {
        private readonly ConcurrentQueue<DateTimeOffset> _attempts = new();

        public IReadOnlyList<DateTimeOffset> Attempts => [.. _attempts];

        public string Channel => NotificationChannels.Email;

        public ValueTask<NotificationChannelSendResult> SendAsync(
            NotificationRenderContext context,
            RenderedNotification notification,
            CancellationToken cancellationToken
        )
        {
            _attempts.Enqueue(clock.GetUtcNow());

            return ValueTask.FromResult(
                _attempts.Count == 1
                    ? NotificationChannelSendResult.Retry("RateLimited", "slow down") with
                    {
                        RetryAfter = _ProviderWait,
                    }
                    : NotificationChannelSendResult.Sent("pm-1")
            );
        }
    }
}
