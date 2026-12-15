// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Processor;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Simulation;

namespace Tests;

/// <summary>
/// A host started before the deployment ran <c>resources provision</c>, on the real pipeline against the simulated
/// broker: a subscription whose broker objects are missing leaves the host running with that subscription unhealthy,
/// and the transport check rebuilds it once they exist.
/// </summary>
public sealed class MissingTopologyTests : TestBase
{
    private const string _RuntimeMessage = "tests.missing-topology.audit";

    // The transport check runs every 30 seconds; a little more than one interval covers the next check.
    private static readonly TimeSpan _PastTransportCheck = TimeSpan.FromSeconds(31);

    // The transport check rebuilds the order subscription inside the register's restart gate, and the rebuilt client
    // turning healthy raises no broker event, so waiting on broker events can miss it. Holding the rebuild's first
    // client creation shows the rebuild began; applying a topology change then waits for the gate it holds, and itself
    // rebuilds nothing degraded, so it cannot heal the subscription in the transport check's place.
    private static async Task _RunTransportCheckAsync(SimulationHost host)
    {
        // A client that reports the missing topology while the host reads its names never subscribes on the broker, so
        // the order subscription is read from the clients the register asked for.
        var refund = host.RefundSubscription();
        var order = host.ClientFactory()
            .Subscriptions.Should()
            .ContainSingle(name => !string.Equals(name, refund, StringComparison.Ordinal))
            .Subject;
        var rebuild = host.ClientFactory().Hold(order, skip: 0);
        await host.RunForAsync(_PastTransportCheck, AbortToken);
        await host.WithinBoundAsync(rebuild.Entered, AbortToken);
        rebuild.Release();
        await host.WithinBoundAsync(host.Register().OnTopologyChangedAsync(AbortToken).AsTask(), AbortToken);
    }

    // The transport check also runs once as the host starts, and rebuilds the subscription the start left unhealthy on
    // its own, after the host has started. Provisioning while that rebuild's client is still starting lets it heal the
    // subscription, and the check the test runs then finds nothing to rebuild. Once that rebuild reports the topology
    // missing again, no client of the subscription is starting until the next check, so provisioning then leaves the
    // rebuild to the check the test runs.
    private static async Task _ProvisionAfterStartupCheckAsync(SimulationHost host, SimulatedTopology topology)
    {
        await host.WithinBoundAsync(
            host.GetRequiredService<RegisterEventLog>()
                .WhenAsync(static log =>
                    log.SkipWhile(static e => !string.Equals(e.Name, "TransportUnhealthy", StringComparison.Ordinal))
                        .Any(static e => string.Equals(e.Name, "ConsumerTopologyMissing", StringComparison.Ordinal))
                ),
            AbortToken
        );
        host.Register().IsHealthy().Should().BeFalse("the startup check's rebuild found the topology missing too");

        topology.Provision();

        // The rebuild logs the missing topology before it returns, and the check arms its next pass only once it has; a
        // busy thread pool runs that late, and a clock moved first would put the pass past the time the test runs.
        var checkInterval = host.GetRequiredService<TransportCheckProcessor>().CheckInterval;
        await host.WhenWaitArmedAsync(0, due => due == checkInterval, AbortToken);
    }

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
        await _ProvisionAfterStartupCheckAsync(host, topology);
        await _RunTransportCheckAsync(host);
        host.Register().IsHealthy().Should().BeTrue();

        // then: the rebuilt subscription consumes on the host that started before provisioning
        await host.EnqueueAsync("order-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("order-1", 1), AbortToken);
        host.GetRequiredService<IBootstrapper>().IsStarted.Should().BeTrue();
    }

