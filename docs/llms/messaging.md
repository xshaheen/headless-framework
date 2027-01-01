---
domain: Messaging
packages: Messaging.Abstractions, Messaging.Bus.Abstractions, Messaging.Queue.Abstractions, Messaging
---

# Messaging

> Durable publish and consume: typed Bus and Queue APIs, compile-time consumer registration, a storage-backed outbox, inbox, and retries, provider transports, request/reply, telemetry, and a test harness.

## Orientation

Install `Headless.Messaging`, exactly one transport, and exactly one storage. `IBus.PublishAsync` sends on the Bus lane (broadcast: one copy per consumer identity). `IQueue.EnqueueAsync` sends on the Queue lane (point-to-point: one consumer per message). Message types are plain classes or records that need no attribute and no base type. A host that bridges a second broker adds it as a [named transport](messaging/transports.md#named-transports).

Every send names a **topic**: a `static readonly` field that fixes the message type, its name on the broker, and whether the message is saved with your transaction. The publisher and the consumer share the field, so they cannot disagree about the name or the payload.

| The message | Declare | Send it with |
| --- | --- | --- |
| Reports work your transaction saves, such as an order placed. It must go out when the work commits, and never when it rolls back. **Choose this unless the row below applies.** | `CommittedTopic<T>` | `unit.Outbox.PublishAsync` or `unit.Outbox.EnqueueAsync` |
| Belongs to no transaction, such as a hint to drop a cached value, or a request someone waits for. | `SignalTopic<T>` | `IBus.PublishAsync`, `IQueue.EnqueueAsync`, or `IRequestClient.RequestAsync` |

Any other pair does not compile. See [Topics](messaging/publishing.md#topics).

Registration has four parts:

1. The project that owns the message declares its topic.
2. A consumer class declares itself with `[BusConsumer(identity)]` or `[QueueConsumer(identity)]` and implements `IConsume<T>` for each message it handles, or `IConsumeBatch<T>` to handle the messages in batches.
3. The project declares one module (`public sealed partial class OrdersModule : IModule;`), and the build registers each of its topics and consumers in it. The project's setup method adds it with `services.AddModule<Orders.OrdersModule>()`. It calls `services.ConfigureMessaging(...)` only to give a message settings, such as its lanes or a correlation key.
4. The host calls `AddHeadlessMessaging(...)` once for transport, storage, and options, and tunes consumers by identity.

### Default setup

```csharp
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;

// Orders assembly: message, topic, publisher, consumer, and the module entry point.
public sealed record OrderPlaced(Guid OrderId);

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
}

public sealed class OrderService(IUnitOfWorkFactory unitOfWorkFactory, AppDbContext db)
{
    public Task PlaceAsync(Guid orderId, CancellationToken cancellationToken) =>
        unitOfWorkFactory.RunAsync(db, async (unit, ct) =>
        {
            // ... add the order to db and save it ...
            await unit.Outbox.PublishAsync(OrderTopics.Placed, new OrderPlaced(orderId), ct);
        }, cancellationToken);
}

[BusConsumer(Identity)]
public sealed class OrderProjection(IOrderReadModel readModel) : IConsume<OrderPlaced>
{
    public const string Identity = "orders.projection";

    public async ValueTask<Result> ConsumeAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken)
    {
        await readModel.ApplyAsync(context.Message, cancellationToken);

        return Result.Success;
    }
}

public static class OrdersMessaging
{
    public static IServiceCollection AddOrders(this IServiceCollection services)
    {
        // This project declares, in namespace Orders: public sealed partial class OrdersModule : IModule;
        services.AddModule<Orders.OrdersModule>();
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(OrderTopics.Placed, MessageLanes.Bus)
                .CorrelateBy(order => order.OrderId.ToString())
        );

        return services;
    }
}

// Host: one AddHeadlessMessaging call, then the modules, in any order.
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("App"))
);

builder.Services.AddHeadlessMessaging(setup =>
{
    setup.UseRabbitMq(options =>
    {
        options.HostName = "localhost";
        options.UserName = builder.Configuration["RabbitMq:UserName"]!;
        options.Password = builder.Configuration["RabbitMq:Password"]!;
    });
    // EF-backed storage declares the Transactional inbox guarantee that durable consumers require by default.
    setup.UsePostgreSqlEntityFramework<AppDbContext>();

    setup.Tune(OrderProjection.Identity, consumer => consumer
        .Concurrency(4)
        .UseRabbitMq(rabbit => rabbit.PrefetchCount(20)));
});

builder.Services.AddOrders();
```

This is the production default: `Headless.Messaging.RabbitMq` for the transport and `Headless.Messaging.Storage.PostgreSql.EntityFramework` for storage over the application's `DbContext`. The consumer identity (`orders.projection`) is the consumer's durable name: the Bus subscription name, and the key of its inbox rows, circuit breaker, metrics, and tuning. A host without EF Core uses the raw `UsePostgreSql(...)` or `UseSqlServer(...)` storage, which declares the same `Transactional` inbox guarantee for writes on the attempt's own connection and refuses a command on a `DbContext`; see [Run a command from a consumer](messaging/storage.md#run-a-command-from-a-consumer) and [Raw storage handlers](messaging/storage.md#raw-storage-handlers).

Deploy the RabbitMQ topology and the storage tables with `resources provision` before the host serves traffic. The running host only checks that they exist.

**Verify:** after `resources provision`, the `messaging`, `messaging-broker`, and `messaging-storage-postgresql-default` readiness checks report `Healthy`, the `warmup` readiness check reports `Healthy` once the topology check passes, and `describe` prints a `messaging` section that lists `orders.projection` with `runState: runs-here`. See [Health checks](messaging/operations.md#health-checks) and [Host manifest](messaging/operations.md#host-manifest).

## Agent Rules

- **Install one transport and one storage.** Startup fails with zero or several storage providers. `Headless.Messaging` brings the Bus, Queue, and shared abstractions with it.
- **Use `InMemory` and `InMemoryStorage` only for development and tests.** All state is lost on restart, and the in-memory storage cannot satisfy a durable inbox guarantee. A host outside `Development` and `Test` that registers either fails to start on the `Messaging.InMemoryTransport` or `Messaging.InMemoryStorage` [development-only rule](utilities.md#development-only-rules).
- **Libraries reference only the abstractions.** A library that declares contracts, publishes, or ships consumers calls `services.AddModule<...>()` for the module it declares, and `services.ConfigureMessaging(...)` for settings, from its own `Add{Module}` entry point and never calls `AddHeadlessMessaging`. `ConfigureMessaging`, the topics, and the consumer attributes live in `Headless.Messaging.Abstractions`, which also brings the generated module. `Tune` needs `Headless.Messaging`.
- **Declare one topic per message type, in the project that owns the type.** Write `public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");` with a constant name, and pass the field to every call. Never build a topic where you send: the module registers only a topic that a `static readonly` field holds, and nothing reports any other. A second topic for the type is an error in the same project ([HA031](diagnostics.md#ha031)) and a warning across the projects of a host ([HA033](diagnostics.md#ha033)). See [Topics](messaging/publishing.md#topics).
- **Give every consumed message a topic.** A consumer whose message has none fails the start, and the error prints the line to add. To consume another service's message, declare its type and a topic with that service's name in your own project.
- **Declare each consumer with exactly one lane attribute.** Put `[BusConsumer("owner.name")]` or `[QueueConsumer("owner.name")]` on a class that implements `IConsume<T>` or `IConsumeBatch<T>`. No fluent call declares a consumer, and nothing scans assemblies at run time. See [Consumers](messaging/consumers.md#consumer-identity-and-lanes).
- **Treat the consumer identity as durable.** It is at most 200 characters in `owner.name` form, and it keys the Bus subscription, the inbox rows, the circuit breaker, metrics, `Tune`, and configuration. Renaming it starts a new consumer with no inbox history.
- **Give a message at most one Queue consumer.** A second one is reported: the error HM004 in one assembly, and the warning [HA020](diagnostics.md#ha020) in the build of the host across assemblies. Use `[BusConsumer]` for fan-out.
- **Contribute with `ConfigureMessaging`, never a second `AddHeadlessMessaging`.** Nothing registers until `services.AddModule<Orders.OrdersModule>()` adds the project's generated module. Adding a module twice registers it once. Conflicting contributions fail startup naming both sources.
- **Declare a message contract once with explicit lanes.** A topic needs a contract only for a setting or a publish-only host. `m.Message(topic, lanes, version = "1")` requires `MessageLanes.Bus`, `MessageLanes.Queue`, or `MessageLanes.Both` (default `0` is rejected). Share one declaration method between modules. Declarations that differ in topic, allowed lanes, version, selectors, or lane settings conflict. Selectors compare by delegate, so two identical lambdas conflict. A host that uses only one lane of a shared `MessageLanes.Both` contract can call `m.RestrictTo<T>(MessageLane.Queue)` or `m.RestrictTo<T>(MessageLane.Bus)`. See [Message contracts](messaging/consumers.md#message-contracts) and [Restricting a contract to one lane](messaging/consumers.md#restricting-a-contract-to-one-lane).
- **Never put a secret in a message payload.** A payload is stored in the published and received tables for the retention window (`SucceededMessageRetention` one day, `FailedMessageRetention` 15 days, inbox generations 30 days), re-sent by retries and operator actions, copied to the broker, and shown in full by the dashboard. Send a reference, such as the user ID and the purpose, and let the consumer generate or resolve the secret (a one-time code, a reset token) right before it calls the sender. This covers passwords, one-time codes, reset or invitation tokens, API keys, and connection strings. Messaging has no payload encryption; do not build one for this.
- **A committed topic goes through `unit.Outbox`, and a signal never does.** `unit.Outbox.PublishAsync(...)` writes inside the unit's transaction and is discarded on rollback. `IBus` and `IQueue` never join a unit of work: their rows survive the caller's rollback. When the compiler refuses a committed topic on `IBus` or `IQueue`, open a unit with `IUnitOfWorkFactory.RunAsync` and publish through its outbox. Do not change the topic to a signal to make the call compile. See [Delivery Modes](messaging/publishing.md#delivery-modes).
- **Publish from a consumer through the attempt's unit.** Call `context.GetRequiredUnitOfWork().Outbox.PublishAsync(...)`, so the message commits with the inbox row. An `IBus` publish from a handler that then fails is sent again on the retry. See [Transactional inbox](messaging/storage.md#transactional-inbox).
- **Make consumers idempotent.** Delivery is at least once. Deduplicate by business key or message ID. In `Development` and `Test`, a consumer on the transactional inbox runs twice for each attempt and only the second run commits, so an effect outside its unit happens twice. Fix the effect, or opt the consumer out with `Tune(identity, c => c.Rehearse(false))`. See [Rehearsal of a consumer](messaging/storage.md#rehearsal-of-a-consumer).
- **Retry a durable publish that threw with the same message ID.** A `DbException` from `PublishAsync` or `EnqueueAsync` can follow a committed write, so the message may already be stored. Set `MessageId` before the first attempt and reuse it: the outbox stores the retry as a second row, and a class consumer's inbox runs the handler once. See [When a publish throws](messaging/publishing.md#when-a-publish-throws).
- **A consumer retries by its failure policy, not by `RetryPolicy`.** Without one, a competing consumer retries 2 times at once, then 5 times from 30 seconds capped at 15 minutes. `MessagingOptions.RetryPolicy.RetryStrategy` and `MaxPersistedRetries` govern publishing only. See [Retries](messaging/retries.md#consumer-failure-policy).
- **Batch high-volume writes with `IConsumeBatch<T>`, and fail one message with `Fail`.** A batch consumer gets up to `maxSize` messages of one type and one tenant per call (`Tune(identity, c => c.Batch(maxSize, maxWait))`, default 100 messages or 1 second). Call `context.Fail(message, error)` for one bad message: the rest commit. Returning an error or throwing rolls back the whole batch and re-runs every message, the good ones included. Per-message consume middleware never runs for it; register `IConsumeBatchMiddleware` instead. See [Batch consumers](messaging/consumers.md#batch-consumers).
- **Order by key with `Sequential()`.** `Tune(identity, c => c.Concurrency(n).Sequential())` runs the messages that share a `RoutingAffinityKey` one at a time in admission order, on every transport. A message that ends `Failed` [releases its key](messaging/ordering.md#retries-and-waiting-messages), and later messages of the key run, unless the consumer [parks the key](messaging/ordering.md#park-a-key-after-a-failure) until an operator acts. Without it, `Concurrency` above 1 or `ConsumerThreadCount` above 1 gives no order. See [Ordering](messaging/ordering.md#sequential-consumers).
- **Claim large bodies per lane with `ClaimCheck(thresholdBytes)`, not by hand.** Install `Headless.Messaging.ClaimCheck`, call `setup.UseClaimCheck(...)` with a container and a `Retention` longer than the replay window (over 30 days with the defaults), and opt the lane in with `OnBus(b => b.ClaimCheck(n))` or `OnQueue(q => q.ClaimCheck(n))`. Do not upload a blob and publish its URL yourself: the claim check verifies the body, cleans it up, and shows it in the dashboard. See [Claim check](messaging/claim-check.md#headlessmessagingclaimcheck).
- **Use the messaging abstractions, not a broker client.** Do not consume with `RabbitMQ.Client`, `Confluent.Kafka`, or another raw client. Consume a non-Headless producer's messages through a `RawPayload()` contract; see [Foreign producers](messaging/foreign-producers.md#foreign-producers-and-raw-payloads). An app that also uses NATS directly hands its connection to Headless with `NatsMessagingOptions.UseConnection(...)`.
- **Get a NATS subject from `NatsSubjectResolver`, not a hand-built string.** Code outside Headless that subscribes to what the NATS transport publishes, such as a stream declared by hand or a worker in another language, takes the subject, lane root, or root from the registered `NatsSubjectResolver`. A literal like `"headless.bus." + name` misses the `Headless:Prefix` placement and receives nothing in a prefixed environment. See [Subjects for code outside Headless](messaging/nats.md#subjects-for-code-outside-headless).
- **Set explicit RabbitMQ credentials.** The options validator rejects `guest`/`guest`.
- **Kafka is Queue-only.** A `[BusConsumer]` on Kafka fails startup, and an `IBus` publish fails when attempted.
- **Request/reply needs a supporting transport.** Only InMemory, RabbitMQ, NATS, and Redis support `IRequestClient`. A host on another transport that sends requests or declares a responder fails startup. See [Request/reply](messaging/request-reply.md#requestreply).
- **Configure tenancy through `AddHeadlessTenancy`.** `tenancy.Messaging(m => m.PropagateTenant().RequireTenantOnPublish())` stamps and enforces the tenant. Set `PublishOptions.TenantId` or the ambient tenant. Never write `Headers.TenantId`. See [Strict Publish Tenancy](messaging/publishing.md#strict-publish-tenancy).
- **Culture propagates by default.** `MessagingOptions.PropagateCulture` (`true` by default) captures `CultureInfo.CurrentCulture` and `CultureInfo.CurrentUICulture` into the reserved `headless-culture` and `headless-ui-culture` headers and restores them around consumers, responders, retries, and `OnTerminal`. Override per call with `PublishOptions.Culture`/`UICulture` or `.WithCulture(...)`; never write `Headers.Culture` or `Headers.UICulture` directly. See [Culture propagation](messaging/publishing.md#culture-propagation).
- **Choose a dashboard authentication mode before production.** The Messaging dashboard module shows every payload to anyone its view policy admits. See [Dashboard](messaging/dashboard.md#headlessmessagingdashboard).
- **Test through the harness.** In a test host that registers a broker, call `ReplaceMessagingTransportWithInMemory()`, then `AddMessagingTestHarness()`, and assert with `WaitFor*`. See [Test harness](messaging/test-harness.md#headlessmessagingtesting).

## Choosing a Provider

| Provider | Use when | Avoid when | Trade-off |
| --- | --- | --- | --- |
| InMemory | Local development, unit tests, demos | Production durability or multi-process delivery | No external dependency, no durability |
| RabbitMQ | General-purpose broker, routing keys, queue semantics | Strict partitioned ordering across large streams | Topology is deployed with `resources provision`; ordering per key needs `Sequential()` |
| Kafka | Ordered partitions, high-throughput streams | Bus (broadcast) semantics | Queue-only; no request/reply |
| Azure Service Bus | Azure-hosted topics and queues, sessions | Non-Azure deployments | `PartitionKey` at most 128 characters and must equal `SessionId` with sessions; no request/reply yet |
| AWS SNS/SQS | AWS-native pub-sub and queue workloads | Non-AWS deployments, every-instance consumers | FIFO destinations use `MessageGroupId`; no request/reply |
| NATS | Subject-based routing, JetStream | Per-consumer storage-specific routing | Subject shards must be one safe token |
| Redis | Redis Streams already in the stack | Workloads that need a broker dead-letter queue | Pending entries reclaimed after 60 s; streams trimmed by age (7 days) |

| Storage | Inbox guarantee | Use when |
| --- | --- | --- |
| `UsePostgreSqlEntityFramework<TContext>()`, `UseSqlServerEntityFramework<TContext>()` | `Transactional` | The app uses EF Core and publishes atomically with its writes |
| `UsePostgreSql(...)`, `UseSqlServer(...)` | `Transactional` | The app uses raw ADO.NET or Dapper |
| `UseInMemoryStorage()` | `ProcessLocal` | Development and tests only |

[Transports](messaging/transports.md#provider-capabilities) compares lanes, hatches, every-instance support, and request/reply per provider. [Storage](messaging/storage.md#choosing-storage) covers the inbox guarantees.

## Topics

| Read when | Topic |
| --- | --- |
| You declare a consumer, a message contract, or a module, consume another service's message, tune a consumer, consume messages in batches (`IConsumeBatch<T>`), use `ConsumeOnly`, every-instance delivery, or a runtime subscription. | [Consumers](messaging/consumers.md) |
| You declare a topic, choose `CommittedTopic` or `SignalTopic`, choose `Durable` or `Direct`, publish atomically through `unit.Outbox`, delay, schedule, revoke, or expire a message, set headers or correlation, enforce a tenant on publish, or retry a publish that threw. | [Publishing](messaging/publishing.md) |
| You choose storage, write from a consumer inside the inbox transaction, set the schema, or add an outbox for another database. | [Storage](messaging/storage.md) |
| You change how a consume or publish failure retries, return an error from a consumer, decide between `Fail` and a whole-batch failure in a batch consumer, handle `OnTerminal`, configure the circuit breaker, or wire the retry lock. | [Retries and failures](messaging/retries.md) |
| You need per-key ordering, need to know what a broker orders, or throttle a consumer. | [Ordering and rate limits](messaging/ordering.md) |
| You add publish, receive, consume, or batch middleware, or propagate the tenant. | [Middleware](messaging/middleware.md) |
| A caller must await a typed answer from another service. | [Request/reply](messaging/request-reply.md) |
| A non-Headless producer publishes the messages, or you parse a foreign JSON body. | [Foreign producers](messaging/foreign-producers.md) |
| A message body can outgrow the broker's size limit, or you want large bodies out of the outbox and inbox tables. | [Claim check](messaging/claim-check.md) |
| You compare transports, need broker object names, routing affinity, topology permissions, a second broker in one host (named transports), or the in-memory transport. | [Transports](messaging/transports.md) |
| You use AWS SNS/SQS. | [AWS](messaging/aws.md) |
| You use Azure Service Bus. | [Azure Service Bus](messaging/azure-service-bus.md) |
| You use Kafka. | [Kafka](messaging/kafka.md) |
| You use NATS JetStream, declare streams, or consume external subjects. | [NATS](messaging/nats.md) |
| You use RabbitMQ, dead-lettering, or quorum queues. | [RabbitMQ](messaging/rabbitmq.md) |
| You use Redis Streams. | [Redis](messaging/redis.md) |
| You write a transport for another broker. | [Custom transport](messaging/custom-transport.md) |
| You write a storage provider for another database, or implement the bulk received-row members. | [Custom storage](messaging/custom-storage.md) |
| You wire readiness, read the host manifest, operate on stored messages, or tune history retention. | [Operations](messaging/operations.md) |
| You export traces or metrics, trace a batch consumer, add a tag enricher, or alert on the backlog. | [Observability](messaging/observability.md) |
| You add the Messaging dashboard module or node discovery. | [Dashboard](messaging/dashboard.md) |
| You test code that publishes or consumes, or flush batches on a frozen clock. | [Test harness](messaging/test-harness.md) |

---

## Headless.Messaging.Abstractions

The shared contracts: `CommittedTopic<T>`, `SignalTopic<T>`, `IConsume<T>`, `IConsumeBatch<T>`, the consumer attributes, `ConsumeContext`, `MessageOptions`, `unit.Outbox`, `RawJson`, and the contribution surface (`ConfigureMessaging`). Reference it directly from a library that declares contracts or consumers without bootstrapping messaging.

### Setup

```bash
dotnet add package Headless.Messaging.Abstractions
```

```csharp
[BusConsumer("orders.projection")]
public sealed class OrderPlacedConsumer : IConsume<OrderPlaced>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult(Result.Success);
    }
}
```

A consumer that publishes a follow-up message publishes it through the attempt's unit, so the message commits with the inbox row and a retried attempt does not send it twice:

```csharp
[QueueConsumer("orders.fulfillment")]
public sealed class OrderFulfillmentConsumer : IConsume<OrderPlaced>
{
    public async ValueTask<Result> ConsumeAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken)
    {
        var unit = context.GetRequiredUnitOfWork();

        await unit.Outbox.PublishAsync(OrderTopics.Changed, new OrderChanged(context.Message.OrderId), cancellationToken);

        return Result.Success;
    }
}
```

A library that ships consumers exposes an `Add{Module}` entry point that adds its generated module; see [Orientation](#orientation).

**Verify:** a consumer that the module does not add is never called. After the host starts, `describe` lists the consumer identity in its `messaging` section.

### API

- `CommittedTopic<T>` and `SignalTopic<T>` are the two topics, both `Topic<T>`. `CommittedTopic.FromRuntimeName<T>(name)` and `SignalTopic.FromRuntimeName<T>(name)` make one from a name that exists only at run time. See [Topics](messaging/publishing.md#topics).
- `IConsume<TMessage>` with exactly one of `[BusConsumer(identity)]` (optional `EveryInstance`, `FailurePolicy`) or `[QueueConsumer(identity)]` (optional `FailurePolicy`). `IOnSubscriptionEstablished` is the reconnect hook of an every-instance consumer. See [Consumers](messaging/consumers.md).
- `IConsumeBatch<TMessage>` receives a `ConsumeBatchContext<TMessage>` per call: `Messages`, `TenantId`, `UnitOfWork`, `GetRequiredUnitOfWork()`, and `Fail(message, error)` or `Fail(message, exception)`. See [Batch consumers](messaging/consumers.md#batch-consumers).
- `ConsumeContext.UnitOfWork` is the unit the inbox transaction enlisted the attempt in, or `null` under a weaker inbox guarantee and for an every-instance consumer. `ConsumeContext.GetRequiredUnitOfWork()` returns it or throws `InvalidOperationException` naming the setting that removed it.
- `IRespond<TRequest, TResponse>` is the request/reply responder contract on a `[QueueConsumer]`. See [Request/reply](messaging/request-reply.md#responders).
- `MessageOptions` is the shared base of `PublishOptions`, `QueueOptions`, and `OutboxOptions`: headers, correlation, causation, `Delay` or `ScheduledAt`, `DeliverWithin`, message ID, tenant, and `RoutingAffinityKey`. See [Publishing](messaging/publishing.md#publish-options-and-receipts).
- `unit.Outbox` (an extension property on `IUnitOfWork`, namespace `Headless.UnitOfWork`) publishes inside the unit's transaction. It throws `InvalidOperationException` naming `AddHeadlessMessaging` when the host registered no messaging. See [Delivery Modes](messaging/publishing.md#delivery-modes).
- `IMessageRevoker` deletes a scheduled row before its first dispatch. See [Scheduling and revocation](messaging/publishing.md#scheduling-and-revocation).
- `RawJson` holds a body exactly as produced. See [Consume the body as raw JSON](messaging/foreign-producers.md#consume-the-body-as-raw-json).
- `services.ConfigureMessaging(...)` with `Message(topic, lanes, version)`, `RestrictTo<T>(lane)`, and `AddModule<T>()` for a library's [optional consumers](messaging/consumers.md#optional-consumers). See [Modules and registration](messaging/consumers.md#modules-and-registration).

Framework-owned headers are reserved: a custom header with a reserved name throws at the publish call. See [Envelope, headers, and correlation](messaging/publishing.md#envelope-headers-and-correlation).

## Headless.Messaging.Bus.Abstractions

`IBus`, the autonomous Bus publisher of a `SignalTopic<T>`, with `PublishOptions`, `PublishOptionsBuilder`, and the callback overload. A library references it to publish without bootstrapping messaging.

### Setup

```bash
dotnet add package Headless.Messaging.Bus.Abstractions
```

```csharp
using Headless.Messaging;

public sealed record PriceChanged(string Sku);

public static class PriceTopics
{
    public static readonly SignalTopic<PriceChanged> Changed = new("prices.changed");
}

public sealed class PriceAnnouncer(IBus bus)
{
    public Task AnnounceAsync(string sku, CancellationToken cancellationToken)
    {
        return bus.PublishAsync(PriceTopics.Changed, new PriceChanged(sku), cancellationToken);
    }

    public Task AnnounceWithMetadataAsync(string sku, string correlationId, CancellationToken cancellationToken)
    {
        return bus.PublishAsync(PriceTopics.Changed, new PriceChanged(sku), options => options
            .WithHeader("source", "back-office")
            .WithCorrelationId(correlationId), cancellationToken);
    }
}
```

**Verify:** `PublishAsync` returns a `PublishReceipt` with a non-null `StorageId` under the default `Durable` mode. In a test, `MessagingTestHarness.WaitForPublishedAsync<T>(MessageLane.Bus)` returns the recorded message.

### Behavior

- `IBus` takes only a `SignalTopic<T>`. A `CommittedTopic<T>` does not compile here: publish it through `unit.Outbox`.
- `IBus` is a singleton that never joins a unit of work. The default `Durable` mode stores the row first, standalone, and the relay dispatches it: the row survives a rollback of any unit open in the calling scope.
- Acceptance waits for storage, not for any consumer. Restart survival needs persistent storage.
- Every Bus publish carries `MessageLane.Bus` through storage, tracing, the dashboard, and the consume context.
- Options, builders, receipts, and delivery-mode precedence: [Publish options and receipts](messaging/publishing.md#publish-options-and-receipts). The package registers no services; runtime wiring comes from `Headless.Messaging`.

## Headless.Messaging.Queue.Abstractions

`IQueue`, the autonomous Queue publisher of a `SignalTopic<T>`, with `QueueOptions` and `QueueOptionsBuilder`, and `IRequestClient`, the request/reply caller.

### Setup

```bash
dotnet add package Headless.Messaging.Queue.Abstractions
```

```csharp
using Headless.Messaging;

public sealed record ThumbnailRequested(Guid ImageId);

public static class ImageTopics
{
    public static readonly SignalTopic<ThumbnailRequested> ThumbnailRequested = new("images.thumbnail-requested");
}

public sealed class Thumbnails(IQueue queue)
{
    public Task RequestAsync(Guid imageId, CancellationToken cancellationToken)
    {
        return queue.EnqueueAsync(ImageTopics.ThumbnailRequested, new ThumbnailRequested(imageId), cancellationToken);
    }

    public Task RequestWithMetadataAsync(Guid imageId, string correlationId, CancellationToken cancellationToken)
    {
        return queue.EnqueueAsync(ImageTopics.ThumbnailRequested, new ThumbnailRequested(imageId), options => options
            .WithHeader("source", "gallery")
            .WithCorrelationId(correlationId), cancellationToken);
    }
}
```

**Verify:** `EnqueueAsync` returns a `PublishReceipt` with a non-null `StorageId` under the default `Durable` mode. In a test, `MessagingTestHarness.WaitForPublishedAsync<T>(MessageLane.Queue)` returns the recorded message.

### Behavior

- `IQueue` behaves as `IBus` does, on the Queue lane: it takes only a `SignalTopic<T>`, and it is a singleton, never enlisted, `Durable` by default. Enqueue a `CommittedTopic<T>` with `unit.Outbox.EnqueueAsync`.
- `IRequestClient.RequestAsync<TRequest, TResponse>` and `GetReplyAsync<TRequest, TResponse>` send a request under a `SignalTopic<TRequest>` and return a `Result` of one response: a responder's returned error arrives as the failed result. `RequestOptions` carries `Timeout`, `TenantId`, `CorrelationId`, and `Headers` only. Everything else throws an exception that derives from `RequestReplyException`, except the caller's own cancellation (`OperationCanceledException`) and an unreadable response body (`MessageDeserializationException`). Only `setup.AddRequestReply()` registers `IRequestClient`. See [Request/reply](messaging/request-reply.md#requestreply).
- The package registers no services; runtime wiring comes from `Headless.Messaging`.

## Headless.Messaging

The runtime: `AddHeadlessMessaging`, publishers, consumers, the outbox relay, retries, middleware, request/reply, telemetry, readiness checks, and the host manifest section.

### Setup

```bash
dotnet add package Headless.Messaging
dotnet add package Headless.Messaging.InMemory
dotnet add package Headless.Messaging.Storage.InMemory
```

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

Inside a unit of work, `unit.Outbox.PublishAsync(OrderTopics.Placed, ...)` reaches `OrderPlacedConsumer`, and `unit.Outbox.EnqueueAsync(OrderTopics.Fulfil, ...)` reaches `FulfilOrder`. Hosts that share modules but split consumption add the same modules to each host and filter with `ConsumeOnly`:

```csharp
services.AddHeadlessMessaging(setup =>
{
    // ... transport + storage ...
    setup.ConsumeOnly("orders.projection"); // every-instance consumers still run
});
```

**Verify:** the `messaging` readiness check reports `Healthy` once messaging has started. `describe` lists `orders.projection` and `orders.fulfil-order` in the `messaging` section, with `runState: runs-here` for every consumer the host's `ConsumeOnly` filter keeps.

### API

- `services.AddHeadlessMessaging(setup => ...)`, called once by the host. `MessagingSetupBuilder` configures the transport, storage, `Options`, `Instrumentation`, conventions (`UseConventions`), `Tune(identity, ...)`, `ConsumeOnly(...)`, `DefaultFailurePolicy(...)`, `AddOutbox(name)`, and `AddRequestReply(...)`. It returns the `MessagingBuilder` that registers middleware and `UseDistributedLock(...)`.
- Message names: the topic states the name, and nothing else on the host changes it except `MessageNamePrefix`. `UseConventions(...)` names only a [response type](messaging/request-reply.md#responders) that has no topic. The type name is the default.
- `IRuntimeSubscriber` attaches a Bus delegate after startup. See [Runtime subscriptions](messaging/consumers.md#runtime-subscriptions).
- `ICircuitBreakerMonitor` and `IRetryProcessorMonitor` observe and reset consumer circuits and retry back-off. See [Circuit Breaker](messaging/retries.md#circuit-breaker).
- `IMonitoringApi`, `IInboxOperationsApi`, `IPublishedOperationsApi`, and `IScheduledDeliveryOperationsApi` read and operate on stored messages. See [Operator APIs](messaging/operations.md#operator-apis).
- Register every middleware while you configure services. Registering one after the host started throws `InvalidOperationException`. See [Middleware](messaging/middleware.md#middleware). `IConsumeBatchMiddleware<TContext>` wraps batch consumers; see [Batch middleware](messaging/middleware.md#batch-middleware).

### Host options

Set these on `setup.Options` inside `AddHeadlessMessaging`. Topic files own the options of their area: retry and lease options in [Retries](messaging/retries.md), circuit breaker in [Circuit Breaker](messaging/retries.md#circuit-breaker), request/reply in [Request/reply](messaging/request-reply.md#setup), history retention and orphan probes in [Operations](messaging/operations.md#operation-history-retention), `MissingSubscriptionTimeout` in [Messages waiting for a runtime subscription](messaging/operations.md#messages-waiting-for-a-runtime-subscription), and `BacklogSamplingInterval` in [Outbox and inbox backlog](messaging/observability.md#outbox-and-inbox-backlog).

| Option | Default | Effect |
| --- | --- | --- |
| `MessageNamePrefix` | `null` | Prefixes every message name, framework `headless.*` names included. The framework adds the dot: `"prod"` turns `orders.placed` into `prod.orders.placed`, and `"prod."` fails startup. Consumer identities are never prefixed. |
| `DefaultDeliveryMode` | `Durable` | Delivery mode of an `IBus` or `IQueue` publish that sets none and whose contract pins none. See [Delivery Modes](messaging/publishing.md#delivery-modes). |
| `MinimumInboxGuarantee` | `Transactional` | Guarantee the storage must declare for durable consumers (`ProcessLocal` < `Durable` < `Transactional`). A weaker value is an explicit opt-down. |
| `SucceededMessageRetention` | 1 day | Retention of succeeded rows. Must be positive and at most `int.MaxValue` seconds, about 68 years. |
| `FailedMessageRetention` | 15 days | Retention of terminally failed rows, counted from the terminal write. Same limits as `SucceededMessageRetention`. |
| `CleanupInterval` | 5 minutes | Pause between collector passes once a pass finds nothing to delete. From zero to about 49.7 days. |
| `ConsumerThreadCount` | 1 | Consumer clients per subscription (1 to 1,024). Above 1, messages can run out of order. |
| `EnableSubscriberParallelExecute` | `false` | Buffers deliveries for parallel execution; no ordering. `SubscriberParallelExecuteThreadCount` (processor count) and `SubscriberParallelExecuteBufferFactor` (1) size it; their product must not exceed 100,000. |
| `EnablePublishParallelSend` | `false` | `false`: the next send starts once the broker accepted the previous one, so a host sends in order, while up to 8 accepted rows are still being marked as sent. A host that dies leaves those rows unmarked, and they are sent again. `true`: sends stored rows on a sliding window of `PublishBatchSize` (1 to 500) concurrent sends, unordered. Turn it on only when the broker's round trip limits the rate. |
| `RetryBatchSize` | 200 | Rows one retry pickup claims (1 to 100,000). |
| `RetryPolicy.ConsumeRetryConcurrency` | processor count | Persisted consume retries one host runs at once, one per consumer at a time (1 to 1,024). See [Retry concurrency and ordering](messaging/retries.md#retry-concurrency-and-ordering). |
| `SchedulerBatchSize` | 1,000 | Rows one delayed claim takes, and the size of the in-memory scheduler queue (1 to 100,000). |
| `DelayedMessagePollInterval` | 60 s | Poll of storage for delayed messages due within two minutes (at most 2 minutes). |
| `ConsumerPollTimeout` | 1 s | Listening timeout of every consumer client (at most 30 s). A wait bound on Kafka and in-memory, the idle sleep on Redis and SQS, ignored on RabbitMQ and Azure Service Bus. |
| `TransportPublishTimeout` | 10 s | A send the transport does not confirm in this time fails its attempt with `TimeoutException`. It also bounds a send's confirm wait during shutdown, which does not cancel a send already handed to the transport. |
| `CommandTimeout` | 30 s | Timeout of each storage command. |
| `ShutdownTimeout` | 30 s | One end-to-end shutdown bound (at most 5 minutes), measured in real time on the back-off clock. Give the host or orchestrator a longer termination grace. |
| `SubscriptionEstablishedTimeout` | 30 s | Bound on each `IOnSubscriptionEstablished` call (at most 5 minutes). |
| `UseStorageLock` | `false` | Serializes retry pickup across replicas through the messaging lock. `UseDistributedLock(...)` sets it. See [Distributed Lock Integration](messaging/retries.md#distributed-lock-integration). |
| `DeadNodeReconcileInterval` | `null` (half the coordination `DeadRetentionWindow`) | Cadence of dead-owner recovery. See [Dead-owner recovery](messaging/retries.md#dead-owner-recovery). |
| `MaxPoisonEnvelopeBytes` | 1 MiB | Cap on a stored poison envelope. |
| `JsonSerializerOptions` | storage JSON options | Serializer settings of the default `IMessageSerializer`. See [How a raw delivery is completed](messaging/foreign-producers.md#how-a-raw-delivery-is-completed). |
| `BackoffClockServiceKey` (constant) | `TimeProvider.System` registered under it | Clock of the failure waits and the shutdown bound. Production hosts leave it alone; see [Test harness](messaging/test-harness.md#headlessmessagingtesting). |

**Give each service that shares a database its own schema.** Hosts with the same database and schema poll the same tables and pick up each other's rows. Replicas of one service must share a schema, and two services must not:

```csharp
setup.ConfigureStorage(storage => storage.Schema = "billing"); // default: "headless"
```

**Two services that share only a lock store set nothing for their retry locks.** On PostgreSQL and SQL Server storage each retry lock is named after the database and schema it guards, and on any other storage each host names its own. See [Lock names and isolation](messaging/retries.md#lock-names-and-isolation). The lock of a [sequential subscription](messaging/ordering.md#order-across-feeds-and-hosts) is named after the lane and the subscription alone. When two services or environments use one such name for different subscriptions, separate their locks as that section describes.

**Give each environment its own `Headless:Prefix` to share one broker.** Worktrees or preview stacks that point at one NATS, Redis, RabbitMQ, Kafka, AWS, or Azure Service Bus set different [isolation prefixes](utilities.md#isolation-prefix), and each transport puts the prefix in front of the broker names it derives, so the environments do not receive each other's messages. Message names, storage, and dashboards keep the unprefixed names. The prefix does not separate messaging storage: give each environment its own database or schema. See [Host prefix](messaging/transports.md#host-prefix).

Tenant propagation and strict publishing are configured through `AddHeadlessTenancy(tenancy => tenancy.Messaging(...))`; `MessagingOptions.TenantContextRequired` reports the setting and has no public setter.

### Runtime behavior

Registers the messaging services, hosted processors, publishers, consumers, the middleware registries, the always-on dead-owner recovery service, the `messaging`, `messaging-broker`, and `messaging-consumers` readiness checks (`messaging-outboxes` when the host adds an outbox, and `messaging-broker-{name}` for each `AddTransport(name)`), and the `messaging` host manifest section. Messaging starts in the background after the host serves requests; the `messaging` check holds readiness until it has started. See [Operations](messaging/operations.md).

### Generated registration

The build registers a project's topics, its `[BusConsumer]` classes, and its `[QueueConsumer]` classes in the [module the project declares](core.md#generated-module). Any project that references `Headless.Messaging`, or only `Headless.Messaging.Abstractions`, can declare one with no other package.

- **Topics.** The module also registers the topics its project declares. A project that declares only topics needs a module too: add it on every host that publishes or consumes its messages. The rules `HA030`–`HA032` check the fields of one project ([HA030](diagnostics.md#ha030)), and `HA033` and `HA035` the topics and consumers of a whole host ([host checks](core.md#host-checks)).
- **One entry per message.** A class registers an entry for every `IConsume<T>`, `IConsumeBatch<T>`, and `IRespond<TRequest, TResponse>` it implements, with the attribute's identity, lane, `EveryInstance`, and a factory for its `FailurePolicy` type. The host builds the policy once per identity.
- **Construction.** Each attempt resolves the consumer class from the attempt's DI scope when the application registered it, and otherwise creates it with `ActivatorUtilities.CreateInstance<T>`. Only an instance the dispatcher created is disposed by it. A registered singleton consumer is shared by concurrent deliveries, so it must be thread-safe. Dispatch uses no reflection.
- **A host without messaging does not start.** `services.AddModule<Orders.OrdersModule>()` in a host that never calls `AddHeadlessMessaging` fails options validation at startup (`OptionsValidationException`), before any hosted service runs, and names every such module and the call to add. A module that declares only topics is the exception: it does nothing there. The host commands (`check`, `deploy`, `describe`) report it the same way and exit 1. The two calls may come in either order.
- **No module, no consumers.** In a project that declares no module, its topics and consumers are not registered and the rules below do not run.

### Consumer build rules

<a id="messaging-source-generator-diagnostics"></a>The build reports a mistake in a consumer class, or a request call that expects the wrong response type, as one of `HM001`–`HM015`. HM006 and HM014 are warnings; every other rule is an error. [Headless diagnostics](diagnostics.md#hm001) explains each one with the wrong code, the fix, and when suppressing it is fair. The module still holds every consumer no rule reports, or none for HM002, HM004, and HM009, so one broken consumer causes no second error where the host names the module.
