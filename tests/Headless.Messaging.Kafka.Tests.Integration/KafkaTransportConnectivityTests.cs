// Copyright (c) Mahmoud Shaheen. All rights reserved.

using DotNet.Testcontainers.Containers;
using Headless.Messaging;
using Headless.Testing.Testcontainers;

namespace Tests;

[Collection("KafkaConnectivity")]
public sealed class KafkaTransportConnectivityTests : TransportConnectivityTestsBase
{
    private readonly FixedPortKafkaFixture _broker = new();

    // Kafka carries only the Queue lane.
    protected override MessageLane ProbeLane => MessageLane.Queue;

    protected override ValueTask StartBrokerAsync(CancellationToken cancellationToken)
    {
        return new ValueTask(_broker.StartAsync(cancellationToken));
    }

    protected override void ConfigureTransport(MessagingSetupBuilder setup)
    {
        setup.UseKafka(_broker.ConnectionString);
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
        return _broker.DisposeAsync();
    }
}

/// <summary>
/// The outage and network-fault suites. Each test stops and starts, or cuts a proxy in front of, a Kafka broker it
/// started for itself, so nothing it does reaches the broker of <see cref="KafkaCollection"/> and the two collections
/// run beside each other. The tests here still run one at a time, which keeps one such broker up at once.
/// </summary>
[CollectionDefinition("KafkaConnectivity")]
public sealed class KafkaConnectivityCollection;

/// <summary>
/// A Kafka of its own behind a <see cref="BrokerPortForwarder"/> that it also advertises, so a stop and start brings
/// it back at the address the host connects to. The broker's advertised address must be the forwarder's: a client
/// that bootstrapped through the forwarder connects next to whatever address the broker advertises.
/// </summary>
internal sealed class FixedPortKafkaFixture : IAsyncDisposable
{
    private const int _ClientPort = 9092;

    private readonly BrokerPortForwarder _forwarder;

    public FixedPortKafkaFixture()
    {
        _forwarder = new BrokerPortForwarder(_GetContainer, _ClientPort);
        var advertised = $"PLAINTEXT://{_forwarder.Address}";
        var clusterId = PublishedPortProbes.NewKafkaClusterId();
        Container = SingleNodeKafka
            .CreateBuilder([("PLAINTEXT", _ClientPort)], (_, _) => Task.FromResult(advertised), clusterId)
            .Build();
        // The broker advertises the forwarder, not its published port, so a restart on another port keeps working.
        PortCheck = new PublishedPortCheck(_ClientPort, PublishedPortProbes.KafkaClusterId);
    }

    public IContainer Container { get; }

    /// <summary>Gets the check that proves the published port reaches this broker; start the broker only through it.</summary>
    public PublishedPortCheck PortCheck { get; }

    /// <summary>Gets the bootstrap address, which stays the same across a stop and start.</summary>
    public string ConnectionString => _forwarder.Address;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        return PortCheck.StartAsync(Container, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Container.DisposeAsync();
        }
        finally
        {
            await _forwarder.DisposeAsync();
        }
    }

    private IContainer _GetContainer()
    {
        return Container;
    }
}
