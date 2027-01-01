---
domain: Messaging
packages:
---

# Messaging retries and failure handling

> Part of [Messaging](../messaging.md). How consume and publish failures retry, when a message ends terminally, how the circuit breaker pauses a consumer, and what the retry lock and dead-owner recovery do.

Messaging retries in two directions with separate settings. A failed consume attempt follows the consumer's failure policy. A failed publish follows `MessagingOptions.RetryPolicy.RetryStrategy` and `MaxPersistedRetries`. Changing the publish settings does not change how a consumer retries. Both share the dispatch lease, the storage clock (see [Storage clock and leases](storage.md#storage-clock-and-leases)), and the `RetryPolicy.OnTerminal` callback.

## Consumer failure policy

A competing consumer names a `FailurePolicy` type on its attribute. The policy model, its delay math, and how it compares with Jobs are in [reliability.md](../reliability.md). A batch consumer follows the same policy per message, with the differences in [Batch consumer failures](#batch-consumer-failures).

```csharp
using Headless.Reliability;

public sealed class PaymentsFailurePolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) =>
        policy
            .Immediate(retries: 1)
            .Delayed(retries: 6, initialDelay: TimeSpan.FromMinutes(1), maxDelay: TimeSpan.FromMinutes(30))
            .FailOn<PaymentDeclinedException>();
}

public sealed class PaymentDeclinedException(string message) : Exception(message);

[QueueConsumer("payments.charge-order", FailurePolicy = typeof(PaymentsFailurePolicy))]
public sealed class ChargeOrder : IConsume<PlaceOrder>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<PlaceOrder> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

The host sets the default for consumers that declare nothing, and replaces one consumer's policy by identity:

```csharp
builder.Services.AddHeadlessMessaging(setup =>
{
    // ... transport + storage ...
    setup.DefaultFailurePolicy(policy =>
        policy.Immediate(1).Delayed(3, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10))
    );
    setup.Tune(
        "orders.projection",
        consumer => consumer.FailurePolicy(policy => policy.Delayed(10, TimeSpan.FromSeconds(30), TimeSpan.FromHours(1)))
    );
});
```

**Verify:** the `describe` output shows each consumer's `failurePolicy` (`immediateRetries`, `delayedRetries`, and the delay fields). See [Host manifest](operations.md#host-manifest).

### Resolution

- `Tune(identity, c => c.FailurePolicy(...))` replaces the declared policy.
- A consumer with neither gets the host's `setup.DefaultFailurePolicy<TPolicy>()` or `DefaultFailurePolicy(p => ...)`.
- Without that, the framework default applies: 2 immediate retries, then 5 delayed retries from 30 seconds capped at 15 minutes, with no fail rules.
- `Headless:Messaging:Consumers:{identity}:FailurePolicy` then overrides `ImmediateRetries`, `DelayedRetries`, `DelayedInitialDelay`, or `DelayedMaxDelay` of the winner and keeps its fail rules.
- A publisher cannot choose a consumer's policy. One identity has one policy, applied to every message its class handles. Two modules that declare one identity with different policy types fail startup naming both.
- A competing runtime subscription uses the host default. An every-instance consumer has no policy: declaring one is [HM010](../diagnostics.md#hm010), and tuning or configuring one fails startup.

### Attempts

A failing message gets at most `1 + ImmediateRetries + DelayedRetries` attempts.

- The first dispatch runs the first attempt and then the immediate retries back to back, with no delay.
- Every attempt, immediate retries included, runs the consumer and its consume middleware in a fresh DI scope. A scoped service a failed attempt left dirty, such as a `DbContext` with tracked changes, never carries into the next attempt.
- Each delayed retry is one later dispatch with one attempt. The row is stored with `NextRetryAt` set to the database clock plus the policy's jittered delay. The retry processor polls every `RetryProcessor.BaseInterval` (adaptive), so a delayed retry can run up to one poll interval late. A delay shorter than the poll interval is not honored precisely.
- A failure that carries [a wait](../reliability.md#a-wait-the-dependency-asks-for), such as a returned `RateLimitedError`, skips the immediate retries left. Its delayed retry waits at least that long, up to the policy's `maxDelay`, so the message gets fewer attempts than the maximum above. With no delayed retry left, the immediate retries that remain still run.
- A request answers its caller only from the first dispatch. A failure whose wait needs a delayed retry therefore ends the request at once with a fault reply.
- Each row is judged against its own consumer's current policy. A row whose retry count already exceeds a policy that shrank since it was scheduled ends as a spent budget without running the handler. A dispatch that crashed after reserving its final attempt ends the same way, so a crash loop cannot exceed the budget.

With the framework default, a message that keeps failing runs 3 attempts at once, then 5 more after about 30 s, 60 s, 120 s, 240 s, and 480 s (each ±20%, each up to one poll interval late), then fails terminally: 8 attempts.

### Before the inbox admits a delivery

The policy counts attempts of a stored row, so it does not apply before admission.

- When the inbox row cannot be written, for example while the messaging database is down, the consumer retries the write in process three times, about 250 ms, 500 ms, and 1 s apart (jittered, under two seconds total), and logs EventId 4134 (`InboxAdmissionRetrying`) for each.
- If the write still fails, the delivery goes back to the broker before any attempt runs. The redelivery delay starts at about 1 s and doubles, up to 30 s, for each further delivery in a row the client could not admit. It starts over once one is admitted. Deliveries of a [batch consumer](consumers.md#concurrency-and-intake) that fail in one shared write count as one failure, here and for the circuit breaker. In an outage, the deliveries waiting behind that write go back with it, without a write of their own.
- NATS (`NAK` delay), SQS (visibility timeout), and Redis (pending-entry idle time, `PendingClaimMinIdleTime`) delay the redelivery in the broker. Azure Service Bus, RabbitMQ, Kafka, and InMemory hold the delivery for the delay before they abandon, requeue, or seek back.
- The failure is reported to the consumer's circuit breaker. When the transient predicate accepts it (the default accepts an unreachable, overloaded, or failing-over database), a lasting outage opens the circuit and pauses the client. A failure the predicate does not accept never closes a half-open circuit.
- The broker still counts each redelivery against its own limit: NATS `MaxDeliver` (no limit by default), the Azure Service Bus max delivery count, or an SQS redrive `maxReceiveCount`. The policy's retry count does not move. Size the broker limit for the storage outage you expect to ride out.

### Classification

- **A returned error is judged by its kind.** An `UnavailableError` or a `RateLimitedError` can pass, so the message is retried. Every other error gives the same answer again, so the message ends `Failed` at once. Either way the attempt rolls back, and no callback is sent. Return an error for an answer you expect, and throw for a fault.

  ```csharp
  using Headless.Primitives;

  public interface IOrderStore
  {
      ValueTask<bool> TryPlaceAsync(Guid orderId, CancellationToken cancellationToken);
  }

  public sealed class PlaceOrderConsumer(IOrderStore orders) : IConsume<PlaceOrder>
  {
      public async ValueTask<Result> HandleAsync(ConsumeContext<PlaceOrder> context, CancellationToken cancellationToken)
      {
          if (!await orders.TryPlaceAsync(context.Message.OrderId, cancellationToken))
          {
              return new ConflictError("orders:already_cancelled", "The order is cancelled.");
          }

          return Result.Success;
      }
  }
  ```

- **Retry an error that a later message resolves.** A `NotFoundError` for a row that another message creates ends the message when you return it. Throw it instead (`throw OrderErrors.NotFound();`), and the policy retries it like any exception.
- Fail rules see the handler's own exception, unwrapped from the framework wrapper. A returned error reaches them as the exception its kind throws, so `FailOn<UnavailableException>()` also ends a returned `UnavailableError`. A fail rule can end an error that would retry, and never makes another kind retry.
- A failure ends at once, skipping remaining retries, when a fail rule matches or the exception is in the built-in permanent set: `ArgumentException` and subtypes, `NotSupportedException`, `SubscriberNotFoundException`, and a `UnitOfWorkRollbackOnlyException` whose error is a business answer.
- **A command that joined the attempt's unit and returned an error fails the attempt**, even when the handler ignores the result ([Return an error from a block](../unit-of-work.md#return-an-error-from-a-block)). The attempt rolls back and throws `UnitOfWorkRollbackOnlyException`. An `UnavailableError` or a `RateLimitedError` can pass, so the message is retried. Every other error, such as a conflict or a validation error, gives the same answer again, so the message ends at once. A handler for which the refusal is expected checks it before the joined call. See [Run a command from a consumer](storage.md#run-a-command-from-a-consumer).
- A `FailWhen` predicate that throws counts as a match and is logged (EventId 111, `FailurePolicyRuleThrew`).
- Every other exception is retried, a thrown `Error` included.
- A cancellation of the consume token, such as host shutdown, is not a failure. Once that token is cancelled, any `OperationCanceledException` that ends the attempt writes nothing, and the row is picked up again later.
- Shutdown cancels the consume token as soon as it starts, not at the `ShutdownTimeout` deadline. Under the transactional inbox, once the handler has returned, the save, inbox completion, and commit no longer observe the consume token, so a finished attempt commits during shutdown instead of rolling back and running again on the next host. The completion is still fenced on the attempt's lease. A handler that returns early on cancellation therefore commits what it did as a success; throw instead to have the message retried.
- An `OperationCanceledException` raised while the consume token is live is an ordinary failure. That covers an `HttpClient` timeout, a handler-owned `CancelAfter`, and a timeout raised by commit work after the handler, such as a `SaveChanges` interceptor. To end such a cancellation at once, declare `FailOn<OperationCanceledException>()`, which also matches `TaskCanceledException`.

### Failures before the handler runs

Under the `Transactional` inbox guarantee an attempt can fail before the handler runs: opening the connection (a pool timeout when consumer parallelism reaches the pool size), beginning the transaction, or enlisting the unit of work. On the EF storages this counts once the execution strategy gives up. On the raw `UsePostgreSql(...)` and `UseSqlServer(...)` storages it counts on the first fault.

- The attempt hands its reservation back. The retry count stays, no immediate retry runs, and the row is rescheduled after about 1 s, doubling per such failure up to 5 minutes (±20% jitter).
- The attempt logs EventId 133 (`InboxAttemptNotStartedRescheduled`, Warning), records the fault as the row's failure text, and does not count toward a circuit.
- Each message stores how many attempts failed this way (`MediumMessage.PreEntryFailures`), and the count never resets while the row lives.
- Once the count reaches `RetryPolicy.MaxPreEntryFailures` (default 10, range 0 to 100), every later pre-entry failure counts like a handler failure: fail rules see the fault, and the policy decides. A fault that never clears, such as a wrong connection string, therefore ends the message `Failed` after about 14 minutes of reschedules plus the policy's own attempts, and `OnTerminal` fires with `RetriesExhausted`, or `PermanentFailure` when a fail rule matches.
- Set `MaxPreEntryFailures` to 0 to count every pre-entry failure against the budget. A request (request/reply) always counts it.

### A failed success write

When the handler succeeds but writing `Succeeded` throws, for example during a storage outage, the attempt ends without an immediate retry, without `OnTerminal`, and without a circuit-breaker failure, and logs EventId 122 (`ConsumerSucceededButStateWriteFailed`). The retry processor picks the row up once its lease is released or expires, which may run the handler again. Under the `Transactional` guarantee the success write commits with the handler's unit, so its failure rolls back the handler's effects too.

### Terminal failure

A message the policy gives up on is stored as `Failed` with no `NextRetryAt`. There is no separate dead-letter status. It stays until `FailedMessageRetention` (15 days by default, counted from the terminal write) expires. On a sequential consumer that [parks a key after a failure](ordering.md#park-a-key-after-a-failure), it stays until an operator replays or discards it. An operator re-executes it from the Messaging dashboard. A re-executed request runs as a plain Queue message and answers no caller (see [Deadlines](request-reply.md#deadlines-timeouts-and-clock-skew)).

`RetryPolicy.OnTerminal` fires once per terminal consume outcome, only on the node whose terminal write wins:

- the budget is spent (`RetriesExhausted`);
- a fail rule or the built-in permanent set matches (`PermanentFailure`);
- the payload fails to deserialize at execution (`PermanentFailure`);
- a [claimed](claim-check.md#consume-behavior) body is gone or does not match its reference (`PermanentFailure`, fingerprint `v1:claim-check-missing`); a store that cannot be reached is retried instead;
- no host attached the stored message's [runtime subscription](operations.md#messages-waiting-for-a-runtime-subscription) within `MissingSubscriptionTimeout` (`PermanentFailure`);
- the delivery deadline, or a request's response deadline, passed before the attempt (`DeliveryDeadlineExpired`);
- the message is poisoned on arrival (`PermanentFailure`, no storage id). The transport message is dead-lettered with a reason code where the transport supports it (Azure Service Bus, RabbitMQ with a dead-letter exchange, NATS JetStream `AckTerminate`) and committed elsewhere. A redelivery of the message is dead-lettered again without a second `OnTerminal` call, so a crash or a failed dead-letter call loses no copy, and the destination can hold more than one. The poison row is the record the dashboard shows and re-executes.

### Batch consumer failures

A [batch consumer](consumers.md#batch-consumers) is judged per message. These rules differ from a single-message consumer:

- **`Fail` fails one message.** `context.Fail(message, error)` fails only that message, as if a single-message consumer had returned the error: an `UnavailableError` or a `RateLimitedError` retries it, and any other error ends it at once. `context.Fail(message, exception)` is for an exception you caught, and the policy classifies it as if a single-message consumer had thrown it. The other messages complete, and the failed message's state is written in the same transaction.
- **`Result.Success` commits.** A handler that returns success commits its writes and every message it did not fail, even when it failed every message. Only a returned error or a throw rolls back.
- **A returned error or a throw rolls the whole batch back.** A command that joined the batch's unit and returned an error counts as a throw, even when the handler ignores the result or calls `Fail` for that message. No message completes, and under the `Transactional` guarantee none of the handler's writes commit. Every message is charged the attempt, and the batch retries together while immediate retries remain and the failure carries no wait.
- **With two or more messages, neither one ends a message.** The kind of the error, the fail rules, and the permanent set do not apply, because the failure says nothing about any one message. Once the immediate retries are spent, each message takes its own delayed retry and is redelivered alone. As a batch of one, the failure is classified as usual, so a poison message ends on its own.
- **Failed messages retry in smaller batches, then alone.** Messages failed through `Fail` that have immediate retries left retry at once, together, as the next attempt. After that, each runs as a batch of one on its delayed retries. A message whose failure carries a wait skips the immediate retry and waits alone, and the others still retry at once. The attempt cap stays `1 + ImmediateRetries + DelayedRetries` per message.
- **Startup requires a delayed retry.** The split above needs one, so startup refuses a batch consumer whose resolved policy has `DelayedRetries` of 0. The framework default (5) passes.
- **`OnTerminal`** fires once per message that ends, from the write that ended it, as for a single message.
- **Circuit breaker.** One batch attempt is one circuit outcome. A handler that returns success with at least one message completed reports a success, because the dependency answered. A returned error, a throw, or `Fail` on every message, reports one failure.
- **Store outage while settling.** When the handler returned under the `Transactional` guarantee and a transient store fault then stops flushing or committing the handler's writes, no message is charged. The batch goes back for retry, and the outage counts once toward the circuit. Each such hand-back counts toward `RetryPolicy.MaxPreEntryFailures`, like a failure before the handler ran. Past that bound the attempt is charged like a throw, so a fault that recurs on every pass, such as the handler's own writes failing to flush every time, still reaches the retry budget instead of running the handler forever.
- **A failed commit or settlement write.** Under `Transactional`, a commit that fails for any other reason, such as a violated constraint, rolls back, and every message is charged the attempt as if the handler had thrown. When it is unknown whether the commit landed, nothing more is written, and the retry pickup runs the messages that did not complete once their leases end. Under `Durable`, a success write that fails leaves the messages for the retry pickup and is not counted as a circuit failure, because the handler's work is done. A failure write that throws is tried once more, so each failed message keeps its own exception and policy decision. If that write fails too, only the failed messages are released with their attempt counted, any completed ones stay `Succeeded`, and the circuit still receives the handler's real outcome.
- **Shutdown.** A `Fail` with a cancellation during shutdown is no verdict: the message keeps its retry.

**Failing the whole batch costs the good messages.** Every message of it runs again on each immediate retry, then once more alone. Each one waits one delayed-retry hop (the policy's first delayed delay, plus up to one retry poll) and is charged one `Retries`. Call `Fail` for a message you can identify as bad. Return an error or throw only when the whole batch must roll back, such as when a dependency every message needs is down.

**Verify:** in a test, a message passed to `Fail` records `Faulted` (`WaitForFaultedAsync<T>`) while the batch's other messages record `Consumed`.

## Publish retries

`RetryPolicy.RetryStrategy` and `RetryPolicy.MaxPersistedRetries` govern publishing only.

- `RetryStrategy` is a Polly `RetryStrategyOptions`. Its `MaxRetryAttempts` excludes the original execution and controls inline retries. Each attempt is reserved before it runs, so a process crash and recovery do not reset the current inline burst. The first attempt can be reserved [when the row is stored](storage.md#storage-clock-and-leases), so a host that stops before the first send also spends one.
- Once the inline budget is spent, Messaging stores `NextRetryAt`, and the retry processor performs up to `MaxPersistedRetries` (default 15) pickups, each with a fresh inline burst. Total attempts are `(RetryStrategy.MaxRetryAttempts + 1) × (MaxPersistedRetries + 1)`. With the defaults (2 and 15) a publish gets 48 attempts.
- A row already past a lowered cap is claimed, written `Failed` without another send, and fires `OnTerminal` once with `RetriesExhausted`.
- A publish the broker refuses for good ends `Failed` after one send, with no retry scheduled, and fires `OnTerminal` once with `PermanentFailure` and the transport's reason as `Exception`. This holds whatever `RetryStrategy.ShouldHandle` says, so a custom strategy cannot spend the budget on a send that can never succeed. The messages beside it keep flowing. The [permanent set](#permanent-publish-refusals) lists what each transport reports. A stored lane no registered transport serves ends with `NoTransport`.
- A publish the transport does not confirm within `MessagingOptions.TransportPublishTimeout` is a failed attempt with a `TimeoutException`, retried like any transient failure. A cancellation the transport raises on its own while neither the timeout nor shutdown fired is a failed attempt with a `MessageSendFailedException`, retried the same way. The broker may still have taken it, so delivery stays at-least-once. The timeout runs on the back-off clock, not the registered `TimeProvider` (see [Headless.Messaging.Testing](test-harness.md#headlessmessagingtesting)).
- Stopping or disposing the host stops a publish only before the sender hands it to the transport, including one waiting for its next in-process retry. Such a publish is not an attempt: it writes no state, and pickup resumes the row after restart.
- A publish already handed to the transport keeps waiting for the broker's confirm while the host stops, so a publish the broker took is recorded as sent instead of being sent again. The wait ends at `TransportPublishTimeout`. A timeout during shutdown writes no state either, and the row is picked up again once its lease runs out. The lease keeps renewing until the confirm arrives or the timeout fires.
- Keep `TransportPublishTimeout` below `ShutdownTimeout`, and both below the host's shutdown timeout (`HostOptions.ShutdownTimeout`) and the orchestrator's termination grace. A host that stops waiting first abandons the confirm wait, and the row is resent after restart.
- When the broker accepted a publish but the success write matches no row, the sender logs why: EventId 69 `PublishSucceededButStorageTerminal` (Information, row already terminal), 4121 `PublishSucceededButLeaseLost` (Warning), or 4122 `PublishSucceededButStorageRowMissing` (Warning). The consumer still receives the message.
- Startup rejects a `RetryPolicy.DispatchTimeout` (default 5 minutes) that does not exceed the worst-case inline burst: `(RetryStrategy.MaxRetryAttempts + 1) × TransportPublishTimeout` plus each nominal backoff delay capped at `RetryStrategy.MaxDelay`. Jitter and a custom `DelayGenerator` are not counted.

```csharp
using Polly;
using Polly.Retry;

