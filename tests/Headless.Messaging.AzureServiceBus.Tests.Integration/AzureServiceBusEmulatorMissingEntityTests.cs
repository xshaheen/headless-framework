// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Messaging.ServiceBus.Administration;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.AzureServiceBus;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// The missing-entity cases the shared read-fault scenario does not reach: that scenario deletes a plain queue, while a
/// Bus client reads a subscription and a session processor fails its session accept rather than a receive.
/// </summary>
[Collection("AzureServiceBusEmulator")]
public sealed class AzureServiceBusEmulatorMissingEntityTests(AzureServiceBusEmulatorFixture fixture) : TestBase
{
    [Fact]
    public async Task should_end_listening_when_the_subscription_is_deleted_under_a_running_bus_consumer()
    {
        // given: a Bus consumer receiving from a subscription of its own
        AzureServiceBusEmulatorFixture.RequireEulaAccepted();
        var administration = new ServiceBusAdministrationClient(fixture.AdministrationConnectionString);
        var group = $"deleted-{Guid.NewGuid():N}";
        var subscriptionName = AzureServiceBusConsumerClientFactory.BusSubscriptionName(group);
        await administration.CreateSubscriptionAsync(
            AzureServiceBusEmulatorFixture.TopicName,
            subscriptionName,
            AbortToken
        );
        await using var session = await fixture.CreateBusSessionAsync(group, "entity-missing", AbortToken);
        var listening = session.Consumer.ListeningAsync(TimeSpan.FromSeconds(2), AbortToken).AsTask();
        await session.Consumer.WaitUntilReadyAsync(AbortToken);

        // when
        await administration.DeleteSubscriptionAsync(
            AzureServiceBusEmulatorFixture.TopicName,
            subscriptionName,
            AbortToken
        );

        // then
        var act = () => listening.WaitAsync(TimeSpan.FromSeconds(60), AbortToken);
        (await act.Should().ThrowAsync<ResourceProvisioningException>())
            .Which.Message.Should()
            .Match($"*{subscriptionName}*resources provision*");
    }

    [Fact]
    public async Task should_end_listening_when_a_session_queue_was_never_provisioned()
    {
        // given: a host started before its deployment created the session-enabled queue
        AzureServiceBusEmulatorFixture.RequireEulaAccepted();
        var queueName = $"unprovisioned-{Guid.NewGuid():N}";
        await using var session = await AzureServiceBusFixture.CreateSessionAsync(
            fixture.ConnectionString,
            MessageLane.Queue,
            queueName,
            $"group-{Guid.NewGuid():N}",
            AzureServiceBusMessagingOptions.DefaultTopicPath,
            disposeEntity: null,
            AbortToken,
            enableSessions: true
        );

        // when
        var act = () =>
            session
                .Consumer.ListeningAsync(TimeSpan.FromSeconds(2), AbortToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(60), AbortToken);

        // then
        (await act.Should().ThrowAsync<ResourceProvisioningException>())
            .Which.Message.Should()
            .Match($"*{queueName}*resources provision*");
    }
}
