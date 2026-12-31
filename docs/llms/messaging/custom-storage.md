---
domain: Messaging
packages:
---

# Writing a storage provider

> Part of [Messaging](../messaging.md). The contract a third-party messaging storage implements: `IDataStorage`, its optional capabilities, and the rules each member owes the core.

## Writing a Storage Provider

A storage package holds the outbox, inbox, retry state, and monitoring reads for one database. It implements `IDataStorage` and `IMonitoringApi` (namespace `Headless.Messaging`), declares a storage capability, and registers through `MessagingSetupBuilder.RegisterExtension(...)` with an `IMessagesOptionsExtension`, as a transport does ([Registration shape](custom-transport.md#registration-shape)).

**A custom storage does not yet have the parity a custom transport has.** The interfaces on this page are public, but the transactional inbox and enlistment in a caller's unit of work run through internal members, so a third-party storage cannot declare the `Transactional` inbox guarantee or let `unit.Outbox` join a unit. Declare `InboxGuarantee.Durable`, and set `MessagingOptions.MinimumInboxGuarantee = InboxGuarantee.Durable` in hosts that use it. The built-in storages still compile against `Headless.Messaging` internals.

Declare the capability from the extension's `AddServices`:

```csharp
services.AddMessagingProviderCapabilities(
    MessagingProviderCapabilities.Storage(
        "MyStore",
        [MessageLane.Bus, MessageLane.Queue],
        supportsDelayedScheduling: true,
        InboxGuarantee.Durable
    )
);
```

**Verify:** `describe` lists the store under `messaging.outboxes` as `primary` with your storage type name. A host whose `MinimumInboxGuarantee` is above the declared guarantee and that has durable consumers fails startup with a `MessagingConfigurationException`, so a passing start with durable consumers proves the declaration.

## Clock and due times

- **Decide due time and leases on the store's own clock.** Core never passes an application-clock due time. A state write takes a `RetryDelay?`:
  - `RetryDelay.Exactly(delay)` makes the row due `delay` after the store's clock.
  - `RetryDelay.AtLeast(delay)` does the same but keeps a later due time already on the row.
  - `null` clears the due time.
- A store whose clock lives in process resolves the instant with `RetryDelay.ResolveDueAt(now, currentDue)`. A database store computes it in the update statement.
- A store with an in-process clock can apply the shared lease rules from `RowLeaseRules` instead of writing them again.
- **Read the clock after you lock the row.** A decision that waited for another transaction's lock must use the clock as it stood when the lock was granted.

## Leases and attempts

- **`ReservePublishAttemptAsync` and `ReserveReceiveAttemptAsync` renew the lease they reserve under.** Renew the caller's held generation to the store's clock plus `RetryPolicy.DispatchTimeout`, refuse when the generation is no longer the row's or has lapsed, then reserve the attempt under that generation and copy the renewed lease back onto the `MediumMessage`. A refused reservation changes neither the counter nor the lease. Do both in one atomic step.
- **`RenewPublishLeaseAsync` and `RenewReceiveLeaseAsync` renew a running attempt's lease.** Their default implementations throw `NotSupportedException`. Implement each as a renewal of the held generation by the duration the caller passes, and return `false` when the caller no longer holds the lease. A renewal judges the lease alone: the state write that ends the attempt carries the terminal and inbox guards. Without them, a row reached after its claim ran out is released for the next pickup instead of renewed.
- **`ReclaimDeadPublishedOwnersAsync` and `ReclaimDeadReceivedOwnersAsync` return once the owners hold no live lease in the table.** Core does not pass an owner again after a normal return. A store that skips a row another transaction holds must wait for it before it returns, or throw, so that the next reconcile repeats the call.
- **Inbox fence.** Releasing an inbox lease and deferring an inbox retry require the complete stored attempt fence: generation, incarnation, and attempt ID. A missing or mismatched fence leaves the row unchanged. An inline inbox reservation verifies the full active fence before it advances the counter and keeps the attempt ID within the lease. A fresh lease or a claimed due retry gets a new attempt ID.

## Inbox admission

`AdmitReceivedMessageAsync(name, consumerIdentity, contractVersion, message, generation, inboxRetention, cancellationToken)` is a required member with no default implementation. It is the duplicate suppression of the store: Core calls it for each delivery to a durable consumer, runs the handler only for `InboxAdmissionDisposition.Winner`, and settles the delivery with the broker when the call returns. `StoreReceivedMessageAsync` followed by `Winner` does not satisfy it, because every redelivery would run the handler again.

- **Key.** One row per tenant (the `Headers.TenantId` header of `message.Origin`), message ID (`message.Origin.Id`), `message.Lane`, `name`, `contractVersion`, `consumerIdentity`, and `generation`. Compare every component byte-exactly.
- **One winner.** Decide and insert in one atomic step, such as a unique constraint over the key, so concurrent admissions of one key yield exactly one `Winner`. A read followed by an insert does not.
- **Winner.** Commit the row before you return. Store `Content` (serialize `Origin` when it is empty) and `SequenceKey`, set the status to `Scheduled`, and make the row due `RetryPolicy.InitialDispatchGrace` after the store's clock. Return the stored row, with its `StorageId`, `InboxKey`, and `InboxGeneration`, as a new `MediumMessage`, and take no lease. Never return the `message` argument: it can carry internal lease state that only the built-in storages honor, and Core would then time the attempt's lease renewal from it.
- **Duplicate.** Write nothing and return the stored row, with `SucceededDuplicate` when it is `Succeeded` with no `NextRetryAt`, `TerminalFailedDuplicate` when it is `Failed` with no `NextRetryAt`, and `InFlightDuplicate` otherwise.
- **Retention.** Keep `inboxRetention` (30 days when `null`) with the row, and start it when the row ends. The key holds until the expired row is deleted. Throw `ArgumentOutOfRangeException` for a retention that is not a positive whole number of seconds up to `int.MaxValue`.
- **Field limits.** Validate like the built-in storages:
  - Contract names, consumer identities, and message IDs must be nonblank and at most 200 characters.
  - Contract versions must be nonblank and at most 100 characters.
  - Generations are not negative.
  - Tenant IDs are at most 200 characters. A blank tenant header normalizes to no tenant.

### Admit a group

`AdmitReceivedMessagesAsync(name, consumerIdentity, contractVersion, messages, inboxRetention, cancellationToken)` is a required member with no default implementation. Core calls it for the deliveries a [batch consumer](consumers.md#concurrency-and-intake) receives together, up to 255 in one call, and settles each delivery on its own result when the call returns. Every rule of `AdmitReceivedMessageAsync` holds for each message, with generation `0`. A group adds these:

- **One result for each message, in the order of `messages`.** Core fails the whole group when the count differs. An empty list returns an empty list, whatever the other arguments are.
- **A copy inside the group is a duplicate.** When two messages have the same key, insert one row. The first message gets the row's outcome, and each later one returns the same row with a duplicate disposition.
- **All or nothing.** Commit every winner before you return. When you throw, commit none of them. Core then retries the group, and after a failure that is not an outage it calls the member again with each message alone.
- **One round trip.** Send the group in one command batch. A loop over the single-message member is correct, but a batch consumer then gains nothing from a wider intake.
- **One lock order.** Two hosts can admit the same messages in a different order. Take the locks or insert the rows in an order that depends only on the key, or the two calls can deadlock.
- **No sequence key.** A batch consumer is never sequential, so a message that carries a `SequenceKey` is a caller error: throw `ArgumentException` before you write.

**Verify:** two concurrent admissions of one key return one `Winner` and one `InFlightDuplicate` with the same `StorageId`. A group of three where the third repeats the first returns two `Winner` results, then one `InFlightDuplicate` with the first one's `StorageId`, and the store holds two rows.

## State writes

- **Commit outside a caller's `TransactionScope`.** A publish through `IBus` or `IQueue` can run inside a scope the caller opened, and that scope's rollback must not undo the row the publish stored. If your database driver joins an ambient transaction, open the connection inside `new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled)`.
- **`MessageContentWrite`.** `ChangePublishStateAsync`, `ChangePublishRetryStateAsync`, `ChangeReceiveStateAsync`, and `ChangeReceiveRetryStateAsync` take a `MessageContentWrite`.
  - `Preserve`, the default on the two non-retry methods, leaves the stored envelope byte-identical and omits the content from the update.
  - `Refresh` re-serializes `MediumMessage.Origin`, writes it, and refreshes `MediumMessage.Content`.
  - Keep `persisted content == Serialize(Origin)` in both directions. A store that keeps the envelope in more than one form updates every form on `Refresh`.
- **Persist `PreEntryFailures`.** `ChangeReceiveStateAsync` and `ChangeReceiveRetryStateAsync` write `MediumMessage.PreEntryFailures` with the rest of the state. Every received row handed to dispatch (inbox admission and the retry claim) carries it back. A store that drops it lets a fault that never clears reschedule forever.
- **Failure text and fingerprint.** Store `MediumMessage.ExceptionInfo` and `MediumMessage.FailureFingerprint` on every state write, in the same guarded statement as the state. `StoreReceivedExceptionMessageAsync` and a row a retry claim cannot deserialize store `MessagingFailureFingerprints.Poison` when the message carries no fingerprint. Never derive a fingerprint from stored text.
- **A failed redelivery reports what it found.** `StoreReceivedExceptionMessageAsync` returns a `ReceivedExceptionStoreOutcome`. Read the existing row and write it under one lock or in one transaction, so the outcome describes the row the write met.
  - `Stored`: a new row, or the overwrite of a row that no attempt holds and that records no outcome yet. Core dead-letters the message, answers a request's caller with a fault, and runs `OnTerminal`.
  - `AlreadyFailed`: the row is `Failed` with no due time. Write nothing. Core dead-letters the message again, because the delivery that stored the row may have stopped before the broker took the message. It sends no second fault and does not run `OnTerminal` again.
  - `Refused`: the row is `Succeeded`, a live lease holds it, or it is `Failed` with a due time and waits for its next attempt. Write nothing. Core commits the delivery. Never return `AlreadyFailed` here, because Core would dead-letter a message that a handler ran or will run. Overwriting a leased row revokes the lease, so the running handler's success is lost and the message stays failed.
- **`ChangePublishStateToDelayedAsync`** takes the `MediumMessage` instances the caller holds, not bare IDs. The scheduler queue it flushes on shutdown holds rows this node claimed and unleased copies of rows another node may have claimed since.
  - Reset a leased copy's row to `Delayed` by releasing the generation the message holds.
  - Reset an unleased copy's row only while no attempt holds it and it is still at the generation the copy read.
  - Require the lane to match, and leave terminal and unknown rows unchanged.
  - The delayed processor uses the same method to hand back claimed rows the scheduler queue refused.

## Inbox and ordering checks

- **`IsInboxMessageAdmittedAsync(tenantId, messageId, messageName, consumerIdentity, lane)`** reports whether an inbox row exists for that exact identity, any contract version included. Core asks it before it stores a poison row for a delivery that failed before admission, and commits the delivery as a duplicate when it returns `true`. Compare every component byte-exactly: a database whose `=` ignores trailing spaces must confirm the matched columns ordinally. A store without an inbox returns `false`.
- **`DeferReceivedDispatchAsync(message, delay, cancellationToken)`** puts off retry pickup of a received row whose first dispatch a host still holds in memory. A [sequential consumer](ordering.md#sequential-consumers) and a [rate-limited consumer](ordering.md#consumer-rate-limit) use it for messages that wait. In one statement, set the due time to the store's clock plus `delay` and stamp the change marker, only while the row is not terminal, no live lease holds it, and its `Retries` and `InlineAttempts` equal the message's. Return whether a row changed. Take no lease and change nothing else. The default throws `NotSupportedException`, and Core then leaves waiting rows to retry pickup, which can run one out of its key's order.
- **`GetSequenceBlockAsync(message, cancellationToken)`** is the check a sequential consumer makes before it runs a keyed received row.
  - Persist `MediumMessage.SequenceKey` with the admitted row, and give each received row an admission number that increases in admission order.
  - Serialize keyed admission against `GetSequenceBlockAsync` per `(consumer identity, sequence key)` when the engine's identity sequence is non-transactional, so an earlier uncommitted admission cannot be skipped by a concurrent read.
  - Clear the key in every write that makes the row terminal: success, terminal failure, and a poison or exception row. A store that supports key parking keeps it on a failed row that parks its key.
  - Return a `SequenceBlock` when an earlier row of the same consumer identity and key is not terminal. Set `Wait` to the remaining time until that earliest blocking row is due on the store's own clock (`TimeSpan.Zero` when it is queued, running, or already due). Return `null` when the row has no key or nothing earlier blocks it.
  - Compare keys and identities ordinally, and answer from an indexed read.
  - The default returns `null`, so a store without it orders each key per host only.
- **`IKeyParkingStorage`** is an optional interface of a store that can [park a key](ordering.md#park-a-key-after-a-failure). Startup refuses a consumer tuned with `KeyFailure.Park` on a store that does not implement it. A store that does:
  - Persists `MediumMessage.ParksKey` with the admitted row. When such a row fails for good, poison included, keeps its key and gives it no expiry. The exception is a terminal write whose message has `MediumMessage.ReleasesKey` set, which a request that expired before it ran gets: clear the key and start retention as for a row that does not park.
  - Reports a failed row that keeps its key as a block from `GetSequenceBlockAsync`, with `SequenceBlock.IsParked` set.
  - Never deletes such a row by retention, by id, or by a delete over a filter, and answers its purge with `InboxOperationOutcome.KeyParked`.
  - Moves the key to the child of a `ForceReprocessAsync` in the same transaction, with the parent's place in the key's order. The child parks the key again if it fails for good.
  - Guards the child in the same way until it ends: no delete, and a purge answers `KeyParked`. When the child loses its consumer before it ends, `QueryParkedKeysAsync`, `BacklogView.ParkedKeys`, and `MessageView.HoldsParkedKey` report it, and `DiscardAsync` ends it as `Failed` and releases the key while no live lease holds it.
  - Implements `DiscardAsync` and `QueryParkedKeysAsync` of `IInboxOperationsApi`, `BacklogView.ParkedKeys`, and `MessageView.HoldsParkedKey` in `ListMessagesAsync`.
  - Makes the waiting rows of a key due again in the write that takes the key from a failed row: the discard, and the `ForceReprocessAsync` that hands it to the child.
  - Implements `ParkReceivedMessageAsync(message, recheck, cancellationToken)`, which puts a waiting row off for `recheck` on the store's clock, only while its key is parked. Decide and write under the lock a release of the key takes, so no row is put off past its release. Leave a leased or terminal row alone, and return whether the row was put off.

## Rows waiting for a runtime subscription

A row without an inbox record belongs to a runtime subscription, which only some hosts attach. Two members keep such a row waiting until a host that attaches it takes over. Both decide on the store's clock.

- **`GetReceivedMessagesOfNeedRetryAsync(lane, filter, cancellationToken)`** takes a `ReceivedRetryFilter`. Apply it inside the claim, before the batch limit, and compare identities ordinally. Write nothing to a row the filter leaves out. A `null` filter claims every due row, and an empty `ConsumerIdentities` is a filter that lists nobody. Claim a due row when one of these holds:
  - Its consumer identity is in `ConsumerIdentities`.
  - It has an inbox record and `LimitsInboxRows` is `false`.
  - It has no inbox record and has been due for longer than `MissingSubscriptionTimeout`.
- **`DeferReceivedMissingSubscriptionAsync(message, missingSubscriptionTimeout, delay, cancellationToken)`** ends the claim of a row whose subscription the host does not run. In one statement, end the lease, keep the status and the retry counters, and stamp the change marker. With a `delay`, also set the due time to the store's clock plus `delay`; with `null`, keep the due time. Copy the ended lease and the due time onto the message and return `true`. Write nothing and return `false` when any of these holds:
  - The message's lease generation is no longer the row's.
  - The row is terminal or has an inbox record.
  - The row has been due for longer than `missingSubscriptionTimeout`.
  - `delay` has a value, and the row was stored longer ago than `missingSubscriptionTimeout`. The delay moves the due time, so only the row's age still bounds the wait.
- **After a refusal**, core ends the row as `Failed`, or leaves it alone when the lease was lost.

## Bulk received-row operations

[Batch consumers](consumers.md#batch-consumers) lease, reserve, renew, settle, defer, and release many received rows per store call. `IDataStorage` declares six abstract members for this, with no default implementation (and a default-implemented `RenewPublishLeasesAsync(messages, leaseDuration, ct)` for published claim batches that delegates to `RenewPublishLeaseAsync` unless overridden):

| Member | Writes | Refuses a row when |
| --- | --- | --- |
| `LeaseReceivesAndReserveAttemptsAsync(messages, leaseDuration, ct)` | A new lease from the store's clock plus `leaseDuration`, and the next inline attempt. Copy `InlineAttempts`, the granted `Lease`, and, for an inbox row, a new `InboxAttemptFence` onto the message | The row is terminal, a live lease holds it, or its `Retries` or `InlineAttempts` differ from the message's |
| `ReserveReceiveAttemptsAsync(messages, ct)` | The next inline attempt (`InlineAttempts + 1`) and a renewed lease deadline of the store's clock plus `RetryPolicy.DispatchTimeout`. Copy `InlineAttempts` and the renewed `Lease` onto the message | The row is terminal, the message's lease generation or inbox attempt is no longer the row's, the lease is no longer live, or its `Retries` or `InlineAttempts` differ from the message's |
| `RenewReceiveLeasesAsync(messages, leaseDuration, ct)` | A new lease deadline from the store's clock plus `leaseDuration`. Copy the renewed `Lease` onto the message | The message's lease generation is no longer the row's, or that lease is no longer live on the store's clock |
| `ChangeReceiveRetryStatesAsync(changes, transaction, ct)` | Each `ReceiveRetryStateChange`: its `State`, the message's `Retries`, `InlineAttempts`, `ExpiresAt`, `ExceptionInfo`, and `FailureFingerprint`, the due time from `RetryDelay`, and the envelope under `ContentWrite`. Keep the lease when `KeepLease` is `true`, end it otherwise. Copy the lease the write left onto the message | The row's lease or inbox attempt is no longer the message's, or its counters differ from `OriginalRetries` and `OriginalInlineAttempts` |
| `DeferReceivedDispatchesAsync(messages, delay, ct)` | A due time of the store's clock plus `delay` (`TimeSpan.Zero` makes the row due now), and the change marker. Take no lease and change nothing else | The row is terminal, a live lease holds it, or its `Retries` or `InlineAttempts` differ from the message's |
| `ReleaseReceiveLeasesAsync(messages, ct)` | The end of the lease, and a due time of the store's clock, so retry pickup takes the row at once. Leave the messages unchanged | The row is terminal, or the message's lease generation or inbox attempt is no longer the row's |

Every member keeps these rules:

- **One result per row, in the caller's order.** Return an `IReadOnlyList<ReceivedRowResult>` with one entry per input row, in input order, each with the row's `StorageId` and an `Outcome`:
  - `Applied`: the write won. Set `Lease` to the lease the row holds afterwards when the member grants, renews, or writes under one.
  - `NotFound`: no row has the storage id.
  - `Terminal`: the row is `Succeeded`, or `Failed` with no `NextRetryAt`.
  - `Held`: another attempt holds the row under a live lease, or another writer had it locked.
  - `Stale`: the row's counters, lease generation, or inbox attempt no longer match what the caller holds.
  Core acts only on `Applied` rows, and fires `OnTerminal` and reports the circuit only for them, so never report `Applied` for a row you did not write.
- **Judge each row on its own.** One refused row never stops the others. Write nothing to a refused row.
- **Each row once.** Throw `ArgumentException` when two entries name the same storage id. Throw `ArgumentOutOfRangeException` for a `leaseDuration` that is not positive or a negative `delay`.
- **Store clock.** Read the store's own clock once per statement, and compute every lease deadline and due time from that reading. Never take a time from the application.
- **Storage-id order.** Lock and write the rows in ascending storage-id order, so two bulk writes over overlapping rows cannot deadlock.
- **Narrow terminal guard.** Never rewrite a row that is `Succeeded`, or `Failed` with no `NextRetryAt`. A `Failed` row with a retry due is not terminal.
- **Commit.** Each member commits on its own, except `ChangeReceiveRetryStatesAsync` with a `transaction`, whose writes join it and land or roll back with it. Without one, write all its rows in one transaction of the store's own. A store with no transactions writes each row on its own.
- **`SettleWitness`.** When a change carries one, record it as the row's current inbox attempt identity and set it on the message's `InboxAttemptFence`. Core sets it only inside the transactional inbox, which a custom store cannot host.
- **Call size.** Every bulk member, `DeferReceivedDispatchesAsync` included, carries at most 1,000 rows (`ConsumerTuningBuilder.MaxBatchSize`). The host splits a larger deferral into calls of that size. Pass the storage ids as one array or table parameter, not one parameter per row.

This sample renews leases for a store that keeps its received rows in process. A database store runs one statement instead of the loop, under the same rules:

```csharp
using Headless.Fencing;
using Headless.Messaging.Persistence;

public sealed class StoredReceivedRow
{
    public RowLeaseSnapshot Lease { get; set; }
}

// The part of the storage class that holds one bulk member; the class implements IDataStorage elsewhere.
public sealed partial class MyDataStorage(TimeProvider storeClock)
{
    private readonly Lock _receivedLock = new();
    private readonly Dictionary<Guid, StoredReceivedRow> _received = [];

    public ValueTask<IReadOnlyList<ReceivedRowResult>> RenewReceiveLeasesAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        if (messages.Select(m => m.StorageId).Distinct().Count() != messages.Count)
        {
            throw new ArgumentException("A bulk received-row operation takes each row once.", nameof(messages));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var results = new ReceivedRowResult[messages.Count];

        lock (_receivedLock)
        {
            // One clock reading for the call, as one statement reads the database clock once.
            var now = storeClock.GetUtcNow();

            // Storage-id order; each result still lands at its caller's index.
            foreach (var i in Enumerable.Range(0, messages.Count).OrderBy(i => messages[i].StorageId))
            {
                var message = messages[i];
                if (!_received.TryGetValue(message.StorageId, out var row))
                {
                    results[i] = new ReceivedRowResult { StorageId = message.StorageId, Outcome = ReceivedRowOutcome.NotFound };
                    continue;
                }

                var renewal = RowLeaseRules.Renew(row.Lease, message.Lease.Generation, now, leaseDuration);
                if (renewal.Status != LeaseRenewalStatus.Renewed)
                {
                    var outcome = renewal.Status == LeaseRenewalStatus.Settled
                        ? ReceivedRowOutcome.Terminal
                        : ReceivedRowOutcome.Stale;
                    results[i] = new ReceivedRowResult { StorageId = message.StorageId, Outcome = outcome };
                    continue;
                }

                row.Lease = renewal.Next;
                message.Lease = message.Lease with { ExpiresAt = renewal.Next.ExpiresAt };
                results[i] = new ReceivedRowResult
                {
                    StorageId = message.StorageId,
                    Outcome = ReceivedRowOutcome.Applied,
                    Lease = message.Lease,
                };
            }
        }

        return ValueTask.FromResult<IReadOnlyList<ReceivedRowResult>>(results);
    }
}
```

**Verify:** a test that renews two leased rows and one row another attempt took gets `Applied`, `Applied`, and `Stale`, in the order it passed them.

## Operator and monitoring reads

- **`RequeuePublishedMessagesAsync(ids)`** backs the dashboard's published requeue and returns the IDs it requeued.
  - Requeue only a row that is `Failed` with no `NextRetryAt`.
  - Reset `Retries` and `InlineAttempts` to zero, clear `ExpiresAt`, revoke any lease, and set `NextRetryAt` from the store's clock.
  - Decide each row on its own under its row lock. Leave every other row, including a missing one, unchanged.
- **`IMonitoringApi.GetBacklogAsync`** has no default implementation. Return the pending outbox and inbox counts and the oldest pending age, measured on the store's clock ([Outbox and inbox backlog](observability.md#outbox-and-inbox-backlog) defines pending). `MediumMessage.StatusName` carries the stored status on monitoring reads.
- **`IMonitoringApi.GetCorrelatedMessagesAsync`** has a default that throws `NotSupportedException` naming the provider, so a store written before it still compiles. The dashboard trace lists such a store as unavailable. Implement it to return, for one correlation id, the oldest `Limit + 1` published rows and the oldest `Limit + 1` received rows (every generation, not only the current one), each ordered by time added, then storage id. Keep these rules:
  - Match the id exactly and by ordinal comparison. `C-42`, `c-42` and `c-42 ` are three ids, so compare in code even where the database's `=` ignores case or trailing spaces.
  - Store the correlation and causation ids in columns of their own at publish and receive, and write null for a value over 200 characters or containing a NUL character or unpaired UTF-16 surrogate instead of cutting it short or failing the write. A receive never fails for it, and a lookup for such an id returns no rows.
  - Copy both values onto a row created from another row, such as a replay's child generation.
  - Return an empty received list when the store holds no received table.
  - Fill `MessageTraceRow`: a published row is identified by `MessageId`, a received generation by `StorageId`; `CausationId` is the stored causation id; `DueAt` is the publish time of a delayed or queued published row, else the next retry time.
  - `MessageListQuery.CorrelationId` follows the same match rule.
- **`GetScheduledDeliveryOperationsApi()` and `GetPublishedOperationsApi()`** throw `NotSupportedException` naming the provider by default. Implement them to support the audited operator actions in [Operator APIs](operations.md#operator-apis).

## Optional capabilities

Core detects each capability with a type check on the registered `IDataStorage`. A store without one keeps the fallback in the last column.

| Interface | Members | Contract | Without it |
| --- | --- | --- | --- |
| `IDelayedMessageClaimStorage` | `ClaimDelayedMessagesAsync` | Atomically claim and transition a bounded batch of due delayed rows, then return only after commit. Grant each winner a new lease generation expiring at `max(store now, ExpiresAt) + DispatchTimeout` from the same clock snapshot that tests eligibility, and skip terminal rows | `ScheduleMessagesOfDelayedAsync` |
| `IGracefulLeaseReleaseStorage` | `ReleasePublishedLeaseAsync`, `ReleaseReceivedLeaseAsync`, and their batch forms | Release only the exact `(StorageId, lane, Generation)` lease the store returned, refuse terminal rows, change nothing else | Rows recover when the lease expires after a graceful shutdown |
| `IMessageRevocationStorage` | `RevokeAsync(storageId)` | Atomically delete a scheduled row before its first attempt reservation, fenced by terminal status and retry state. Return `Revoked`, `NotFound`, or `AttemptReserved` | `IMessageRevoker` throws `NotSupportedException` naming the provider |

The circuit-deferral capability is internal. A circuit-open received retry therefore keeps its claim until normal lease expiry on a third-party store, instead of being deferred to the circuit's next probe.