builder.Services.AddHeadlessMessaging(setup =>
{
    setup.Options.RetryPolicy.RetryStrategy = new RetryStrategyOptions
    {
        MaxRetryAttempts = 2,
        Delay = TimeSpan.FromSeconds(1),
        BackoffType = DelayBackoffType.Exponential,
        UseJitter = true,
        MaxDelay = TimeSpan.FromMinutes(5),
        ShouldHandle = args => ValueTask.FromResult(
            args.Outcome.Exception is TimeoutException or HttpRequestException
        ),
    };
});
```

When you replace `RetryStrategy`, reuse or compose `RetryPolicyOptions.DefaultShouldHandle` (retry anything that is not a cancellation and not classified permanent), so a custom strategy keeps the built-in classification.

**Verify:** startup throws an options validation error when `DispatchTimeout` is too short for the burst. A row that exhausts its budget logs EventId 4137 `MessageTerminal` with reason `RetriesExhausted`.

### Permanent publish refusals

A transport reports a send as refused for good only when resending the same message cannot succeed. Anything else, including a refusal the transport cannot tell apart from a transient one, is retried under `RetryStrategy` and `MaxPersistedRetries`. An unreachable broker is always retried.

| Transport | Refused for good | Still retried |
| --- | --- | --- |
| Kafka | `MsgSizeTooLarge` or `RecordListTooLarge` (body over `message.max.bytes`); topic, cluster, or transactional-id authorization failure; SASL authentication failure | Unknown topic or partition, timeouts, leader changes |
| RabbitMQ | Body over the connection's `MaxInboundMessageBodySize`, checked before the send; the broker closing the channel with 406 `PRECONDITION_FAILED` during the publish (for example a body over `max_message_size`); 403 `ACCESS_REFUSED`. With `PublishConfirms = false` a broker close during the publish stays retryable, because it can belong to an earlier message on the same channel | 404 `NOT_FOUND` (missing exchange), 406 while declaring a queue |
| NATS | Payload over the server's `max_payload`; JetStream error 10054 (message over the stream's maximum size) | Missing stream; a permissions violation, which the server reports asynchronously, so the publish only goes unanswered |
| Azure Service Bus | `MessageSizeExceeded`; `UnauthorizedAccessException` | Missing entity, `QuotaExceeded`, `ServiceBusy` |
| AWS SQS and SNS | SQS `InvalidMessageContents` or `InvalidParameterValue` (body over 256 KiB among them); SNS `InvalidParameter` or `InvalidParameterValue`; SNS `AuthorizationError`; KMS access denied; `AccessDenied` | Missing queue or topic, throttling |
| Redis | `NOPERM`, `NOAUTH`, or `WRONGPASS` | A body over `proto-max-bulk-len`, which Redis reports only as free text |
| InMemory | Nothing | Not applicable |

A size refusal names `ClaimCheck(thresholdBytes)` in its message: enable [claim check](claim-check.md) on the lane so a large body travels as a reference instead. An authorization refusal needs an operator to grant the permission; after that, re-execute the row from the dashboard.

**Verify:** publish a body over the broker's limit with `DeliveryMode.Durable`. Its row ends `Failed` with no `NextRetryAt`, EventId 4137 `MessageTerminal` logs reason `PermanentFailure`, and `OnTerminal` receives `MessageTerminalReason.PermanentFailure`.

## Terminal callback (`OnTerminal`)

`RetryPolicy.OnTerminal` is one callback for every stored message the framework gives up on. It receives a `TerminalMessageInfo` whose `Reason` says why:

| `MessageTerminalReason` | Publish | Consume |
| --- | --- | --- |
| `RetriesExhausted` (0) | The publish budget is spent, or a row is already past a lowered cap | The failure policy budget is spent, or a request's remaining retries cannot finish before its deadline |
| `PermanentFailure` (1) | The transport refused the send for good, or the retry classification calls the failure non-retryable | A fail rule or the built-in permanent set matches, the payload fails to deserialize, no host attached the runtime subscription within `MissingSubscriptionTimeout`, a responder returns null, or the message is poisoned on arrival |
| `DeliveryDeadlineExpired` (2) | The row's `DeliverWithin` deadline passed before the relay sent it | The row's delivery deadline, or a request's response deadline, passed before an attempt ran |
| `NoTransport` (3) | No registered transport serves the row's lane | Not applicable |

Handle unrecognized values in a `switch`: more reasons may be added.

- **Once per stored message.** It fires after the terminal write lands, only on the node whose write landed. A racing replica that finds the row already terminal skips it (EventId 66 `SkippingOnTerminalAlreadyTerminal`). Host shutdown is not terminal.
- **Tenant.** `TenantId` is the envelope's `headless-tenant-id` header. Missing, blank, oversized, or containing a control character resolves to `null`. With tenant propagation enabled, `ICurrentTenant` is also set for the callback.
- **Log line.** Every terminal outcome logs EventId 4137 `MessageTerminal` at Error, with storage id, message id, type, reason, tenant, and retry count, whether or not a callback is set.
- **Lifetime.** The callback is bounded by `RetryPolicy.OnTerminalTimeout` (default 30 seconds, at most 1 hour) on the back-off clock. A throw or timeout is logged and absorbed. A timed-out callback's token is cancelled. The token also fires on host shutdown.
- **No stored row, no callback.** A `Direct` send is never stored, and a delivery whose deadline passed before admission is dropped. Neither fires `OnTerminal`. Watch `headless.messaging.send.expired` and the `expired` receive outcome instead.
- **Best effort across crashes.** The terminal write commits first. A process that dies before the callback never fires it, and nothing replays it. Treat it as a notification. The stored `Failed` row is the record.
- **Every-instance consumers** never call it.

`TerminalMessageInfo` has nine required-init properties. Build one in a test or fake like this:

```csharp
var info = new TerminalMessageInfo
{
    ServiceProvider = scope.ServiceProvider, // live per-message dispatch scope: not the root provider, not the handler's scope
    MessageType = MessageType.Subscribe, // or MessageType.Publish
    Message = mediumMessage.Origin, // the message envelope, not the payload
    Lane = MessageLane.Bus, // or MessageLane.Queue
    Reason = MessageTerminalReason.RetriesExhausted,
    TenantId = null, // the envelope's tenant header, or null
    Exception = ex, // the exception that ended delivery; null when none did
    StorageId = mediumMessage.StorageId, // storage row identifier for DLQ correlation; Guid.Empty when poisoned on arrival
    RetryCount = mediumMessage.Retries, // final persisted-retry count
};
```

`ServiceProvider` is the per-message dispatch scope, not the handler's. Each attempt runs the consumer in its own scope, which ends with the attempt. A scoped service resolved through `TerminalMessageInfo.ServiceProvider` is never the instance the handler used and takes no part in its transaction. A message poisoned on arrival gets a fresh scope.

## Retry processor polling

`MessagingOptions.RetryProcessor` controls the persisted-retry processor's cadence:

| Property | Default | Effect |
| --- | --- | --- |
| `BaseInterval` | 60 s | Base polling interval |
| `AdaptivePolling` | `true` | Halves the interval on healthy cycles and doubles it when the circuit-open skip rate exceeds the threshold |
| `MaxPollingInterval` | 15 min | Cap on adaptive doubling |
| `CircuitOpenRateThreshold` | 0.8 | Fraction of circuit-open skips above which the processor backs off |

Published-Bus, Published-Queue, Received-Bus, and Received-Queue retries run as four independent loops, each with its own claim, failure state, cadence, and adaptive interval. A backlog in one does not slow another. `IRetryProcessorMonitor` reports an aggregate: the maximum interval, and backed off when any loop is backed off.

```csharp
var retryMonitor = app.Services.GetRequiredService<IRetryProcessorMonitor>();

