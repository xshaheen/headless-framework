---
domain: Messaging
packages:
---

# Publishing

> Part of [Messaging](../messaging.md). How a publish is stored, enlisted, scheduled, expired, addressed, and stamped with a tenant.

## Delivery Modes

Two questions decide how a publish behaves, and two different things answer them:

- **Durability** is `DeliveryMode`, an option. `Durable` (the default) stores the row first and the relay dispatches it. `Direct` sends straight to the transport and stores nothing.
- **Enlistment** is the receiver you call, not an option. `IBus` and `IQueue` never enlist: their rows are standalone and survive the caller's rollback, whatever unit of work is open. `unit.Outbox` always enlists: its row is written inside that unit's transaction and discarded with it.

No per-call value, per-type policy, or host default moves a publish from one receiver to the other. The framework resolves the path before any effect and throws rather than grant a weaker guarantee. Every throw below happens before any storage or transport effect.

| Receiver | A unit of work the storage can join | A unit of work the storage cannot join | No unit of work |
| --- | --- | --- | --- |
| `IBus` / `IQueue`, `Durable` (default) | Standalone durable row; the unit is never consulted | Standalone durable row | Standalone durable row, dispatched by the relay |
| `IBus` / `IQueue`, `Direct` | Straight to the transport, no storage | Same | Same |
| `unit.Outbox` (always durable) | Row inside the unit's transaction, dispatched after commit, discarded on rollback | **Throws** before any effect | Not reachable: the unit is the receiver |

### Choose the delivery mode

- **Precedence.** The per-call `PublishOptions.DeliveryMode` or `QueueOptions.DeliveryMode` wins. Then the per-type, per-lane policy declared on the contract: `m.Message<T>(...).OnBus(b => b.WithDeliveryMode(...))` or `.OnQueue(q => q.WithDeliveryMode(...))`. Then `MessagingOptions.DefaultDeliveryMode` (`Durable`). An unset per-call mode inherits, including omitted, `null`, metadata-only, and fluent options.
- **`Direct` rejects `Delay` and `ScheduledAt`**, because scheduling needs storage.
- **The default costs one storage write.** A `Durable` publish pays a storage write and a relay hop per message. For high-rate events that may be lost, opt out per type and lane with `.OnBus(b => b.WithDeliveryMode(DeliveryMode.Direct))` (or `.OnQueue(...)`), or per host with `DefaultDeliveryMode = DeliveryMode.Direct`. `Direct` gives up durability and atomicity and returns a receipt with no `StorageId`.
- **An enlisted publish consults none of these.** `OutboxOptions` carries no delivery mode, and `unit.Outbox` is `Durable` by construction. `Delay` and `ScheduledAt` still work on it.
- **Storage is mandatory.** A host with no storage fails startup validation.

### Publish atomically with your data

Use `unit.Outbox` when the message must commit or roll back with the application's own writes:

