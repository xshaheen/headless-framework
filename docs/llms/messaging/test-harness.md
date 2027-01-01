---
domain: Messaging
packages: Messaging.Testing
---

# Messaging test harness

> Part of [Messaging](../messaging.md). Assert published, consumed, and failed messages in application tests, with no broker.

## Headless.Messaging.Testing

`MessagingTestHarness` records messages at the Bus and Queue transport layer over the in-memory transport. Use it in application tests that assert what was published or consumed. For the shared test base classes and Testcontainers fixtures, see [testing.md](../testing.md).

### Setup

```bash
dotnet add package Headless.Messaging.Testing
```

Choose an entry point:

- **`services.AddMessagingTestHarness()`** decorates an existing host's messaging registrations (a `WebApplicationFactory`, an `IHost`). Call it after `AddHeadlessMessaging(...)`.
- **`services.AddMessagingStateObserver()`** registers a transport-agnostic `MessageStateObserver` that observes post-commit outbox and inbox transitions (`WaitForOutboxStatusAsync`, `WaitForInboxCommittedAsync`, `WaitForInboxStatusAsync`) over **any** transport (RabbitMQ, Kafka, Redis, Amazon SQS, Azure Service Bus, NATS, or in-memory) and any storage, without replacing the host's broker or disabling parallelism. Use it in real-broker integration tests that need deterministic storage settlement waits without polling outbox or inbox tables.
- **`MessagingTestHarness.CreateAsync(...)`** builds and owns a standalone test `ServiceProvider`. Dispose the harness after each test.
- **`services.ReplaceMessagingTransportWithInMemory()`** swaps the broker transport an application registered (RabbitMQ, Kafka, Amazon SQS, Azure Service Bus, NATS, Redis, or a custom `IMessagesOptionsExtension`) for the in-memory transport, so the application's own registration runs without a broker. Each [named transport](transports.md#named-transports) becomes a named in-memory transport of its own, so routing stays as in production, and `AddMessagingTestHarness()` records publishes through every transport. Call it after `AddHeadlessMessaging` and before `AddMessagingTestHarness()`. The swapped transport declares the `Messaging.InMemoryTransport` [development-only rule](../utilities.md#development-only-rules), so run that host as `Development`, the `WebApplicationFactory` default, or `Test`.

Consumers under test register as in production: attribute-declared classes and `services.AddModule<…>()`.

```csharp
using AwesomeAssertions;

services.AddMessagingTestHarness();

var harness = provider.GetRequiredService<MessagingTestHarness>();
await harness.WaitForPublishedAsync<OrderPlaced>(TimeSpan.FromSeconds(5));

// Shared harness: wait for in-flight store-first work, then clear observations and storage.
await harness.ResetAsync();

// Enlisted publish: completing the unit of work dispatches the captured message;
// a throwing delegate rolls it back and nothing is recorded.
await harness.RunInUnitOfWorkAsync(async (sp, unit) =>
{
    await unit.Outbox.PublishAsync(OrderTopics.Placed, new OrderPlaced(Guid.NewGuid()));
});

var recorded = await harness.WaitForPublishedAsync<OrderPlaced>(TimeSpan.FromSeconds(5));
recorded.ResolvedDeliveryMode.Should().Be(DeliveryMode.Durable);
recorded.IsEnlisted.Should().BeTrue();
```

To test an application whose `Program` registers a broker, replace its transport in the test host. With `WebApplicationFactory<Program>`, register both calls inside `ConfigureTestServices`, which runs after the application's registrations:

```csharp
// Inside builder.ConfigureTestServices(services => { ... }) of a WebApplicationFactory<Program>:
services.ReplaceMessagingTransportWithInMemory().AddMessagingTestHarness();

// After the factory has started the host:
await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(cancellationToken);

var harness = provider.GetRequiredService<MessagingTestHarness>();
await harness.WaitForConsumedAsync<OrderPlaced>(TimeSpan.FromSeconds(5), cancellationToken);
```

**Verify:** a `WaitForPublishedAsync<T>` or `WaitForConsumedAsync<T>` call returns a `RecordedMessage`. When nothing matches in time, it throws `MessageObservationTimeoutException`.

