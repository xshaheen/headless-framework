---
domain: Messaging
packages:
---

# Messaging consumers

> Part of [Messaging](../messaging.md). Declare consumers and message contracts, register modules, tune consumers per host, consume in batches, and choose competing, every-instance, or runtime delivery.

## Consumer identity and lanes

A consumer is a class that implements `IConsume<T>` for each message it handles, or `IConsumeBatch<T>` to receive the messages in batches (see [Batch consumers](#batch-consumers)), and carries exactly one lane attribute: `[BusConsumer(identity)]` or `[QueueConsumer(identity)]`. One class may handle several messages. No fluent call declares a consumer, and nothing scans assemblies at runtime.

- **Lanes.** Bus is broadcast. Every consumer identity gets one copy, shared by the processes that register it. Queue is point-to-point. A message has at most one Queue consumer and one destination keyed by the message name. The publisher verb selects the lane (`IBus.PublishAsync` or `IQueue.EnqueueAsync`), and the attribute selects the consumer's lane. For fan-out, use `[BusConsumer]`.
- **Identity.** The identity is the consumer's durable name, in `owner.name` form, at most 200 characters (`ConsumerMetadata.ConsumerIdentityMaxLength`), with the first segment naming the owning module. The build checks it ([HM001](../diagnostics.md#hm001)).
- **What the identity keys.** On the Bus lane it is the broker subscription name (see [Bus subscription names](transports.md#bus-subscription-names)), so processes that register one identity compete for each message wherever the module runs. It also keys the consumer's inbox rows, circuit breaker, metrics, `Tune`, configuration, and `ConsumeOnly`. A consumer is keyed by lane, identity, message name, and contract version, so one identity covers every message its class handles.
- **The work.** Write it in the consumer. Send a mediator request instead only when [other code sends it too, or it needs its validator or a behavior](../mediator.md#send-outside-http).
- **Renaming.** The identity is independent of the CLR type name, so you can rename or move the class freely. Renaming the identity starts a new consumer with empty inbox history. Changing a contract version is not a way to reset deduplication.
- **Both lanes for one message.** A Bus consumer and a Queue consumer of the same message have independent subscriptions, inbox rows, middleware, circuits, and retry state. Every built-in dual-lane transport keeps the two lanes' topology apart. Kafka is Queue-only: a Bus consumer on Kafka fails startup, and a Bus publish fails when attempted.
- **Second Queue consumer.** A second Queue consumer for one message fails the build ([HM004](../diagnostics.md#hm004)) within an assembly, and is a warning in the build of the host ([HA020](../diagnostics.md#ha020)) across assemblies. A batch consumer counts as the message's Queue consumer.

```csharp
using Headless.Hosting;

[BusConsumer("orders.projection")]
public sealed class OrderPlacedConsumer : IConsume<OrderPlaced>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

[QueueConsumer("orders.fulfil-order")]
public sealed class FulfilOrder : IConsume<FulfilOrderCommand>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<FulfilOrderCommand> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
    public static readonly CommittedTopic<FulfilOrderCommand> Fulfil = new("orders.fulfil");
}

services.AddModule<Orders.OrdersModule>();
services.AddHeadlessMessaging(setup =>
{
    setup.UseInMemory();
    setup.UseInMemoryStorage();
    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
});

services.ConfigureMessaging(messaging =>
{
    messaging.Message(OrderTopics.Placed, MessageLanes.Bus).CorrelateBy(order => order.OrderId.ToString());
    messaging.Message(OrderTopics.Fulfil, MessageLanes.Queue);
});
```

Inside a unit of work, `unit.Outbox.PublishAsync(OrderTopics.Placed, ...)` reaches `OrderPlacedConsumer`, and `unit.Outbox.EnqueueAsync(OrderTopics.Fulfil, ...)` reaches `FulfilOrder`. A consumer receives a committed topic and a signal the same way.

### The topic of a consumed message

A consumer class names only its message type. The host finds the type's [topic](publishing.md#topics) and subscribes under its name.

- **The project that owns the message declares the topic.** That project's module registers it. Add both modules on the host: the one of the project that declares the topic and the one of the consumer.
- **For another service's message,** declare the type and a topic with that service's name in your own project. Copy the name exactly, because nothing else connects the two services:

```csharp
// Published by the payments service under this name.
public sealed record PaymentCaptured(Guid PaymentId);

public static class PaymentsServiceTopics
{
    public static readonly CommittedTopic<PaymentCaptured> Captured = new("payments.captured");
}
```

- **Either kind works for a message you only consume.** `CommittedTopic<T>` and `SignalTopic<T>` differ in how the message is sent.
- **The build of the host warns about a consumer without a topic** ([HA035](../diagnostics.md#ha035)). The warning names the consumer and the message type, and prints the line to add. What the build cannot see fails the start with the same line, or with the module to add when the message's project has one.

**Verify:** `describe` prints the message name beside each consumer. Compare it with the name the publisher's `describe` prints.

### Relay a message to a job

- **Jobs** keeps one store. To schedule a job or deliver a workflow signal atomically with a consumer's business writes, call `unit.Jobs.EnqueueAsync(...)` or `unit.Jobs.SignalAsync(...)` inside the consumer's `IUnitOfWork` (see [Jobs external waits and signals](../jobs/scheduling.md#external-waits-and-signals)).

```csharp
using Headless.Jobs;
using Headless.Messaging;
using Headless.Primitives;
using Headless.Reliability;

public sealed record PaymentSettledEvent(string OperationId, string ProviderRef, decimal Amount);
public sealed record PaymentSignalPayload(string ProviderRef, decimal Amount);
public sealed class SignalConflictException(string message) : Exception(message);

public sealed class SignalRelayFailurePolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) =>
        policy
            .Immediate(retries: 1)
            .Delayed(retries: 5, initialDelay: TimeSpan.FromSeconds(30), maxDelay: TimeSpan.FromMinutes(15))
            .FailOn<SignalConflictException>();
}

public static class PaymentWorkflowSignals
{
    public static readonly JobSignalKey<PaymentSignalPayload> Settled = new("payments.settled", "v1");
}

[BusConsumer("orders.relay-payment-signal", FailurePolicy = typeof(SignalRelayFailurePolicy))]
public sealed class PaymentSettledRelayConsumer(IJobScheduler jobs) : IConsume<PaymentSettledEvent>
{
    public async ValueTask<Result> ConsumeAsync(ConsumeContext<PaymentSettledEvent> context, CancellationToken ct)
    {
        var payload = new PaymentSignalPayload(context.Message.ProviderRef, context.Message.Amount);
        var outcome = await jobs.SignalAsync(
            PaymentWorkflowSignals.Settled,
            context.Message.OperationId,
            payload,
            ct
        );

        // Delivered, Stored, AlreadyDelivered, and Closed are safe to acknowledge;
        // Conflict is permanent (different payload or version for the same occurrence) and fails immediately.
        if (outcome == JobSignalOutcome.Conflict)
        {
            throw new SignalConflictException(
                $"Conflicting payment signal for operation '{context.Message.OperationId}'."
            );
        }

        return Result.Success;
    }
}
```

**Verify:** run the host's `describe` verb. Its `messaging` section lists one consumer entry per identity and lane, with `runState: runs-here` (see [Host manifest](operations.md#host-manifest)).

## Message contracts

The [topic](publishing.md#topics) states the name. `m.Message(topic, lanes, version = "1")` adds what a topic does not: the allowed `MessageLanes` (`Bus`, `Queue`, or `Both`), the schema version, and settings such as a correlation key. A topic without a contract travels on both lanes at version `"1"`. Declare a contract to set any of these, and on a host that publishes a message it does not consume, so `resources provision` creates the destination. The `lanes` argument is required. `default(MessageLanes)` (`0`) and undefined values throw `InvalidEnumArgumentException`.

```csharp
services.ConfigureMessaging(messaging =>
    messaging.Message(OrderTopics.Placed, MessageLanes.Bus, "2").CorrelateBy(order => order.OrderId.ToString())
);
```

- Chain `.CorrelateBy(selector)` for the root correlation id, `.RouteBy(selector)` to derive `Headers.RoutingAffinityKey` from the outgoing payload on every active lane whenever the publish call does not pass an explicit `RoutingAffinityKey` (returning `null` or whitespace omits the header), `.DeliverWithin(period)` for a default delivery deadline a publish without its own `DeliverWithin` uses ([Delivery deadline](publishing.md#delivery-deadline-deliverwithin)), and `.OnBus(b => ...)` and `.OnQueue(q => ...)` for lane settings: `RequireRoutingAffinity()`, `WithDeliveryMode(mode)`, `RawPayload()`, and provider message hatches. See [Delivery Modes](publishing.md#delivery-modes), [Routing affinity](transports.md#routing-affinity), and [Foreign producers](foreign-producers.md#foreign-producers-and-raw-payloads).
- The name and version are stamped on every outgoing envelope and checked before durable dispatch. Consumers check the version header before deserialization and expose it as `ConsumeContext.ContractVersion`. A missing header reads as `"1"`, except on a `RawPayload()` lane, which fills in the contract's own version.
- Identical declarations from several modules merge. A different topic, allowed `MessageLanes`, version, correlation selector, routing affinity selector, `DeliverWithin`, or lane setting fails startup and names both sources. Selectors compare by delegate, so share one declaration method instead of writing the same lambda twice.
- Declaring a single lane inline (`MessageLanes.Queue` or `MessageLanes.Bus`) enforces the same startup, transport-capability, topology, manifest, excluded-name, and runtime guards described below without a separate `RestrictTo<T>` call. Declare `MessageLanes.Both` when a contract intentionally travels on both lanes (a `MessageLanes.Both` contract without a host restriction stays accepted on Queue-only transports such as Kafka, which skip the unsupported Bus lane).
- Pass the message's actual lane: `MessageLanes.Bus` for broadcast events, `MessageLanes.Queue` for commands, work items, and request/reply, or `MessageLanes.Both` for a message that travels on both.
- The contract callback runs once, synchronously. A contract builder used after the callback returns throws.
- `MessagingOptions.MessageNamePrefix` prefixes every message name, joined with a dot: `"prod"` turns `orders.placed` into `prod.orders.placed`. The prefix follows the same [name rules](publishing.md#topic-rules), so `"prod."` fails startup. The 200 characters include the prefix. Consumer identities are never prefixed.

### Restricting a contract to one lane

For a single-lane contract, declare `MessageLanes.Queue` or `MessageLanes.Bus` directly in `Message(topic, lanes, version)`. When a shared module declares a contract with `MessageLanes.Both`, a host can call `m.RestrictTo<T>(MessageLane.Queue)` or `m.RestrictTo<T>(MessageLane.Bus)` to narrow that contract to one lane locally without repeating its schema. `RestrictTo<T>` can run in any `ConfigureMessaging(...)` contribution, before or after `Message(...)`.

```csharp
// Shared module declares the contract once for every host.
services.ConfigureMessaging(m =>
    m.Message(OrderTopics.Placed, MessageLanes.Both)
        .OnBus(bus => bus.WithDeliveryMode(DeliveryMode.Durable))
);

// A Queue-only host narrows the shared contract to Queue without repeating its schema.
services.ConfigureMessaging(m => m.RestrictTo<OrderPlaced>(MessageLane.Queue));
```

- **Narrowing and inactive lane settings.** `RestrictTo<T>` narrows a `MessageLanes.Both` contract or repeats an identical single lane (`MessageLanes.Queue` with `MessageLane.Queue`, or `MessageLanes.Bus` with `MessageLane.Bus`). It can never widen a single-lane contract or switch it to the opposite lane. Identical restrictions from several contributions merge. Conflicting restrictions fail startup. Both `OnBus(...)` and `OnQueue(...)` settings remain on the contract for cross-module schema equality checks, while settings on an excluded lane stay inert for provider validation, claim check, and topology planning.
- **Startup checks.** `RestrictTo<T>` requires a `Message(...)` contract for the type. A topic alone fails startup. For any single-lane contract (declared inline or narrowed by `RestrictTo<T>`), startup rejects any consumer or explicitly lane-targeted middleware (`AddPublishMiddlewareFor`, `AddConsumeMiddlewareFor`, `AddConsumeBatchMiddlewareFor`, `AddReceiveMiddlewareFor`) on the excluded lane, even when `ConsumeOnly` excludes the consumer. Host-wide and lane-wide middleware stay valid. Another type declaring or consuming the contract's prefixed name on the excluded lane fails startup naming both types.
- **Transport capabilities.** Startup fails if the default transport does not support a contract's single active lane, even with zero consumers and even when a dual-lane named transport is registered (for example, `MessageLanes.Bus` or `RestrictTo<T>(MessageLane.Bus)` on Kafka). An unrestricted `MessageLanes.Both` contract remains allowed on Queue-only Kafka. Named transports are checked only for bound consumers and actual keyed sends.
- **Runtime enforcement.** An excluded type or destination name causes an `InvalidOperationException` before publish middleware, batch flush, or a request's reply-listener wait. This covers sends, outbox writes, and callback publishes. Runtime Bus subscriptions check the type and resolved name before changing the registry or broker. Replies use the declared schema independently of lanes, so `IRequestClient` can receive a Bus-only response contract.
- **Rollout and drain precondition.** Before removing a lane that previously carried traffic (whether by changing `MessageLanes.Both` to a single lane or adding `RestrictTo<T>`), stop new sends on that lane and drain scheduled, retry, and outbox rows that rely on its provider bindings or affinity settings. Historical outbox relays and retries bypass new-send checks and keep their persisted lane, logical name, transport, and wire identity while the original broker resources remain available, but excluding a lane does not preserve removed provider bindings (for example, a NATS `ExternalSubject` binding resolves from current route metadata). To re-enable a lane, restore the prior bindings and provision topology before re-enabling sends.

**Verify:** run `describe`. The `messaging.messages` section lists only the active lane for each single-lane or host-restricted contract, and calling `NatsSubjectResolver.Subject<T>(excludedLane)` throws `InvalidOperationException`.

## Modules and registration

The build registers a project's topics and consumers in the module the project declares, such as `public sealed partial class OrdersModule : IModule;` (see [Generated registration](../messaging.md#generated-registration)). Nothing registers until `services.AddModule<Orders.OrdersModule>()` adds it. That one call covers everything the project declares, so a new consumer class needs no other line.

- The host calls `AddHeadlessMessaging(...)` exactly once, for transport, storage, and options.
- A module adds its consumers and contracts from its own `Add{Module}` entry point with `services.AddModule<...>()` and `services.ConfigureMessaging(m => m.Message(topic, ...))`, before or after the host's call. Never call `AddHeadlessMessaging` a second time from a module.
- Adding a module twice registers it once. A framework package registers its own consumers in its setup method, so an application adds nothing for them.
- Every contribution is folded once per service provider, when messaging first builds its consumer registry: at startup, or at an earlier publish. Identical contributions merge there. One identity on two consumer classes in the same lane, a conflicting contract, two topics for one message type, or a consumer without a topic fails at that point and names both sources.
- A host that adds a module with consumers and never calls `AddHeadlessMessaging` fails to start, and so do its `check` and `deploy` commands. The error names the module and the missing call. `ConfigureMessaging` alone stays inert in such a host.
- A library that declares consumers references `Headless.Messaging.Abstractions`, declares its module `internal` so an application [cannot bind to it by mistake](../core.md#generated-module), and exposes an `Add{Module}` entry point. A library never calls `AddHeadlessMessaging`. `Tune` needs `Headless.Messaging`.

**Verify:** a conflicting contribution throws at startup naming both sources. A missing `AddModule` call shows as an absent consumer in the `describe` output.

### Optional consumers

A library that also works in a host without messaging, such as one that refreshes a cache sooner when a message arrives, adds its consumers through `ConfigureMessaging` instead. So does a library where the host chooses which features run, for the consumers of a feature the host chose:

```csharp
services.ConfigureMessaging(messaging => messaging.AddModule<Orders.OrdersModule>());
```

This registers the module's consumers and nothing else the project declares. In a host without `AddHeadlessMessaging` it does nothing, so document what the library does there. An application calls `services.AddModule` instead, which reports the missing setup.

**Verify:** the library's tests start a host without `AddHeadlessMessaging`, and one with it where `describe` lists the consumer.

## Host controls

Deployment settings are keyed by consumer identity. An identity that no registered consumer declares fails startup. Tuning cannot declare a consumer or change its identity, lane, or messages.

### Tune

`Tune(identity, c => ...)` on the `AddHeadlessMessaging` setup or on `services.ConfigureMessaging(...)` changes one consumer on this host:

| Call | Effect |
| --- | --- |
| `Concurrency(byte n)` | Handlers running at once for the identity. On a batch consumer it counts batches, not messages. `0` is rejected |
| `Sequential(bool enabled = true, KeyFailure? onTerminalFailure = null)` | One message per routing affinity key at a time; see [Sequential consumers](ordering.md#sequential-consumers). `KeyFailure.Park` holds a key after one of its messages fails for good; see [Park a key after a failure](ordering.md#park-a-key-after-a-failure). Omitted, it keeps what an earlier `Tune` set, `Release` by default |
| `RateLimit(ConsumerRateLimit)` | Throttles handler starts; see [Consumer Rate Limit](ordering.md#consumer-rate-limit) |
| `InboxRetention(TimeSpan)` | Terminal inbox generations kept this long, positive whole seconds. Default 30 days |
| `CircuitBreaker(Action<ConsumerCircuitBreakerOptions>)` | See [Circuit Breaker](retries.md#circuit-breaker) |
| `FailurePolicy<TPolicy>()`, `FailurePolicy(p => ...)` | Replaces the declared policy; see [Consumer failure policy](retries.md#consumer-failure-policy) |
| `Batch(int maxSize, TimeSpan maxWait)` | Batch limits of a batch consumer; see [Batch limits](#batch-limits) |
| `Intake(byte maxMessages)` | Messages a batch consumer takes from the transport at once. Default: its `Concurrency`. Above 1, a batch can hold messages out of arrival order; see [Concurrency and intake](#concurrency-and-intake). `0` is rejected |
| `UseMiddleware<TMiddleware>()` | Consume middleware for this consumer only; see [Middleware](middleware.md#middleware). Refused on a batch consumer |
| `UseBatchMiddleware<TMiddleware>()` | Batch middleware for this batch consumer only; see [Batch middleware](middleware.md#batch-middleware) |
| `UseKafka(...)`, `UseNats(...)`, `UseRabbitMq(...)` | Provider consumer hatches. AWS and Azure Service Bus have none |
| `Rehearse(bool enabled)` | `false` runs the consumer once per attempt in `Development` and `Test`. No effect elsewhere; see [Rehearsal of a consumer](storage.md#rehearsal-of-a-consumer) |
| `Transport(string name)` | Subscribes on a [named transport](transports.md#named-transports) instead of the default; `Transport("default")` binds it back |

Several `Tune` calls for one identity apply in registration order: a later value wins, and middleware accumulates. A later `Tune` with the same provider config type replaces the earlier one. A consumer that handles several messages takes the settings for each of them. `InboxRetention`, `CircuitBreaker`, `FailurePolicy`, `Sequential`, or `Rehearse` on an every-instance consumer fails startup. `Batch`, `Intake`, or `UseBatchMiddleware` on a consumer that does not implement `IConsumeBatch<T>` fails startup.

Inbox retention bounds duplicate suppression. While a message's inbox row is retained, a redelivery of it is suppressed. Once that row expires or an operator purges it, the same message ID is admitted again as a new message and runs the handler again. An unreadable inbox envelope recovered after a crash is recorded as a terminal failure, retained from the database clock for the row's retention, and its redeliveries are suppressed until it expires.

### Configuration

`Headless:Messaging:Consumers:{identity}` binds after every `Tune` call and after the host default fills in:

- `Concurrency` (1 to 255).
- `InboxRetention`, a `TimeSpan` such as `30.00:00:00`.
- `CircuitBreaker:Enabled`, `CircuitBreaker:FailureThreshold`, `CircuitBreaker:OpenDuration`.
- `FailurePolicy:ImmediateRetries`, `FailurePolicy:DelayedRetries`, `FailurePolicy:DelayedInitialDelay`, `FailurePolicy:DelayedMaxDelay`.
- `RateLimit`, holding exactly one of `FixedWindow:PermitLimit` with `FixedWindow:Window`, or `TokenBucket:TokenLimit`, `TokenBucket:TokensPerPeriod`, and `TokenBucket:ReplenishmentPeriod`.
- `Sequential`, `true` or `false`.
- `KeyFailure`, `Release` or `Park`. `Park` needs a sequential consumer.
- `Rehearse`, `true` or `false`.
- `Batch:MaxSize` (1 to 1000), `Batch:MaxWait`, a positive `TimeSpan` such as `00:00:01`, and `Batch:Intake` (1 to 255). Set any of them alone, and the others keep their `Tune` value or default. Only a batch consumer accepts them.
- `Transport`, the name of a [named transport](transports.md#named-transports).

The transient-exception predicate and fail rules are code-only. An unknown identity, an unknown setting, an empty or scalar `CircuitBreaker`, `FailurePolicy`, `RateLimit`, or `Batch` section, an invalid value, or a retention, circuit breaker, failure policy, or `Rehearse` on an every-instance consumer fails startup.

```json
{
  "Headless": {
    "Messaging": {
      "Consumers": {
        "orders.projection": {
          "Concurrency": 8,
          "InboxRetention": "14.00:00:00",
          "CircuitBreaker": { "FailureThreshold": 3, "OpenDuration": "00:01:00" },
          "FailurePolicy": { "DelayedRetries": 8, "DelayedMaxDelay": "00:30:00" },
          "RateLimit": { "FixedWindow": { "PermitLimit": 100, "Window": "00:00:01" } }
        }
      }
    }
  }
}
```

### ConsumeOnly

Hosts that share modules but split consumption add the same modules to each host and filter with `ConsumeOnly`:

```csharp
services.AddHeadlessMessaging(setup =>
{
    // ... transport + storage ...
    setup.ConsumeOnly("orders.projection"); // every-instance consumers still run
});
```

- An entry is an exact identity or an `owner.*` pattern that matches the first identity segment, such as `ConsumeOnly("orders.*", "billing.invoice-projection")`.
- Consumers outside the filter stay registered, so the host still publishes their messages. Another host consumes them.
- The filter also scopes this host's received-retry and orphan pickup. The host never leases a row of an identity outside the filter, so it never marks another host's healthy row as an orphan or fails its retry for want of a subscriber. The one exception is a runtime subscription's message that [waited past its limit](operations.md#messages-waiting-for-a-runtime-subscription), which any host ends. A host without the filter picks up inbox rows of every identity.
- Every-instance consumers and runtime subscriptions are never filtered. Pickup includes every competing runtime subscription attached to the host.
- An entry that matches no registered consumer, or only every-instance consumers, fails startup.

**Verify:** the `describe` output shows the tuned values (`concurrency`, `sequential`, `rateLimit`, `circuitBreaker`, `failurePolicy`, `batch`) and, under `ConsumeOnly`, `consumeOnly: listed` or `not-listed` per competing consumer. See [Host manifest](operations.md#host-manifest).

### Read effective settings in code

When a startup check or a test needs a consumer's resolved settings, read them from `IConsumerRegistry`, not by parsing the `describe` JSON. Each `ConsumerMetadata` entry carries the values after `Tune`, configuration, and the host default resolve:

- `Sequential` is `true` when `Tune` or `Sequential` configuration made the consumer handle one message per routing affinity key at a time.
- `KeyFailure` is `Park` when a message that fails for good holds its key, else `Release`.
- `FailurePolicy` is the resolved `FailurePolicyDefinition`: the `Tune` policy, else the declared one, else the host default, with `FailurePolicy:*` configuration applied over it. It is `null` for an every-instance consumer, which never retries.
- `Concurrency`, `InboxRetention`, `EveryInstance`, `Rehearse`, and `TransportName` carry their resolved values too.

The registry is read-only, and every value is immutable. Read it after the host is built; the entries do not change at run time.

```csharp
var registry = provider.GetRequiredService<IConsumerRegistry>();

foreach (var consumer in registry.GetAll())
{
    if (consumer.FailurePolicy is { TotalAttempts: > 10 })
    {
        throw new InvalidOperationException($"{consumer.ConsumerIdentity} retries more than 10 times.");
    }

    if (consumer.MessageName == "orders.order-placed" && !consumer.Sequential)
    {
        throw new InvalidOperationException($"{consumer.ConsumerIdentity} must handle orders sequentially.");
    }
}
```

**Verify:** in a test, build the host's service provider and assert `Sequential` and `FailurePolicy` on the entry whose `ConsumerIdentity` you tuned.

## Batch consumers

A batch consumer implements `IConsumeBatch<T>` instead of `IConsume<T>`. The host gathers admitted messages into batches and calls the handler once per batch, so a projection, a bulk insert, or a bulk API call writes once instead of once per message. It works on every transport and every storage. Choose it for high-volume messages whose handling costs one round trip each. Keep `IConsume<T>` for work that must run one message at a time.

### Write a batch consumer

1. Implement `IConsumeBatch<T>` on a class with one lane attribute. One class can implement several `IConsumeBatch<T>`, but never `IConsume<T>` or `IRespond<TRequest, TResponse>` beside them ([HM015](../diagnostics.md#hm015)).
2. Read each message from `context.Messages`. Write everything once, after the loop.
3. Call `context.Fail(message, error)` for a message that must not commit with the rest. Write nothing for that message, because the batch commits every write the handler made.
4. Tune the limits by identity on the host.

```csharp
using Headless.Hosting;

public sealed record StockChanged(string Sku, int Quantity);

public sealed class StockLevel
{
    public required string Sku { get; init; }

    public int Quantity { get; set; }
}

[QueueConsumer(Identity)]
public sealed class StockLevelProjection(AppDbContext db) : IConsumeBatch<StockChanged>
{
    public const string Identity = "inventory.stock-levels";

    public async ValueTask<Result> ConsumeAsync(ConsumeBatchContext<StockChanged> context, CancellationToken cancellationToken)
    {
        foreach (var message in context.Messages)
        {
            if (message.Message.Quantity < 0)
            {
                // Only this message fails, and it ends at once; the others commit with the batch.
                context.Fail(message, Error.Conflict("stock_negative", "The stock cannot be negative."));
                continue;
            }

            db.Add(new StockLevel { Sku = message.Message.Sku, Quantity = message.Message.Quantity });
        }

        // One save for the whole batch. On an EF Core storage over AppDbContext it commits with every message's inbox row.
        await db.SaveChangesAsync(cancellationToken);

        return Result.Success;
    }
}

builder.Services.AddModule<Inventory.InventoryModule>();
builder.Services.AddHeadlessMessaging(setup =>
{
    // ... transport + storage ...
    setup.Tune(StockLevelProjection.Identity, consumer => consumer
        .Batch(maxSize: 500, maxWait: TimeSpan.FromSeconds(1))
        .Concurrency(2));
});
```

**Verify:** the `describe` output lists `inventory.stock-levels` with `batch: { maxSize: 500, maxWaitSeconds: 1, intake: 2 }` and `concurrency: 2` (see [Host manifest](operations.md#host-manifest)). In a test, publish a few messages, call `MessagingTestHarness.FlushBatchesAsync()`, and assert each message with `WaitForConsumedAsync<StockChanged>`; see [Test batch consumers](test-harness.md#test-batch-consumers).

### Batch limits

`Tune(identity, c => c.Batch(maxSize, maxWait))` or the `Batch:MaxSize` and `Batch:MaxWait` [configuration keys](#configuration) set the limits:

| Limit | Default | Range |
| --- | --- | --- |
| `maxSize` | 100 (`ConsumerTuningBuilder.DefaultBatchMaxSize`) | 1 to 1000 (`ConsumerTuningBuilder.MaxBatchSize`). `Batch(...)` throws `ArgumentOutOfRangeException` outside it |
| `maxWait` | 1 second | Positive, and shorter than `RetryPolicy.InitialDispatchGrace` (default 30 seconds) |

`maxSize` counts messages. A batch has no byte-size limit, so size `maxSize` for the largest payloads your handler and its database accept in one call.

### How a batch forms

- **Grouping.** A batch holds messages of one consumer identity, one message type, and one tenant. Messages with no tenant form batches of their own. A class that implements `IConsumeBatch<A>` and `IConsumeBatch<B>` gets separate batches of `A` and `B`. Batches are not split by culture; each member `ConsumeContext` exposes `Culture` and `UICulture` so the handler can wrap per-item work with `CultureHelper.Use(...)` when needed.
- **Closing.** A batch closes and goes to the handler at the first of these:
  - it holds `maxSize` messages;
  - `maxWait` has passed since its first message arrived. The wait is a maximum age, not a quiet period: later messages never extend it;
  - the consumer's buffer is full and no batch has reached `maxSize`, so the oldest open batch closes at once;
  - the host stops, which closes every open batch at once.
- **Half-open probe.** While the consumer's [circuit](retries.md#circuit-breaker) is half-open, the message that carries the probe skips the wait and runs alone.
- **Order.** Messages in a batch keep the order they were taken in. With an [intake](#concurrency-and-intake) of 1 that is their arrival order. Above 1, the host takes in several messages side by side, so do not rely on the order inside a batch: compare a version or timestamp from the message instead. Closed batches take a free slot oldest first, by the arrival of their first message, so a busy tenant cannot starve a quiet one.
- **Never empty.** A message whose body does not deserialize ends alone with `PermanentFailure`, and a message past its delivery deadline ends alone with `DeliveryDeadlineExpired`. Neither fails the batch, so `context.Messages` can hold fewer messages than the batch closed with. A batch with no message left is not run.
- **Retries run alone.** A message that comes back from a delayed retry runs as a batch of one. It never joins another batch, so a failure is judged on that message alone.
- **Messages that never ran batch again.** Retry pickup takes a message the handler never ran, such as one left in a host's buffer by a shutdown or a crash, and adds it to a batch on the host that picked it up. If that consumer's buffer is full, the message runs as a batch of one instead. A message that already ran, or whose attempt a store fault handed back, still runs alone.

### Concurrency and intake

- **`Concurrency(n)` counts batches.** At most `n` batches run at once on each host, so up to `n × maxSize` messages are in flight. The dashboard and the host manifest show the same count.
- **The buffer holds at most `maxSize × n` messages** across all of the consumer's open batches. A delivery waits only while every slot is busy and closed batches fill the buffer. On Kafka that wait holds the poll loop.
- **`Intake(k)` counts messages.** The host takes up to `k` messages from the transport at once and admits them to the inbox before it buffers them. `k` is `n` until you set `Intake` or `Batch:Intake`, and it can be lower or higher than `n`.
- **Messages that arrive together share one inbox write.** A message that finds no write running is stored at once, so an idle consumer waits for nothing. Messages that arrive during a write are stored together by the next one, up to 255 messages or 4 MiB of content. Each message is acknowledged only after the write that stores it commits, and a duplicate inside the group is acknowledged without a second row. A batch fills at up to `k` messages for each inbox write.
- **Raise `Intake` first when batches close by `time`** with fewer than `maxSize` messages, before you raise `maxWait` or `Concurrency`. Start near `maxSize`, up to 255. The cost is arrival order inside a batch and more unacknowledged messages on each host: `k` for each of its `ConsumerThreadCount` clients, plus what the transport fetches ahead. RabbitMQ [prefetches](rabbitmq.md#configuration) `4 × k` for each client by default.
- **One bad message does not hold its group back.** When the store refuses a group for a reason that is not an outage, the host logs EventId 4170 (`InboxGroupAdmissionSplit`) and stores each message on its own, so only the message at fault goes back to the broker. In an outage the whole group goes back and counts as one failure; see [Before the inbox admits a delivery](retries.md#before-the-inbox-admits-a-delivery).
- **Buffered messages are stored.** A buffered message is acknowledged and its inbox row is written. The host keeps the row out of retry pickup while it waits in the buffer. After a crash, retry pickup takes it after `RetryPolicy.InitialDispatchGrace` and batches it again. That is why `maxWait` must stay shorter than the grace.
- **Shutdown.** The host runs the closed batches until `ShutdownTimeout`. Messages that have not started by then go back to retry pickup, due at once, and any host's retry pickup batches them again.
- **Open circuit.** A batch that closes while the circuit is open does not run. Its messages wait until the open period ends.
- **Rate limit.** A [rate-limited](ordering.md#consumer-rate-limit) batch consumer takes one permit per message before the batch runs.
- `EnableSubscriberParallelExecute` does not apply to a batch consumer.

### The batch context

`ConsumeBatchContext<T>` carries one batch:

| Member | Meaning |
| --- | --- |
| `Messages` | One `ConsumeContext<T>` per message, with its `Message`, `MessageId`, `CorrelationId`, `Headers`, and the rest of the single-message context |
| `TenantId` | The tenant every message of the batch carries, or `null` |
| `UnitOfWork`, `GetRequiredUnitOfWork()` | The unit the batch's inbox transaction enlisted, under the `Transactional` inbox guarantee. `UnitOfWork` is `null` under a weaker guarantee, and `GetRequiredUnitOfWork()` throws `InvalidOperationException` |
| `Fail(message, error)`, `Fail(message, exception)` | Fails one message of the batch, with an error or with an exception you caught. See [Batch consumer failures](retries.md#batch-consumer-failures) |

- **Outcomes.** A handler that returns `Result.Success` commits every message it did not fail, with its own writes and its `unit.Outbox` publishes. It commits them even when it failed every message. A handler that returns an error or throws commits nothing, and the whole batch retries.
- **`Fail` rules.** Pass a context from `context.Messages`. `Fail` throws `ArgumentException` for a context from another batch, and `InvalidOperationException` for a message failed twice or for a call after the handler returned. It is safe to call from parallel work inside the handler.
- **One transaction per batch.** Under the `Transactional` guarantee, the inbox outcome of every message, the handler's writes, and its outbox publishes commit together. If another host takes any message of the batch before the commit, the whole batch rolls back and runs again later.
- **Weaker guarantees.** Below `Transactional`, the handler runs outside any transaction. The completed messages and the failed messages are written in two separate store calls.
- **Scope and lifecycle.** Each attempt builds the consumer in a fresh DI scope, as a single-message attempt does. `IConsumerLifecycle` runs once around each batch call.
- **Tenant.** With tenant propagation on, the batch middleware and the handler run inside the batch's tenant scope, so `ICurrentTenant.Id` equals `context.TenantId`.

### Correlation from a batch

No consume context is ambient while a batch runs, because no single message caused the batch. A publish from the handler therefore inherits no correlation or causation from any member. It takes the contract's `CorrelateBy(...)` selector when one is declared, and otherwise starts a new correlation. To keep a follow-up message in one member's chain, copy that member's ids onto the publish options:

```csharp
[QueueConsumer("orders.invoice-batch")]
public sealed class InvoiceBatch : IConsumeBatch<OrderPlaced>
{
    public async ValueTask<Result> ConsumeAsync(ConsumeBatchContext<OrderPlaced> context, CancellationToken cancellationToken)
    {
        var unit = context.GetRequiredUnitOfWork();

        foreach (var member in context.Messages)
        {
            await unit.Outbox.PublishAsync(
                OrderTopics.Changed,
                new OrderChanged(member.Message.OrderId),
                new OutboxOptions { CorrelationId = member.CorrelationId, CausationId = member.MessageId },
                cancellationToken
            );
        }

        return Result.Success;
    }
}
```

Use `PublishOptions.CorrelationId` and `PublishOptions.CausationId` the same way for an `IBus` publish. Tracing keeps the link to every member: the batch span links each member's trace ([Batch spans](observability.md#batch-spans)).

### Startup refusals

Startup collects every refusal and throws one `InvalidOperationException` that starts with `Messaging tuning is invalid:`, with one line per violation:

| Refused | The line says |
| --- | --- |
| `maxWait` not shorter than `RetryPolicy.InitialDispatchGrace` | `Batch consumer '{identity}' waits up to {maxWait} for a batch, which is not shorter than RetryPolicy.InitialDispatchGrace` |
| A batch consumer tuned `Sequential()` | `Batch consumer '{identity}' is also sequential` |
| An every-instance batch consumer | `Batch consumer '{identity}' is an every-instance consumer` |
| A batch consumer and a responder on one identity | `Consumer '{identity}' handles messages in batches and also responds to requests` |
| One identity with both `IConsume<T>` and `IConsumeBatch<T>` classes, such as from two modules | `Consumer '{identity}' implements both IConsume<TMessage> and IConsumeBatch<TMessage>` |
| A resolved failure policy with no delayed retries | `Batch consumer '{identity}' runs under a failure policy with no delayed retries` |
| `Tune(...).UseMiddleware<T>()` on a batch consumer | `Batch consumer '{identity}' is tuned with consume middleware` |
| `AddConsumeMiddlewareFor<TMiddleware, T>(lane)` where every consumer of `T` on that lane batches | `Consume middleware {type} is registered for {message type} on lane {lane}, where every consumer of that message handles it in batches` |
| `Batch(...)`, `Intake(...)`, `UseBatchMiddleware<T>()`, or `Batch:*` configuration on a consumer that does not implement `IConsumeBatch<T>` | `... gives consumer '{identity}' batch settings, but it handles one message at a time` |
| `Batch:MaxSize` outside 1 to 1000, a `Batch:MaxWait` that is not a positive duration, a `Batch:Intake` outside 1 to 255, or another key under `Batch` | `Configuration '{path}' must be ...` or `... is not a batch setting` |

Within one class, the build already fails for `IConsume<T>` or `IRespond<TRequest, TResponse>` beside `IConsumeBatch<T>` ([HM015](../diagnostics.md#hm015)).

### What cannot batch

- **Runtime subscriptions.** `IRuntimeSubscriber` attaches a per-message delegate only.
- **Every-instance consumers, responders, and sequential consumers.** Startup refuses each, as listed above.
- **Per-message consume middleware.** It never runs around a batch. Use [batch middleware](middleware.md#batch-middleware) instead.

## Every-instance Bus delivery

A competing Bus subscription gives one copy per consumer identity, shared by every process that registers it. A consumer that holds per-process state, such as an in-memory cache or a lock waiter, needs every process to receive every message. Declare it every-instance:

```csharp
[BusConsumer("pricing.price-cache", EveryInstance = true)]
public sealed class PriceCache(IPriceCacheStore store) : IConsume<PriceChanged>, IOnSubscriptionEstablished
{
    public async ValueTask<Result> ConsumeAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken)
    {
        await store.EvictAsync(context.Message.Sku, cancellationToken);

        return Result.Success;
    }

    // Messages published while this process was not subscribed never arrive, so drop what may be stale.
    public ValueTask OnSubscriptionEstablishedAsync(SubscriptionEstablishedContext context, CancellationToken cancellationToken) =>
        context.IsReconnect ? store.ClearAsync(cancellationToken) : ValueTask.CompletedTask;
}
```

A runtime subscription sets `RuntimeSubscriptionOptions.EveryInstance = true`.

- **Choose it for derived state only.** Every-instance delivery refreshes what a process can rebuild. Work that must happen once, or must not be lost, stays on a competing consumer.
- **Subscription.** Each process opens its own subscription, named from the identity and the host's `MessagingInstanceId` (a GUID generated once per host start, never the host name). The broker removes it after the process stops or crashes, within the bound in the table below.
- **One client per process.** The identity gets one consumer client whatever `ConsumerThreadCount` is, because a second client would deliver every message twice in one process. `Concurrency` still applies inside that client.
- **At most once, no backlog.** A process receives only what is published while it is subscribed. Nothing is stored: no inbox row, no lease, no retry, no circuit breaker, and no dashboard row. Receive middleware, the contract-version check, and deserialization still run. The consumer runs in a fresh scope with consume middleware, then the message is committed. `ConsumeContext.UnitOfWork` is null.
- **Failures are logged and committed.** A consumer exception, a receive-stage reject, an unhandled message, and a fault outside the consumer are logged, counted, and committed, never requeued. `RetryPolicy.OnTerminal` is not called. Only host shutdown or a client rebuild rejects a delivery.
- **Outcomes.** `headless.messaging.every_instance.deliveries` carries `headless.messaging.every_instance.outcome`: `succeeded`, `failed` (`error.type` is the exception's full type name), `dropped` (the message never reached the consumer or faulted outside it; `error.type` is the exception type, or `overflow` for a NATS subscription channel that discarded it), or `skipped` (receive middleware skipped it).
- **Reconnect signal.** A consumer that implements `IOnSubscriptionEstablished` is called once its subscription receives: at host start (`IsReconnect = false`, `Generation = 1`), after every rebuild of its subscription's clients, and after the transport re-establishes the subscription on its own. `IsReconnect = true` means messages may have been missed, so flush or reload derived state. Attaching or detaching a runtime subscription rebuilds only the groups it changes, so an unrelated every-instance hook does not run.
- **Hook execution.** The hook runs in its own scope, on an instance built the way a delivery builds it. A failing hook is logged and the subscription continues. Hooks of one subscription run one at a time, in establishment order. Host startup waits for the first hooks. A rebuild does not wait and holds no lock, so a hook may attach or detach a runtime subscription. Each call is bounded by `MessagingOptions.SubscriptionEstablishedTimeout` (default 30 seconds, `> 0`, `<= 5m`), on the [back-off clock](test-harness.md#headlessmessagingtesting). On expiry the hook's token is canceled, a warning is logged, and startup goes on. Runtime subscriptions have no hook.
- **Startup rules.** An every-instance consumer on a transport without support fails startup with a `MessagingConfigurationException` naming the consumer and provider, before any client or broker object is created. A runtime subscription is checked the same way before it attaches. A `FailurePolicy` on an every-instance consumer is [HM010](../diagnostics.md#hm010). `EveryInstance` exists only on `[BusConsumer]`. A host whose only consumers are every-instance needs no inbox guarantee from storage.
- **`ConsumeOnly` does not apply.** Every-instance consumers always start, because each process keeps its own state current.

| Provider | Every-instance subscription | Left behind after a crash |
| --- | --- | --- |
| InMemory | A subscription per identity and instance id | Nothing |
| NATS | Core subscription on the Bus subject, not a JetStream consumer. A subject a sharded identity's `name.>` wildcard covers is not subscribed again. The client reconnects on its own and raises the reconnect signal. A consumer slower than the publish rate overflows the pending channel (`NatsOpts.SubPendingChannelCapacity`, 1024 by default), which drops the newest messages, each counted `dropped` with `error.type` `overflow`; a burst raises the reconnect signal once, after a one-second quiet window | Nothing |
| RabbitMQ | Server-named exclusive, non-durable queue bound to the Bus exchange, on its own connection without automatic recovery. Message TTL is a fixed 60 seconds, not `QueueArguments.MessageLifetime`. A lost channel or a broker-cancelled consumer rebuilds the client with a new queue and raises the reconnect signal | Nothing |
| Redis | Group-less polled stream read from each stream's tail at subscribe time. A stream no consumer group reads keeps entries for `EveryInstanceStreamMaxAge` (5 minutes by default). A reader that could not read for half of that raises the reconnect signal | Nothing |
| Azure Service Bus | Subscription named from the identity and instance id with `AutoDeleteOnIdle` of 5 minutes. Deleted on graceful stop (30-second timeout per delete) and recreated if Azure deleted it during a long disconnect; the reconnect signal is raised only on a recreate. Needs Manage rights; without them, the consumer fails when it subscribes | The subscription, for up to 5 minutes |
| AWS SNS/SQS | Not supported: no idle auto-delete, so a crash would leak the queue | Startup fails |
| Kafka | Not applicable: no Bus lane | Not applicable |

**Verify:** the `describe` output shows the consumer with `delivery: every-instance`. On an unsupported transport, startup throws `MessagingConfigurationException`.

## Runtime subscriptions

`IRuntimeSubscriber.SubscribeAsync(topic, handler, options)` attaches a delegate to the Bus lane after startup. It takes a committed topic or a signal. For a name chosen at run time, pass `SignalTopic.FromRuntimeName<T>(name)`: the name is exact, and a pattern such as `orders.*` is refused. Use it for ephemeral, broker-attached handlers. Runtime handlers share scoped DI, middleware, diagnostics, retry, and correlation with class consumers.

- `RuntimeSubscriptionOptions` carries `Identity` (the consumer identity and Bus subscription name, derived from `HandlerId` when omitted), `HandlerId` (defaults to `{DeclaringType}|{Method}|{Message}`; required for anonymous delegates), `Concurrency`, `EveryInstance`, and `DuplicateBehavior` (`RuntimeSubscriptionDuplicateBehavior.Reject` by default, or `Ignore` or `Replace`). The resolved `Identity` must be at most 200 characters of portable key text (no surrounding white space, control characters, or unpaired UTF-16 surrogates), or `SubscribeAsync` throws `ArgumentException` before mutating state. A duplicate runtime subscription throws unless you opt out; colliding with an active compiled Bus consumer on the default transport always throws `InvalidOperationException`.
- The returned `RuntimeSubscriptionHandle` exposes `Identity`, `HandlerId`, `MessageName`, `SubscriptionId`, and `IsAttached`. Dispose it to unsubscribe. An attempt that already started finishes on the handler it started with, so keep what the delegate captured usable until then. A later immediate retry does not run the detached handler: it waits for a subscription like any stored message.
- A competing runtime subscription retries by the host's `DefaultFailurePolicy`. It keeps no inbox record, so a broker redelivery of a message it already stored finds the stored row: a due row runs again as its next attempt, keeping its retry count, and a row whose retry, circuit deferral, or dispatch grace is still ahead is left to retry pickup.
- Only a host with the subscription attached runs its stored messages. When none has it, they wait without spending a retry and end `Failed` after `MissingSubscriptionTimeout` (24 hours by default). See [Messages waiting for a runtime subscription](operations.md#messages-waiting-for-a-runtime-subscription).
- Keep `Identity` and the topic's name stable across deployments and hosts, or a new release leaves the stored messages of the old identity waiting. When several subscriptions share one explicit `Identity`, attach all of them on every host that attaches one.
- On a running host, `SubscribeAsync` and `UnsubscribeAsync` apply the change before they return. While the host is starting or rebuilding clients after a broker failure, they return at once and the change applies afterwards. If old clients do not stop in time, or the broker is unreachable, the call still returns, the host reports itself unhealthy, and the transport health check's full rebuild applies the change. Only subscription groups whose consumers or concurrency changed are restarted.
- A transport without the Bus lane rejects `SubscribeAsync` with `MessagingConfigurationException` before registering anything. If applying the topology fails or the caller cancels `SubscribeAsync` while it waits to apply, nothing stays attached, a `Replace` call restores the previous handler, and the call can be repeated.
- During `UnsubscribeAsync`, the caller's token applies until the registration is removed; stopping the broker client then finishes regardless of the token. A competing message that arrives for a detached name while its client is still stopping is rejected back to the broker with redelivery backoff instead of being stored as failed, committed, or dead-lettered, so another host with the subscription can handle it. An every-instance delivery already matched before the detach finishes on the handler it was matched with.
- The handler does not run under the subscriber's ambient state. A request that calls `SubscribeAsync` under a tenant, culture, or activity lends none of them to the messages that arrive later. To give the handler a value, capture it in the delegate.
- A runtime subscription handles one message per call. It cannot batch; declare an `IConsumeBatch<T>` class for that.
- Runtime subscriptions do not appear in the host manifest. On RabbitMQ the running host declares their queues itself; see [Runtime create rights](transports.md#runtime-create-rights).

**Verify:** `RuntimeSubscriptionHandle.IsAttached` is `true` after `SubscribeAsync` returns on a running host.

## Consumer lifecycle

- Consumers need no DI registration. Each attempt builds the consumer class from the attempt's own DI scope: `GetService<T>()` first, so your own registration of the class, or a decorator, is used with its lifetime, then `ActivatorUtilities.CreateInstance<T>` when the class is not registered. Register custom services that a consumer takes explicitly in DI.
- The dispatcher disposes only an instance it constructed. A container-resolved instance belongs to its scope or container.
- A registered singleton consumer is shared by concurrent deliveries, so make it thread-safe.
- `IConsumerLifecycle` runs per attempt on that instance. Do not use it for application startup or shutdown.
- Consumer client creation, provisioning, and subscription receive the host-stopping token. Shutdown cancellation surfaces as `OperationCanceledException`, not as a broker failure.
- `ConsumeContext.TransportAddress` is the native address the delivery arrived on: the NATS subject (shard token included), the Kafka topic, the RabbitMQ routing key, the Azure Service Bus entity path, the SQS queue URL, or the Redis stream key. It is `null` on the in-memory transport. Read routing tokens such as a tenant from it instead of the payload. The consumer client overwrites any wire value, so a producer cannot choose it, and a retry from storage sees the original address.
- Publish from a consumer through the attempt's unit (`context.GetRequiredUnitOfWork().Outbox`), not through `IBus` or `IQueue`. See [Transactional inbox](storage.md#transactional-inbox).

## Framework messages

Every message a Headless package publishes or consumes is declared by that package as `headless.<domain>.<event>`, version `1`, through `ConfigureMessaging`. Each one is a `SignalTopic<T>`. No host setting renames them except `MessagingOptions.MessageNamePrefix`, so all services on one broker agree.

An application consumer of a framework message declares only its consumer, never a second topic or contract for it. A runtime subscription passes the public topic.

| Message | Name | Topic |
| --- | --- | --- |
| `CacheInvalidationMessage` | `headless.caching.hybrid.invalidation` | Internal to `Headless.Caching.Hybrid.Messaging` |
| `DistributedLockReleased` | `headless.locks.released` | Internal to `Headless.DistributedLocks.Messaging` |
| `SettingChangedMessage` | `headless.settings.changed` | `SettingTopics.Changed` |
| `FeatureChangedMessage` | `headless.features.changed` | `FeatureTopics.Changed` |
| `PermissionGrantChangedMessage` | `headless.permissions.grant-changed` | `PermissionTopics.GrantChanged` |
| `DynamicPermissionDefinitionsChanged` | `headless.permissions.definitions-changed` | `PermissionTopics.DefinitionsChanged` |

These messages are system messages: they publish without a tenant under required tenancy. See [Strict Publish Tenancy](publishing.md#strict-publish-tenancy).