1. Install `Headless.Messaging.Storage.PostgreSql.EntityFramework` or `Headless.Messaging.Storage.SqlServer.EntityFramework`, and select `setup.UsePostgreSqlEntityFramework<TContext>()` or `setup.UseSqlServerEntityFramework<TContext>()`. The raw `UsePostgreSql(...)` and `UseSqlServer(...)` storages join a raw-ADO unit of work the same way.
2. Open the unit of work yourself: `factory.RunAsync(db, ...)` from `Headless.UnitOfWork.EntityFramework`, or the `RunAsync` overload of your provider. Only a consumer under the `Transactional` inbox guarantee already has one: `context.GetRequiredUnitOfWork()` (see [Publish from a consumer](storage.md#publish-from-a-consumer)).
3. Publish through that unit: `unit.Outbox.PublishAsync(...)` (Bus) or `unit.Outbox.EnqueueAsync(...)` (Queue).

An `IBus.PublishAsync` inside the same block still writes a standalone row that survives a rollback. A `HeadlessDbContext` save pipeline enlists its own unit around each `SaveChangesAsync()` for domain and integration events; a plain `DbContext` gets no such wrapping. The outbox is an atomicity guarantee for the write, not exactly-once delivery: delivery stays at-least-once, so consumers deduplicate by business key or message id.

`unit.Outbox` is an extension property on `IUnitOfWork` in the `Headless.UnitOfWork` namespace. It throws `InvalidOperationException` naming `AddHeadlessMessaging` when the host registered no messaging, and a completed or rolled-back unit refuses it.

**Verify:** in a test, `MessagingTestHarness.RunInUnitOfWorkAsync` publishes through `unit.Outbox`, and the recorded message has `RecordedMessage.IsEnlisted == true`; see [test-harness.md](test-harness.md#headlessmessagingtesting).

### Which units a storage can join

- **Relational storages** join only a unit whose live transaction is on the same database, judged by the same database-identity check the Jobs store uses (see [unit-of-work.md § Database identity](../unit-of-work.md#database-identity-and-several-databases)).
- **In-memory storage** joins any active unit, including a resource-less one from `IUnitOfWorkFactory.RunAsync(operation, ct)` (test hosts). The row waits on the unit and is stored only after the unit commits; a rollback publishes nothing.
- **Additional outboxes.** `unit.Outbox` writes to the outbox whose database matches the unit; see [storage.md § Additional outboxes](storage.md#additional-outboxes).
- **A refused enlistment throws** `Publishing 'OrderPlaced' cannot join the active unit of work ({Mismatch}): {detail}. {advice}`, for example when the unit exposes no relational resource for the messaging database, is on another database, has a completed transaction, or belongs to another provider. Only `unit.Outbox` can throw it: `IBus` and `IQueue` hand the storage no unit.
- **There is no startup gate for enlistment.** `IUnitOfWorkFactory` is always registered: `AddHeadlessMessaging`, `AddHeadlessJobs`, `AddHeadlessDbContextServices`, and the `Headless.UnitOfWork.*` setups all call the idempotent `AddUnitOfWork()`.

### Guard against autonomous publishes

No host-wide setting forbids an un-enlisted publish. Reading `unit.Outbox.PublishAsync(...)` at the call site proves enlistment. For a build-time guard, reference `Headless.UnitOfWork.Analyzers`: [HF2001](../unit-of-work.md#hf2001) reports an `IBus.PublishAsync` or `IQueue.EnqueueAsync` made while a unit of work is in scope, and its code fix rewrites the call to `unit.Outbox`. It is a suggestion by default; set `dotnet_diagnostic.HF2001.severity = error` in `.editorconfig` to fail the build (see [Severity and suppression](../unit-of-work.md#severity-and-suppression)).

HF2001 reports nothing where no unit is in scope. To forbid autonomous publishes in a whole assembly, ban the `IBus` and `IQueue` types with `Microsoft.CodeAnalysis.BannedApiAnalyzers` and a `BannedSymbols.txt` `AdditionalFiles` item that holds exactly:

```text
T:Headless.Messaging.IBus;Publish through unit.Outbox in this assembly — IBus never joins the transaction.
T:Headless.Messaging.IQueue;Enqueue through unit.Outbox in this assembly — IQueue never joins the transaction.
```

### Execution-strategy replay

- **Inside `factory.RunAsync(db, ...)`** a transient failure before the commit starts replays your whole block with a fresh transaction and unit. Once the commit has started, or after `IUnitOfWork.PreventRetry()`, the fault surfaces without a replay, so treat the commit outcome as unknown. The first attempt's row rolls back, and the replay publishes again. A `RunAsync` block that publishes through `unit.Outbox` stays retriable under `EnableRetryOnFailure`.
- **A `HeadlessDbContext` save that owns its unit** (no caller transaction) ends replay once any event handler returns. A `unit.Outbox` publish from a domain-event handler there calls `IUnitOfWork.PreventRetry()` before it writes, so that save surfaces its fault without replay. Retry it with a fresh context and aggregate graph.
- **Integration events an entity emitted** stay retriable: the save pipeline keeps and re-publishes them on a replayed attempt. A save that mixes emitted integration events and a `unit.Outbox` publish from a handler is not retriable. See [Headless.EntityFramework.Messaging](../orm.md#headlessentityframeworkmessaging).
- **A `SaveChangesAsync` inside your own block that dispatched domain or integration events** also ends replay, because it clears the aggregate's events.
- **`IUnitOfWork.OnCompleted` is savepoint-blind.** A registration made inside a savepoint that is later rolled back still runs when the outer transaction commits. Publish after the last partial rollback. See [Unit of Work](../unit-of-work.md).

### Hand-off after commit

Once a durable row is stored (the standalone write, or the unit's commit for `unit.Outbox`), the publish hands the message to this host's in-process sender so it goes out without waiting for the relay. The hand-off channel holds `Environment.ProcessorCount * 500` messages.

- When a burst fills the channel, the publish waits up to about 100 ms of real time for a slot. If none frees, it drops the hand-off and returns normally. The row is committed, so the relay sends it after `RetryPolicy.InitialDispatchGrace` (default 30 s) plus up to one retry poll (`RetryProcessor.BaseInterval`, default 60 s).
- The bound is per operation: a unit that commits N messages against a full channel waits about 100 ms in total, and `IUnitOfWork.CompleteAsync` returns after that wait.
- The publish's cancellation token does not cover this wait, because the publish already succeeded. A stopping host drops the hand-off at once.
- Delayed and scheduled publishes never wait. One due within two minutes goes to the scheduler queue when it has room; a later one stays in storage until the delayed processor claims it.

### Delivery telemetry

`headless.messaging.delivery.requested` and `headless.messaging.delivery.resolved` carry `durable` or `direct` only. The `headless-delivery-requested` and `headless-delivery-resolved` message headers carry the same values. Whether a row was written inside a transaction travels in the reserved `headless-delivery-enlisted` header as `"true"` or `"false"`. An absent header means unrecorded, never "not enlisted". `MessageView.IsEnlisted` is the monitoring projection and `RecordedMessage.IsEnlisted` exposes it to tests. Both are `bool?`: `true`, `false`, or `null` when the row records no answer. The dashboard does not show this field.

Jobs follows the same rule: `unit.Jobs` enlists and the injected `IJobScheduler` never does. See [Enlisted Enqueue](../jobs/atomic-enqueue.md#enlisted-enqueue-atomic-enqueue).

## Delivery deadline (`DeliverWithin`)

Set `MessageOptions.DeliverWithin` when a message is worthless after a period, such as a price quote, a one-time-code notification, or a cache invalidation for a short-lived key. Past the deadline the message is dropped instead of delivered, visibly. `PublishOptions`, `QueueOptions`, and `OutboxOptions` all carry it, and the builders have `WithDeliverWithin(TimeSpan?)`.

```csharp
await publisher.PublishAsync(message, new PublishOptions { DeliverWithin = TimeSpan.FromMinutes(2) }, cancellationToken);
await queue.EnqueueAsync(message, o => o.WithDeliverWithin(TimeSpan.FromSeconds(30)), cancellationToken);
```

When every publish of a message type needs a deadline, declare it once on the contract with `DeliverWithin(TimeSpan)`, so a call site that forgets the option still gets one:

```csharp
services.ConfigureMessaging(messaging =>
    messaging.Message<PriceChanged>("prices.changed", MessageLanes.Bus).DeliverWithin(TimeSpan.FromMinutes(2))
);
```

- **A per-call value wins over the contract default,** shorter or longer. A publish that sets no `DeliverWithin` uses the default on every active lane, outbox writes included. There is no per-call way to remove the default: pass a longer `DeliverWithin` instead.
- **The contract default obeys the same publish-time rules.** A non-positive default throws `ArgumentOutOfRangeException` when the contract is declared. A `Delay` or `ScheduledAt` due at or after the default deadline throws `ArgumentException` naming the contract's `DeliverWithin`, so a scheduled publish of such a message passes a longer per-call value.
- **Two declarations of one contract must agree on it.** Declarations that differ only in `DeliverWithin` fail as conflicting, like any other contract setting.

- **The deadline is absolute and stamped once.** The publisher's registered `TimeProvider` adds `DeliverWithin` to the time the publish builds its envelope (after publish middleware) and writes it as the reserved `headless-deliver-by` header (`Headers.DeliverBy`, UTC ISO 8601). Retries and redeliveries read that one instant; nothing extends it.
- **Validated at publish, before any side effect.** A non-positive `DeliverWithin` throws `ArgumentOutOfRangeException`. A `Delay` or `ScheduledAt` due at or after the deadline throws `ArgumentException`. A shorter delay is fine: the deadline counts from publish time.
- **Each side checks it on its own clock.** Clock skew shifts the window, so keep host clocks synchronized and leave headroom in short deadlines. An unreadable `headless-deliver-by` value (a foreign producer's) is ignored.

| Situation | Past the deadline |
| --- | --- |
| The relay reaches a stored published row: first dispatch, a delayed or scheduled row coming due, a persisted retry, or a crash-recovered attempt | Not sent. The row becomes terminal `Failed` with `MessageDeliverByExceededException` (`deliver_by_exceeded: ...`) in the stored envelope's `headless-exception` header. No retry. `OnTerminal` fires with `DeliveryDeadlineExpired`. Counted on `headless.messaging.send.expired`; logged at Information (EventId 4125) |
| `Direct` send | Not sent; the call still returns a receipt with the message id. No row, so no `OnTerminal`. Counted on `headless.messaging.send.expired`; logged (EventId 4128) |
| A competing consumer receives the delivery | Committed and dropped before receive middleware and inbox admission: no row, no handler, no `OnTerminal`, no circuit-breaker report. `headless.messaging.receive.outcomes` with `expired`; logged (EventId 4126) |
| An every-instance consumer receives the delivery | Committed and dropped. `receive.outcomes` `expired`, plus `headless.messaging.every_instance.deliveries` `dropped`; logged (EventId 4126). A rate-limited consumer checks again after its permit wait and drops the same way (EventId 4132) |
| A stored inbox row starts an attempt | The consumer does not run. The row becomes terminal `Failed`; `OnTerminal` fires with `DeliveryDeadlineExpired`; no circuit-breaker report. Counted on `headless.messaging.inbox.terminal` with outcome `FailedExpired`; logged (EventId 4127) |
| An operator force-reprocesses a received message | The replayed generation drops `headless-deliver-by` and runs: the operator works past the deadline on purpose |

- **Dropped rows are `Failed` with a reason**, not a separate status. Their `FailureFingerprint` is `v1:expired`. Requeuing a dropped published row does not deliver it, because the stored deadline still applies. To run a dropped received message anyway, force-reprocess it.
- **Native broker TTL.** RabbitMQ and Azure Service Bus receive the remaining time at send, so an unconsumed message expires inside the broker. The framework never sees a broker expiry, so watch the broker's own metrics. A Service Bus entity that dead-letters on expiry moves an expired message to its dead-letter subqueue. RabbitMQ expires a message only at the head of its queue, so behind a backlog the consumer check drops it. Kafka, Redis Streams, NATS JetStream, Amazon SQS, and the in-memory transport get no broker TTL; the relay and consumer checks still apply.
- **RabbitMQ with dead-lettering on sets no broker TTL.** When `QueueArguments.EnableDeadLettering` is on, an expired message would land in a `headless_dlq.` queue nothing reads, so the transport sends it without `expiration` and the consumer drops it when it reads it. See [rabbitmq.md](rabbitmq.md) for what that costs a queue nobody consumes.
- **Requests use their own deadline.** `RequestOptions` has no `DeliverWithin`, and a contract's `DeliverWithin` default does not apply to a request; see [request-reply.md § Deadlines](request-reply.md#deadlines-timeouts-and-clock-skew). A `DeliverWithin` that publish middleware sets on a request is ignored.

## Scheduling and revocation

- **`Delay` and `ScheduledAt` are mutually exclusive one-shot schedules.** Both need storage, so they work on every durable publish, enlisted or not, and `Direct` rejects them before any side effect. A delay must be positive; both resolve to UTC at microsecond precision (a delay below one microsecond counts as due now).
- **`ScheduledAt` accepts past instants.** Dispatch is best effort after the resolved not-before instant, with no upper latency bound.
- **Revoke with `IMessageRevoker.RevokeAsync`.** Keep `PublishReceipt.StorageId` and revoke after the publishing transaction commits. Outcomes:
  - `Revoked`: deletion won before the first dispatch attempt was reserved.
  - `NotFound`: no matching row in the configured storage.
  - `AttemptReserved`: dispatch, terminal, or retry state prevented deletion. It is not proof of delivery.
- Canceling the publish token cancels the request, not an accepted message. A storage without revocation support throws `NotSupportedException` naming the provider.
- **Revocation has no audit record and no tenant filter.** Authorize access to storage ids in your application.
- **Use Jobs for anything richer.** Keyed identity, replace, reschedule, tenant scoping, and transactional business deadlines belong to Jobs. See [Enlisted Enqueue (Atomic Enqueue)](../jobs/atomic-enqueue.md#enlisted-enqueue-atomic-enqueue).

Operators revoke or dispatch a scheduled row now, with an audit receipt, through `IScheduledDeliveryOperationsApi`; see [operations.md § Operator APIs](operations.md#operator-apis).

## Publish options and receipts

`IBus.PublishAsync` and `IQueue.EnqueueAsync` return `Task<PublishReceipt>`. Await the task to read it:

```csharp
var receipt = await publisher.PublishAsync(message, cancellationToken);
```

- `PublishReceipt.MessageId` is the resolved wire message id. `StorageId` is the durable row id, or `null` for `Direct` delivery.
- Publish middleware that suppresses the message before it is published returns both values `null`.
- A receipt from `unit.Outbox` is still subject to that unit's completion or rollback. No receipt implies that a consumer ran.
- Durable acceptance waits for storage, not for a consumer. Restart survival needs persistent storage.

### Options records and builders

Pass a `PublishOptions` or `QueueOptions` record before the cancellation token, or a builder callback:

```csharp
public sealed class OrderEvents(IBus bus)
{
    public Task PublishWithMetadataAsync(OrderPlaced message, string correlationId, CancellationToken cancellationToken)
    {
        return bus.PublishAsync(message, options => options
            .WithHeader("source", "checkout")
            .WithCorrelationId(correlationId), cancellationToken);
    }
}
```

- `PublishOptionsBuilder` and `QueueOptionsBuilder` (namespace `Headless.Messaging`) offer `WithHeader`, `WithHeaders`, `WithCorrelationId`, `WithCausationId`, `WithMessageId`, `WithTenantId`, `WithCulture`, `WithDelay`, `WithScheduledAt`, `WithDeliverWithin`, and `Build`. Set `DeliveryMode` and other advanced values on the record, or with `builder.Build() with { ... }`.
- A callback runs synchronously, exactly once, on a fresh builder. Async-void callbacks are unsupported. A throwing callback submits nothing.
- A builder supports sequential reuse, not concurrent mutation. Header input is copied on each call and on each `Build()`. Keys are ordinal and the last write wins.
- `Build()` leaves `DeliveryMode` `null`, so the publish inherits the policy. It does not validate; the publisher validates headers, tenancy, and positive delays (zero is invalid).
- Use the named arguments `options:` and `configure:` to make intent explicit when you pass `null` or `default`.

`IBus` and `IQueue` are singletons that never look for a unit of work, so any singleton or hosted service can take them directly. A custom `IBus` or `IQueue` implementation or test double returns a `PublishReceipt`.

## When a publish throws

A `Durable` `IBus.PublishAsync` or `IQueue.EnqueueAsync` writes its outbox row on the storage's own connection. When the database fails during that write, the call throws the driver's exception unchanged: an `NpgsqlException` on PostgreSQL or a `SqlException` on SQL Server, both `DbException`. A cancelled token throws `OperationCanceledException`. A `Direct` publish the transport refuses or cancels on its own throws `MessageSendFailedException`.

The exceptions Messaging defines derive from `MessagingException`: catch it to handle a messaging failure without naming each type. The database, cancellation, and argument errors above and your handler's own exceptions do not derive from it.

- **The exception does not tell you whether the row was written.** The database can commit the insert and then lose the reply. That publish throws the same exception type as a write that never reached the database, and its message is still delivered.
- **Retry with the same message id.** Set `MessageId` on `PublishOptions` or `QueueOptions` before the first attempt, from the business operation (for example `$"order-placed:{orderId}"`), and pass the same value on every retry. Without it, each attempt gets a fresh id, and nothing can tell the retry from a new message. A recurring job takes the id from its occurrence: see [Publish a message from a recurring job](../jobs/recurring.md#publish-a-message-from-a-recurring-job).
- **The outbox stores a retry as a second row.** It does not deduplicate on the message id, so a retry after a lost reply sends the message twice.
- **The consumer's inbox runs the handler once.** For a `[BusConsumer]` or `[QueueConsumer]` class on PostgreSQL or SQL Server storage, the second copy is admitted as a duplicate of the first, and the handler does not run again. This holds while the first copy's inbox row is retained: `InboxRetention`, 30 days by default (see [Tune](consumers.md#tune)).
- **Make these handlers idempotent by business key.** The handler can run twice for a runtime subscription, an every-instance Bus consumer, in-memory storage after a restart, a retry that arrives after the inbox row expired, and a retry with a different message id.
- **An enlisted publish fails with its unit.** `unit.Outbox` writes inside your transaction, so the exception comes from your own commit, and your writes share its unknown outcome. Retry the unit only when its writes are safe to repeat, and keep the message id.

```csharp
var options = new QueueOptions { MessageId = $"order-placed:{message.OrderId}" };

// A DbException does not say whether the row was written. Retrying with the same id is safe:
// the consumer's inbox admits the second copy as a duplicate.
await queue.EnqueueAsync(message, options, cancellationToken);
```

**Verify:** in an integration test, route the storage's connection through a proxy that drops the database's reply to the insert, retry the publish with the same `MessageId`, and assert that the consumer's handler ran once. The Published view of the dashboard shows both rows under one message id.

## Envelope, headers, and correlation

Every message carries framework headers: message id, message name, contract version, type, sent time, lane, root correlation id, optional causation id, and optional tenant id.

### Reserved and custom headers

- **Reserved names are rejected** in custom publish headers, `RequestOptions.Headers`, and provider contributions: `MessageId`, `ContractVersion`, `CorrelationId`, `CausationId`, `CorrelationSequence`, `CallbackName`, `MessageName`, `Type`, `SentTime`, `DelayTime`, `DeliverBy` (`headless-deliver-by`), `Intent`, `RequestId` (`headless-request-id`), `ReplyTo` (`headless-reply-to`), `RequestDeadline` (`headless-request-deadline`), `InReplyTo` (`headless-in-reply-to`), `ReplyStatus` (`headless-reply-status`), `TransportAddress` (`headless-transport-address`), `Culture` (`headless-culture`), and `UICulture` (`headless-ui-culture`), as named on the `Headers` class.
- **Never write `Headers.TenantId`, `Headers.Culture`, or `Headers.UICulture` directly.** Set `MessageOptions.TenantId`, `Culture`, or `UICulture` (or `.WithCulture(...)`), or rely on ambient propagation; see [Strict Publish Tenancy](#strict-publish-tenancy) and [Culture propagation](#culture-propagation).
- **A header name** must be 1 to 255 printable ASCII characters (`!` through `~`) other than `:`, which every transport can carry. Any other name throws `InvalidOperationException` at the publish call, so an outbox row never fails on every retry later.
- **Header values** reject control characters before publish, including explicit `MessageId`, `CorrelationId`, `CallbackName`, and `TenantId`.
- **`PublishOptions.MessageName`** follows the same validator as registered message names.
- **Contract version.** `Message<T>(name, lanes, version)` sets it (default `"1"`). `PublishOptions.ContractVersion` overrides it for one send. Consumers check it before deserialization and expose it as `ConsumeContext.ContractVersion`. A missing header reads as `"1"`, except on a `RawPayload()` lane, which fills in the contract's own version.

### Polymorphic payloads

The payload follows System.Text.Json's polymorphic rules, whichever contract you publish it under:

- **A listed subtype carries its discriminator.** A type that a `[JsonDerivedType]` base lists is written with a leading `$type` member, even when you publish it under its own contract. A consumer of the base reads the subtype back. A consumer of the subtype skips the member under the default options, but a reader that rejects unknown members, such as one on the internal JSON preset (`JsonConstants.CreateInternalJsonOptions()`), refuses it.
- **An unlisted subtype cannot be published.** When a type's base class or interface carries `[JsonDerivedType]` but does not list that type, `PublishAsync` and `EnqueueAsync` throw `NotSupportedException`, and a responder that returns it faults the call with `response_not_sent`. List the type on the base, or remove the attribute from the base.

### Correlation and causation

1. `PublishOptions.CorrelationId` wins.
2. Otherwise the contract's `CorrelateBy(...)` selector runs on the payload.
3. Otherwise a publish inside a consumer keeps the ambient `ConsumeContext.CorrelationId`. A consumed correlation id that is longer than 200 characters or contains a control character is skipped, so the publish starts its own correlation instead of failing. The jobs, domain events, and audit rows the consumer creates do not inherit such an id either.
4. Otherwise a publish inside a running job keeps the job's correlation id (`CausalScope`), unless that id contains a control character.
5. Otherwise the message id becomes the root correlation id.

`PublishOptions.CausationId` sets the immediate parent. Otherwise a publish inside a consumer uses that consumer's message id, and a publish inside a running job uses the job's run id. Consumers read it from `ConsumeContext.CausationId`.

An explicit or selector correlation id, or an explicit causation id, longer than 200 characters (`CausalScope.IdMaxLength`) throws `ArgumentOutOfRangeException` at publish. One that contains a control character throws `InvalidOperationException`.

`MessageOptions.SuppressAmbientBusinessContext = true` turns off the ambient correlation, causation, tenant, and culture defaults, the running job's included, so a forwarder can replay a captured snapshot. Explicit options and the contract's selector still apply, and trace propagation is unchanged.

### Culture propagation

By default (`MessagingOptions.PropagateCulture = true`), every publish stamps the ambient `CultureInfo.CurrentCulture` and `CultureInfo.CurrentUICulture` into the reserved `headless-culture` (`Headers.Culture`) and `headless-ui-culture` (`Headers.UICulture`) headers, and every consumer, request-reply responder, callback, retry, and `OnTerminal` handler runs inside a `CultureHelper.Use(...)` scope restored from those headers.

- **Explicit overrides.** Set `Culture` and `UICulture` on `PublishOptions`, `QueueOptions`, `OutboxOptions`, or `RequestOptions`, or call `.WithCulture(culture, uiCulture)` on `PublishOptionsBuilder` or `QueueOptionsBuilder`. Setting `Culture` alone (`UICulture` omitted) applies that culture to both formatting and UI culture. Setting `UICulture` alone keeps the ambient formatting culture when propagation is enabled. Explicit values still apply when `PropagateCulture` is `false`.
- **When ambient capture is skipped.** System messages (`IsSystemMessage = true`), `SuppressAmbientBusinessContext = true`, `PropagateCulture = false`, and `CultureInfo.InvariantCulture` (empty name) do not stamp ambient culture headers. Neither does an ambient culture that `CultureHelper.IsValidCultureCode` refuses, such as `ar-SA-u-ca-gregory`.
- **Validation.** Explicit culture tags are validated strictly at publish with `CultureHelper.TryGetCultureInfo` (recognized BCP-47 tags up to `MessageOptions.CultureMaxLength`, 128 characters); invalid tags throw `ArgumentException`. On consume, invalid wire header values log a warning (EventId 4160) and leave the host default culture untouched.
- **Batch consumers.** Batches stay grouped by `(consumer, message type, tenant)` and are not split by culture. Read `Culture` and `UICulture` on each member `ConsumeContext` and wrap per-item work with `CultureHelper.Use(...)` when needed.
- **Dashboard.** The Messaging dashboard message inspector displays `Culture` and `UI culture` under Identity whenever those headers are recorded (including when headers and body are withheld under a payload policy).

### Transport address

`ConsumeContext.TransportAddress` is the native address a delivery arrived on: the NATS subject (shard token included), the Kafka topic, the RabbitMQ routing key, the Azure Service Bus entity path, the Amazon SQS queue URL, or the Redis stream key. It is `null` on the in-memory transport. Read routing tokens such as a tenant or run id from it, not from the payload. The consumer client stamps it on receipt and overwrites any wire value, so a producer cannot choose it, and a retry from storage sees the original address.

### Callbacks

Set `CallbackName` on `PublishOptions` or `QueueOptions` to have the consumer publish a response with `SetResponse<TResponse>`. The response always goes out as a durable Bus publish, including for a Queue-originated message. It keeps the consumed message's correlation id when that id has at most 200 characters and no control character, and falls back to the consumed message's own id otherwise. A callback is fire-and-forget and at-least-once, so response consumers must be idempotent, and a Bus request that fans out gets one response per subscriber. When the caller must wait for the answer, use [request/reply](request-reply.md#requestreply).

## Strict Publish Tenancy

Strict publish tenancy makes every publish resolve a tenant. It is off by default. Turn it on, together with tenant propagation, through the root tenancy setup:

```csharp
builder.AddHeadlessTenancy(tenancy =>
    tenancy
        .Http(http => http.ResolveFromClaims()) // the ambient tenant that propagation captures
        .Messaging(messaging => messaging.PropagateTenant().RequireTenantOnPublish())
);
```

Configure transport and storage with `AddHeadlessMessaging(...)`, and tenancy only through `AddHeadlessTenancy(...)`. `MessagingOptions.TenantContextRequired` reports the setting and has no public setter.

A guarded publish resolves its tenant in this order:

1. `PublishOptions.TenantId` when set.
2. Otherwise the ambient `ICurrentTenant.Id`, unless `SuppressAmbientBusinessContext` is set.
3. Otherwise the publish throws `Headless.MultiTenancy.MissingTenantContextException`, unless it is a system message.

`MissingTenantContextException` derives from `ForbiddenException`, not `InvalidOperationException`, so an endpoint answers it with 403. Declare `FailOn<MissingTenantContextException>()` to stop retries. A raw `headless-tenant-id` header written without `TenantId` throws `InvalidOperationException` whether or not strict tenancy is on, so turning the setting on cannot bypass that check.

**System messages.** `MessageOptions.IsSystemMessage = true` lets a publish with no explicit and no ambient tenant go out tenantless instead of throwing. It never removes a resolved tenant, and a system message that sets `SuppressAmbientBusinessContext` while an ambient tenant exists is still rejected. The framework sets it on its own messages (cache invalidations, lock release signals, and settings, features, and permissions change announcements). Leave it unset on application messages. It mirrors `JobOptions.IsSystemJob`.

**Background workers** have no ambient HTTP tenant. Pass the tenant explicitly, or scope it:

```csharp
// Option A: pass the tenant explicitly
await publisher.PublishAsync(message, new PublishOptions { TenantId = tenantId }, cancellationToken);

// Option B: scope the AsyncLocal accessor before publishing
using (currentTenant.Change(tenantId))
{
    await publisher.PublishAsync(message, cancellationToken);
}
```

**Verify:** a test that publishes with no tenant asserts `MissingTenantContextException`. See [multi-tenancy.md § Message Consumers](../multi-tenancy/background-work.md) for the trust boundary, and [middleware.md § Tenant propagation](middleware.md#tenant-propagation) for the consume side.