// Inspect backpressure state
var pollingInterval = retryMonitor.CurrentPollingInterval;
var isBackedOff = retryMonitor.IsBackedOff;

// Manual recovery (operator/agent action)
await retryMonitor.ResetBackpressureAsync(cancellationToken);
```

`ResetBackpressureAsync` resets all four loops.

## Retry concurrency and ordering

A received-retry pickup claims up to `RetryBatchSize` due rows, hands each one to its consumer's retry queue, and goes back to polling. It does not wait for handlers. Published retries are not queued this way.

| Property | Default | Effect |
| --- | --- | --- |
| `RetryPolicy.ConsumeRetryConcurrency` | `Environment.ProcessorCount` | Persisted consume retries that run at once on one host, across all consumers (1 to 1,024). |

- **One consumer runs one retry at a time per host,** in the order its pickups claimed the rows, which is `NextRetryAt` order within one claim. A consumer here is one identity on one lane, as for its circuit, so an identity that consumes on both lanes runs one retry per lane.
- **Different consumers run side by side,** up to `ConsumeRetryConcurrency` retries at once. A consumer gives its slot back after each retry, so a long queue on one consumer does not keep a slot from the others.
- **No order across consumers or hosts.** Two hosts can each run a retry of the same consumer at once. Use [`Sequential()`](ordering.md#sequential-consumers) when one key's messages must run in order.
- **A slow consumer does not hold another consumer's retry.** A due row runs in the pickup that claims it, as soon as a slot is free. A consumer that still has retries queued or running from an earlier pickup gets its newly claimed rows put back unleased, due one poll interval later, with no retry spent.
- **Two limits remain.** A busy consumer whose own backlog exceeds one claim (`RetryBatchSize` rows) still fills claims, so another consumer's due row can wait about one poll per claim-sized block of that backlog. When every `ConsumeRetryConcurrency` slot is busy, other consumers wait for a slot.
- **A put-back row loses its place.** The rows a pickup puts back share one due time, so their order among themselves is not kept.
- **A queued row keeps its claim.** Its lease is renewed every `RetryPolicy.LeaseRenewalInterval` until the row starts, so a long queue does not outlive `DispatchTimeout`.
- **A rate-limited retry takes its permit when it starts,** not when it is claimed. See [Consumer Rate Limit](ordering.md#consumer-rate-limit).
- **Sequential consumers keep their key order.** Their retries go to the key's sequencer instead of the retry queue, and `ConsumeRetryConcurrency` does not apply to them.
- **Shutdown gives queued claims back.** A queued retry that has not started has its lease cleared when the host stops, so the next pickup on any host claims it. A started retry finishes or observes the host's cancellation.
- **`UseStorageLock` serializes claims, not handlers.** With the lock, one replica claims each loop per tick, and the claimed retries still run concurrently as described above.

**Verify:** block one consumer's handler while another consumer on the same lane has a due retry. The other consumer's row reaches `Succeeded` on the next poll. The blocked consumer's later rows log Debug EventId 3133 `RetryDeferredForBusyConsumer`, and their `Retries` count does not change.

## Circuit Breaker

A per-consumer circuit breaker pauses transport consumption when a dependency is unhealthy, preventing retry storms. A circuit belongs to one consumer identity on one lane: it opens on that consumer's failures and pauses every client that delivers to it.

- **States.** Closed, then Open (transport paused), then HalfOpen (one probe), then Closed (resume) or Open again. Open duration escalates exponentially on repeated trips and resets after consecutive successful close cycles.
- **Only the probe decides HalfOpen.** A failure or success from a delivery admitted before the circuit opened neither reopens, escalates, nor closes it.
- **Persisted retries share the circuit.** While Open, received retries of that consumer are deferred to the next probe time. In HalfOpen, one row or delivery owns the probe. The other claimed rows of that consumer keep their leases and become available again only when those leases expire. Healthy consumers in the same claimed batch dispatch first, so an open consumer cannot monopolize retry pickup.
- **Force-open wins.** A resume already in flight cannot reopen a circuit that `ForceOpenAsync` or a later trip opened. If `ResetAsync` fails while resuming the transport, it reopens the circuit with a fresh recovery timer and rethrows instead of leaving the consumer paused in `Closed`.
- **Per process.** Each instance keeps its own circuit state. One replica can be open while others are closed.
- **Every-instance consumers** have no circuit breaker. An override on one fails startup.

### Configuration

```csharp
builder.Services.AddHeadlessMessaging(setup =>
{
    // Global circuit breaker (applies to all consumers)
    setup.Options.CircuitBreaker.FailureThreshold = 5; // consecutive transient failures to trip
    setup.Options.CircuitBreaker.OpenDuration = TimeSpan.FromSeconds(30); // initial open duration
    setup.Options.CircuitBreaker.MaxOpenDuration = TimeSpan.FromSeconds(240); // cap after escalation

    // Adaptive retry backpressure
    setup.Options.RetryProcessor.AdaptivePolling = true;
    setup.Options.RetryProcessor.MaxPollingInterval = TimeSpan.FromMinutes(15);
    setup.Options.RetryProcessor.CircuitOpenRateThreshold = 0.8; // back off above 80% circuit-open rate
});
```

Override one consumer by identity. A setting left `null` on `ConsumerCircuitBreakerOptions` falls back to `MessagingOptions.CircuitBreaker`:

```csharp
builder.Services.AddHeadlessMessaging(setup =>
{
    // ... transport + storage registration ...
    setup.Tune("payments.handler", consumer => consumer.CircuitBreaker(cb =>
    {
        cb.FailureThreshold = 3; // more sensitive
        cb.OpenDuration = TimeSpan.FromSeconds(60); // longer cooldown
        cb.IsTransientException = ex => ex is PaymentGatewayUnavailableException;
    }));

    // Disable the circuit breaker for a best-effort consumer
    setup.Tune("metrics.handler", consumer => consumer.CircuitBreaker(cb => cb.Enabled = false));
});
```

The same overrides bind from `Headless:Messaging:Consumers:{identity}:CircuitBreaker` (`Enabled`, `FailureThreshold`, `OpenDuration`); see [Host controls](consumers.md#host-controls). `IsTransientException` is code-only. A per-consumer `OpenDuration` above the global `CircuitBreakerOptions.MaxOpenDuration` (240 seconds by default, at most 24 hours) fails startup, so raise the global maximum with it. Overrides for one identity do not merge: a later `CircuitBreaker(...)` call or configuration section replaces the earlier override and drops every value it set, including a code-set `IsTransientException`.

### Transient exceptions

```csharp
setup.Options.CircuitBreaker.IsTransientException = ex =>
    CircuitBreakerDefaults.IsTransient(ex) || ex is MyCustomTransientException;
