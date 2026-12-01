// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Nats;
using NATS.Client.JetStream;

namespace Tests;

[Collection("Nats")]
public sealed class NatsBrokerFaultTests(NatsFixture fixture) : BrokerFaultTestsBase
{
    // Set by the read-fault leaf, which needs a client that binds the deployed durable rather than creating it.
    private bool _bindsDeployedTopology;

    protected override string ProviderName => "NATS";

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    )
    {
        return _bindsDeployedTopology
            ? fixture.CreateBindingConformanceSessionAsync(cancellationToken)
            : fixture.CreateConformanceSessionAsync(cancellationToken);
    }

    /// <summary>
    /// Deletes the session's durable consumer. A client that only binds the deployed topology, as a registered
    /// subscription's does, cannot bind it again (provisioning is a deploy step), so listening ends; a client that
    /// provisions its own topology would recreate the durable and keep listening.
    /// </summary>
    protected override async Task FaultReadsAsync(
        TransportConsumerConformanceSession session,
        CancellationToken cancellationToken
    )
    {
        var js = new NatsJSContext(await fixture.GetConnectionAsync());
        var streams = new List<string>();
        await foreach (
            var name in js.ListStreamNamesAsync(
                NatsPhysicalAddress.Subject("", MessageLane.Queue, session.Destination),
                cancellationToken
            )
        )
        {
            streams.Add(name);
        }

        var stream = streams.Should().ContainSingle("one stream carries the session's subject").Subject;
        var durables = new List<string>();
        await foreach (var name in js.ListConsumerNamesAsync(stream, cancellationToken))
        {
            durables.Add(name);
        }

        durables.Should().ContainSingle("the session's client binds one durable on its stream");

        // The session reports ready once it binds the durable, before its first pull reaches the server. The server
        // tells only a waiting pull that its consumer was deleted, so delete the durable while the client's pull waits
        // on it: deleted earlier, the fault lands on no read at all.
        using (var pullWindow = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            pullWindow.CancelAfter(TimeSpan.FromSeconds(10));

            while ((await js.GetConsumerAsync(stream, durables[0], pullWindow.Token)).Info.NumWaiting == 0)
            {
                // real-wait: the pull is the server's state, read over the wire; no client event announces it.
                await Task.Delay(TimeSpan.FromMilliseconds(50), pullWindow.Token);
            }
        }

        (await js.DeleteConsumerAsync(stream, durables[0], cancellationToken))
            .Should()
            .BeTrue("the session's durable must exist before the test deletes it");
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
        _bindsDeployedTopology = true;
        return base.should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription();
    }
}
