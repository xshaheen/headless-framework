// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tests.Guarantees;
using Tests.Simulation;

namespace Tests.Consume;

/// <summary>
/// What the broker keeps of a message that fails on arrival, on the real consume pipeline against the simulated broker
/// and store: it reaches the dead-letter destination however the delivery that recorded the failure ended, and a message
/// a handler ran or still will run never does.
/// </summary>
public sealed class RejectedOnArrivalTests : TestBase
{
    private const string _OrderId = "order-1";

    private static readonly QueueOptions _Direct = new()
    {
        MessageId = "rejected-1",
        DeliveryMode = DeliveryMode.Direct,
    };

    [Fact]
    [Guarantee("MSG-SETTLE-09")]
    public async Task should_dead_letter_the_redelivery_when_the_first_delivery_stopped_after_storing_the_failure()
    {
        // given: the failure is stored, and nothing after the write runs for that delivery, as when its process dies
        var probe = new PipelineProbe();
        var arrival = new ArrivalFault { Active = true };
        await using var host = await _StartAsync(probe, arrival);
        host.Faults.LoseStoreReply(StorageOperation.StoreReceivedExceptionMessage);

        // when: the broker delivers the message again
        await host.EnqueueAsync(_OrderId, _Direct, AbortToken);
        await host.StepShortWaitsUntilAsync(host.Broker.WaitForEventAsync(_IsFinal, AbortToken), AbortToken);
        await host.Broker.WhenQuiescentAsync(AbortToken);

        // then: the broker keeps the message in its dead-letter destination instead of dropping it
        host.Storage.AppliedFaults.Should().ContainSingle();
        _Settlements(host).Should().Equal(BrokerEventKind.Rejected, BrokerEventKind.DeadLettered);
        (await host.ReceivedRowsAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Which.StatusName.Should()
            .Be(StatusName.Failed);
        probe.Attempts(_OrderId).Should().Be(0);
        probe.Exhausted.Should().BeEmpty("OnTerminal belongs to the delivery that stored the failure");
    }

    [Fact]
    [Guarantee("MSG-SETTLE-09")]
    public async Task should_dead_letter_the_redelivery_and_run_on_terminal_once_when_the_dead_letter_call_fails()
    {
        // given
        var probe = new PipelineProbe();
        var arrival = new ArrivalFault { Active = true };
        await using var host = await _StartAsync(probe, arrival);
        host.Faults.FailSettlements(1);

        // when: the call that dead-letters the first delivery fails, so the delivery goes back and comes again
        await host.EnqueueAsync(_OrderId, _Direct, AbortToken);
        await host.StepShortWaitsUntilAsync(host.Broker.WaitForEventAsync(_IsFinal, AbortToken), AbortToken);
        await host.Broker.WhenQuiescentAsync(AbortToken);

        // then
        _Settlements(host).Should().Equal(BrokerEventKind.Rejected, BrokerEventKind.DeadLettered);
        host.Storage.CallsFinished(StorageOperation.StoreReceivedExceptionMessage).Should().Be(2);
        probe.Exhausted.Should().ContainSingle();
    }

    [Fact]
    public async Task should_run_on_terminal_only_after_the_broker_took_the_message()
    {
        // given: OnTerminal may run longer than the broker holds a delivery, so the delivery must be settled by then
        var settledFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var broker = new SimulatedBroker(new SimulationClock());
        var arrival = new ArrivalFault { Active = true };
        await using var host = await PipelineHosts.StartAsync(
            new PipelineProbe(),
            AbortToken,
            setup =>
                setup.Options.RetryPolicy.OnTerminal = (_, _) =>
                {
                    settledFirst.TrySetResult(broker.Events.Any(e => e.Kind is BrokerEventKind.DeadLettered));
                    return Task.CompletedTask;
                },
            broker,
            services => _AddArrivalFault(services, arrival)
        );

        // when
        await host.EnqueueAsync(_OrderId, _Direct, AbortToken);
        await host.WithinBoundAsync(settledFirst.Task, AbortToken);

        // then
        (await settledFirst.Task).Should().BeTrue();
    }

    [Fact]
    [Guarantee("MSG-INBOX-04")]
    public async Task should_never_dead_letter_a_message_its_class_consumer_already_handled()
    {
        // given: the consumer handled the message
        var probe = new PipelineProbe();
        var arrival = new ArrivalFault();
        await using var host = await _StartAsync(probe, arrival);
        await host.EnqueueAsync(_OrderId, _Direct, AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync(_OrderId, 1), AbortToken);
        await host.WaitForEveryRowAsync(row => row.StatusName is StatusName.Succeeded, AbortToken);

        // when: the broker delivers it again, and that delivery fails on arrival
        arrival.Active = true;
        await host.EnqueueAsync(_OrderId, _Direct, AbortToken);
        await host.WithinBoundAsync(host.Broker.WaitForEventsAsync(_IsFinal, 2, AbortToken), AbortToken);
        await host.Broker.WhenQuiescentAsync(AbortToken);

        // then: the duplicate is committed, and the message stays handled
        arrival.Faults.Should().Be(1);
        _Settlements(host).Should().Equal(BrokerEventKind.Committed, BrokerEventKind.Committed);
        host.Storage.CallsFinished(StorageOperation.StoreReceivedExceptionMessage).Should().Be(0);
        (await host.ReceivedRowsAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Which.StatusName.Should()
            .Be(StatusName.Succeeded);
        probe.Exhausted.Should().BeEmpty();
    }

    [Fact]
    public async Task should_commit_the_redelivery_of_a_message_a_runtime_subscription_already_handled()
    {
        // given: a runtime subscription, which has no inbox row to find its duplicates by, handled the message
        var probe = new PipelineProbe();
        var arrival = new ArrivalFault();
        await using var host = await _StartAsync(probe, arrival);
        await using var subscription = await _SubscribeAsync(host, probe);
        await _PublishAsync(host);
        await host.WithinBoundAsync(probe.WhenCompletedAsync(_OrderId, 1), AbortToken);
        await host.WaitForEveryRowAsync(row => row.StatusName is StatusName.Succeeded, AbortToken);

        // when: the broker delivers it again, and that delivery fails on arrival
        arrival.Active = true;
        await _PublishAsync(host);
        await host.WithinBoundAsync(host.Broker.WaitForEventsAsync(_IsFinal, 2, AbortToken), AbortToken);
        await host.Broker.WhenQuiescentAsync(AbortToken);

        // then
        arrival.Faults.Should().Be(1);
        _Settlements(host).Should().Equal(BrokerEventKind.Committed, BrokerEventKind.Committed);
        host.Storage.CallsFinished(StorageOperation.StoreReceivedExceptionMessage).Should().Be(1);
        (await host.ReceivedRowsAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Which.StatusName.Should()
            .Be(StatusName.Succeeded);
        probe.Exhausted.Should().BeEmpty();
    }

    [Fact]
    public async Task should_leave_the_next_attempt_in_place_when_a_waiting_message_fails_on_arrival()
    {
        // given: a runtime subscription's first attempt failed, and the row waits for its next one
        var probe = new PipelineProbe
        {
            Behavior = static (_, attempt, _) =>
                attempt == 1 ? throw new TimeoutException("dependency down") : ValueTask.CompletedTask,
        };
        var retryDelay = TimeSpan.FromMinutes(5);
        var arrival = new ArrivalFault();
        await using var host = await PipelineHosts.StartAsync(
            probe,
            AbortToken,
            setup => setup.DefaultFailurePolicy(policy => policy.Delayed(1, retryDelay, retryDelay)),
            configureServices: services => _AddArrivalFault(services, arrival)
        );
        await using var subscription = await _SubscribeAsync(host, probe);
        await _PublishAsync(host);
        await host.WithinBoundAsync(probe.WhenAttemptsAsync(_OrderId, 1), AbortToken);
        await host.WaitForEveryRowAsync(
            row => row.StatusName is StatusName.Failed && row.NextRetryAt is not null && row.LockedUntil is null,
            AbortToken
        );

        // when: the broker delivers the message again, and that delivery fails on arrival
        arrival.Active = true;
        await _PublishAsync(host);
        await host.WithinBoundAsync(host.Broker.WaitForEventsAsync(_IsFinal, 2, AbortToken), AbortToken);
        await host.Broker.WhenQuiescentAsync(AbortToken);

        // then: the broker drops the duplicate, and the message keeps its next attempt, which handles it
        _Settlements(host).Should().Equal(BrokerEventKind.Committed, BrokerEventKind.Committed);
        (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle().Which.NextRetryAt.Should().NotBeNull();
        await host.RunRetryPickupAsync(retryDelay + PipelineHosts.PollInterval, AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync(_OrderId, 1), AbortToken);
        probe.Attempts(_OrderId).Should().Be(2);
        probe.Exhausted.Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_without_poisoning_when_receive_middleware_cancels_deserialization()
    {
        // given: a receive middleware swaps in a cancellation token that cancels while DeserializeAsync runs,
        // and a custom serializer honors that token
        var probe = new PipelineProbe();
        var deserializeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var middlewareCts = new CancellationTokenSource();
        var cancelOnce = 0;

        await using var host = await PipelineHosts.StartAsync(
            probe,
            AbortToken,
            PipelineHosts.QuietRetryPickup,
            configureServices: services =>
            {
                services.AddSingleton(middlewareCts);
                services.AddSingleton<IMessageSerializer>(sp => new CancellingOnDeserializeSerializer(
                    new JsonUtf8Serializer(sp.GetRequiredService<IOptions<MessagingOptions>>()),
                    () => Interlocked.Increment(ref cancelOnce) == 1,
                    deserializeStarted
                ));
                new MessagingBuilder(services).AddReceiveMiddleware<SwapTokenReceiveMiddleware>();
            }
        );

        // when: the middleware token cancels while DeserializeAsync is in flight
        await host.EnqueueAsync(_OrderId, _Direct, AbortToken);
        await host.WithinBoundAsync(deserializeStarted.Task, AbortToken);
        await middlewareCts.CancelAsync();
        await host.WithinBoundAsync(
            host.Broker.WaitForEventAsync(
                e => e.Kind is BrokerEventKind.Rejected or BrokerEventKind.DeadLettered,
                AbortToken
            ),
            AbortToken
        );

        // then: the cancelled delivery is rejected, not poisoned or dead-lettered
        _Settlements(host)[0].Should().Be(BrokerEventKind.Rejected);
        host.Storage.CallsFinished(StorageOperation.StoreReceivedExceptionMessage).Should().Be(0);
        probe.Exhausted.Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_without_poisoning_when_receive_middleware_throws_for_the_receive_token()
    {
        // given: a receive middleware that hands the first delivery back by throwing for the receive's own token, which
        // nobody cancelled
        var probe = new PipelineProbe();
        await using var host = await PipelineHosts.StartAsync(
            probe,
            AbortToken,
            PipelineHosts.QuietRetryPickup,
            configureServices: static services =>
            {
                services.AddSingleton<FirstDelivery>();
                new MessagingBuilder(services).AddReceiveMiddleware<HandBackReceiveMiddleware>();
            }
        );

        // when: the broker delivers the message again
        await host.EnqueueAsync(_OrderId, _Direct, AbortToken);
        await host.StepShortWaitsUntilAsync(host.Broker.WaitForEventAsync(_IsFinal, AbortToken), AbortToken);
        await host.Broker.WhenQuiescentAsync(AbortToken);

        // then: no failure was stored for the first delivery, and the second one reached the consumer
        _Settlements(host).Should().Equal(BrokerEventKind.Rejected, BrokerEventKind.Committed);
        host.Storage.CallsFinished(StorageOperation.StoreReceivedExceptionMessage).Should().Be(0);
        probe.Exhausted.Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_every_instance_delivery_without_committing_when_host_shutdown_cancels_deserialization()
    {
        // given: zero receive middleware on an every-instance Bus consumer and a serializer that honors host shutdown
        var probe = new PipelineProbe();
        var deserializeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = await PipelineHosts.StartAsync(
            probe,
            AbortToken,
            PipelineHosts.QuietRetryPickup,
            configureServices: services =>
            {
                services.AddSingleton<IMessageSerializer>(sp => new CancellingOnDeserializeSerializer(
                    new JsonUtf8Serializer(sp.GetRequiredService<IOptions<MessagingOptions>>()),
                    static () => true,
                    deserializeStarted
                ));
            }
        );

        await using var subscription = await host.GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<PipelineOrder>(
                PipelineOrder.Topic,
                async (context, _, cancellationToken) =>
                {
                    await probe.HandleAsync(context.Message.Id, host.Clock.GetUtcNow(), cancellationToken);

                    return Result.Success;
                },
                new RuntimeSubscriptionOptions
                {
                    Identity = "tests.pipeline.every-instance-cancel",
                    HandlerId = "tests.pipeline.every-instance-cancel",
                    EveryInstance = true,
                },
                AbortToken
            );

        // when: host shutdown cancels while DeserializeAsync is in flight
        await _PublishAsync(host);
        await host.WithinBoundAsync(deserializeStarted.Task, AbortToken);
        await host.StopAsync(AbortToken);

        // then: every delivery is rejected rather than dropped and committed. Their number is not fixed, because a
        // rejection hands the message back and the broker can deliver it again before the subscription closes.
        var delivered = host.Broker.Events.Count(static e => e.Kind is BrokerEventKind.Delivered);
        _Settlements(host)
            .Should()
            .HaveCount(delivered)
            .And.OnlyContain(static kind => kind == BrokerEventKind.Rejected);
        probe.Attempts(_OrderId).Should().Be(0);
    }

    private Task<SimulationHost> _StartAsync(PipelineProbe probe, ArrivalFault arrival)
    {
        return PipelineHosts.StartAsync(
            probe,
            AbortToken,
            PipelineHosts.QuietRetryPickup,
            configureServices: services => _AddArrivalFault(services, arrival)
        );
    }

    private static void _AddArrivalFault(IServiceCollection services, ArrivalFault arrival)
    {
        services.AddSingleton(arrival);
        new MessagingBuilder(services).AddReceiveMiddleware<ArrivalFaultMiddleware>();
    }

    private async Task<RuntimeSubscriptionHandle> _SubscribeAsync(SimulationHost host, PipelineProbe probe)
    {
        return await host.GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<PipelineOrder>(
                PipelineOrder.Topic,
                async (context, _, cancellationToken) =>
                {
                    await probe.HandleAsync(context.Message.Id, host.Clock.GetUtcNow(), cancellationToken);

                    return Result.Success;
                },
                new RuntimeSubscriptionOptions
                {
                    Identity = "tests.pipeline.runtime",
                    HandlerId = "tests.pipeline.runtime",
                },
                AbortToken
            );
    }

    private async Task _PublishAsync(SimulationHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<IBus>()
            .PublishAsync(
                PipelineOrder.Topic,
                new PipelineOrder(_OrderId),
                new PublishOptions { MessageId = "rejected-1", DeliveryMode = DeliveryMode.Direct },
                AbortToken
            );
    }

    private static bool _IsFinal(BrokerEvent e) => e.Kind is BrokerEventKind.Committed or BrokerEventKind.DeadLettered;

    private static List<BrokerEventKind> _Settlements(SimulationHost host) =>
        [
            .. host
                .Broker.Events.Select(static e => e.Kind)
                .Where(static kind =>
                    kind is BrokerEventKind.Committed or BrokerEventKind.Rejected or BrokerEventKind.DeadLettered
                ),
        ];

    /// <summary>Decides whether deliveries fail on arrival, before any consumer is reached.</summary>
    private sealed class ArrivalFault
    {
        private int _faults;

        public volatile bool Active;

        /// <summary>Gets how many deliveries failed on arrival.</summary>
        public int Faults => Volatile.Read(ref _faults);

        public void Apply()
        {
            if (Active)
            {
                Interlocked.Increment(ref _faults);
                throw new InvalidOperationException("The envelope could not be verified.");
            }
        }
    }

    private sealed class ArrivalFaultMiddleware(ArrivalFault fault) : IReceiveMiddleware
    {
        public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
        {
            fault.Apply();
            return next(cancellationToken);
        }
    }

    /// <summary>Tells the first delivery of a message from its redeliveries.</summary>
    private sealed class FirstDelivery
    {
        private int _taken;

        public bool TryTake() => Interlocked.Exchange(ref _taken, 1) == 0;
    }

    private sealed class HandBackReceiveMiddleware(FirstDelivery firstDelivery) : IReceiveMiddleware
    {
        public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
        {
            return firstDelivery.TryTake()
                ? throw new OperationCanceledException(context.CancellationToken)
                : next(cancellationToken);
        }
    }

    private sealed class SwapTokenReceiveMiddleware(CancellationTokenSource cts) : IReceiveMiddleware
    {
        public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
        {
            return next(cts.IsCancellationRequested ? cancellationToken : cts.Token);
        }
    }

    private sealed class CancellingOnDeserializeSerializer(
        IMessageSerializer inner,
        Func<bool> shouldWaitForCancel,
        TaskCompletionSource deserializeStarted
    ) : IMessageSerializer
    {
        public string Serialize(Message message) => inner.Serialize(message);

        public string Serialize(Message message, ReadOnlyMemory<byte> serializedValue) =>
            inner.Serialize(message, serializedValue);

        public ValueTask<TransportMessage> SerializeToTransportMessageAsync(
            Message message,
            CancellationToken cancellationToken = default
        ) => inner.SerializeToTransportMessageAsync(message, cancellationToken);

        public Message? Deserialize(string json) => inner.Deserialize(json);

        public async ValueTask<Message> DeserializeAsync(
            TransportMessage transportMessage,
            Type? valueType,
            CancellationToken cancellationToken = default
        )
        {
            if (shouldWaitForCancel())
            {
                var waitForCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = cancellationToken.Register(
                    static state =>
                    {
                        var (tcs, token) = ((TaskCompletionSource, CancellationToken))state!;
                        tcs.TrySetCanceled(token);
                    },
                    (waitForCancel, cancellationToken)
                );
                deserializeStarted.TrySetResult();
                await waitForCancel.Task.ConfigureAwait(false);
            }

            return await inner.DeserializeAsync(transportMessage, valueType, cancellationToken).ConfigureAwait(false);
        }

        public object? Deserialize(object value, Type valueType) => inner.Deserialize(value, valueType);

        public bool IsJsonType(object jsonObject) => inner.IsJsonType(jsonObject);
    }
}
