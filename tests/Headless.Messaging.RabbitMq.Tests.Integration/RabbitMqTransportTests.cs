// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.RabbitMq;
using Headless.Messaging.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Capabilities;

namespace Tests;

/// <summary>
/// Integration tests for RabbitMQ transport using real RabbitMQ container.
/// Inherits from <see cref="TransportTestsBase"/> to run standard transport tests.
/// </summary>
[Collection<RabbitMqFixture>]
public sealed class RabbitMqTransportTests(RabbitMqFixture fixture) : TransportTestsBase
{
    private readonly string _exchange = $"test-exchange-{Guid.NewGuid():N}";
    private IConnectionChannelPool? _connectionChannelPool;

    // The transport only checks that the lane exchanges exist; the deployment's resources provision creates them.
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var options = _CreateOptions();
        await using var pool = new ConnectionChannelPool(
            NullLogger<ConnectionChannelPool>.Instance,
            Options.Create(new MessagingOptions { Version = "v1" }),
            Options.Create(options)
        );
        await new RabbitMqTopologyProvisioner(pool, Options.Create(options)).ProvisionAsync(
            MessagingTopology.Empty,
            AbortToken
        );
    }

    /// <inheritdoc />
    protected override TransportCapabilities Capabilities =>
        new()
        {
            SupportsOrdering = true,
            SupportsDeadLetter = true,
            SupportsPriority = false,
            SupportsDelayedDelivery = false,
            SupportsBusTransport = true,
            SupportsQueueTransport = true,
            SupportsHeaders = true,
        };

    /// <inheritdoc />
    protected override IBusTransport GetBusTransport()
    {
        var logger = NullLogger<RabbitMqTransport>.Instance;
        _connectionChannelPool = _CreateConnectionChannelPool();

        return new RabbitMqTransport(logger, _connectionChannelPool);
    }

    protected override IQueueTransport GetQueueTransport()
    {
        return GetBusTransport() as IQueueTransport
            ?? throw new InvalidOperationException("RabbitMQ transport must support queue intent.");
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsyncCore()
    {
        if (_connectionChannelPool is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }
        else if (_connectionChannelPool is IDisposable disposable)
        {
            disposable.Dispose();
        }

        await base.DisposeAsyncCore();
    }

    private IConnectionChannelPool _CreateConnectionChannelPool()
    {
        var messagingOptions = Options.Create(new MessagingOptions { Version = "v1" });
        var logger = NullLogger<ConnectionChannelPool>.Instance;

        return new ConnectionChannelPool(logger, messagingOptions, Options.Create(_CreateOptions()));
    }

    private RabbitMqMessagingOptions _CreateOptions() =>
        new()
        {
            HostName = fixture.HostName,
            VirtualHost = fixture.VirtualHost,
            Port = fixture.Port,
            UserName = fixture.UserName,
            Password = fixture.Password,
            ExchangeName = _exchange,
        };
}
