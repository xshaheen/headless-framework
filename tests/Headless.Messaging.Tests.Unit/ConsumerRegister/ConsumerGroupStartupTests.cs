// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Checks;
using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.Primitives;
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
        await using var host = await LedgerHosts.StartAsync(new PipelineProbe(), AbortToken, arrangeClients: factory =>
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
        });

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

        await using var host = await LedgerHosts.StartAsync(probe, AbortToken, arrangeClients: factory =>
        {
            factory.OnCreateAsync = (_, _) =>
                Volatile.Read(ref brokerDown) == 1
                    ? Task.FromException(new BrokerConnectionException(new InvalidOperationException("broker down")))
                    : Task.CompletedTask;
        });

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
            m.Message(AlphaMessage.Topic, MessageLanes.Queue);
            m.Message(BetaMessage.Topic, MessageLanes.Queue);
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

        await using var host = await LedgerHosts.StartAsync(probe, AbortToken, arrangeClients: factory =>
        {
            factory.WrapClients((_, inner) => new RecordingConsumerClient(inner, onFetch: names =>
                    {
                        var materialized = names.ToArray();
                        if (materialized.Contains(PipelineOrder.Name, StringComparer.Ordinal))
                        {
                            throw new ResourceProvisioningException("Missing queue for order.");
                        }

                        return materialized;
                    }));
        });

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

        await using var host = await LedgerHosts.StartAsync(new PipelineProbe(), AbortToken, arrangeClients: factory =>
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
        });

        // when: a runtime subscription is attached
        await using var handle = await host.GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<PipelineRefund>(
                SignalTopic.FromRuntimeName<PipelineRefund>(_RuntimeMessage),
                static (_, _, _) => ValueTask.FromResult(Result.Success),
                new RuntimeSubscriptionOptions { Identity = _RuntimeMessage, HandlerId = _RuntimeMessage },
                AbortToken
            );

        // then: one client was created with ProvisionsTopology=true and FetchMessageNamesAsync ran before SubscribeAsync
        createCount.Should().Be(1);
        sawProvisionsTopology.Should().BeTrue();
        events.ToArray().Should().Equal("fetch", "subscribe");
    }

    [Fact]
    public async Task should_start_degraded_and_recover_when_distributed_lock_sequential_consumer_broker_is_down()
    {
        // given: a sequential consumer using a distributed lock whose broker connection fails at startup,
        // while a sibling subscription starts normally
        var probe = new PipelineProbe();
        var orderBrokerDown = 1;

        await using var host = await LedgerHosts.StartAsync(
            probe,
            AbortToken,
            configure: static setup =>
                setup.Tune(LedgerConsumer.Identity, static consumer => consumer.Concurrency(4).Sequential()),
            configureServices: static services =>
            {
                services.AddHeadlessDistributedLocks(static setup => setup.UseInMemory());
                services.AddKeyedSingleton<IDistributedLock>(MessagingKeys.LockProvider, static (sp, _) =>
                    sp.GetRequiredService<IDistributedLock>()
                );
            },
            arrangeClients: factory =>
            {
                factory.OnCreateAsync = (request, _) =>
                    Volatile.Read(ref orderBrokerDown) == 1
                    && string.Equals(request.SubscriptionName, PipelineOrder.Name, StringComparison.Ordinal)
                        ? Task.FromException(
                            new BrokerConnectionException(new InvalidOperationException("broker down"))
                        )
                        : Task.CompletedTask;
            }
        );

        // then: host started degraded without aborting startup, and the healthy sibling consumes
        host.Register().IsHealthy().Should().BeFalse();
        await host.EnqueueRefundAsync("refund-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("refund-1", 1), AbortToken);

        // when: the broker recovers and ReStartAsync runs
        Volatile.Write(ref orderBrokerDown, 0);
        await host.Register().ReStartAsync(cancellationToken: AbortToken);

        // then: the sequential subscription is rebuilt and consumes
        host.Register().IsHealthy().Should().BeTrue();
        await host.EnqueueAsync("order-1", new QueueOptions { RoutingAffinityKey = "a" }, AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("order-1", 1), AbortToken);
    }

    [Fact]
    public async Task should_start_degraded_and_recover_when_subscribe_throws_broker_connection_exception()
    {
        // given: SubscribeAsync throws BrokerConnectionException for the order subscription at startup
        var probe = new PipelineProbe();
        var failOrderSubscribe = 1;

        await using var host = await LedgerHosts.StartAsync(probe, AbortToken, arrangeClients: factory =>
        {
            factory.WrapClients((request, inner) => new RecordingConsumerClient(inner, onSubscribe: _ =>
                    {
                        if (
                            string.Equals(request.SubscriptionName, PipelineOrder.Name, StringComparison.Ordinal)
                            && Volatile.Read(ref failOrderSubscribe) == 1
                        )
                        {
                            throw new BrokerConnectionException(new InvalidOperationException("broker down"));
                        }
                    }));
        });

        // then: startup completed degraded, healthy sibling consumes
        host.Register().IsHealthy().Should().BeFalse();
        await host.EnqueueRefundAsync("refund-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("refund-1", 1), AbortToken);

        // when: broker recovers and ReStartAsync rebuilds the degraded subscription
        Volatile.Write(ref failOrderSubscribe, 0);
        await host.Register().ReStartAsync(cancellationToken: AbortToken);

        // then: both subscriptions are healthy and consume
        host.Register().IsHealthy().Should().BeTrue();
        await host.EnqueueAsync("order-1", AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("order-1", 1), AbortToken);
    }

    [Fact]
    public async Task should_not_subscribe_a_client_disposed_by_concurrent_handle_disposal_during_startup()
    {
        // given: ConsumerThreadCount = 2; the second client finishes creation after best-effort teardown sets _disposing
        var broker = new SimulatedBroker(new SimulationClock());
        var firstSubscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstShuttingDown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCreateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondClientDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DisposeGuardingConsumerClient? secondClient = null;
        var createCount = 0;

        var factory = new DelegateConsumerClientFactory(
            async (request, _) =>
            {
                var ordinal = Interlocked.Increment(ref createCount);
                var inner = broker.CreateConsumerClient(request);
                if (ordinal == 1)
                {
                    return new RecordingConsumerClient(
                        inner,
                        onSubscribe: _ => firstSubscribed.TrySetResult(),
                        onShutdown: () => firstShuttingDown.TrySetResult()
                    );
                }

                secondCreateEntered.TrySetResult();
                await firstShuttingDown.Task.WaitAsync(AbortToken);
                secondClient = new DisposeGuardingConsumerClient(inner, onDispose: () =>
                    secondClientDisposed.TrySetResult()
                );
                return secondClient;
            }
        );

        await using var provider = _BuildSingleOrderProvider(broker, factory, setup =>
            setup.Options.ConsumerThreadCount = 2
        );
        var register = provider.GetRequiredService<IConsumerRegister>();
        var log = provider.GetRequiredService<RegisterEventLog>();
        using var hostCts = new CancellationTokenSource();

        var startTask = register.StartAsync(hostCts.Token).AsTask();
        await Task.WhenAll(firstSubscribed.Task, secondCreateEntered.Task).WaitAsync(AbortToken);

        // when: zero-budget teardown triggers best-effort handle disposal while the second client is still creating
        await ((IProcessingServerShutdown)register).StopAsync(TimeSpan.Zero);
        await secondClientDisposed.Task.WaitAsync(AbortToken);
        try
        {
            await startTask.WaitAsync(AbortToken);
        }
        catch (OperationCanceledException)
        {
            // Expected when startup is cancelled by disposal.
        }

        // then: the second client was disposed by AddClientAsync and never subscribed to
        secondClient.Should().NotBeNull();
        secondClient!.DisposeCount.Should().Be(1);
        secondClient.SubscribeCalls.Should().Be(0);
        log.Entries.Should()
            .NotContain(e => string.Equals(e.Name, "ConsumerProcessingLoopFailed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_not_use_a_client_disposed_by_concurrent_handle_disposal_in_locked_sequential_consumer()
    {
        // given: a distributed-lock sequential consumer whose client finishes creation after handle disposal sets _disposing
        var broker = new SimulatedBroker(new SimulationClock());
        var createEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handleDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DisposeGuardingConsumerClient? guardedClient = null;

        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        circuitBreaker
            .RemoveConsumerAsync(Arg.Any<string>())
            .Returns(_ =>
            {
                handleDisposed.TrySetResult();
                return ValueTask.CompletedTask;
            });

        var factory = new DelegateConsumerClientFactory(
            async (request, _) =>
            {
                createEntered.TrySetResult();
                await handleDisposed.Task.WaitAsync(AbortToken);
                guardedClient = new DisposeGuardingConsumerClient(broker.CreateConsumerClient(request), onDispose: () =>
                    clientDisposed.TrySetResult()
                );
                return guardedClient;
            }
        );

        await using var provider = _BuildSingleOrderProvider(
            broker,
            factory,
            setup => setup.Tune(AlphaConsumer.Identity, static c => c.Concurrency(4).Sequential()),
            services =>
            {
                services.AddSingleton(circuitBreaker);
                services.AddHeadlessDistributedLocks(static setup => setup.UseInMemory());
                services.AddKeyedSingleton<IDistributedLock>(MessagingKeys.LockProvider, static (sp, _) =>
                    sp.GetRequiredService<IDistributedLock>()
                );
            }
        );
        var register = provider.GetRequiredService<IConsumerRegister>();
        var log = provider.GetRequiredService<RegisterEventLog>();
        using var hostCts = new CancellationTokenSource();

        var startTask = register.StartAsync(hostCts.Token).AsTask();
        await createEntered.Task.WaitAsync(AbortToken);

        // when: zero-budget teardown triggers best-effort handle disposal while client creation is blocked
        await ((IProcessingServerShutdown)register).StopAsync(TimeSpan.Zero);
        await clientDisposed.Task.WaitAsync(AbortToken);
        try
        {
            await startTask.WaitAsync(AbortToken);
        }
        catch (OperationCanceledException)
        {
            // Expected when startup is cancelled by disposal.
        }

        // then: the client was disposed without FetchMessageNamesAsync or SubscribeAsync, and no error was logged
        guardedClient.Should().NotBeNull();
        guardedClient!.DisposeCount.Should().Be(1);
        guardedClient.FetchCalls.Should().Be(0);
        guardedClient.SubscribeCalls.Should().Be(0);
        log.Entries.Should()
            .NotContain(e => string.Equals(e.Name, "ConsumerProcessingLoopFailed", StringComparison.Ordinal));
        log.Entries.Should()
            .NotContain(e => string.Equals(e.Name, "ConsumerClientStoppedListening", StringComparison.Ordinal));
    }

    private static ServiceProvider _BuildSingleOrderProvider(
        SimulatedBroker broker,
        IConsumerClientFactory clientFactory,
        Action<MessagingSetupBuilder>? configure = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(broker.Clock);
        services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, broker.Clock);
        RegisterEventLog.AddTo(services);
        services.AddHeadlessMessaging(setup =>
        {
            setup.AddConsumer<AlphaConsumer>();
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            configure?.Invoke(setup);
        });
        services.AddSingleton(clientFactory);
        services.ConfigureMessaging(static m => m.Message(AlphaMessage.Topic, MessageLanes.Queue));
        services.AddSingleton<AlphaConsumer>();
        configureServices?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private sealed class DelegateConsumerClientFactory(
        Func<ConsumerClientRequest, CancellationToken, Task<IConsumerClient>> create
    ) : IConsumerClientFactory
    {
        public Task<IConsumerClient> CreateAsync(
            ConsumerClientRequest request,
            CancellationToken cancellationToken = default
        ) => create(request, cancellationToken);
    }

    private sealed class DisposeGuardingConsumerClient(IConsumerClient inner, Action? onDispose = null)
        : IConsumerClient
    {
        private int _disposeCount;
        private int _fetchCalls;
        private int _subscribeCalls;

        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public int FetchCalls => Volatile.Read(ref _fetchCalls);
        public int SubscribeCalls => Volatile.Read(ref _subscribeCalls);

        public BrokerAddress BrokerAddress => inner.BrokerAddress;
        public Func<TransportMessage, object?, Task>? OnMessageCallback => inner.OnMessageCallback;
        public Action<LogMessageEventArgs>? OnLogCallback => inner.OnLogCallback;

        public void AttachCallbacks(
            Func<TransportMessage, object?, Task>? onMessage,
            Action<LogMessageEventArgs>? onLog
        ) => inner.AttachCallbacks(onMessage, onLog);

        public void AttachReestablishedCallback(Func<CancellationToken, Task>? onReestablished) =>
            inner.AttachReestablishedCallback(onReestablished);

        public ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref _fetchCalls);
            Ensure.NotDisposed(Volatile.Read(ref _disposeCount) > 0, this);
            return inner.FetchMessageNamesAsync(messageNames, cancellationToken);
        }

        public ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _subscribeCalls);
            Ensure.NotDisposed(Volatile.Read(ref _disposeCount) > 0, this);
            return inner.SubscribeAsync(messageNames, cancellationToken);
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

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            onDispose?.Invoke();
            return inner.DisposeAsync();
        }
    }

    private sealed record AlphaMessage(string Id)
    {
        public static readonly SignalTopic<AlphaMessage> Topic = new("tests.named.alpha");
    }

    private sealed record BetaMessage(string Id)
    {
        public static readonly SignalTopic<BetaMessage> Topic = new("tests.named.beta");
    }

    [QueueConsumer(Identity)]
    private sealed class AlphaConsumer : IConsume<AlphaMessage>
    {
        public const string Identity = "tests.named.alpha-consumer";

        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<AlphaMessage> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    [QueueConsumer(Identity)]
    private sealed class BetaConsumer : IConsume<BetaMessage>
    {
        public const string Identity = "tests.named.beta-consumer";

        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<BetaMessage> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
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
        Action<IEnumerable<string>>? onSubscribe = null,
        Action? onShutdown = null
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

        public ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            onShutdown?.Invoke();
            return inner.ShutdownAsync(timeout, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