```

`CircuitBreakerDefaults.IsTransient` covers `TimeoutException`, `HttpRequestException` (5xx), `SocketException`, `BrokerConnectionException`, `TaskCanceledException` (timeout only), an `UnavailableError` that a consumer returns or throws, and a database fault that is transient: an unreachable, overloaded, or failing-over PostgreSQL, SQL Server, or SQLite database, including a dropped or refused SQL Server connection. A delivery whose inbox row cannot be written is reported too, so a lasting messaging-storage outage pauses the client. A `RateLimitedError` does not count, because the dependency is up and the retry already waits as long as it asked.

### Observe and control

- Metrics: `headless.messaging.circuit_breaker.trips` (counter), `headless.messaging.circuit_breaker.open_duration` (histogram, seconds), and `headless.messaging.circuit_breaker.state` (gauge: 0 Closed, 1 Open, 2 HalfOpen), each tagged `messaging.consumer.group.name` with the lane-qualified identity.
- State transitions log at Warning.
- An `Open` circuit turns the `messaging-consumers` readiness check `Degraded` (see [Health checks](operations.md#health-checks)).

```csharp
var monitor = app.Services.GetRequiredService<ICircuitBreakerMonitor>();

// Enumerate the lane-qualified circuit keys of registered consumers (available before any messages are processed)
IReadOnlySet<string> consumers = monitor.KnownConsumers;

