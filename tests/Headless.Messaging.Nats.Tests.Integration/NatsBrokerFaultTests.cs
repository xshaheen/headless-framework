// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection("Nats")]
public sealed class NatsBrokerFaultTests(NatsFixture fixture) : BrokerFaultTestsBase
{
    protected override string ProviderName => "NATS";

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    )
    {
        return fixture.CreateConformanceSessionAsync(cancellationToken);
    }

    protected override async ValueTask<InterruptibleTransportSession> CreateInterruptibleSessionAsync(
        CancellationToken cancellationToken
    )
    {
        // A server of its own behind a port forwarder: a restart must not disturb the collection's server, and the
        // session must find the restarted server at the address it already holds.
#pragma warning disable CA2000 // Ownership moves to the returned session, or the catch disposes it.
        var broker = new FixedPortNatsFixture();
#pragma warning restore CA2000

        try
        {
            await broker.StartAsync();
            var session = await NatsFixture.CreateDurableConformanceSessionAsync(
                broker.ConnectionString,
                cancellationToken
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
