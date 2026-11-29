// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Tests.Simulation;

namespace Tests;

/// <summary>
/// A host started before the deployment ran <c>resources provision</c>, on the real pipeline against the simulated
/// broker: a subscription whose broker objects are missing leaves the host running with that subscription unhealthy,
/// and the transport check rebuilds it once they exist.
/// </summary>
public sealed class MissingTopologyTests : TestBase
{
    // The transport check runs every 30 seconds; a little more than one interval covers the next check.
    private static readonly TimeSpan _PastTransportCheck = TimeSpan.FromSeconds(31);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_start_unhealthy_then_consume_once_provisioned_when_a_subscription_topology_is_missing(
        bool reportedWhenReadingNames
    )
    {
        // given: the order subscription's broker objects do not exist yet, so its client reports it the way a transport
        // does, either when the host reads the subscription's message names or once its client starts. A client that
        // reports only after it turned ready already degrades its subscription like any other ended listener.
        var topology = new SimulatedTopology();
        var probe = new PipelineProbe();

        // when
        await using var host = await LedgerHosts.StartAsync(
            probe,
            AbortToken,
            arrangeClients: factory =>
                factory.WrapClients(inner => new TopologyCheckingClient(inner, topology, reportedWhenReadingNames))
        );

        // then: the host started and the other subscription consumes, while the register reports the missing one
        host.GetRequiredService<IBootstrapper>().IsStarted.Should().BeTrue();
        host.Register().IsHealthy().Should().BeFalse();
        await host.EnqueueRefundAsync("refund-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("refund-1", 1), AbortToken);

        // and when: the deployment provisions the topology, and the next transport check runs
        topology.Provision();
        await host.RunForAsync(_PastTransportCheck, AbortToken);
        await host.WaitUntilAsync(() => host.Register().IsHealthy(), AbortToken);
        await host.WithinBoundAsync(host.Register().OnTopologyChangedAsync(AbortToken).AsTask(), AbortToken);

        // then: the rebuilt subscription consumes on the host that started before provisioning
        await host.EnqueueAsync("order-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("order-1", 1), AbortToken);
        host.GetRequiredService<IBootstrapper>().IsStarted.Should().BeTrue();
    }

    /// <summary>Whether the deployment has created the order subscription's broker objects yet.</summary>
    private sealed class SimulatedTopology
    {
        private volatile bool _provisioned;

        public void Provision() => _provisioned = true;

        public void EnsureProvisioned(IEnumerable<string> messageNames)
        {
            if (!_provisioned && messageNames.Contains(PipelineOrder.Name, StringComparer.Ordinal))
            {
                throw new ResourceProvisioningException(
                    $"Simulated queue '{PipelineOrder.Name}' does not exist. Run 'resources provision'."
                );
            }
        }
    }

    /// <summary>
    /// A client that refuses to read or start the order subscription until <see cref="SimulatedTopology"/> is
    /// provisioned, as a transport whose consumer only binds to existing broker objects does. Once it reads the names, it
    /// reports from both readiness and listening, so the report always lands before the start completes.
    /// </summary>
    private sealed class TopologyCheckingClient(
        IConsumerClient inner,
        SimulatedTopology topology,
        bool reportedWhenReadingNames
    ) : IConsumerClient
    {
        private string[] _subscribed = [];

        public BrokerAddress BrokerAddress => inner.BrokerAddress;

        public Action<LogMessageEventArgs>? OnLogCallback => inner.OnLogCallback;

        public Func<TransportMessage, object?, Task>? OnMessageCallback => inner.OnMessageCallback;

        public ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        )
        {
            var names = messageNames.ToArray();
            if (reportedWhenReadingNames)
            {
                topology.EnsureProvisioned(names);
            }

            return inner.FetchMessageNamesAsync(names, cancellationToken);
        }

        public ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default)
        {
            _subscribed = [.. messageNames];
            return inner.SubscribeAsync(_subscribed, cancellationToken);
        }

        public ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (!reportedWhenReadingNames)
            {
                topology.EnsureProvisioned(_subscribed);
            }

            return inner.ListeningAsync(timeout, cancellationToken);
        }

        public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default)
        {
            if (!reportedWhenReadingNames)
            {
                topology.EnsureProvisioned(_subscribed);
            }

            return inner.WaitUntilReadyAsync(cancellationToken);
        }

        public ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            inner.ShutdownAsync(timeout, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        public ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default) =>
            inner.CommitAsync(sender, cancellationToken);

        public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default) =>
            inner.RejectAsync(sender, cancellationToken);

        public ValueTask RejectAsync(object? sender, TimeSpan redeliveryDelay, CancellationToken cancellationToken) =>
            inner.RejectAsync(sender, redeliveryDelay, cancellationToken);

        public ValueTask DeadLetterAsync(
            object? sender,
            string reason,
            string? description,
            CancellationToken cancellationToken = default
        ) => inner.DeadLetterAsync(sender, reason, description, cancellationToken);

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) =>
            inner.PauseAsync(cancellationToken);

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) =>
            inner.ResumeAsync(cancellationToken);

        public void AttachCallbacks(
            Func<TransportMessage, object?, Task>? onMessage,
            Action<LogMessageEventArgs>? onLog
        ) => inner.AttachCallbacks(onMessage, onLog);

        public void AttachReestablishedCallback(Func<CancellationToken, Task>? onReestablished) =>
            inner.AttachReestablishedCallback(onReestablished);
    }
}
