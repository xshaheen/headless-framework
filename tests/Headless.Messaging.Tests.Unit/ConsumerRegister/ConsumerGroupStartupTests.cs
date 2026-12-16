// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tests.Simulation;

namespace Tests;

public sealed class ConsumerGroupStartupTests : TestBase
{
    private const string _RuntimeMessage = "tests.startup.runtime";

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task should_create_exact_consumer_thread_count_clients_per_competing_group_without_probe_client(
        int consumerThreadCount
    )
    {
        // given: a host with two competing subscription groups and a configured ConsumerThreadCount
        var createCounts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var fetchCounts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var subscribedNames = new ConcurrentDictionary<string, ConcurrentBag<string[]>>(StringComparer.Ordinal);

        // when
        await using var host = await LedgerHosts.StartAsync(
            new PipelineProbe(),
            AbortToken,
            configure: setup => setup.Options.ConsumerThreadCount = consumerThreadCount,
            arrangeClients: factory =>
            {
                factory.WrapClients(
                    (request, inner) =>
                    {
                        createCounts.AddOrUpdate(request.SubscriptionName, 1, static (_, c) => c + 1);
                        return new RecordingConsumerClient(
                            inner,
                            onFetch: names =>
                            {
                                fetchCounts.AddOrUpdate(request.SubscriptionName, 1, static (_, c) => c + 1);
                                return names.Select(static n => $"resolved:{n}").ToArray();
                            },
                            onSubscribe: names =>
                            {
                                subscribedNames.GetOrAdd(request.SubscriptionName, static _ => []).Add([.. names]);
                            }
                        );
                    }
                );
            }
        );

        // then: CreateAsync ran ConsumerThreadCount times per group (not +1), FetchMessageNamesAsync ran once per
        // group, and every listening client subscribed with the resolved names
        var order = host
            .Broker.SubscriptionsFor(MessageLane.Queue, $"resolved:{PipelineOrder.Name}")
            .Should()
            .ContainSingle()
            .Subject;
        var refund = host
            .Broker.SubscriptionsFor(MessageLane.Queue, $"resolved:{PipelineRefund.Name}")
            .Should()
            .ContainSingle()
            .Subject;

        createCounts[order].Should().Be(consumerThreadCount);
        createCounts[refund].Should().Be(consumerThreadCount);
        fetchCounts[order].Should().Be(1);
        fetchCounts[refund].Should().Be(1);
        subscribedNames[order].Should().HaveCount(consumerThreadCount);
        subscribedNames[refund].Should().HaveCount(consumerThreadCount);
        subscribedNames[order]
            .Should()
            .OnlyContain(names => names.SequenceEqual(new[] { $"resolved:{PipelineOrder.Name}" }));
        subscribedNames[refund]
            .Should()
            .OnlyContain(names => names.SequenceEqual(new[] { $"resolved:{PipelineRefund.Name}" }));
    }

    [Fact]
    public async Task should_start_multiple_consumer_groups_concurrently()
    {
        // given: two competing groups whose client creation blocks until both groups are in CreateAsync at the same
        // time — a serial startup loop would deadlock until the bound expires
        var enteredGroups = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // when
        await using var host = await LedgerHosts.StartAsync(
            new PipelineProbe(),
            AbortToken,
            arrangeClients: factory =>
            {
                factory.OnCreateAsync = async (request, ct) =>
                {
                    enteredGroups.TryAdd(request.SubscriptionName, 0);
                    if (enteredGroups.Count >= 2)
                    {
                        bothEntered.TrySetResult();
                    }

                    await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                };
            }
        );

        // then
        enteredGroups.Should().HaveCount(2);
        host.Register().IsHealthy().Should().BeTrue();
    }

