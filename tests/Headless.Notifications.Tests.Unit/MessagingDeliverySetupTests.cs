// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// <c>UseMessagingDelivery()</c> adds the consumer that sends each queued notification, so an application adds no module
/// for it, and a host without messaging fails to start instead of queueing sends nobody makes.
/// </summary>
public sealed class MessagingDeliverySetupTests : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_register_one_send_consumer_when_added_before_or_after_messaging(bool notificationsFirst)
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        if (notificationsFirst)
        {
            _AddNotifications(services);
            services.AddHeadlessMessaging(_ => { });
        }
        else
        {
            services.AddHeadlessMessaging(_ => { });
            _AddNotifications(services);
        }

        // when
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates();

        // then
        provider
            .GetRequiredService<IConsumerRegistry>()
            .GetAll()
            .Should()
            .ContainSingle()
            .Which.MessageName.Should()
            .Be(NotificationDispatchMessage.MessageName);
    }

    [Fact]
    public async Task should_fail_the_start_when_messaging_is_absent()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        _AddNotifications(services);
        await using var provider = services.BuildServiceProvider();

        // when
        var act = async () =>
        {
            foreach (var service in provider.GetServices<IHostedService>().OfType<IHostedLifecycleService>())
            {
                await service.StartingAsync(AbortToken);
            }
        };

        // then
        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*AddHeadlessMessaging*");
    }

    private static void _AddNotifications(IServiceCollection services) =>
        services.AddHeadlessNotifications(static setup => setup.UseInMemory().UseMessagingDelivery());
}
