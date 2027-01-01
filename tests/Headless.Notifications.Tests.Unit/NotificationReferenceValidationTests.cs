// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class NotificationReferenceValidationTests : TestBase
{
    private static readonly DateTimeOffset _Day = new(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, string> InvalidReferences =>
        new()
        {
            { "", "42" },
            { "receipt", "" },
            { " receipt", "42" },
            { "receipt", "42 " },
            { "receipt", "4\02" },
            { new string('k', NotificationFieldLimits.ReferenceKindMaxLength + 1), "42" },
            { "receipt", new string('i', NotificationFieldLimits.ReferenceIdMaxLength + 1) },
        };

    [Theory]
    [MemberData(nameof(InvalidReferences))]
    public async Task should_refuse_a_reference_no_store_could_match_when_dispatching_and_when_listing(
        string kind,
        string id
    )
    {
        await using var provider = _CreateProvider();
        var reference = new NotificationReference(kind, id);

        var dispatch = async () =>
            await provider
                .GetRequiredService<INotificationDispatcher>()
                .DispatchAsync(
                    new NotificationRequest
                    {
                        EventId = "evt-1",
                        NotificationType = "orders.shipped",
                        TemplateCode = "order_shipped",
                        Reference = reference,
                        Channels = [NotificationChannels.Email],
                        Recipients = [new NotificationRecipient { Kind = "user", Id = "u-1" }],
                    },
                    AbortToken
                );
        var list = async () =>
            await provider
                .GetRequiredService<INotificationLedgerInspector>()
                .ListAsync(new NotificationLedgerQuery { Reference = reference }, cancellationToken: AbortToken);

        await dispatch.Should().ThrowAsync<ArgumentException>();
        await list.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task should_refuse_a_creation_window_that_can_hold_no_send(int days)
    {
        await using var provider = _CreateProvider();

        var list = async () =>
            await provider
                .GetRequiredService<INotificationLedgerInspector>()
                .ListAsync(
                    new NotificationLedgerQuery { CreatedFrom = _Day, CreatedBefore = _Day.AddDays(days) },
                    cancellationToken: AbortToken
                );

        await list.Should().ThrowAsync<ArgumentException>();
    }

    private static ServiceProvider _CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICommittedQueue>());
        services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());

        return services.BuildServiceProvider();
    }
}