    [Fact]
    public async Task should_mark_full_restart_on_single_transport_broker_connection_failure()
    {
        // given: a single-transport host whose broker refuses connections at start
        var probe = new PipelineProbe();
        var brokerDown = 1;

        await using var host = await LedgerHosts.StartAsync(
            probe,
            AbortToken,
            arrangeClients: factory =>
            {
                factory.OnCreateAsync = (_, _) =>
                    Volatile.Read(ref brokerDown) == 1
                        ? Task.FromException(
                            new BrokerConnectionException(new InvalidOperationException("broker down"))
                        )
                        : Task.CompletedTask;
            }
        );

        // then: the host started unhealthy and marked a full restart
        host.Register().IsHealthy().Should().BeFalse();
        host.Broker.SubscriptionsFor(MessageLane.Queue, PipelineOrder.Name).Should().BeEmpty();
        host.Broker.SubscriptionsFor(MessageLane.Queue, PipelineRefund.Name).Should().BeEmpty();

        // when: the broker recovers and ReStartAsync runs
        Volatile.Write(ref brokerDown, 0);
        await host.Register().ReStartAsync(cancellationToken: AbortToken);

        // then: every subscription is rebuilt and consumes
        host.Register().IsHealthy().Should().BeTrue();
        await host.EnqueueAsync("order-1", AbortToken);
        await host.EnqueueRefundAsync("refund-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("order-1", 1), AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("refund-1", 1), AbortToken);
    }

    [Fact]
    public async Task should_start_other_named_transports_when_one_named_transport_broker_is_down()
    {
        // given: two named transports ("alpha" down, "beta" healthy), each with its own subscription group
        var alphaBroker = new SimulatedBroker(new SimulationClock());
        var betaBroker = new SimulatedBroker(new SimulationClock());
        var alphaFactory = new TrackingNamedFactory(alphaBroker, failWithBrokerConnectionException: true);
        var betaFactory = new TrackingNamedFactory(betaBroker, failWithBrokerConnectionException: false);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.AddConsumer<AlphaConsumer>();
            setup.AddConsumer<BetaConsumer>();
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.AddTransport("alpha").UseInMemory();
            setup.AddTransport("beta").UseInMemory();
            setup.Tune(AlphaConsumer.Identity, static c => c.Transport("alpha"));
            setup.Tune(BetaConsumer.Identity, static c => c.Transport("beta"));
        });
        services.AddKeyedSingleton<IConsumerClientFactory>("alpha", alphaFactory);
        services.AddKeyedSingleton<IConsumerClientFactory>("beta", betaFactory);
        services.ConfigureMessaging(static m =>
        {
            m.Message<AlphaMessage>("tests.named.alpha", MessageLanes.Queue);
            m.Message<BetaMessage>("tests.named.beta", MessageLanes.Queue);
        });
        services.AddSingleton<AlphaConsumer>();
        services.AddSingleton<BetaConsumer>();

        await using var provider = services.BuildServiceProvider();
        var bootstrapper = provider.GetRequiredService<IBootstrapper>();
        var register = provider.GetRequiredService<IConsumerRegister>();

        // when
        await bootstrapper.BootstrapAsync(AbortToken);

