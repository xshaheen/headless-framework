// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class NotificationCallbackFailureCodeTests : TestBase
{
    [Theory]
    [InlineData("Permanent.General", "Permanent.General")]
    [InlineData("30003", "30003")]
    [InlineData("550 5.1.1 patient@example.com unknown", null)]
    [InlineData("patient@example.com", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public async Task should_apply_a_bounce_and_keep_only_a_code_shaped_reason(string? reported, string? stored)
    {
        await using var provider = _CreateProvider(reported);
        var dispatched = await provider
            .GetRequiredService<INotificationDispatcher>()
            .DispatchAsync(
                new NotificationRequest
                {
                    EventId = "evt-bounce",
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    Channels = [NotificationChannels.Email],
                    Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
                },
                AbortToken
            );
        var entry = dispatched.Entries.Should().ContainSingle().Subject;

        var result = await provider
            .GetRequiredService<INotificationCallbackProcessor>()
            .ProcessAsync(
                new NotificationCallbackRequest
                {
                    Provider = BounceVerifier.ProviderName,
                    Channel = NotificationChannels.Email,
                    CallbackToken = entry.CallbackToken,
                },
                AbortToken
            );

        result.Outcome.Should().Be(NotificationCallbackOutcome.Applied);
        result.Items.Should().ContainSingle().Which.DeliveryFailureCode.Should().Be(stored);
        var record = await provider
            .GetRequiredService<INotificationLedgerInspector>()
            .GetByIdAsync(entry.SendId!.Value, AbortToken);
        record!.DeliveryStatus.Should().Be(NotificationDeliveryStatus.Bounced);
        record.DeliveryFailureCode.Should().Be(stored);
    }

    private static ServiceProvider _CreateProvider(string? failureCode)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var queue = Substitute.For<ICommittedQueue>();
        queue
            .EnqueueAsync(
                NotificationTopics.Dispatch,
                Arg.Any<NotificationDispatchMessage>(),
                Arg.Any<QueueOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new PublishReceipt("m-1", Guid.NewGuid())));
        services.AddSingleton(queue);
        services.AddSingleton<INotificationWebhookVerifier>(new BounceVerifier(failureCode));
        services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());

        return services.BuildServiceProvider();
    }

    private sealed class BounceVerifier(string? failureCode) : INotificationWebhookVerifier
    {
        public const string ProviderName = "resend";

        public string Provider => ProviderName;

        public string Channel => NotificationChannels.Email;

        public ValueTask<NotificationWebhookVerificationResult> VerifyAndParseAsync(
            NotificationCallbackRequest request,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.FromResult(
                NotificationWebhookVerificationResult.Verified([
                    new NotificationCallbackEvent
                    {
                        CallbackToken = request.CallbackToken,
                        DeliveryStatus = NotificationDeliveryStatus.Bounced,
                        FailureCode = failureCode,
                    },
                ])
            );
        }
    }
}
