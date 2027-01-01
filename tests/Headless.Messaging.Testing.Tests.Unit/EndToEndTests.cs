// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Reflection;
using Headless.Messaging;
using Headless.Messaging.Testing;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

// ─── Message types ────────────────────────────────────────────────────────────

public sealed record OrderCreatedEvent(string OrderId, decimal Amount)
{
    public static readonly SignalTopic<OrderCreatedEvent> Topic = new("order-created");
}

public sealed class OrderCreatedConsumer : IConsume<OrderCreatedEvent>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<OrderCreatedEvent> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class FailingConsumer : IConsume<OrderCreatedEvent>
{
    // Transient exception so the default RetryExceptionClassifier does NOT short-circuit to Stop.
    // The classifier (RetryExceptionClassifier.IsPermanent) now unwraps SubscriberExecutionFailedException
    // and treats InvalidOperationException as permanent — using TimeoutException keeps the failure
    // retryable so the exhaustion budget governs the terminal transition (and OnTerminal fires).
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<OrderCreatedEvent> context,
        CancellationToken cancellationToken
    )
    {
        throw new TimeoutException("Test failure");
    }
}

public sealed class RefusingConsumer : IConsume<OrderCreatedEvent>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<OrderCreatedEvent> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult<Result>(Error.Conflict("order:closed", "The order is closed."));
    }
}

public interface INotificationService
{
    void Notify(string orderId);
}

public sealed class NotifyingConsumer(INotificationService notifier) : IConsume<OrderCreatedEvent>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<OrderCreatedEvent> context,
        CancellationToken cancellationToken
    )
    {
        notifier.Notify(context.Message.OrderId);
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class LaneRecorder
{
    private readonly ConcurrentQueue<MessageLane> _lanes = [];

    public IReadOnlyCollection<MessageLane> Lanes => _lanes.ToArray();

    public void Record(MessageLane lane)
    {
        _lanes.Enqueue(lane);
    }
}

public sealed class BusLaneConsumer(LaneRecorder recorder) : IConsume<OrderCreatedEvent>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<OrderCreatedEvent> context,
        CancellationToken cancellationToken
    )
    {
        recorder.Record(context.Lane);
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class QueueLaneConsumer(LaneRecorder recorder) : IConsume<OrderCreatedEvent>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<OrderCreatedEvent> context,
        CancellationToken cancellationToken
    )
    {
        recorder.Record(context.Lane);
        return ValueTask.FromResult(Result.Success);
    }
}

// ─── Tests ────────────────────────────────────────────────────────────────────

public sealed class EndToEndTests : TestBase
{
    private static Task<MessagingTestHarness> _CreateHarnessAsync(Action<MessagingSetupBuilder>? configure = null)
    {
        return _CreateHarnessAsync((services, setup) => configure?.Invoke(setup));
    }

    private static Task<MessagingTestHarness> _CreateHarnessAsync(
        Action<IServiceCollection, MessagingSetupBuilder> configure
    )
    {
        return MessagingTestHarness.CreateAsync(services =>
        {
            services.AddHeadlessMessaging(setup =>
            {
                setup.UseInMemory();
                setup.UseInMemoryStorage();
                setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                configure(services, setup);
            });
        });
    }

    // ─── Test 1: publish → consume → assert ──────────────────────────────────