        // then: beta started in the same pass while alpha stayed unhealthy
        register.IsHealthy().Should().BeFalse();
        alphaFactory.CreateCount.Should().BeGreaterThanOrEqualTo(1);
        betaFactory.CreateCount.Should().Be(1);
        betaBroker.ClientsOf(betaFactory.LastSubscriptionName!).Should().ContainSingle();
    }

    [Fact]
    public async Task should_log_event_4147_and_start_other_groups_when_registered_group_topology_is_missing()
    {
        // given: the order group's topology is missing while the refund group is provisioned
        var probe = new PipelineProbe();

        await using var host = await LedgerHosts.StartAsync(
            probe,
            AbortToken,
            arrangeClients: factory =>
            {
                factory.WrapClients(
                    (_, inner) =>
                        new RecordingConsumerClient(
                            inner,
                            onFetch: names =>
                            {
                                var materialized = names.ToArray();
                                if (materialized.Contains(PipelineOrder.Name, StringComparer.Ordinal))
                                {
                                    throw new ResourceProvisioningException("Missing queue for order.");
                                }

                                return materialized;
                            }
                        )
                );
            }
        );

        // then: EventId 4147 ConsumerTopologyMissing was logged, register is unhealthy, and refund still consumes
        host.Register().IsHealthy().Should().BeFalse();
        host.GetRequiredService<RegisterEventLog>()
            .Entries.Should()
            .Contain(e => string.Equals(e.Name, "ConsumerTopologyMissing", StringComparison.Ordinal));

        await host.EnqueueRefundAsync("refund-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("refund-1", 1), AbortToken);
    }

    [Fact]
    public async Task should_provision_runtime_subscription_topology_before_subscribing_without_probe_client()
    {
        // given: a started host
        var createCount = 0;
        var events = new ConcurrentQueue<string>();
        bool? sawProvisionsTopology = null;

        await using var host = await LedgerHosts.StartAsync(
            new PipelineProbe(),
            AbortToken,
            arrangeClients: factory =>
            {
                factory.WrapClients(
                    (request, inner) =>
                    {
                        if (!string.Equals(request.SubscriptionName, _RuntimeMessage, StringComparison.Ordinal))
                        {
                            return inner;
                        }

                        Interlocked.Increment(ref createCount);
                        sawProvisionsTopology = request.ProvisionsTopology;
                        return new RecordingConsumerClient(
                            inner,
                            onFetch: names =>
                            {
                                events.Enqueue("fetch");
                                return [.. names];
                            },
                            onSubscribe: _ => events.Enqueue("subscribe")
                        );
                    }
                );
            }
        );

        // when: a runtime subscription is attached
        await using var handle = await host.GetRequiredService<IRuntimeSubscriber>()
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

        // then: one client was created with ProvisionsTopology=true and FetchMessageNamesAsync ran before SubscribeAsync
        createCount.Should().Be(1);
        sawProvisionsTopology.Should().BeTrue();
        events.ToArray().Should().Equal("fetch", "subscribe");
    }

    private sealed record AlphaMessage(string Id);

    private sealed record BetaMessage(string Id);

    [QueueConsumer(Identity)]
    private sealed class AlphaConsumer : IConsume<AlphaMessage>
    {
        public const string Identity = "tests.named.alpha-consumer";

        public ValueTask ConsumeAsync(ConsumeContext<AlphaMessage> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    [QueueConsumer(Identity)]
    private sealed class BetaConsumer : IConsume<BetaMessage>
    {
        public const string Identity = "tests.named.beta-consumer";

        public ValueTask ConsumeAsync(ConsumeContext<BetaMessage> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class TrackingNamedFactory(SimulatedBroker broker, bool failWithBrokerConnectionException)
        : IConsumerClientFactory
    {
        private int _createCount;
        public int CreateCount => Volatile.Read(ref _createCount);
        public string? LastSubscriptionName { get; private set; }

        public Task<IConsumerClient> CreateAsync(
            ConsumerClientRequest request,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref _createCount);
            LastSubscriptionName = request.SubscriptionName;
            if (failWithBrokerConnectionException)
            {
                return Task.FromException<IConsumerClient>(
                    new BrokerConnectionException(new InvalidOperationException("Named transport broker down."))
                );
            }

            return Task.FromResult<IConsumerClient>(broker.CreateConsumerClient(request));
        }
    }

    private sealed class RecordingConsumerClient(
        IConsumerClient inner,
        Func<IEnumerable<string>, ICollection<string>>? onFetch = null,
        Action<IEnumerable<string>>? onSubscribe = null
    ) : IConsumerClient
    {
        public BrokerAddress BrokerAddress => inner.BrokerAddress;
        public Func<TransportMessage, object?, Task>? OnMessageCallback => inner.OnMessageCallback;
        public Action<LogMessageEventArgs>? OnLogCallback => inner.OnLogCallback;

        public void AttachCallbacks(
            Func<TransportMessage, object?, Task>? onMessage,
            Action<LogMessageEventArgs>? onLog
        ) => inner.AttachCallbacks(onMessage, onLog);

        public void AttachReestablishedCallback(Func<CancellationToken, Task>? onReestablished) =>
            inner.AttachReestablishedCallback(onReestablished);

        public async ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        )
        {
            if (onFetch is not null)
            {
                var resolved = onFetch(messageNames);
                return await inner.FetchMessageNamesAsync(resolved, cancellationToken).ConfigureAwait(false);
            }

            return await inner.FetchMessageNamesAsync(messageNames, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default)
        {
            var materialized = messageNames.ToArray();
            onSubscribe?.Invoke(materialized);
            return inner.SubscribeAsync(materialized, cancellationToken);
        }

        public ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            inner.ListeningAsync(timeout, cancellationToken);

        public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default) =>
            inner.WaitUntilReadyAsync(cancellationToken);

        public ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default) =>
            inner.CommitAsync(sender, cancellationToken);

        public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default) =>
            inner.RejectAsync(sender, cancellationToken);

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) =>
            inner.PauseAsync(cancellationToken);

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) =>
            inner.ResumeAsync(cancellationToken);

        public ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            inner.ShutdownAsync(timeout, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
