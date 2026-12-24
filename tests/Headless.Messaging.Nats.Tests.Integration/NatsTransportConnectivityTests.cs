// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using DotNet.Testcontainers.Builders;
using Headless.Messaging;
using Headless.Testing.Testcontainers;
using Testcontainers.Nats;

namespace Tests;

[Collection("NatsConnectivity")]
public sealed class NatsTransportConnectivityTests : TransportConnectivityTestsBase
{
    private readonly FixedPortNatsFixture _broker = new();

    // The NATS client reconnects on its own without ever failing the consume, so the host learns of the outage only
    // when the listener gives up on a pull that stays silent: after ten missed-heartbeat reports, about 100 seconds,
    // which this suite waits out on the default settings. Only the rebuild that follows is checked every second: the
    // Kafka, Amazon, and Redis suites hold the shared check to its 30-second cadence.
    protected override TimeSpan? TransportCheckInterval => TimeSpan.FromSeconds(1);

    protected override ValueTask StartBrokerAsync(CancellationToken cancellationToken)
    {
        return _broker.StartAsync();
    }

    protected override void ConfigureTransport(MessagingSetupBuilder setup)
    {
        setup.UseNats(_broker.ConnectionString);
    }

    protected override Task InterruptBrokerAsync(CancellationToken cancellationToken)
    {
        return _broker.Container.StopAsync(cancellationToken);
    }

    protected override Task RestoreBrokerAsync(CancellationToken cancellationToken)
    {
        return _broker.PortCheck.StartAsync(_broker.Container, cancellationToken);
    }

    protected override ValueTask StopBrokerAsync()
    {
        return ((IAsyncDisposable)_broker).DisposeAsync();
    }
}

/// <summary>
/// The outage suites. Each test stops and starts a NATS server it started for itself, so nothing it does reaches the
/// server of <see cref="NatsCollection"/> and the two collections run beside each other.
/// </summary>
[CollectionDefinition("NatsConnectivity")]
public sealed class NatsConnectivityCollection;

/// <summary>
/// A JetStream-enabled NATS of its own behind a <see cref="BrokerPortForwarder"/>, so a stop and start brings it back at
/// the address the host connects to.
/// </summary>
internal sealed class FixedPortNatsFixture : HeadlessNatsFixture
{
    private static readonly byte[] _Config = Encoding.UTF8.GetBytes(
        """
        port: 4222
        monitor_port: 8222
        jetstream {}
        """
    );

    private readonly BrokerPortForwarder _forwarder;

    public FixedPortNatsFixture()
    {
        _forwarder = new BrokerPortForwarder(() => Container, NatsBuilder.NatsClientPort);
    }

    public string ConnectionString => $"nats://{_forwarder.Address}";

    public ValueTask StartAsync()
    {
        return InitializeAsync();
    }

    protected override NatsBuilder Configure()
    {
        return new NatsBuilder(TestImages.Nats)
            .WithResourceMapping(_Config, FilePath.Of("/etc/nats/nats-server.conf"))
            .WithCommand("--server_name", ServerName)
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilMessageIsLogged("Server is ready")
                    .UntilExternalTcpPortIsAvailable(NatsBuilder.NatsClientPort)
            );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        try
        {
            await base.DisposeAsyncCore();
        }
        finally
        {
            await _forwarder.DisposeAsync();
        }
    }
}
