// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using Headless;
using Headless.Jobs.Testing;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Notifications.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Tests.Simulation;

namespace Tests;

/// <summary>A planned or postponed send reaches the provider at its time under either delivery.</summary>
public sealed class NotificationSchedulingDeliveryTests : TestBase
{
    private static readonly TimeSpan _Wait = TimeSpan.FromMinutes(10);

    // No other messaging loop waits this long, so a timer of this length is the delayed-message poll waiting again.
    private static readonly TimeSpan _PollInterval = TimeSpan.FromSeconds(17);

    // How long before its due time the delayed-message poll claims a message.
    private static readonly TimeSpan _ClaimLookahead = TimeSpan.FromMinutes(2);

    // A planned send is queued once. A send the recheck postpones is queued again by the attempt that gave it back.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_send_once_at_the_planned_time_when_jobs_deliver(bool postponedBeforeSend)
    {
        // given
        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureServices(services =>
                _AddNotifications(services, static setup => setup.UseJobsDelivery(), postponedBeforeSend)
            )
            .Build();
        var sender = harness.Services.GetRequiredService<RecordingSender>();
        var dueAt = harness.Clock.GetUtcNow() + _Wait;

        // when
        await _DispatchAsync(harness.Services, postponedBeforeSend ? null : dueAt);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        await harness.AdvanceClockAsync(_Wait - TimeSpan.FromSeconds(10), cancellationToken: AbortToken);

        // then
        sender.Attempts.Should().BeEmpty();

        await harness.AdvanceClockAsync(_Wait, cancellationToken: AbortToken);
        sender.Attempts.Should().Equal(dueAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_send_once_at_the_planned_time_when_messaging_delivers(bool postponedBeforeSend)
    {
        // given
        await using var host = await SimulationHost.StartAsync(
            static messaging => messaging.Options.DelayedMessagePollInterval = _PollInterval,
            services => _AddNotifications(services, static setup => setup.UseMessagingDelivery(), postponedBeforeSend),
            cancellationToken: AbortToken
        );
        var sender = host.Services.GetRequiredService<RecordingSender>();
        var inspector = host.Services.GetRequiredService<INotificationLedgerInspector>();
        var dueAt = host.Clock.GetUtcNow() + _Wait;

        // when
        var sendId = await _DispatchAsync(host.Services, postponedBeforeSend ? null : dueAt);
        await _WaitForQueuedAsync(host, messages: postponedBeforeSend ? 2 : 1);

        await _AdvanceToAsync(host, dueAt);
        await sender.FirstAttempt.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        sender.Attempts.Should().ContainSingle().Which.Should().BeOnOrAfter(dueAt - TimeSpan.FromSeconds(5));
        var record = await inspector.GetByIdAsync(sendId, AbortToken);
        record!.AttemptCount.Should().Be(1);
    }

    // A send without a tenant is queued on its own, inside a unit of work, or again after the recheck postpones it.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task should_deliver_a_host_send_in_its_culture_when_every_publish_requires_a_tenant(
        bool enlisted,
        bool postponedBeforeSend
    )
    {
        // given
        await using var host = await SimulationHost.StartAsync(
            static messaging => messaging.Options.DelayedMessagePollInterval = _PollInterval,
            services =>
            {
                _AddNotifications(services, static setup => setup.UseMessagingDelivery(), postponedBeforeSend);
                _RequireTenantOnPublish(services);
            },
            cancellationToken: AbortToken
        );
        var sender = host.Services.GetRequiredService<RecordingSender>();
        var dueAt = host.Clock.GetUtcNow() + _Wait;

        // when
        using (CultureHelper.Use("fr-FR", "ar-EG"))
        {
            if (enlisted)
            {
                await host
                    .Services.GetRequiredService<IUnitOfWorkFactory>()
                    .RunAsync(
                        async (unit, token) => await unit.Notifications.DispatchAsync(_Request(sendAt: null), token),
                        AbortToken
                    );
            }
            else
            {
                await _DispatchAsync(host.Services, sendAt: null);
            }
        }

        if (postponedBeforeSend)
        {
            await _WaitForQueuedAsync(host, messages: 2);
            await _AdvanceToAsync(host, dueAt);
        }

        await sender.FirstAttempt.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        sender.Attempts.Should().ContainSingle();
        sender.Cultures.Should().Equal(("fr-FR", "ar-EG"));
    }

    private async Task _AdvanceToAsync(SimulationHost host, DateTimeOffset dueAt)
    {
        while (host.Clock.GetUtcNow() < dueAt)
        {
            // The poll claims the message shortly before it is due and a timer then holds it. Time moved before that
            // timer is armed would push the timer past the due time.
            await host
                .Clock.WhenTimersAsync(
                    (now, timers) =>
                        timers.Any(timer => timer.DueAt == now + _PollInterval)
                        && (dueAt - now >= _ClaimLookahead || timers.Any(timer => timer.DueAt == dueAt)),
                    AbortToken
                )
                .WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
            host.Advance(_PollInterval);
        }
    }

    // RequireTenantOnPublish() is the public switch, but it hangs off the host-builder tenancy seam, and the option's
    // setter is internal, so set it the way that seam's PostConfigure does.
    private static void _RequireTenantOnPublish(IServiceCollection services)
    {
        services.PostConfigure<MessagingOptions>(static options =>
            typeof(MessagingOptions)
                .GetProperty(
                    nameof(MessagingOptions.TenantContextRequired),
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )!
                .SetValue(options, true)
        );
    }

    /// <summary>Waits, without moving time, until the store holds that many messages of the send.</summary>
    private async Task _WaitForQueuedAsync(SimulationHost host, int messages)
    {
        while (true)
        {
            var mark = host.Storage.CallMark;
            var page = await host
                .Storage.GetMonitoringApi()
                .GetMessagesAsync(
                    new MessageQuery
                    {
                        MessageType = MessageType.Publish,
                        CurrentPage = 0,
                        PageSize = 10,
                    },
                    AbortToken
                );

            if (page.Items.Count == messages)
            {
                return;
            }

            await host.Storage.WhenCallFinishedAsync(mark, AbortToken).WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        }
    }

    private static void _AddNotifications(
        IServiceCollection services,
        Action<HeadlessNotificationsSetupBuilder> useDelivery,
        bool postponedBeforeSend
    )
    {
        services.AddSingleton<RecordingSender>();
        services.AddSingleton<INotificationChannelSender>(static provider =>
            provider.GetRequiredService<RecordingSender>()
        );
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            useDelivery(setup);
            setup.ConfigureOptions(options => options.RecheckPolicyBeforeSend = postponedBeforeSend);

            if (postponedBeforeSend)
            {
                setup.Services.AddSingleton<INotificationChannelPolicy, QuietAtSendTimePolicy>();
            }

            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer(
                    static (_, _) => ValueTask.FromResult(RenderedNotification.ForCustom("body"))
                )
            );
        });
    }

    private async Task<Guid> _DispatchAsync(IServiceProvider services, DateTimeOffset? sendAt)
    {
        await using var scope = services.CreateAsyncScope();
        var result = await scope
            .ServiceProvider.GetRequiredService<INotificationDispatcher>()
            .DispatchAsync(_Request(sendAt), AbortToken);

        return result.Entries.Single().SendId!.Value;
    }

    private static NotificationRequest _Request(DateTimeOffset? sendAt) =>
        new()
        {
            EventId = "evt-planned",
            NotificationType = "orders.shipped",
            TemplateCode = "order_shipped",
            Channels = [NotificationChannels.Email],
            Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
            SendAt = sendAt,
        };

    /// <summary>Lets dispatch through, then finds quiet hours that started before the send.</summary>
    private sealed class QuietAtSendTimePolicy(TimeProvider clock) : INotificationChannelPolicy
    {
        private readonly DateTimeOffset _quietUntil = clock.GetUtcNow() + _Wait;

        public ValueTask<IReadOnlyList<NotificationChannelDecision>> EvaluateAsync(
            NotificationChannelPolicyContext context,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult<IReadOnlyList<NotificationChannelDecision>>([
                context.SendId is null
                    ? NotificationChannelDecision.Allow(NotificationChannels.Email)
                    : NotificationChannelDecision.Postpone(NotificationChannels.Email, _quietUntil),
            ]);
    }

    private sealed class RecordingSender(TimeProvider clock) : INotificationChannelSender
    {
        private readonly ConcurrentQueue<DateTimeOffset> _attempts = new();
        private readonly ConcurrentQueue<(string Culture, string UICulture)> _cultures = new();
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<DateTimeOffset> Attempts => [.. _attempts];

        public IReadOnlyList<(string Culture, string UICulture)> Cultures => [.. _cultures];

        public Task FirstAttempt => _first.Task;

        public string Channel => NotificationChannels.Email;

        public ValueTask<NotificationChannelSendResult> SendAsync(
            NotificationRenderContext context,
            RenderedNotification notification,
            CancellationToken cancellationToken
        )
        {
            _attempts.Enqueue(clock.GetUtcNow());
            _cultures.Enqueue((CultureInfo.CurrentCulture.Name, CultureInfo.CurrentUICulture.Name));
            _first.TrySetResult();

            return ValueTask.FromResult(NotificationChannelSendResult.Sent("pm-1"));
        }
    }
}
