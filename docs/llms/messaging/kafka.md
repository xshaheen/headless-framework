---
domain: Messaging
packages: Messaging.Kafka
---

# Kafka transport

> Part of [Messaging](../messaging.md). The `Headless.Messaging.Kafka` transport: Queue lane only, deploy-time topics through `resources provision`, partition keys, offset commits, rebalances, and the consumer lag metric.

## Headless.Messaging.Kafka

Use Kafka for ordered partitions and high-throughput streams. Kafka carries only the Queue lane. The deployment creates its topics with [resources provision](../utilities.md#resource-provisioning). The running host checks them.

With Kafka as the default transport, declare `MessageLanes.Queue` for work items. Shared `MessageLanes.Both` contracts can use Queue. An explicit Bus-only declaration or a host restriction to Bus fails startup even without a consumer. Adding a named Bus transport does not satisfy the default transport check.

With Kafka as the default, Settings, Features and Permissions skip their four optional Bus announcements (`SettingChangedMessage`, `FeatureChangedMessage`, `PermissionGrantChangedMessage` and `DynamicPermissionDefinitionsChanged`). They create no topics, appear nowhere in `describe` and send nothing, even with a named Bus transport. Consumers bound to that named transport can receive messages from other publishers.

A Bus consumer on the default transport, including `AddSettingsSnapshot<T>`, still fails startup. The same applies to explicit Bus-only declarations of those announcements, hybrid-cache invalidation and distributed-lock release signals.

A Bus consumer bound to Kafka fails startup. A publish through a Kafka-backed `IBus` fails when attempted.

### Setup

```bash
dotnet add package Headless.Messaging.Kafka
```

```csharp
using Confluent.Kafka;
using Headless.Hosting;

setup.UseKafka(options => options.Servers = "localhost:9092");

setup.Tune(PlaceOrderWorker.Identity, consumer =>
    consumer.UseKafka(kafka => kafka.WithIsolationLevel(IsolationLevel.ReadCommitted))
);

// In the Orders module:
services.AddModule<Orders.OrdersModule>();
services.ConfigureMessaging(messaging =>
    messaging
        .Message(OrderTopics.Place, MessageLanes.Queue)
        .OnQueue(queue => queue.UseKafka(kafka => kafka.PartitionBy(order => order.CustomerId.ToString())))
);

public static class OrderTopics
{
    public static readonly CommittedTopic<PlaceOrder> Place = new("orders.place");
}

[QueueConsumer(Identity)]
public sealed class PlaceOrderWorker : IConsume<PlaceOrder>
{
    public const string Identity = "orders.place-order";

    public ValueTask<Result> ConsumeAsync(ConsumeContext<PlaceOrder> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

Then create the topics as a deploy step, before the new release serves traffic. Their kind is `Kafka` (`SetupMessagingKafka.TopologyResourceKind`):

```bash
dotnet MyApp.dll resources provision -k Kafka
```

In development, call `services.AddDeployStepsOnStartup()` instead; in a test, call `await provider.ProvisionResourcesAsync(cancellationToken)` before the host starts.

**Verify:** `resources provision` prints the `Kafka` `topology` line with status `Ok`, then the `warmup` readiness check turns `Healthy` once the host's [topology check](transports.md#topology-check) passes, and `messaging-broker` reports `Healthy` once a consumer reaches the brokers ([Broker reachability](operations.md#broker-reachability)). Until provisioning runs, `warmup` stays `Unhealthy` and names the missing topics, such as `Kafka topic 'orders.place' does not exist. Run 'resources provision' ...`. The `describe` host manifest's `messaging.transports` shows `"queue": "kafka"` with no `bus` entry. A `[BusConsumer]` in the host fails startup with a `MessagingConfigurationException`.

### Topics

A Queue message's topic is its message name (`orders.place`), with the [host prefix](#configuration) in front when one is set.

**What the topology resource does:**

- `provision` creates one topic per message a Queue consumer on this host subscribes to, and one per registered Queue-lane message (consumed on this host or not), with `TopicOptions`. A topic that already exists keeps its partitions and settings, so running it again changes nothing. `provision` returns only once the broker serves every topic, with a leader for each partition, so a consumer that subscribes right after it finds the topic. When you delete a topic and provision it again at once, the broker can still be deleting the name and refuse the create; `provision` retries until the delete finishes and the topic exists. The create, its retries, and the wait for leaders together stop at the caller's cancellation or after 30 seconds in total, and then `provision` fails with a `ResourceProvisioningException` that names each topic and what it still waits for, such as `Kafka topic 'orders.place' (still being deleted) is not ready after 30 seconds.` A broker with `delete.topic.enable=false` keeps a deleted name marked for good, so provisioning that name fails this way until an operator clears the mark. The deploy identity needs `DESCRIBE` as well as `CREATE` on the topics, because `provision` reads their metadata after the create.
- `verify` reads the metadata of every topic in one request and fails naming each missing one. The read never asks the broker to create a topic.
- `purge` deletes every record of the topics this host consumes, up to each partition's end; the topics and the consumer groups' offsets stay. A topic with `cleanup.policy=compact` refuses it, and the operation fails naming the topic.
- `delete` deletes the topics this host consumes. A topic this host only publishes to belongs to its consumer's deployment, so neither `purge` nor `delete` touches it. Kafka creates a consumer group when its first member joins and removes an empty group once its offsets expire, so no step manages groups.

Neither the producer nor a consumer asks the broker to create a topic: `allow.auto.create.topics` stays `false` for both unless `MainConfig` sets it, so a broker with `auto.create.topics.enable=true` still creates no topic with its own defaults. A publish to a missing topic fails and retries as described in [Publish retries](retries.md#publish-retries) until the deployment runs `resources provision`. A consumer that starts against a reachable broker without its topic fails its listener with a `ResourceProvisioningException` that names `resources provision`. A host started before `resources provision` keeps running: the subscription logs EventId 4147 `ConsumerTopologyMissing`, readiness holds, and the next transport check after the deployment creates the topic rebuilds the listener, which reads from the earliest offset by default and consumes what was produced meanwhile. A topic deleted while a consumer listens ends that consumer's listener with the same `ResourceProvisioningException` once librdkafka's next metadata refresh reports the topic missing (`topic.metadata.refresh.interval.ms` in `MainConfig`; about 30 seconds was observed at the defaults). Restoring the topic under the same name does not yet resume that subscription reliably: the rebuilt consumer can stay connected and receive nothing, so check the consumer lag metric after you restore a deleted topic. A subscription an `IRuntimeSubscriber` adds while the host runs creates its own concrete topics, so the runtime identity needs `CREATE` on those topics only. Its create retries a name the broker is still deleting in the same way, for up to 30 seconds, and logs the failure if the name stays marked.

### Configuration

`UseKafka()` binds `KafkaMessagingOptions` from `Headless:Messaging:Kafka` (`KafkaMessagingOptions.SectionPath`), alongside the bootstrap-servers string, `IConfiguration`, `Action<KafkaMessagingOptions>`, and `Action<KafkaMessagingOptions, IServiceProvider>` overloads. `Headless.Messaging.Kafka` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion under `Headless:Messaging:Kafka`; see [Configuration schemas and IDE completion](../utilities.md#configuration-schemas-and-ide-completion). Configure bootstrap servers, `MainConfig`, `TopicOptions` (`NumPartitions`, `ReplicationFactor` for the topics `resources provision` and runtime subscriptions create), `CustomHeadersBuilder`, `MaxDeliveryCount` (default `10`, `null` for no limit, otherwise greater than `0`; see the delivery budget below), and `RetriableErrorCodes` through `KafkaMessagingOptions`. `UseKafka("host:9092")` sets only the servers.

- **`MainConfig` applies to the producer and the consumers.** Client-specific `dotnet.producer.*` keys are stripped from consumer and admin configs, and `dotnet.consumer.*` keys are stripped from producer and admin configs, so setting either in `MainConfig` does not break other clients on the same host. `TopicOptions.NumPartitions` and `TopicOptions.ReplicationFactor` must be `-1` (broker default) or greater than `0`.
- **Producer.** Idempotence (`enable.idempotence`) is on unless `MainConfig` sets it, or sets something librdkafka cannot combine with it: `acks` other than `all`, more than five in-flight requests, zero retries, or a non-FIFO `queuing.strategy`. Each setting is recognized under every name librdkafka accepts, such as `request.required.acks` for `acks`. `message.timeout.ms` defaults to 5000 and `request.timeout.ms` to 3000. `allow.auto.create.topics` defaults to `false`.
- **Consumers.** `partition.assignment.strategy` defaults to `cooperative-sticky`, so a rebalance moves only the partitions that change owner. The transport owns offset commits and always overrides `enable.auto.commit` and `enable.auto.offset.store`. `auto.commit.interval.ms` (librdkafka default 5000) still sets how often stored offsets reach the broker.
- **Switching an existing group to cooperative-sticky** from an eager strategy (`range`, `roundrobin`) needs a two-step rolling upgrade, because a group cannot mix eager and cooperative members. First deploy with `MainConfig["partition.assignment.strategy"] = "cooperative-sticky,range"`, then remove `range`.
- **`RetriableErrorCodes`** (default `DefaultRetriableErrorCodes`) are `int` values of Confluent's `ErrorCode` enum, so you configure them without a compile-time `Confluent.Kafka` reference.
- **Routing affinity.** `QueueOptions.RoutingAffinityKey` maps to the native UTF-8 key on registered Queue routes. `PartitionBy(...)` and the `KafkaMessagingHeaders.KafkaKey` header must agree with it. `RequireRoutingAffinity()` rejects a random or unknown `MainConfig["partitioner"]`. The accepted partitioners are `consistent`, `consistent_random` (default), `murmur2`, `murmur2_random`, `fnv1a`, and `fnv1a_random`, all deterministic for a nonempty key. No key-length cap beyond the broker's message limits. Keep partition count, encoding, and partitioner fixed while placement matters. Different keys can share a partition, so affinity alone gives neither FIFO nor exclusive handling. A consumer tuned `Sequential()` handles each key one message at a time, in partition order.
- **Consumer hatch.** `Tune(identity, c => c.UseKafka(k => k.WithIsolationLevel(IsolationLevel.ReadCommitted)))` sets the consumer's isolation level and overrides `MainConfig["isolation.level"]` for that consumer.
- **Group id.** A Queue consumer's Kafka `group.id` is its message name, so every host that consumes the message joins one consumer group.
- **Host prefix.** With `Headless:Prefix` set to `wt1`, topics and consumer groups start with `wt1.` (`wt1.orders.placed`), and a topic past 249 characters takes the hash fallback. Message names, headers, and storage keep the unprefixed name. A `group.id` set in `MainConfig` stays as written, so it joins every environment to one group. See [host prefix](transports.md#host-prefix).
- Not supported: request/reply (Kafka has no per-process address short of a partition per instance) and every-instance consumers (no Bus lane). A host that sends requests or declares a responder fails startup.

### Consumer lag metric

Each consumer reads librdkafka statistics and reports, per partition it owns, how many messages sit between the group's committed offset and the end of the partition (the high watermark, or the last stable offset under `read_committed`). librdkafka emits statistics only when `statistics.interval.ms` is above zero, and its default is 0, so turn it on:

```csharp
setup.UseKafka(options =>
{
    options.Servers = "localhost:9092";
    options.MainConfig["statistics.interval.ms"] = "15000";
});
```

| Instrument | Kind | Unit | Dimensions |
| --- | --- | --- | --- |
| `headless.messaging.kafka.consumer.lag` | ObservableGauge (`long`) | `{message}` | `messaging.system` (`kafka`), `messaging.destination.name` (topic), `messaging.destination.partition.id` (partition number as a string), `messaging.consumer.group.name` (the Kafka `group.id`) |

**Verify:** subscribe the meter with `AddMessagingInstrumentation()` ([observability](observability.md#instrument-reference)) and the gauge reports a value per owned partition after one statistics interval.

- The value is the latest sample, so it is up to one `statistics.interval.ms` old. It is measured from the committed offset, which trails handler completion by up to `auto.commit.interval.ms`.
- A partition is reported only while this consumer owns it. A revoke, a lost assignment, or shutdown removes it at once. A partition whose lag is not known yet is omitted, not reported as -1.
- The setting also turns on producer statistics, which the transport ignores.
- A statistics payload that cannot be parsed is logged as a consume error and keeps the previous values. It never interrupts consumption.
- Keep the interval in seconds: each sample is a JSON document that grows with brokers and partitions, and cardinality grows with assigned partitions per group.

### Design and runtime behavior

- **Delivery is at-least-once.** Dedupe by business key or message id. A publish succeeds only when Kafka reports `Persisted`. `PossiblyPersisted` is retried, which can produce duplicates.
- **One idempotent producer per process,** built on first publish. Idempotence stops a broker retry from writing a second copy within one producer session. An application retry after a failed publish still writes a new record. Disposal flushes for up to `message.timeout.ms`. A fatal producer error discards the producer, and the next publish builds a new one.
- **Offsets.** A handler's settlement stores its offset, and the background auto-commit sends stored offsets. With concurrency above one, handlers can finish out of order, but the commit advances only to the lowest offset still in flight per partition. A reject seeks back to the rejected offset and keeps every lower in-flight offset. Offsets the application never sees (transaction control records, aborted batches under `read_committed`, compaction holes, tombstones) do not hold the commit back. A crash between storing an offset and the next auto-commit redelivers records handled since the last commit.
- **Rebalances.** A partition revoke waits up to 30 seconds for in-flight handlers on the revoked partitions, then commits synchronously. Tracked offsets of revoked or lost partitions are dropped, so a late handler cannot commit or seek a partition another consumer now owns. A handler that outlives the revoke wait never stores its offset, and the next owner redelivers that record.
- **Shutdown.** The poll loop stops within one `MessagingOptions.ConsumerPollTimeout`, because Kafka's blocking poll does not observe cancellation. Shutdown then waits, within the shutdown budget, for in-flight handlers, and closes the consumer, which commits stored offsets synchronously and leaves the group. Leaving can wait for a rebalance in progress, so it counts against the same budget: when it runs out, shutdown returns, logs it, and the close finishes in the background. Records whose offsets were not committed are redelivered.
- **Handler duration.** librdkafka evicts a member that does not call `Consume` for `max.poll.interval.ms` (default 300 s). Every handler runs off the poll loop, at the default concurrency of 1 too, so neither a handler's duration nor the subscriber's immediate retries, which run inside its handler, count toward that limit. Do not raise `max.poll.interval.ms` for slow handlers. When every handler slot is busy, the consumer seeks the next record back, pauses its assigned partitions, keeps calling `Consume`, and resumes them when a handler finishes. At concurrency 1 a partition's records still run one at a time in offset order. A consumer slower than its input shows growing lag in the lag metric instead of leaving and rejoining its group. Each time every slot fills, the consumer refetches the records it had prefetched. A rebalance still waits only 30 seconds for handlers on revoked partitions, as **Rebalances** says.
- **Pausing.** A circuit-breaker pause pauses the assigned partitions and keeps calling `Consume`, so the member stays in its group however long the circuit stays open. A record that still arrives while paused is not dispatched: the client seeks back to it, and the poll resumes there after the circuit closes. A partition resumes only when nothing else holds it: the circuit is closed, a handler slot is free, and its redelivery delay below has ended.
- **Failures.** A record whose `CustomHeadersBuilder` throws, or whose callback throws without settling it, is sought back, so Kafka redelivers it after the redelivery delay below. If that seek fails, the client is rebuilt and reads again from the last committed offset. A malformed envelope is logged and its offset joins the per-partition commit, so poison replay is bounded without skipping lower in-flight records.
- **Delivery budget.** Kafka keeps no delivery count, so the consumer counts the failures above per record in memory. Each redelivery waits about 1 second, doubling up to 30 seconds, and only that record's partition pauses meanwhile; other partitions keep flowing, the member stays in its group, and a circuit-breaker resume leaves a waiting partition paused until its delay ends. Once a record has failed `MaxDeliveryCount` times (default `10`, about two and a half minutes), its offset is committed as a handled record's is, never past a lower record still in flight, and a consume error naming the topic, partition, offset, and count is logged; no handler runs, and the record stays in the topic until retention deletes it. A delivery the core rejects (an inbox write that failed, a refusal while the circuit is open) is not counted, because a record past the budget is skipped for good. A rebalance that moves the partition, a restart, or a rebuilt client starts the count again. `null` redelivers without limit. See [Translating other conventions](foreign-producers.md#translating-other-conventions).
- **Delivery deadline.** Kafka has no per-message TTL. A late message is dropped by the consumer's `DeliverWithin` check instead of by the broker.
- **Raw producers.** A raw record's message id is `kafka:{topic}:{partition}:{offset}:{timestampMs}`. Use `message.timestamp.type=LogAppendTime` on raw topics so a recreated topic cannot collide with old inbox rows; see [Message identity](foreign-producers.md#message-identity).