    [Fact]
    public async Task should_start_unhealthy_then_consume_once_provisioned_when_a_leased_subscription_topology_is_missing()
    {
        // given: the ledger consumer is sequential on a transport without a single active consumer, so the order
        // subscription listens only under the messaging lock, and its client finds its broker objects missing
        var topology = new SimulatedTopology();
        var probe = new PipelineProbe();

        // when
        await using var host = await LedgerHosts.StartAsync(
            probe,
            AbortToken,
            configure: static setup => setup.Tune(LedgerConsumer.Identity, static consumer => consumer.Sequential()),
            configureServices: static services =>
            {
                services.AddHeadlessDistributedLocks(static setup => setup.UseInMemory());
                services.AddKeyedSingleton<IDistributedLock>(
                    MessagingKeys.LockProvider,
                    static (provider, _) => provider.GetRequiredService<IDistributedLock>()
                );
            },
            arrangeClients: factory =>
                factory.WrapClients(inner => new TopologyCheckingClient(
                    inner,
                    topology,
                    reportedWhenReadingNames: false
                ))
        );

        // then: the host started, the refund subscription consumes, and the order one is unhealthy
        host.GetRequiredService<IBootstrapper>().IsStarted.Should().BeTrue();
        host.Register().IsHealthy().Should().BeFalse();
        await host.EnqueueRefundAsync("refund-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("refund-1", 1), AbortToken);

        // and when: the deployment provisions the topology, and the next transport check runs
        await _ProvisionAfterStartupCheckAsync(host, topology);
        await _RunTransportCheckAsync(host);
        host.Register().IsHealthy().Should().BeTrue();

        // then: the rebuilt subscription takes its lease again and consumes
        await host.EnqueueAsync("order-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("order-1", 1), AbortToken);
        var intakes = await host.GetRequiredService<IDistributedLock>().ListActiveLocksAsync(AbortToken);
        intakes
            .Should()
            .ContainSingle(
                lease => lease.Resource.EndsWith(PipelineOrder.Name, StringComparison.Ordinal),
                "the order subscription listens only under its lease"
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_fail_a_runtime_subscribe_whose_topology_is_missing(bool reportedWhenReadingNames)
    {
        // given: a started host whose registered subscriptions exist, and a runtime subscription whose client creates
        // its own topology yet still finds it missing, as a NATS durable bound to a stream that does not exist does
        var topology = new SimulatedTopology(_RuntimeMessage);
        await using var host = await LedgerHosts.StartAsync(
            new PipelineProbe(),
            AbortToken,
            arrangeClients: factory =>
                factory.WrapClients(inner => new TopologyCheckingClient(inner, topology, reportedWhenReadingNames))
        );

        // when: no deploy step creates a runtime subscription's topology, so nothing would ever rebuild it
        var subscribe = async () =>
            await host.GetRequiredService<IRuntimeSubscriber>()
                .SubscribeAsync<PipelineRefund>(
                    static (_, _, _) => ValueTask.CompletedTask,
                    new RuntimeSubscriptionOptions
                    {
                        MessageName = _RuntimeMessage,
                        Identity = _RuntimeMessage,
                        HandlerId = _RuntimeMessage,
                    },
                    AbortToken
                );

        // then: the caller hears of it instead of holding a subscription that consumes nothing
        await subscribe.Should().ThrowAsync<ResourceProvisioningException>();
    }

    /// <summary>Whether the deployment has created the broker objects of one subscription's message yet.</summary>
    private sealed class SimulatedTopology(string guardedMessage = PipelineOrder.Name)
    {
        private volatile bool _provisioned;

        public void Provision() => _provisioned = true;

        public void EnsureProvisioned(IEnumerable<string> messageNames)
        {
            if (!_provisioned && messageNames.Contains(guardedMessage, StringComparer.Ordinal))
            {
                throw new ResourceProvisioningException(
                    $"Simulated queue '{guardedMessage}' does not exist. Run 'resources provision'."
                );
            }
        }
    }

    /// <summary>
    /// A client that refuses to read or start the guarded subscription until <see cref="SimulatedTopology"/> is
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
