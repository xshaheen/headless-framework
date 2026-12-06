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

    protected override ValueTask StartBrokerAsync(CancellationToken cancellationToken)
    {
        return _broker.StartAsync();
    }

    protected override void ConfigureTransport(MessagingSetupBuilder setup)
    {
        setup.UseNats(options =>
        {
            options.Servers = _broker.ConnectionString;

            // The NATS client reconnects on its own without ever failing the consume, so the host learns of the outage
            // only when the listener gives up on a pull that stays silent: after ten missed-heartbeat reports by
            // default, about 100 seconds. Two reports take the same path, count, give up, rebuild, in about 20.
            options.MaxConsecutiveConsumeFailures = 2;
        });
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

[CollectionDefinition("NatsConnectivity", DisableParallelization = true)]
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