    [Fact]
    public async Task publish_and_consume_flow_works_end_to_end()
    {
        // given
        await using var harness = await _CreateHarnessAsync(
            (services, setup) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<OrderCreatedModule>();
                });
            }
        );

        // when
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-001", 99.99m),
            cancellationToken: AbortToken
        );
        var recorded = await harness.WaitForConsumedAsync<OrderCreatedEvent>(TimeSpan.FromSeconds(5), AbortToken);

        // then
        recorded.MessageId.Should().NotBeNullOrWhiteSpace();
        recorded.MessageName.Should().NotBeNullOrWhiteSpace();
        recorded.MessageType.Should().Be<OrderCreatedEvent>();
        recorded.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-001");
        recorded.RequestedDeliveryMode.Should().Be(DeliveryMode.Durable);
        recorded.ResolvedDeliveryMode.Should().Be(DeliveryMode.Durable);

        harness.Published.Should().ContainSingle();
        harness.Published.Single().RequestedDeliveryMode.Should().Be(DeliveryMode.Durable);
        harness.Published.Single().ResolvedDeliveryMode.Should().Be(DeliveryMode.Durable);
        harness.Consumed.Should().ContainSingle();
        harness.Faulted.Should().BeEmpty();
    }

    // ─── Test 2: faulted observation captures exception ───────────────────────

    [Fact]
    public async Task faulted_observation_captures_exception()
    {
        // given
        await using var harness = await _CreateHarnessAsync(
            (services, setup) =>
            {
                // Disable retries so a background retry cannot record a second fault before harness.Faulted is read.
                setup.DefaultFailurePolicy(static _ => { });
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<FailingModule>();
                });
            }
        );

        // when
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-002", 50m),
            cancellationToken: AbortToken
        );
        var faulted = await harness.WaitForFaultedAsync<OrderCreatedEvent>(TimeSpan.FromSeconds(5), AbortToken);

        // then
        faulted.Exception.Should().NotBeNull();
        faulted.Exception.Should().BeOfType<TimeoutException>().Which.Message.Should().Be("Test failure");

        harness.Faulted.Should().ContainSingle();
        harness.Consumed.Should().BeEmpty();
    }

    [Fact]
    public async Task a_returned_error_is_observed_as_faulted_once_and_ends_the_message()
    {
        // given: the default policy, which retries a throw
        await using var harness = await _CreateHarnessAsync(
            (services, setup) =>
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<RefusingModule>();
                })
        );

        // when
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-002", 50m),
            cancellationToken: AbortToken
        );
        await harness.WaitForInboxStatusAsync<OrderCreatedEvent>(StatusName.Failed, cancellationToken: AbortToken);

        // then
        harness.Faulted.Should().ContainSingle().Which.Exception.Should().BeOfType<ConflictException>();
        harness.Consumed.Should().BeEmpty();
    }

    // ─── Test 3: WaitForConsumedAsync with predicate filters correctly ─────────────

    [Fact]
    public async Task wait_for_consumed_with_predicate_filters_correctly()
    {
        // given — use TestConsumer so we get a singleton that handles the messages
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddSingleton<TestConsumer<OrderCreatedEvent>>();
                services.AddHeadlessMessaging(options =>
                {
                    options.UseInMemory();
                    options.UseInMemoryStorage();
                    options.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                    services.ConfigureMessaging(messaging =>
                    {
                        messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                        messaging.AddModule<TestConsumerModule>();
                    });
                });
            },
            AbortToken
        );

        // Publish a non-target message first
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("other", 1m),
            cancellationToken: AbortToken
        );

        // Publish the target message
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("target", 200m),
            cancellationToken: AbortToken
        );

        // when — wait for specifically the "target" order
        var recorded = await harness.WaitForConsumedAsync<OrderCreatedEvent>(
            msg => string.Equals(msg.OrderId, "target", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5),
            AbortToken
        );

        // then
        recorded.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("target");
        recorded.MessageType.Should().Be<OrderCreatedEvent>();
    }

    // ─── Test 4: timeout produces descriptive exception ───────────────────────

    [Fact]
    public async Task timeout_produces_descriptive_exception()
    {
        // given — no consumer registered; message never arrives
        await using var harness = await _CreateHarnessAsync();

        // when
        var act = async () =>
            await harness.WaitForConsumedAsync<OrderCreatedEvent>(TimeSpan.FromMilliseconds(100), AbortToken);

        // then
        var ex = await act.Should().ThrowAsync<MessageObservationTimeoutException>();
        ex.Which.ExpectedType.Should().Be<OrderCreatedEvent>();
        ex.Which.ObservationType.Should().Be(MessageObservationType.Consumed);
        ex.Which.Message.Should().Contain(nameof(OrderCreatedEvent));
        ex.Which.Elapsed.Should().BeGreaterThan(TimeSpan.Zero);
    }

    // ─── Test 5: two harness instances do not cross-contaminate ──────────────

    [Fact]
    public async Task two_harness_instances_do_not_cross_contaminate()
    {
        // given
        await using var harness1 = await _CreateHarnessAsync(
            (services, setup) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<OrderCreatedModule>();
                });
            }
        );

        await using var harness2 = await _CreateHarnessAsync(
            (services, setup) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<OrderCreatedModule>();
                });
            }
        );

        // when — publish only in harness1
        await harness1.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("H1-ORD", 10m),
            cancellationToken: AbortToken
        );
        await harness1.WaitForConsumedAsync<OrderCreatedEvent>(TimeSpan.FromSeconds(5), AbortToken);

        // then — harness2 should be untouched
        harness2.Published.Should().BeEmpty();
        harness2.Consumed.Should().BeEmpty();
        harness2.Faulted.Should().BeEmpty();
    }

    // ─── Test 6: consumer with injected dependency resolves correctly ─────────

    [Fact]
    public async Task consumer_with_injected_dependency_resolves_correctly()
    {
        // given
        var notifier = Substitute.For<INotificationService>();

        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddSingleton(notifier);
                services.AddHeadlessMessaging(options =>
                {
                    options.UseInMemory();
                    options.UseInMemoryStorage();
                    options.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                    services.ConfigureMessaging(messaging =>
                    {
                        messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                        messaging.AddModule<NotifyingModule>();
                    });
                });
            },
            AbortToken
        );

        // when
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-INJ", 75m),
            cancellationToken: AbortToken
        );
        await harness.WaitForConsumedAsync<OrderCreatedEvent>(TimeSpan.FromSeconds(5), AbortToken);

        // then — the mock was invoked with the correct order ID
        notifier.Received(1).Notify("ORD-INJ");
    }

    [Fact]
    public async Task bus_and_queue_observations_are_distinguished_by_lane()
    {
        // given
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddSingleton<LaneRecorder>();
                services.AddHeadlessMessaging(options =>
                {
                    options.UseInMemory();
                    options.UseInMemoryStorage();
                    options.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                });
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Both);
                    messaging.AddModule<LaneModule>();
                });
            },
            AbortToken
        );

        var bus = harness.GetRequiredService<IBus>();
        var queue = harness.GetRequiredService<IQueue>();
        var recorder = harness.GetRequiredService<LaneRecorder>();
        var registeredConsumers = harness.GetRequiredService<IConsumerRegistry>().GetAll();

        registeredConsumers
            .Should()
            .Contain(c => c.ConsumerType == typeof(BusLaneConsumer) && c.Lane == MessageLane.Bus);
        registeredConsumers
            .Should()
            .Contain(c => c.ConsumerType == typeof(QueueLaneConsumer) && c.Lane == MessageLane.Queue);
        _GetInnerTransportName(harness.GetRequiredService<IQueueTransport>()).Should().Be("InMemoryQueueTransport");

        // when
        await bus.PublishAsync(OrderCreatedEvent.Topic, new OrderCreatedEvent("same-payload", 10m), AbortToken);
        await queue.EnqueueAsync(OrderCreatedEvent.Topic, new OrderCreatedEvent("same-payload", 10m), AbortToken);

        var busPublished = await harness.WaitForPublishedAsync<OrderCreatedEvent>(
            MessageLane.Bus,
            TimeSpan.FromSeconds(5),
            AbortToken
        );
        var queuePublished = await harness.WaitForPublishedAsync<OrderCreatedEvent>(
            MessageLane.Queue,
            TimeSpan.FromSeconds(5),
            AbortToken
        );
        var busConsumed = await harness.WaitForConsumedAsync<OrderCreatedEvent>(
            MessageLane.Bus,
            TimeSpan.FromSeconds(5),
            AbortToken
        );
        var queueConsumed = await harness.WaitForConsumedAsync<OrderCreatedEvent>(
            MessageLane.Queue,
            TimeSpan.FromSeconds(5),
            AbortToken
        );

        // then
        busPublished.Lane.Should().Be(MessageLane.Bus);
        queuePublished.Lane.Should().Be(MessageLane.Queue);
        busConsumed.Lane.Should().Be(MessageLane.Bus);
        queueConsumed.Lane.Should().Be(MessageLane.Queue);
        recorder.Lanes.Should().BeEquivalentTo([MessageLane.Bus, MessageLane.Queue]);
    }

    [Fact]
    public async Task durable_bus_and_queue_flow_through_inmemory_transport_with_lane()
    {
        // given
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddSingleton<LaneRecorder>();
                services.AddHeadlessMessaging(options =>
                {
                    options.UseInMemory();
                    options.UseInMemoryStorage();
                    options.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                });
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Both);
                    messaging.AddModule<DurableLaneModule>();
                });
            },
            AbortToken
        );

        var bus = harness.GetRequiredService<IBus>();
        var queue = harness.GetRequiredService<IQueue>();
        var recorder = harness.GetRequiredService<LaneRecorder>();

        // when
        await bus.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("durable-bus", 10m),
            new PublishOptions { DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );
        await queue.EnqueueAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("durable-queue", 20m),
            new QueueOptions { DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );

        var busPublished = await harness.WaitForPublishedAsync<OrderCreatedEvent>(
            MessageLane.Bus,
            TimeSpan.FromSeconds(5),
            AbortToken
        );
        var queuePublished = await harness.WaitForPublishedAsync<OrderCreatedEvent>(
            MessageLane.Queue,
            TimeSpan.FromSeconds(5),
            AbortToken
        );
        var busConsumed = await harness.WaitForConsumedAsync<OrderCreatedEvent>(
            message => string.Equals(message.OrderId, "durable-bus", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5),
            AbortToken
        );
        var queueConsumed = await harness.WaitForConsumedAsync<OrderCreatedEvent>(
            message => string.Equals(message.OrderId, "durable-queue", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5),
            AbortToken
        );

        // then
        busPublished.Lane.Should().Be(MessageLane.Bus);
        queuePublished.Lane.Should().Be(MessageLane.Queue);
        busConsumed.Lane.Should().Be(MessageLane.Bus);
        queueConsumed.Lane.Should().Be(MessageLane.Queue);
        busPublished.RequestedDeliveryMode.Should().Be(DeliveryMode.Durable);
        busPublished.ResolvedDeliveryMode.Should().Be(DeliveryMode.Durable);
        queuePublished.RequestedDeliveryMode.Should().Be(DeliveryMode.Durable);
        queuePublished.ResolvedDeliveryMode.Should().Be(DeliveryMode.Durable);
        recorder.Lanes.Should().Contain([MessageLane.Bus, MessageLane.Queue]);
    }

    private static string? _GetInnerTransportName(object transport)
    {
        return transport
            .GetType()
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Select(field => field.GetValue(transport)?.GetType().Name)
            .FirstOrDefault(name => name?.Contains("Transport", StringComparison.Ordinal) == true);
    }

    // ─── Test 7: AddMessagingTestHarness registers into existing container ───

    [Fact]
    public async Task add_messaging_test_harness_registers_into_existing_container()
    {
        // given — simulate a host-owned ServiceCollection
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(options =>
        {
            options.UseInMemory();
            options.UseInMemoryStorage();
            options.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            services.ConfigureMessaging(messaging =>
            {
                messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                messaging.AddModule<OrderCreatedModule>();
            });
        });

        // Register the test harness via extension method (hosted mode)
        services.AddMessagingTestHarness();

        await using var sp = services.BuildServiceProvider();

        // Bootstrap manually (in a real host, the HostedService does this)
        var bootstrapper = sp.GetRequiredService<IBootstrapper>();
        await bootstrapper.BootstrapAsync(AbortToken);

        var harness = sp.GetRequiredService<MessagingTestHarness>();

        // when
        var publisher = sp.GetRequiredService<IBus>();
        await publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("HOSTED-1", 42m),
            cancellationToken: AbortToken
        );
        var recorded = await harness.WaitForConsumedAsync<OrderCreatedEvent>(TimeSpan.FromSeconds(5), AbortToken);

        // then — harness observes messages through the same container
        recorded.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("HOSTED-1");
        harness.Published.Should().ContainSingle();
        harness.Consumed.Should().ContainSingle();
    }

    // ─── Test 8: WaitForTerminalAsync observes user OnTerminal callback ──────────

    [Fact]
    public async Task wait_for_terminal_observes_user_callback_invocation()
    {
        // given — single-attempt budget so failure becomes terminal immediately
        var userCallbackFired = 0;
        var userCallbackRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = await _CreateHarnessAsync(
            (services, options) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<FailingModule>();
                });
                // A policy with no retries: the first failure is terminal.
                options.DefaultFailurePolicy(static _ => { });
                options.Options.RetryPolicy.OnTerminal = (_, _) =>
                {
                    Interlocked.Increment(ref userCallbackFired);
                    userCallbackRan.TrySetResult();
                    return Task.CompletedTask;
                };
            }
        );

        // when
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-EXH", 1m),
            cancellationToken: AbortToken
        );
        var recorded = await harness.WaitForTerminalAsync<OrderCreatedEvent>(TimeSpan.FromSeconds(5), AbortToken);

        // then — observation captures the terminal message and its exception
        recorded.MessageType.Should().Be<OrderCreatedEvent>();
        recorded.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-EXH");
        // The exception is the pipeline-wrapped failure; the original "Test failure" is the inner.
        recorded.Exception.Should().NotBeNull();
        recorded.Exception!.GetBaseException().Message.Should().Be("Test failure");

        // The user-supplied callback also ran (recording wraps, does not replace)
        await userCallbackRan.Task.Bounded();
        userCallbackFired.Should().Be(1);

        harness.Terminal.Should().ContainSingle();
        harness.Faulted.Should().NotBeEmpty();
    }

    // ─── Test 8b: a fail rule's terminal failure is recorded like a spent budget ─────

    [Fact]
    public async Task wait_for_terminal_observes_a_fail_rule_terminal_failure()
    {
        // given — retries are configured, but the fail rule ends the message on its first failure.
        await using var harness = await _CreateHarnessAsync(
            (services, options) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<FailingModule>();
                });
                options.DefaultFailurePolicy(static policy =>
                    policy
                        .Immediate(2)
                        .Delayed(3, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10))
                        .FailOn<TimeoutException>()
                );
            }
        );

        // when
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-RULE", 1m),
            cancellationToken: AbortToken
        );
        var recorded = await harness.WaitForTerminalAsync<OrderCreatedEvent>(TimeSpan.FromSeconds(5), AbortToken);

        // then — one attempt, recorded as the terminal-failure outcome.
        recorded.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-RULE");
        recorded.Exception!.GetBaseException().Should().BeOfType<TimeoutException>();
        harness.Terminal.Should().ContainSingle();
        harness.Faulted.Should().ContainSingle("the matched fail rule skips the immediate retries");
    }

    // ─── Test 9: WaitForTerminalAsync survives a hanging user callback ───────────

    [Fact]
    public async Task wait_for_terminal_records_before_user_callback_runs()
    {
        // given — user callback hangs; observation must still be visible
        using var hangGate = new ManualResetEventSlim(initialState: false);

        await using var harness = await _CreateHarnessAsync(
            (services, options) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<FailingModule>();
                });
                // A policy with no retries: the first failure is terminal.
                options.DefaultFailurePolicy(static _ => { });
                options.Options.RetryPolicy.OnTerminalTimeout = TimeSpan.FromMilliseconds(200);
                options.Options.RetryPolicy.OnTerminal = async (_, ct) =>
                {
                    // Park the callback until the test releases it (or the timeout fires).
                    await Task.Run(() => hangGate.Wait(ct), ct);
                };
            }
        );

        try
        {
            // when
            await harness.Publisher.PublishAsync(
                OrderCreatedEvent.Topic,
                new OrderCreatedEvent("ORD-HANG", 1m),
                cancellationToken: AbortToken
            );
            var recorded = await harness.WaitForTerminalAsync<OrderCreatedEvent>(TimeSpan.FromSeconds(5), AbortToken);

            // then — the observation arrived even though the user callback is still parked
            recorded.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-HANG");
        }
        finally
        {
            hangGate.Set();
        }
    }

    [Fact]
    public async Task wait_for_published_observes_internal_message_type()
    {
        // given
        await using var harness = await _CreateHarnessAsync(
            (services, _) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(InternalOrderEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<InternalOrderModule>();
                });
            }
        );

        // when
        await harness.Publisher.PublishAsync(
            InternalOrderEvent.Topic,
            new InternalOrderEvent("INT-1"),
            cancellationToken: AbortToken
        );
        var published = await harness.WaitForPublishedAsync<InternalOrderEvent>(TimeSpan.FromSeconds(5), AbortToken);
        var outbox = await harness.WaitForOutboxStatusAsync<InternalOrderEvent>(
            StatusName.Succeeded,
            TimeSpan.FromSeconds(5),
            AbortToken
        );

        // then
        published.MessageType.Should().Be<InternalOrderEvent>();
        published.Message.Should().BeOfType<InternalOrderEvent>().Which.OrderId.Should().Be("INT-1");
        outbox.MessageType.Should().Be<InternalOrderEvent>();
        outbox.Message.Should().BeOfType<InternalOrderEvent>().Which.OrderId.Should().Be("INT-1");
    }

    [Fact]
    public async Task wait_for_terminal_deserializes_json_element_payload_and_ignores_cleared_round()
    {
        // given
        await using var harness = await _CreateHarnessAsync(
            (services, _) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                });
            }
        );
        var onTerminal = harness
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<MessagingOptions>>()
            .Value.RetryPolicy.OnTerminal!;

        // when: OnTerminal fires with a JsonElement payload (as loaded from relational storage)
        var jsonElement = System.Text.Json.JsonSerializer.SerializeToElement(
            new OrderCreatedEvent("ORD-REL", 77m),
            harness
                .GetRequiredService<Microsoft.Extensions.Options.IOptions<MessagingOptions>>()
                .Value.JsonSerializerOptions
        );
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "rel-term-1",
            [Headers.MessageName] = "order-created",
            [Headers.Type] = nameof(OrderCreatedEvent),
        };
        var info = new TerminalMessageInfo
        {
            MessageType = MessageType.Subscribe,
            Message = new Message(headers, jsonElement),
            ServiceProvider = harness.ServiceProvider,
            Reason = MessageTerminalReason.RetriesExhausted,
            Exception = new InvalidOperationException("boom"),
            Lane = MessageLane.Bus,
            TenantId = null,
            StorageId = Guid.NewGuid(),
            RetryCount = 1,
        };
        await onTerminal(info, AbortToken);

        // then: WaitForTerminalAsync<OrderCreatedEvent> matches the deserialized POCO
        var recorded = await harness.WaitForTerminalAsync<OrderCreatedEvent>(TimeSpan.FromSeconds(5), AbortToken);
        recorded.MessageType.Should().Be<OrderCreatedEvent>();
        recorded.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-REL");

        // when: harness resets and a cleared-round message (generation 0) fires OnTerminal
        await harness.ResetAsync(cancellationToken: AbortToken);
        var staleHeaders = new Dictionary<string, string?>(headers, StringComparer.Ordinal)
        {
            [Headless.Messaging.Testing.Internal.RecordingHeaders.ResetGeneration] = "0",
        };
        var staleInfo = new TerminalMessageInfo
        {
            MessageType = MessageType.Subscribe,
            Message = new Message(staleHeaders, jsonElement),
            ServiceProvider = harness.ServiceProvider,
            Reason = MessageTerminalReason.RetriesExhausted,
            Exception = new InvalidOperationException("stale"),
            Lane = MessageLane.Bus,
            TenantId = null,
            StorageId = Guid.NewGuid(),
            RetryCount = 1,
        };
        await onTerminal(staleInfo, AbortToken);

        // then: cleared-round terminal observation is dropped
        harness.Terminal.Should().BeEmpty();
    }

    [Fact]
    public async Task create_async_disposes_owned_service_provider_when_bootstrap_fails()
    {
        // given: a DI-owned disposable singleton resolved by a failing processing server during bootstrap
        var probe = new DisposableProbe();

        // when
        var act = async () =>
            await MessagingTestHarness.CreateAsync(
                services =>
                {
                    services.AddSingleton(_ => probe);
                    services.AddSingleton<IProcessingServer, FailingBootstrapProcessingServer>();
                    services.AddHeadlessMessaging(setup =>
                    {
                        setup.UseInMemory();
                        setup.UseInMemoryStorage();
                    });
                },
                AbortToken
            );

        // then: CreateAsync rethrows the bootstrap failure and disposes the owned ServiceProvider (and resolved singletons)
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Simulated bootstrap failure.");
        probe.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task create_async_preserves_bootstrap_exception_when_disposal_also_throws()
    {
        // given: a failing processing server whose DI singleton also throws during cleanup disposal
        var probe = new DisposableProbe(throwOnDispose: true);

        // when
        var act = async () =>
            await MessagingTestHarness.CreateAsync(
                services =>
                {
                    services.AddSingleton(_ => probe);
                    services.AddSingleton<IProcessingServer, FailingBootstrapProcessingServer>();
                    services.AddHeadlessMessaging(setup =>
                    {
                        setup.UseInMemory();
                        setup.UseInMemoryStorage();
                    });
                },
                AbortToken
            );

        // then: AggregateException preserves the original bootstrap failure first alongside the teardown exception
        var thrown = (await act.Should().ThrowAsync<AggregateException>()).Which;
        thrown.InnerExceptions.Should().HaveCount(2);
        thrown
            .InnerExceptions[0]
            .Should()
            .BeOfType<InvalidOperationException>()
            .Which.Message.Should()
            .Be("Simulated bootstrap failure.");
        thrown
            .InnerExceptions[1]
            .Should()
            .BeOfType<IOException>()
            .Which.Message.Should()
            .Be("Simulated disposal failure.");
        probe.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task null_arguments_throw_argument_null_exception_with_caller_parameter_name()
    {
        // given
        await using var harness = await _CreateHarnessAsync((_, _) => { });

        // then: WaitFor* predicate overloads validate predicate eagerly
        (
            await FluentActions
                .Awaiting(() => harness.WaitForPublishedAsync<OrderCreatedEvent>((Func<OrderCreatedEvent, bool>)null!))
                .Should()
                .ThrowAsync<ArgumentNullException>()
        )
            .Which.ParamName.Should()
            .Be("predicate");
        (
            await FluentActions
                .Awaiting(() => harness.WaitForConsumedAsync<OrderCreatedEvent>((Func<OrderCreatedEvent, bool>)null!))
                .Should()
                .ThrowAsync<ArgumentNullException>()
        )
            .Which.ParamName.Should()
            .Be("predicate");
        (
            await FluentActions
                .Awaiting(() => harness.WaitForFaultedAsync<OrderCreatedEvent>((Func<OrderCreatedEvent, bool>)null!))
                .Should()
                .ThrowAsync<ArgumentNullException>()
        )
            .Which.ParamName.Should()
            .Be("predicate");
        (
            await FluentActions
                .Awaiting(() => harness.WaitForTerminalAsync<OrderCreatedEvent>((Func<OrderCreatedEvent, bool>)null!))
                .Should()
                .ThrowAsync<ArgumentNullException>()
        )
            .Which.ParamName.Should()
            .Be("predicate");

        // and: extension methods validate their receiver eagerly
        FluentActions
            .Invoking(() => MessagingTestHarnessExtensions.GetTestConsumer<OrderCreatedEvent>(null!))
            .Should()
            .Throw<ArgumentNullException>()
            .Which.ParamName.Should()
            .Be("harness");
        FluentActions
            .Invoking(() => MessagingTestHarnessExtensions.AddMessagingTestHarness(null!))
            .Should()
            .Throw<ArgumentNullException>()
            .Which.ParamName.Should()
            .Be("services");
    }

    private sealed class DisposableProbe(bool throwOnDispose = false) : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return throwOnDispose
                ? ValueTask.FromException(new IOException("Simulated disposal failure."))
                : ValueTask.CompletedTask;
        }
    }

    private sealed class FailingBootstrapProcessingServer(DisposableProbe probe) : IProcessingServer
    {
        public ValueTask StartAsync(CancellationToken stoppingToken)
        {
            _ = probe;
            return ValueTask.FromException(new InvalidOperationException("Simulated bootstrap failure."));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal sealed record InternalOrderEvent(string OrderId)
    {
        public static readonly SignalTopic<InternalOrderEvent> Topic = new("internal-order-created");
    }

    internal sealed class InternalOrderConsumer : IConsume<InternalOrderEvent>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<InternalOrderEvent> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    internal sealed class InternalOrderModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(InternalOrderEvent.Topic);

            catalog.AddBusConsumer<InternalOrderConsumer, InternalOrderEvent>(
                "tests.messaging-testing.internal-order",
                everyInstance: false,
                TestDispatch.FromServices<InternalOrderConsumer, InternalOrderEvent>()
            );
        }
    }
}
