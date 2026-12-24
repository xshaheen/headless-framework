// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

[Collection("AzureServiceBusEmulator")]
public sealed class AzureServiceBusEmulatorTransportTests(AzureServiceBusEmulatorFixture fixture) : TestBase
{
    [Fact]
    public async Task should_fan_out_bus_delivery_to_the_configured_subscriptions()
    {
        var messageName = $"message-{Guid.NewGuid():N}";
        await using var first = await fixture.CreateBusSessionAsync(
            AzureServiceBusEmulatorFixture.FanOutSubscriptions[0],
            messageName,
            AbortToken
        );
        await using var second = await fixture.CreateBusSessionAsync(
            AzureServiceBusEmulatorFixture.FanOutSubscriptions[1],
            messageName,
            AbortToken
        );
        await first.StartAsync(cancellationToken: AbortToken);
        await second.StartAsync(cancellationToken: AbortToken);

        var expectedId = Guid.NewGuid().ToString("N");
        var result = await first.PublishAsync(_CreateMessage(messageName, expectedId), AbortToken);
        result.Succeeded.Should().BeTrue();

        var firstDelivery = await first.ReceiveAsync(TimeSpan.FromSeconds(20), AbortToken);
        var secondDelivery = await second.ReceiveAsync(TimeSpan.FromSeconds(20), AbortToken);
        firstDelivery.Message.Id.Should().Be(expectedId);
        secondDelivery.Message.Id.Should().Be(expectedId);
        firstDelivery.Message.Headers["x-headless-conformance"].Should().Be("azure-emulator-bus-fanout");
        secondDelivery.Message.Headers["x-headless-conformance"].Should().Be("azure-emulator-bus-fanout");
        firstDelivery.Message.Headers[MessagingHeaders.Intent].Should().Be(nameof(MessageLane.Bus));
        secondDelivery.Message.Headers[MessagingHeaders.Intent].Should().Be(nameof(MessageLane.Bus));
        await first.Consumer.CommitAsync(firstDelivery.SettlementValue, AbortToken);
        await second.Consumer.CommitAsync(secondDelivery.SettlementValue, AbortToken);
    }

    [Fact]
    public Task should_run_one_key_at_a_time_on_a_sequential_consumer()
    {
        AzureServiceBusEmulatorFixture.RequireEulaAccepted();
        var connectionString = fixture.ConnectionString;
        var administrationConnectionString = fixture.AdministrationConnectionString;

        // A plain queue, so the key travels as a header and the sequential consumer alone keeps each key in order.
        // The scenario provisions as a deployment would. Both entities it needs are in Config.json (the topic stands in
        // for the Bus topic every host has), so provision only finds them and creates nothing in the shared emulator.
        return TransportKeySequencingConformance.AssertAsync(
            setup =>
                setup.UseAzureServiceBus(options =>
                {
                    options.ConnectionString = connectionString;
                    options.AdministrationConnectionString = administrationConnectionString;
                    options.TopicPath = AzureServiceBusEmulatorFixture.TopicName;
                }),
            static _ => { },
            AzureServiceBusEmulatorFixture.KeySequencingQueueName,
            deliversInPublishOrder: true,
            AbortToken
        );
    }

    [Fact]
    public Task should_close_a_batch_on_its_maximum_size_or_its_maximum_wait()
    {
        AzureServiceBusEmulatorFixture.RequireEulaAccepted();
        var connectionString = fixture.ConnectionString;
        var administrationConnectionString = fixture.AdministrationConnectionString;

        // Each consumer's queue and the topic every host has are in Config.json, so provision only finds them.
        return TransportBatchConsumeConformance.AssertAsync(
            setup =>
                setup.UseAzureServiceBus(options =>
                {
                    options.ConnectionString = connectionString;
                    options.AdministrationConnectionString = administrationConnectionString;
                    options.TopicPath = AzureServiceBusEmulatorFixture.TopicName;
                }),
            static _ => { },
            AzureServiceBusEmulatorFixture.BatchSizeQueueName,
            AzureServiceBusEmulatorFixture.BatchTimeQueueName,
            AbortToken
        );
    }

    private static TransportMessage _CreateMessage(string messageName, string messageId)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MessagingHeaders.MessageId] = messageId,
            [MessagingHeaders.MessageName] = messageName,
            [MessagingHeaders.Intent] = nameof(MessageLane.Bus),
            ["x-headless-conformance"] = "azure-emulator-bus-fanout",
        };

        return new TransportMessage(headers, "azure-emulator-bus-probe"u8.ToArray());
    }
}
