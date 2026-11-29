// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Redis;
using StackExchange.Redis;

namespace Tests;

[Collection<RedisMessagingFixture>]
public sealed class RedisBrokerFaultTests(RedisMessagingFixture fixture) : BrokerFaultTestsBase
{
    protected override string ProviderName => "Redis";

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    )
    {
        var destination = $"conformance-{Guid.NewGuid():N}";
        return fixture.CreateSessionAsync(MessageLane.Queue, destination, destination, cancellationToken);
    }

    /// <summary>
    /// Deletes the session's consumer group, the one Redis read fault the client does not retry: a host never creates
    /// a group it reads (provisioning is a deploy step), so its next XREADGROUP gets NOGROUP and listening ends.
    /// </summary>
    protected override async Task FaultReadsAsync(
        TransportConsumerConformanceSession session,
        CancellationToken cancellationToken
    )
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        var deleted = await connection
            .GetDatabase()
            .StreamDeleteConsumerGroupAsync(
                RedisPhysicalAddress.QueueStream("", session.Destination),
                RedisPhysicalAddress.ConsumerGroup(MessageLane.Queue, session.Destination)
            );
        deleted.Should().BeTrue("the session's consumer group must exist before the test deletes it");
    }

    protected override async ValueTask<InterruptibleTransportSession> CreateInterruptibleSessionAsync(
        CancellationToken cancellationToken
    )
    {
        // A server of its own at a stable address: a restart must not disturb the collection's server, and the
        // session must find the restarted server at the address it already holds.
#pragma warning disable CA2000 // Ownership moves to the returned session, or the catch disposes it.
        var broker = new FixedPortRedisFixture();
#pragma warning restore CA2000

        try
        {
            await broker.StartAsync();
            var destination = $"conformance-{Guid.NewGuid():N}";
            var session = await fixture.CreateSessionAsync(
                MessageLane.Queue,
                destination,
                destination,
                cancellationToken,
                // The stream lives on the restarted server, which is discarded with it.
                ownsStream: false,
                configure: options => options.Configuration = ConfigurationOptions.Parse(broker.ConnectionString)
            );

            return new InterruptibleTransportSession(
                session,
                async token =>
                {
                    await broker.Container.StopAsync(token);
                    await broker.PortCheck.StartAsync(broker.Container, token);
                },
                () => ((IAsyncDisposable)broker).DisposeAsync()
            );
        }
        catch
        {
            await ((IAsyncDisposable)broker).DisposeAsync();
            throw;
        }
    }

    [Fact]
    public override Task should_resume_delivery_once_after_consumer_pause()
    {
        return base.should_resume_delivery_once_after_consumer_pause();
    }

    [Fact]
    public override Task should_resume_delivery_once_after_broker_restart()
    {
        return base.should_resume_delivery_once_after_broker_restart();
    }

    [Fact]
    public override Task should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription()
    {
        return base.should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription();
    }
}