// Check state
var states = monitor.GetAllStates(); // every consumer circuit with its current state
var isOpen = monitor.IsOpen(MessageLane.Bus, "payments.handler");
var state = monitor.GetState(MessageLane.Bus, "payments.handler"); // Closed, Open, HalfOpen, or null if unregistered

// Rich snapshot with escalation and timing details
CircuitBreakerSnapshot? snapshot = monitor.GetSnapshot(MessageLane.Bus, "payments.handler");

// snapshot.State, snapshot.EscalationLevel, snapshot.ConsecutiveFailures,
// snapshot.FailureThreshold, snapshot.OpenedAt, snapshot.EstimatedRemainingOpenDuration,
// snapshot.EffectiveOpenDuration

// Manual recovery (operator/agent action)
var wasReset = await monitor.ResetAsync(MessageLane.Bus, "payments.handler"); // true if reset performed
var wasOpened = await monitor.ForceOpenAsync(MessageLane.Bus, "payments.handler"); // true if force-opened
```

**Verify:** `monitor.GetState(lane, identity)` returns `Closed` for a registered consumer and `null` for an unknown one.

## Distributed Lock Integration

`MessagingOptions.UseStorageLock` (default `false`) makes each of the four retry loops acquire a named lock before its pickup, so only one replica claims that loop per tick.

The retry claim does not need it for correctness. On PostgreSQL and SQL Server one claim statement skips locked rows and leases each row it returns, so replicas claiming at once take disjoint batches and never the same row. The lock makes replicas take turns instead: on a backlog, one batch per loop per tick drains, instead of one per replica.

Wire a provider with `MessagingBuilder.UseDistributedLock(...)`, which also sets `UseStorageLock = true`:

```csharp
// Instance overload — when you already have an IDistributedLock
var lockProvider = new MyDistributedLock(/* ... */);
builder.Services.AddHeadlessMessaging(setup => { /* ... */ })
    .UseDistributedLock(lockProvider);

