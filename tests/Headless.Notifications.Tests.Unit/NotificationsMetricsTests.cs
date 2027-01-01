// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Notifications.Internal;
using Headless.Notifications.Testing;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OpenTelemetry.Metrics;

namespace Tests;

public sealed class NotificationsMetricsTests : TestBase
{
    private const string _Tenant = "tenant-7";
    private const string _RecipientId = "recipient-7";
    private const string _ReferenceId = "reference-7";
    private const string _EventId = "event-7";

    [Fact]
    public async Task should_record_a_sent_attempt_and_the_time_since_its_dispatch()
    {
        await using var host = new Host(NotificationChannelSendResult.Sent("pm-1"));
        var sendId = await host.InsertAsync(AbortToken);
        host.Clock.Advance(TimeSpan.FromSeconds(90));

        await host.ExecuteAsync(sendId, AbortToken);

        var attempt = host.Recorder.Of(NotificationsMetrics.SendAttemptsName).Should().ContainSingle().Subject;
        attempt.Value.Should().Be(1);
        attempt
            .Tags.Should()
            .BeEquivalentTo(
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    [NotificationsMetrics.TagChannel] = NotificationChannels.Email,
                    [NotificationsMetrics.TagOutcome] = "sent",
                }
            );

        var delay = host.Recorder.Of(NotificationsMetrics.SendDelayName).Should().ContainSingle().Subject;
        // The provider call itself runs on real time, so only the floor is exact.
        delay.Value.Should().BeInRange(90, 120);
        delay.Unit.Should().Be("s");
        delay.Tags.Should().ContainSingle().Which.Value.Should().Be(NotificationChannels.Email);
    }

    [Fact]
    public async Task should_count_every_attempt_of_a_retried_send_and_measure_its_delay_once()
    {
        await using var host = new Host(
            NotificationChannelSendResult.Retry("RateLimited", "slow down"),
            NotificationChannelSendResult.Sent("pm-1")
        );
        var sendId = await host.InsertAsync(AbortToken);

        var first = async () => await host.ExecuteAsync(sendId, AbortToken);
        await first.Should().ThrowAsync<NotificationRetryableSendException>();
        host.Recorder.Of(NotificationsMetrics.SendDelayName).Should().BeEmpty();
        host.Clock.Advance(TimeSpan.FromMinutes(10));
        await host.ExecuteAsync(sendId, AbortToken);
        // A redelivery of a finished send is not an attempt.
        await host.ExecuteAsync(sendId, AbortToken);

        host.Attempts().Should().Equal(("retrying", "RateLimited"), ("sent", null));
        host.Recorder.Of(NotificationsMetrics.SendDelayName)
            .Should()
            .ContainSingle()
            .Which.Value.Should()
            .BeGreaterThanOrEqualTo(600);
    }

    [Theory]
    [InlineData("InvalidRecipient", "InvalidRecipient")]
    [InlineData("smtp.rejected_5-1", "smtp.rejected_5-1")]
    [InlineData("patient@example.com", "other")]
    [InlineData("+201001234567", "other")]
    [InlineData("201001234567", "other")]
    [InlineData("mailbox of patient is full", "other")]
    public async Task should_tag_only_a_failure_kind_that_reads_as_a_name(string reported, string tagged)
    {
        await using var host = new Host(NotificationChannelSendResult.Fail(reported, "failed"));
        var sendId = await host.InsertAsync(AbortToken);

        await host.ExecuteAsync(sendId, AbortToken);

        host.Attempts().Should().Equal(("failed", tagged));
        host.Recorder.Of(NotificationsMetrics.SendDelayName).Should().BeEmpty();
    }

    [Fact]
    public async Task should_count_a_denied_attempt_without_a_failure_kind()
    {
        await using var host = new Host(NotificationChannelSendResult.Deny("recipient_not_found"));
        var sendId = await host.InsertAsync(AbortToken);

        await host.ExecuteAsync(sendId, AbortToken);

        host.Attempts().Should().Equal(("denied", null));
    }

    [Fact]
    public async Task should_count_a_send_that_expired_before_its_attempt_as_failed()
    {
        await using var host = new Host(NotificationChannelSendResult.Sent("pm-1"));
        var sendId = await host.InsertAsync(AbortToken, host.Clock.GetUtcNow().AddMinutes(1));
        host.Clock.Advance(TimeSpan.FromMinutes(2));

        await host.ExecuteAsync(sendId, AbortToken);

        host.Attempts().Should().Equal(("failed", "Expired"));
    }

    [Fact]
    public async Task should_count_a_delivery_status_only_when_it_moves_the_send()
    {
        await using var host = new Host(NotificationChannelSendResult.Sent("pm-1"));
        await host.InsertAsync(AbortToken);

        await host.CallbackAsync(NotificationDeliveryStatus.Delivered, AbortToken);
        await host.CallbackAsync(NotificationDeliveryStatus.Delivered, AbortToken);
        await host.CallbackAsync(NotificationDeliveryStatus.Queued, AbortToken);
        await host.CallbackAsync(NotificationDeliveryStatus.Bounced, AbortToken);

        var updates = host.Recorder.Of(NotificationsMetrics.DeliveryUpdatesName);
        updates
            .Select(static update => update.Tags[NotificationsMetrics.TagDeliveryStatus])
            .Should()
            .Equal("delivered", "bounced");
        updates
            .Should()
            .OnlyContain(static update =>
                Equals(update.Tags[NotificationsMetrics.TagChannel], NotificationChannels.Email)
            );
    }

    [Fact]
    public async Task should_count_the_sends_a_sweep_ended_by_outcome()
    {
        await using var host = new Host(NotificationChannelSendResult.Sent("pm-1"));
        var claimed = await host.InsertAsync(AbortToken);
        await host.InsertAsync(AbortToken, eventId: "event-8");
        await host.InsertAsync(AbortToken, eventId: "event-9");
        await host.Store.ClaimForSendAsync(claimed, TimeSpan.FromMinutes(1), "worker", AbortToken);
        host.Clock.Advance(TimeSpan.FromDays(30));
        var sweeper = host.Services.GetRequiredService<INotificationAbandonmentSweeper>();

        await sweeper.SweepAsync(AbortToken);
        await sweeper.SweepAsync(AbortToken);

        host.Recorder.Of(NotificationsMetrics.SweepEndedName)
            .Select(static ended => (ended.Tags[NotificationsMetrics.TagOutcome], ended.Value))
            .Should()
            .Equal(("unknown", 1d), ("failed", 2d));
    }

    [Fact]
    public async Task should_never_tag_a_tenant_recipient_event_or_reference()
    {
        await using var host = new Host(
            NotificationChannelSendResult.Retry("RateLimited", "slow down"),
            NotificationChannelSendResult.Sent("pm-1")
        );
        var sendId = await host.InsertAsync(AbortToken);

        var first = async () => await host.ExecuteAsync(sendId, AbortToken);
        await first.Should().ThrowAsync<NotificationRetryableSendException>();
        await host.ExecuteAsync(sendId, AbortToken);
        await host.CallbackAsync(NotificationDeliveryStatus.Delivered, AbortToken);

        var tags = host.Recorder.Measurements.SelectMany(static measurement => measurement.RawTags).ToList();
        tags.Select(static tag => tag.Key)
            .Distinct(StringComparer.Ordinal)
            .Should()
            .BeEquivalentTo(
                NotificationsMetrics.TagChannel,
                NotificationsMetrics.TagOutcome,
                NotificationsMetrics.TagFailureKind,
                NotificationsMetrics.TagDeliveryStatus
            );
        tags.Select(static tag => tag.Value)
            .Should()
            .NotContain([_Tenant, _RecipientId, _ReferenceId, _EventId, sendId.ToString()]);
    }

    [Fact]
    public void should_subscribe_to_the_notifications_meter()
    {
        var builder = Substitute.For<MeterProviderBuilder>();

        builder.AddNotificationsInstrumentation();

        builder
            .Received(1)
            .AddMeter(Arg.Is<string[]>(static names => names.SequenceEqual(new[] { "Headless.Notifications" })));
    }

    private sealed class Host : IAsyncDisposable
    {
        private const string _CallbackToken = "token-7";

        private readonly StatusVerifier _verifier = new();

        public Host(params NotificationChannelSendResult[] results)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton(Substitute.For<ICommittedQueue>());
            services.AddSingleton<INotificationChannelSender>(new ScriptedSender(results));
            services.AddSingleton<INotificationWebhookVerifier>(_verifier);
            services.AddHeadlessNotifications(setup =>
            {
                setup.UseInMemory().UseMessagingDelivery();
                setup.Services.AddSingleton<INotificationRenderer>(
                    new DelegateNotificationRenderer(
                        static (_, _) => ValueTask.FromResult(RenderedNotification.ForCustom("body"))
                    )
                );
            });
            Services = services.BuildServiceProvider();
            Recorder = TelemetryRecorder.ForMeterFactory(
                Services.GetRequiredService<IMeterFactory>(),
                NotificationsDiagnostics.MeterName
            );
        }

        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

        public ServiceProvider Services { get; }

        public TelemetryRecorder Recorder { get; }

        public INotificationLedgerStore Store => Services.GetRequiredService<INotificationLedgerStore>();

        public async Task<Guid> InsertAsync(
            CancellationToken cancellationToken,
            DateTimeOffset? expiresAt = null,
            string eventId = _EventId
        )
        {
            var sendId = Guid.CreateVersion7();
            await Store.TryInsertAsync(
                new NotificationLedgerInsertRequest
                {
                    Id = sendId,
                    Key = new NotificationLedgerKey
                    {
                        TenantId = _Tenant,
                        EventId = eventId,
                        Channel = NotificationChannels.Email,
                        RecipientKind = "user",
                        RecipientId = _RecipientId,
                    },
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    IsCritical = false,
                    SendStatus = NotificationSendStatus.Pending,
                    CallbackToken = string.Equals(eventId, _EventId, StringComparison.Ordinal) ? _CallbackToken : null,
                    ExpiresAt = expiresAt,
                    Reference = new NotificationReference("order", _ReferenceId),
                },
                null,
                cancellationToken
            );

            return sendId;
        }

        public ValueTask ExecuteAsync(Guid sendId, CancellationToken cancellationToken) =>
            Services
                .GetRequiredService<NotificationSendExecutor>()
                .ExecuteAsync(new NotificationDispatchMessage { SendId = sendId }, cancellationToken);

        public async Task CallbackAsync(NotificationDeliveryStatus status, CancellationToken cancellationToken)
        {
            _verifier.Next = status;
            await Services
                .GetRequiredService<INotificationCallbackProcessor>()
                .ProcessAsync(
                    new NotificationCallbackRequest
                    {
                        Provider = _verifier.Provider,
                        Channel = _verifier.Channel,
                        CallbackToken = _CallbackToken,
                    },
                    cancellationToken
                );
        }

        public IEnumerable<(object? Outcome, object? FailureKind)> Attempts() =>
            Recorder
                .Of(NotificationsMetrics.SendAttemptsName)
                .Select(static attempt =>
                    (
                        attempt.Tags[NotificationsMetrics.TagOutcome],
                        attempt.Tags.GetValueOrDefault(NotificationsMetrics.TagFailureKind)
                    )
                );

        public ValueTask DisposeAsync()
        {
            Recorder.Dispose();

            return Services.DisposeAsync();
        }
    }

    private sealed class ScriptedSender(NotificationChannelSendResult[] results) : INotificationChannelSender
    {
        private int _calls;

        public string Channel => NotificationChannels.Email;

        public ValueTask<NotificationChannelSendResult> SendAsync(
            NotificationRenderContext context,
            RenderedNotification notification,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(results[_calls++]);
    }

    private sealed class StatusVerifier : INotificationWebhookVerifier
    {
        public NotificationDeliveryStatus Next { get; set; }

        public string Provider => "stub";

        public string Channel => NotificationChannels.Email;

        public ValueTask<NotificationWebhookVerificationResult> VerifyAndParseAsync(
            NotificationCallbackRequest request,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult(
                NotificationWebhookVerificationResult.Verified([
                    new NotificationCallbackEvent { CallbackToken = request.CallbackToken, DeliveryStatus = Next },
                ])
            );
    }
}
