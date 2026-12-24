// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Emails;
using Headless.Messaging;
using Headless.Notifications;
using Headless.Notifications.Testing;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class NotificationEnumNamingTests : TestBase
{
    [Theory]
    [InlineData(true, "in_transit")]
    [InlineData(false, "inTransit")]
    public async Task should_hand_the_renderer_parameters_it_can_read_in_the_host_spelling(bool named, string expected)
    {
        // given
        var enqueued = new List<NotificationDispatchMessage>();
        var queue = Substitute.For<IQueue>();
        queue
            .EnqueueAsync(
                Arg.Do<NotificationDispatchMessage>(enqueued.Add),
                Arg.Any<QueueOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new PublishReceipt("m-1", StorageId: Guid.NewGuid()));
        string? text = null;
        ShipmentParameters? parameters = null;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(queue);
        services.AddHeadlessEmails(e => e.UseDevelopment());
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory();
            setup.Services.AddSingleton<INotificationRenderer>(
                new DelegateNotificationRenderer(
                    (context, _) =>
                    {
                        text = context.Parameters!.Value.GetProperty("State").GetString();
                        parameters = context.DeserializeParameters<ShipmentParameters>();

                        return ValueTask.FromResult(
                            RenderedNotification.ForEmail(
                                new SendSingleEmailRequest
                                {
                                    From = "noreply@example.com",
                                    Destination = new EmailRequestDestination
                                    {
                                        ToAddresses = [new EmailRequestAddress(context.Recipient.Email!)],
                                    },
                                    Subject = "Subject",
                                    MessageText = "Body",
                                }
                            )
                        );
                    }
                )
            );
        });

        if (named)
        {
            services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName);
        }

        await using var provider = services.BuildServiceProvider();

        // when
        await provider
            .GetRequiredService<INotificationDispatcher>()
            .DispatchAsync(
                new NotificationRequest
                {
                    EventId = "evt-1",
                    NotificationType = "orders.shipped",
                    TemplateCode = "order_shipped",
                    Parameters = new ShipmentParameters(ShipmentState.InTransit),
                    Recipients =
                    [
                        new NotificationRecipient
                        {
                            Kind = "user",
                            Id = "user-1",
                            Email = "user-1@example.com",
                        },
                    ],
                },
                AbortToken
            );
        await provider.GetRequiredService<NotificationSendExecutor>().ExecuteAsync(enqueued.Single(), AbortToken);

        // then
        text.Should().Be(expected);
        parameters.Should().Be(new ShipmentParameters(ShipmentState.InTransit));
    }

    private sealed record ShipmentParameters(ShipmentState State);

    private enum ShipmentState
    {
        Packed = 0,
        InTransit = 1,
    }
}