// Factory overload — when the provider depends on other DI services
builder.Services.AddHeadlessMessaging(setup => { /* ... */ })
    .UseDistributedLock(sp => sp.GetRequiredService<IDistributedLock>());
```

- Messaging keeps its provider under its own keyed registration, so it never conflicts with an application-level `IDistributedLock`. An application `IDistributedLock` registered without `UseDistributedLock` is not used.
- `UseDistributedLock(...)` is last-wins.
- The same lock also elects the one host that reads a [sequential consumer's](ordering.md#sequential-consumers) subscription on transports without key routing or a broker single active consumer.

**Verify:** with `UseStorageLock = true` and no real provider, startup logs Warning EventId 77 (`UseStorageLockWithNoOpProvider`). With a real provider registered but not passed through `UseDistributedLock`, it logs EventId 78 (`UseStorageLockWithNoOpProviderButRealUnkeyed`). Alert on either. Without a provider, the fallback is `NullDistributedLock`, whose introspection methods return empty results, so the warnings are the only signal.

### When to enable

- **Enable** only when many replicas run an expensive retry claim (a large table where the due-row scan reads many leased or not-yet-due rows) and you accept slower backlog drain for one claim per loop per tick across the fleet.
- **Skip** on a single replica, when the claim cost is not measured, or when duplicate pickup attempts are tolerable. Duplicate pickup is not duplicate delivery.
- **Cost:** a lock-store round trip per acquire and release on every tick, idle fleet included. A lock-store outage skips that loop's pickup.

### Lock names and isolation

- `messaging.publish-retry-bus-{key}`, `messaging.publish-retry-queue-{key}`, `messaging.receive-retry-bus-{key}`, `messaging.receive-retry-queue-{key}` for the primary storage.
- `messaging.publish-retry-{lane}-outbox-{key}` for an [additional outbox](storage.md#additional-outboxes), with the key of that outbox's database. It differs from the name the service whose primary storage is that database uses, so neither blocks the other.
- On PostgreSQL and SQL Server storage, `{key}` is a 16-hex-digit hash of the provider, hosts, database, and schema. Replicas of one service build the same key, whatever their other connection settings are, and services with their own database or schema build different ones. What two services that share a database or a lock store set is in [Host options](../messaging.md#host-options).
- Two replicas that spell the host differently (`db` and `db.internal`) build different keys, so both poll. Row leases still keep each message on one host.
- `localhost` and the loopback addresses count as one host name. Two machines that each run a database of the same name and schema on `localhost`, and share a lock store, build the same key and take turns.
- On any other storage, and when the connection string names no host or no database, each host builds a key of its own at startup, so its retry locks serialize nothing across replicas.
- The names carry no `Headless:Prefix` of their own. A Redis or in-memory lock from `Headless.DistributedLocks` starts its key with the prefix ([Isolation prefix](../utilities.md#isolation-prefix)). A PostgreSQL or SQL Server lock does not.
- Every retry lock is try-once (no wait), leased for that loop's current polling interval, and auto-extended. Contention skips only that loop's cycle. Releasing one sends no lock-release broadcast.
- When a held retry lock's lease is lost (EventId 79), no new pickup starts under it. A dispatch already in flight is not canceled: its own row lease still governs it.

### EventIds

| EventId | Name | Severity | Trigger | Action |
| --- | --- | --- | --- | --- |
| 77 | `UseStorageLockWithNoOpProvider` | Warning | `UseStorageLock = true` but no real provider is registered | Wire one with `UseDistributedLock(...)`, or turn `UseStorageLock` off |
| 78 | `UseStorageLockWithNoOpProviderButRealUnkeyed` | Warning | A real provider is registered un-keyed but not passed through `UseDistributedLock(...)` | Pass it through `UseDistributedLock(...)` |
| 79 | `RetryLockLeaseLost` | Warning | An acquired retry lock's lease was lost before or during pickup | Check lock-store TTLs, clock skew, and auto-extension if frequent |
| 81 | `PublishedRetryLockAcquireFailed` | Warning | Acquiring the published-retry lock threw; pickup skipped | Check lock-store health if persistent |
| 82 | `PublishedRetryLockAcquireFailureEscalated` | Error | Three consecutive published-retry acquire failures; polling backs off | After recovery, call `IRetryProcessorMonitor.ResetBackpressureAsync` |
| 83 | `ReceivedRetryLockAcquireFailed` | Warning | Acquiring the received-retry lock threw; pickup skipped | Check lock-store health if persistent |
| 84 | `ReceivedRetryLockAcquireFailureEscalated` | Error | Three consecutive received-retry acquire failures; polling backs off | After recovery, call `IRetryProcessorMonitor.ResetBackpressureAsync` |

## Dead-owner recovery

Dead-owner recovery runs on every messaging host, independent of `UseStorageLock`. With a Coordination membership provider registered, the host reclaims the retry leases of node incarnations the membership classifies `Dead`, so their rows run again without waiting for the lease to expire. It reacts to a `NodeLeft` event and also reconciles every `MessagingOptions.DeadNodeReconcileInterval`.

- **`DeadNodeReconcileInterval`** defaults to `null`: half the coordination `DeadRetentionWindow` (15 seconds with default coordination options). When set explicitly, it must be positive and at most `uint.MaxValue - 1` ms (~49.7 days); an explicit value above the coordination ceiling is clamped, with one warning per host (Coordination EventId 14, `DeadNodeReconcileIntervalClamped`). To reconcile less often, raise `DeadRetentionWindow`.
- **Idempotent.** A repeated reclaim, or a peer's concurrent reclaim of the same dead owner, is a no-op.
- **Dead only.** A `Suspected` owner is never reclaimed, so a GC pause or a network blip does not cause duplicate delivery.
- **A row another transaction holds follows later.** Its reclaim waits until that transaction ends, for up to `MessagingOptions.CommandTimeout`. After that the pass fails with `DeadNodeReclaimFailed` (EventId 3) and the next reconcile repeats it. The dead node's other rows do not wait. A host stop does not cancel a wait that has started.
- **Lease expiry is the floor.** A row whose lease expired is recovered by normal pickup either way.
- **Set Coordination's dead threshold no lower than the retry `DispatchTimeout`.** A node starved long enough to miss heartbeats is declared `Dead` while it may still be dispatching. With `DeadThreshold >= DispatchTimeout` its lease has already lapsed by then. A lower threshold can revoke a valid lease and re-dispatch a row its owner is still handling, which startup reports as Warning EventId 94 (`MessagingDeadThresholdBelowDispatchTimeout`).
- **Without Coordination** (`NullNodeMembership`), recovery uses lease expiry only, and startup logs Information EventId 88 (`MessagingRecoveryUsingLockedUntilFloorOnly`).
- A reclaim logs Information EventId 91 (`MessagingDeadOwnerRowsReclaimed`) with the row count.
- When `DispatchTimeout - InitialDispatchGrace` exceeds two minutes, startup logs Warning EventId 97 (`MessagingDispatchTimeoutMateriallyExceedsInitialGrace`): a crashed or over-budget handler can delay rolling-restart pickup until lease expiry. Measure the longest valid handler, keep the orchestrator's termination grace above `ShutdownTimeout`, and align the timings. Do not shorten the lease below the valid handler duration.

The recovery service logs under the category `Headless.Coordination.DeadOwnerRecoveryBridge<...>`, with its own EventIds:

| EventId | Name | Severity | Trigger |
| --- | --- | --- | --- |
| 1 | `MembershipWatchFailed` | Error | The membership watch failed; the periodic reconcile still recovers |
| 2 | `DeadNodeReconcileFailed` | Error | A reconcile tick failed; it retries next interval |
| 3 | `DeadNodeReclaimFailed` | Error | A dead owner's reclaim threw, for example because a row stayed locked past `CommandTimeout`; it retries on the next reconcile |
| 14 | `DeadNodeReconcileIntervalClamped` | Warning | `DeadNodeReconcileInterval` exceeded half of `DeadRetentionWindow` and was clamped |

**Verify:** on a host without Coordination, startup logs EventId 88. On a host with Coordination, a stopped node's rows are reclaimed with EventId 91.
