// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Nats;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NATS.Client.JetStream.Models;
using Tests.Capabilities;

namespace Tests;

[Collection("Nats")]
public sealed class NatsTransportTests(NatsFixture fixture) : TransportTestsBase
{
    private INatsConnectionPool? _connectionPool;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        // JetStream requires a stream to exist before publishing.
        // Use exact subjects so these transport-only streams can coexist with the
        // conformance streams that exercise provider-owned auto-provisioning.
        await fixture.EnsureStreamAsync(
            "headless_bus_TEST",
            "headless.bus.TestMessage",
            StreamConfigRetention.Interest
        );
        await fixture.EnsureStreamAsync(
            "headless_bus_TEST_NAME",
            "headless.bus.TestMessageName",
            StreamConfigRetention.Interest
        );
        await fixture.EnsureStreamAsync(
            "headless_queue_TEST",
            "headless.queue.TestMessage",
            StreamConfigRetention.Workqueue
        );
        await fixture.EnsureStreamAsync(
            "headless_queue_TEST_NAME",
            "headless.queue.TestMessageName",
            StreamConfigRetention.Workqueue
        );
    }

    protected override TransportCapabilities Capabilities =>
        new()
        {
            SupportsOrdering = true,
            SupportsDeadLetter = false,
            SupportsPriority = false,
            SupportsDelayedDelivery = false,
            SupportsBusTransport = true,
            SupportsQueueTransport = true,
            SupportsHeaders = true,
        };

    protected override IBusTransport GetBusTransport()
    {
        var natsOptions = Options.Create(
            new NatsMessagingOptions
            {
                Servers = fixture.ConnectionString,
                ConnectionPoolSize = 2,
                // Fifty concurrent JetStream publishes share two connections, so on a loaded runner an acknowledgement
                // can take longer than the client's 5-second default and the publish fails as unacknowledged.
                ConfigureConnection = opts =>
                    opts with
                    {
                        ConnectTimeout = TimeSpan.FromSeconds(10),
                        RequestTimeout = TimeSpan.FromSeconds(30),
                    },
            }
        );

        _connectionPool = new NatsConnectionPool(NullLogger<NatsConnectionPool>.Instance, natsOptions);

        return new NatsTransport(
            NullLogger<NatsTransport>.Instance,
            _connectionPool,
            new NatsStreamProvisioner(natsOptions)
        );
    }

    protected override IQueueTransport GetQueueTransport()
    {
        var natsOptions = Options.Create(
            new NatsMessagingOptions
            {
                Servers = fixture.ConnectionString,
                ConnectionPoolSize = 2,
                // Fifty concurrent JetStream publishes share two connections, so on a loaded runner an acknowledgement
                // can take longer than the client's 5-second default and the publish fails as unacknowledged.
                ConfigureConnection = opts =>
                    opts with
                    {
                        ConnectTimeout = TimeSpan.FromSeconds(10),
                        RequestTimeout = TimeSpan.FromSeconds(30),
                    },
            }
        );

        _connectionPool = new NatsConnectionPool(NullLogger<NatsConnectionPool>.Instance, natsOptions);
        return new NatsTransport(
            NullLogger<NatsTransport>.Instance,
            _connectionPool,
            new NatsStreamProvisioner(natsOptions),
            MessageLane.Queue
        );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_connectionPool is not null)
        {
            await _connectionPool.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }
}