### API

- **Waits.** `WaitForPublishedAsync<T>(...)`, `WaitForConsumedAsync<T>(...)`, `WaitForFaultedAsync<T>(...)`, and `WaitForTerminalAsync<T>(...)` return once a match arrives, or throw `MessageObservationTimeoutException` when the timeout passes. Overloads take a payload predicate. `WaitForPublishedAsync<T>(MessageLane.Bus)` or `MessageLane.Queue` tells apart identical payloads sent on the two lanes. The `timeout` parameter defaults to `MessagingTestHarness.DefaultTimeout` (5 seconds).
- **Post-commit storage settlement waits.** `WaitForInboxCommittedAsync<T>(...)`, `WaitForInboxStatusAsync<T>(StatusName, ...)`, and `WaitForOutboxStatusAsync<T>(StatusName, ...)` return a `RecordedStorageTransition` signaled **after** the outbox or inbox status update commits in storage. In transactional inbox mode (`InboxGuarantee.Transactional`), `WaitForInboxCommittedAsync<T>` signals strictly after the database transaction (both consumer-written rows and the `Succeeded` inbox completion) commits, whereas `WaitForConsumedAsync<T>` signals as soon as the consume pipeline returns before commit. Each method supports the same default, payload-predicate, and `MessageLane` overloads, and throws `MessageObservationTimeoutException` (with `ExpectedStatus` and `ObservedTransitions`) on timeout. Snapshots are exposed on `OutboxTransitions` and `InboxTransitions` and cleared by `ResetAsync()`.
- **A returned error records as `Faulted`.** `RecordedMessage.Exception` is then the exception the error throws, such as a `ConflictException`, for one message of a batch too.
- **`RecordedMessage`.** `RequestedDeliveryMode` and `ResolvedDeliveryMode` report what was asked for and what ran. `IsEnlisted` (`bool?`) reports whether the row was written inside a unit of work.
- **`RecordedStorageTransition`.** Carries `StorageId`, `Direction` (`MessageType.Publish` or `MessageType.Subscribe`), `Status` (`StatusName`), `IsTerminal`, `Retries`, `InlineAttempts`, `ExceptionInfo`, and the deserialized payload and headers.
- **`RunInUnitOfWorkAsync(...)`** creates a service scope, begins a resource-less unit of work on it, and passes the delegate both that scope's `IServiceProvider` and the `IUnitOfWork` (`Func<IServiceProvider, IUnitOfWork, Task>`, plus a `Task<TResult>` overload). Publish through the unit's `Outbox` inside the delegate to test an enlisted publish against a real commit or rollback. A delegate that returns a failed `Result` or `Result<T>` rolls the unit back, as `RunAsync` does.
- **`ResetAsync()`** drains in-flight publish and consume work, then clears a shared harness. It flushes open batches first, as `FlushBatchesAsync()` does. `ResetAsync(MessagingHarnessResetOptions, cancellationToken)` takes the same reset with options: `Timeout` (`null` means `DefaultTimeout`) and `StorageWait`, which selects the stored rows it waits on. `StorageWaitScope.All`, the default and the behavior of `ResetAsync()`, waits on every row in the storage. `StorageWaitScope.ThisHost` waits only on rows this host stored or picked up. See [Share a database across hosts](#share-a-database-across-hosts).
- **`FlushBatchesAsync(timeout, cancellationToken)`** closes every batch a [batch consumer](consumers.md#batch-consumers) is still gathering, hands it to its consumer, and waits for the batches and in-flight work to settle. Pass `StorageWaitScope.ThisHost` as the first argument to limit the storage wait to this host. See [Test batch consumers](#test-batch-consumers).
- **`IServiceProvider.ResetMessagingHarnessAsync()`** resets the registered harness and completes immediately when there is none. It defaults to `StorageWaitScope.All`. Pass `StorageWaitScope.ThisHost` when the host shares its database with other hosts.
- **`TestConsumer<T>`** captures consume contexts with no handler logic. It is generic and carries no consumer attribute, so no generated module registers it. Attach it as a runtime subscription: `subscriber.SubscribeAsync(OrderTopics.Placed, (context, _, ct) => testConsumer.ConsumeAsync(context, ct), new RuntimeSubscriptionOptions { HandlerId = "tests.order-placed" })`.

### Rules and behavior

- **In-memory transport only.** `AddMessagingTestHarness()` and `MessagingTestHarness.CreateAsync(...)` throw `InvalidOperationException` naming the registered transport when it is a broker or a custom transport, so a test never silently needs a reachable broker. Storage is not checked beyond being registered: keep the application's database (for example in a Testcontainers fixture), or use `setup.UseInMemoryStorage()`.
- **Join the bootstrap before the first publish.** In a generic or web host, messaging bootstraps in a background service, so the host's `StartAsync` returns before bootstrap finishes and does not surface its failure. Call `await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(cancellationToken)`, which waits for the running bootstrap and rethrows its failure. Stopping the host while messaging still starts is not a failure: the host stops cleanly, and the waiting call returns with `IsStarted` still `false` or throws `OperationCanceledException`. A processor that fails to start still fails the host.
- **Store-first, like production.** `MessagingOptions.DefaultDeliveryMode` stays `Durable`. `PublishAsync` returns once the row is in storage, and the send, the `Published` record, and consumption follow on dispatcher threads. Assert through `WaitFor*`, never by reading the collections right after a publish.
- **Order of records.** For any one message, `Published` is always observable before `Consumed` or `Faulted`, so reading `harness.Published` after `WaitForConsumedAsync` is safe.
- **`ResetAsync()`** flushes open batches, then waits until no published row is `Scheduled` or `Queued`, no received row is `Scheduled`, and the in-memory transport holds no message a running consumer has not stored yet, so a message published just before the reset runs before it returns. It then drops transport messages still pending and clears observations. A paused consumer, such as one whose circuit is open, does not hold the reset: the reset drops the messages it holds instead of waiting on them. A message that a consumer rejected for a later redelivery, before the reset or during its wait, is dropped: it does not run again, and the reset does not wait for it. It waits the same way on every storage, the application's database included. It clears stored rows only on in-memory storage. A relational store keeps them. A publish delayed by more than a minute is not awaited and still fires when due. When the wait outlives its timeout, it throws `TimeoutException` naming the messages still in flight. A timed-out reset or flush can spend up to 5 additional seconds reading storage to name what is in flight.
- **A reset that times out still drops queued transport messages.** Before it throws `TimeoutException`, or rethrows a cancellation, the reset drops every in-memory transport message no consumer has started, including one queued behind a consumer that is still running. A best-effort reset can therefore catch the `TimeoutException` and move on, for example to truncate a shared database, and no queued delivery runs afterwards against the emptied tables. A message a consumer is already running still finishes. The timed-out reset clears neither observations nor stored rows.
- **Scope the reset to this host when hosts share a database.** By default the reset counts every row in the storage tables. A row that another host, or an earlier test that ended mid-consume, left `Scheduled` holds every later reset until it times out. When a host variant a test disposed, a host that ran seeders, or a tool host writes to the same database, reset with `StorageWait = StorageWaitScope.ThisHost` (see [Share a database across hosts](#share-a-database-across-hosts)). Otherwise give each harness a database or schema of its own.
- **Commit or roll back your own transaction before you reset.** The reset waits for a consumer's inbox commit in progress on every engine. On SQL Server without `READ_COMMITTED_SNAPSHOT`, it also waits for any messaging row an open transaction has written, so a reset called while the test's own transaction holds one times out.
- **Reset the harness before the database.** Call `ResetMessagingHarnessAsync()` before a database reset such as `ResetDatabaseAsync()`. A database reset that runs first deletes the outbox and inbox rows the wait reads, so the wait returns while consumers are still running.
- **Enlistment comes only from the unit passed to the delegate.** In-memory storage is the one storage that joins a resource-less unit (see [Delivery Modes](publishing.md#delivery-modes)), so `unit.Outbox` publishes inside `RunInUnitOfWorkAsync` are captured on the unit. Completion stores them and hands them to the dispatcher. An exception from the delegate rolls the unit back, discards the rows, and records nothing. Each call opens its own scope and unit: a nested call is a second unit. `harness.Publisher`, `harness.Queue`, and `IBus`/`IQueue` resolved anywhere are autonomous, so their publishes are standalone durable writes that survive a rollback, even inside the delegate.
- **A test's own message needs a topic too.** Declare it in a `static readonly` field of the test project, or build one for a single test with `SignalTopic.FromRuntimeName<T>(name)` or `CommittedTopic.FromRuntimeName<T>(name)`.
- **Unit of work registration.** `AddHeadlessMessaging(...)` registers the unit of work, so any host with messaging resolves a real `IUnitOfWorkFactory`. The harness entry points register nothing extra for it.
- **Deterministic dispatch.** Transport parallelism is off inside the harness.
- **A rehearsed consumer is recorded once.** On a relational storage, a host in `Development` or `Test` [runs each consumer twice per attempt](storage.md#rehearsal-of-a-consumer). `Consumed` records only the second run, so `WaitForConsumedAsync<T>` never returns before it. A first run that throws is the attempt's outcome and is recorded in `Faulted`. A first run that returns but whose writes the database then refuses is recorded in neither, and its retry is. The consumer's own code still runs twice: a counter, a fake sender, or a substitute it calls sees two calls. In-memory storage and a runtime subscription, such as one that attaches a `TestConsumer<T>`, never rehearse.

### Wait for one consumer's inbox commit

When several consumers handle a published message, each has its own inbox row. Use the registered consumer identity to wait for the row your assertion depends on. The wait compares the identity ordinally against `Headers.ConsumerIdentity`. You can also filter by payload to distinguish several messages handled by that consumer.

```csharp
var harness = provider.GetRequiredService<MessagingTestHarness>();
var orderId = Guid.NewGuid();
await harness.RunInUnitOfWorkAsync(
    (_, unit) => unit.Outbox.PublishAsync(OrderTopics.Placed, new OrderPlaced(orderId), cancellationToken)
);

await harness.WaitForInboxCommittedAsync<OrderPlaced>(
    consumerIdentity: "orders.ship-on-placed",
    predicate: order => order.OrderId == orderId,
    cancellationToken: cancellationToken
);
```

Use the same `consumerIdentity` argument with `WaitForInboxStatusAsync<T>` to wait for another persisted status. Both overloads are also available on `MessageStateObserver` for tests that keep their broker.

### Seed and inspect storage

Use `harness.Storage` with the in-memory, PostgreSQL or SQL Server store, including the EF Core registrations. To keep a real broker, call `services.AddMessagingStorageInspector()` and resolve `MessagingStorageInspector` without the harness. The inspector reads the primary store. Use an isolated test database because the raw envelopes may contain sensitive data.

```csharp
using AwesomeAssertions;

var inspector = provider.GetRequiredService<MessagingStorageInspector>();
var seed = await inspector.SeedOutboxAsync(
    OrderTopics.Placed,
    new OrderPlaced(Guid.NewGuid()),
    new OutboxSeedOptions { AddedAt = DateTimeOffset.UnixEpoch, Hold = true },
    cancellationToken
);
var row = (await inspector.GetPublishedAsync(seed.MessageId, cancellationToken)).Single();
row.Status.Should().Be(StatusName.Scheduled);
row.NextRetryAt.Should().BeNull();
```

**Verify:** the held row counts towards backlog age and retry pickup leaves it alone. To test recovery, omit `Hold`. Pickup can claim the row at `NextRetryAt`, which defaults to `AddedAt` or the store's insertion time. Explicit times are truncated to UTC microseconds. Seeding uses the message mapping and storage serializer and skips publish middleware and immediate dispatch.

Both reads match the exact message id across retained versions. Use `GetReceivedAsync(messageId, cancellationToken)` after an inbox commit to inspect `Content` by `ConsumerIdentity`. After a replay, the current generation's `ReplayParentIncarnationId` matches its parent's `IncarnationId`. Rows without an inbox generation have null lineage fields.

A held seed stays scheduled indefinitely. Delete it with `IDataStorage.DeletePublishedMessageAsync(seed.StorageId, cancellationToken)` before an all-storage reset, or use `StorageWaitScope.ThisHost` to ignore seeds the host never picked up.

### Fail an outbox write

Register callbacks before building the test host. They run on the built-in stores with any transport, including additional relational outboxes. A direct send bypasses storage.

```csharp
services.AddMessagingStorageInterceptor(afterStore: write =>
{
    if (write.Transaction is not null && string.Equals(write.MessageName, "orders.placed", StringComparison.Ordinal))
    {
        throw new System.IO.IOException("Simulated outbox failure");
    }
});
```

**Verify:** publish through `unit.Outbox` in a matching database transaction. Let the exception abort the unit, then check that neither the business change nor the published row persisted.

Use `beforeStore` to prevent insertion. Use `afterStore` to observe a successful insert before the caller commits. Throwing after a standalone write leaves the row stored. In-memory enlistment calls `afterStore` after buffering, before the unit completes. A batch calls every before callback before writing and the after callbacks only after the batch succeeds. Callbacks run synchronously, can overlap across calls and propagate exceptions. The last registration wins. Never dispose or complete the callback's transaction.

### Share a database across hosts

A suite often runs several hosts against one relational database: a host variant one test builds and disposes, a host that provisions the schema and runs seeders, a tool host. Such a host can store a row and stop before its own dispatcher settles it. The shared host picks that row up only through its retry pickup, after the dispatch grace, which a frozen `FakeTimeProvider` never reaches. With the default scope, every later reset waits on that row and throws `TimeoutException` naming it, before the database reset that would delete it runs.

Reset the shared host with `StorageWaitScope.ThisHost` before resetting the database. Pass the same scope when a test needs to flush batches in that host:

```csharp
await provider.ResetMessagingHarnessAsync(StorageWaitScope.ThisHost, cancellationToken);

var harness = provider.GetRequiredService<MessagingTestHarness>();
await harness.FlushBatchesAsync(
    StorageWaitScope.ThisHost,
    cancellationToken: cancellationToken
);
```

- **What still holds the reset.** A publish this host stored, a message its consumer took in or is still running, a row its retry or delayed pickup took over, a batch still gathering, and a message in the in-memory transport. A reset that outlives its timeout throws `TimeoutException` naming only those rows.
- **What no longer holds it.** A row another host stored that this host never took on. The reset does not delete it from a relational store, and this host's retry pickup can still run it later, as in production.
- **Locks still count.** On SQL Server without `READ_COMMITTED_SNAPSHOT`, a row any host's open transaction has written still holds the reset, because the wait cannot read past it.
- **Tracking across tests.** A publish rolled back by its unit of work is forgotten immediately. A successful scoped reset forgets tracked rows that settled elsewhere or were deleted. Pending delayed publishes on relational storage keep their association with the host.

**Verify:** with a row another host stored as `Scheduled` and abandoned, `ResetAsync()` throws `TimeoutException` naming it, and the `ThisHost` reset returns before its timeout.

### Test batch consumers

A batch consumer gathers messages until its batch is full or its `maxWait` passes on the host `TimeProvider`. A test whose host clock is frozen, such as a `FakeTimeProvider` that the test never advances, never reaches that wait. Call `FlushBatchesAsync()` to close every open batch at once, then assert each message as for any consumer:

```csharp
using AwesomeAssertions;

var harness = provider.GetRequiredService<MessagingTestHarness>();
var queue = provider.GetRequiredService<IQueue>();

await queue.EnqueueAsync(PriceTopics.Changed, new PriceChanged("sku-1"), cancellationToken);
await queue.EnqueueAsync(PriceTopics.Changed, new PriceChanged("sku-2"), cancellationToken);

// Closes the open batch as if its maximum wait had passed, and waits for it to run.
await harness.FlushBatchesAsync(cancellationToken: cancellationToken);

var consumed = await harness.WaitForConsumedAsync<PriceChanged>(TimeSpan.FromSeconds(5), cancellationToken);
consumed.Should().NotBeNull();
```

- **One observation per message.** Each message of a batch records `Consumed` on its own, so `WaitForConsumedAsync<T>` returns per message, not per batch.
- **Failures.** A message the handler passed to `Fail` records `Faulted` with that exception. A handler that throws records every message of the batch `Faulted` with what it threw. Each attempt records again, so a batch that retries records once per attempt.
- **What a flush waits for.** `FlushBatchesAsync` also flushes messages that reach a batch consumer while it waits, and returns once no received row is in flight and the in-memory transport holds no message that a consumer has not stored yet, so a message published just before the call is not left behind. It reads the rows the same way on every storage, the application's database included. A message waiting on a paused consumer, such as one whose circuit is open, holds the flush until its timeout. A message that a consumer rejected for a later redelivery is not awaited. It throws `TimeoutException` when they do not settle within `timeout` (default `MessagingTestHarness.DefaultTimeout`), and `InvalidOperationException` at once when the host replaced `IDispatcher`, because the harness then cannot reach the batches. Advance the host `TimeProvider` past `maxWait` instead on such a host.
- **`ResetAsync()` flushes first.** Buffered batch messages would otherwise wait out `maxWait` on a frozen clock, so a reset flushes open batches before it waits for in-flight work, and keeps flushing while it waits.
- **Completion reason.** A flushed batch closes as if its wait had passed, so its span carries `headless.messaging.batch.completion` = `time`.

### Replacing the transport

`ReplaceMessagingTransportWithInMemory()` removes exactly what the transport's `setup.Use…()` call registered: its transports, consumer client factory, connection pools, capability declaration, options with their start-time validators, processing servers, and health checks (such as `messaging-nats`). It keeps the shared infrastructure, then registers what `setup.UseInMemory()` registers. Consumers, contracts, storage, and the rest of the application's registration are unchanged.

- A host already on the in-memory transport is left as is, so a second call does nothing.
- It throws `InvalidOperationException` when `AddHeadlessMessaging` has not run, when `AddMessagingTestHarness()` already ran, or when a transport was added straight to the service collection instead of through its `setup.Use…()` call.
- The in-memory transport maps no routing affinity. A message that calls `RequireRoutingAffinity()`, as Kafka partition-keyed contracts do, fails startup after the swap with a `MessagingConfigurationException` naming the message, its lane, and the replaced transport. Test such messages against the real broker. A keyed publish without that requirement works, and a consumer tuned `Sequential()` orders by the key as on a broker.

### Step through failure waits

Messaging runs the waits that ride out an unresponsive store or broker on a back-off clock, registered apart from the app clock under `MessagingOptions.BackoffClockServiceKey`. `AddHeadlessMessaging` registers `TimeProvider.System` there, so these waits keep real time when the app registers a `FakeTimeProvider`. They are the in-process inbox admission retries, the in-memory transport's redelivery delay and shutdown drain, the timeout around each lease renewal, the 100 ms wait of a committed publish for room in a full publish channel, `TransportPublishTimeout` (on durable, Direct, and reply sends), `RetryPolicy.OnTerminalTimeout`, `SubscriptionEstablishedTimeout`, the core waits that `ShutdownTimeout` bounds, the RabbitMQ handler drain, and the deletion of Azure Service Bus every-instance subscriptions. The handler drains of the other broker transports always run in real time.

A host whose app clock is a fake that nobody advances therefore still stops and disposes within `ShutdownTimeout`. The waits between in-process publish retries do run on the app clock, and stopping or disposing the host ends them.

To step through them without sleeping, register your own clock under that key, before or after `AddHeadlessMessaging`, and advance it:

```csharp
using Microsoft.Extensions.Time.Testing;

var backoffClock = new FakeTimeProvider();
services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, backoffClock);
```

- Use the app clock's `FakeTimeProvider` or a separate one. A separate one steps a failure wait without moving due times, leases, or retention.
- `ResetAsync()` polls on the system clock regardless.
- The default `IConsumerClient.RejectAsync(sender, redeliveryDelay, ...)` hold, which a broker transport without a native delay uses, always waits real time.
- Production hosts leave the key alone.
