---
domain: Messaging
packages: Messaging.ClaimCheck
---

# Claim check

> Part of [Messaging](../messaging.md). The `Headless.Messaging.ClaimCheck` package: store a large message body in blob storage, and send only a reference through the outbox, the inbox, and the broker.

## Headless.Messaging.ClaimCheck

Use the claim check when some messages on a lane outgrow the broker's message size limit (such as 256 KB on AWS SNS and on Azure Service Bus Standard, or 1 MB by default on Kafka and NATS) or bloat the outbox and inbox tables. A body over the lane's threshold is uploaded to an `IBlobStorage` container before the outbox row is written. The stored rows and the broker message carry the placeholder body `null` and a `headless-claim-check` header. The consumer reads the body back, checks its length and SHA-256, and receives the original message. Nothing is claimed unless a lane opts in.

Prefer a smaller message when you can: send an id and let the consumer load the data. Use the claim check when the body itself must travel, such as a document or a generated report.

### Setup

Install the package in every host that publishes or consumes a claimed message, and register one blob storage provider with it:

```bash
dotnet add package Headless.Messaging.ClaimCheck
dotnet add package Headless.Blobs.Aws   # or Headless.Blobs.Azure, Headless.Blobs.FileSystem, ...
```

```csharp
// Register any IBlobStorage provider with AddHeadlessBlobs(...); the claim check uses the unkeyed one by default.
services.AddHeadlessMessaging(setup =>
{
    setup.UseClaimCheck(options =>
    {
        options.Container = "message-bodies";
        options.Retention = TimeSpan.FromDays(45);
    });
});

// Opt a lane in: a serialized body over 200 KB on the Queue lane is claimed.
services.ConfigureMessaging(messaging =>
    messaging.Message(OrderTopics.Placed, MessageLanes.Queue).OnQueue(queue => queue.ClaimCheck(200 * 1024))
);
```

`ClaimCheck(thresholdBytes)` exists on both lane builders (`OnBus` and `OnQueue`). The threshold is compared with the serialized body in bytes, so set it below the broker's limit minus your headers. A body at or under the threshold travels inline as before.

Then create the container as a deploy step, before the new release serves traffic. Its kind is `MessagingClaimCheck` (`SetupMessagingClaimCheck.ContainerResourceKind`):

```bash
dotnet MyApp.dll resources provision -k MessagingClaimCheck
```

**Verify:** `resources provision` prints the `MessagingClaimCheck` line for your container with status `Ok`, and the host starts. Publish a message over the threshold and open it in the [Messaging dashboard](dashboard.md#headlessmessagingdashboard): its Overview shows a **Claim check** group with the location under `headless-claim-check/`, the size, and `Stored`. A test asserts it the same way through the [test harness](test-harness.md#headlessmessagingtesting): the consumer receives the whole message.

### Configuration

| Option | Default | Meaning |
| --- | --- | --- |
| `Container` | required | The single top-level blob container bodies are written to (at most 178 characters; no `/`, `\`, surrounding white space, path traversal sequences, control characters, or unpaired surrogates). Every publisher and consumer of a claimed message names the same container. Bodies go under the `headless-claim-check/{message name}/` prefix, so the container may hold other data. |
| `Retention` | required | How long a body is kept after it is written. Must cover the replay window (below), or startup fails. Set the same value on every host that shares the container. |
| `StorageKey` | `null` | The service key of a keyed `IBlobStorage` registration; `null` uses the unkeyed one. |
| `Cleanup.Enabled` | `true` | Whether this host runs the pass that deletes bodies older than `Retention`. |
| `Cleanup.Interval` | 1 hour | How often the pass runs (between 1 ms and `uint.MaxValue - 1` ms, ~49.7 days). Each pass lists the prefix, a billed call on most object stores. |
| `Cleanup.MaxBatchesPerRun` | `20` | Maximum listing pages processed in a single pass (1 to 1,000), bounding listing and delete volume before yielding to the next interval. |
| `Cleanup.MaxRunDuration` | 30 seconds | Soft monotonic time budget for one pass (greater than zero, at most 10 minutes) before yielding to the next interval. |

`UseClaimCheck()` binds `Headless:Messaging:ClaimCheck` (`ClaimCheckOptions.SectionPath`); `UseClaimCheck` also takes an `IConfiguration` section, `Action<ClaimCheckOptions>`, or `Action<ClaimCheckOptions, IServiceProvider>`. `Headless.Messaging.ClaimCheck` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion under `Headless:Messaging:ClaimCheck`; see [Configuration schemas and IDE completion](../utilities.md#configuration-schemas-and-ide-completion).

### Retention and the replay window

A claimed body must outlive every row that can still replay it. The **replay window** is the longest of `MessagingOptions.FailedMessageRetention` (15 days by default) and the inbox retention of every consumer on the host (30 days by default), plus the longest `DeliverWithin` of claimed lanes. Every consumer counts, because the publisher declares the threshold: a consumer-only host sees no claimed lane, yet its inbox rows refer to claimed bodies, and its cleanup pass shares the container. With the defaults, set `Retention` to more than 30 days.

- **At startup**, the host fails when `Retention` is shorter than the replay window, naming both. It also fails when no `IBlobStorage` (or no storage under `StorageKey`) is registered, when a lane declares `ClaimCheck` but `UseClaimCheck` was not called, and when a lane declares both `ClaimCheck` and `RawPayload()`. A consumer on a `RawPayload()` lane refuses any delivery that carries the claim-check header, so a publisher on another host must not claim a message it sends to a raw lane.
- **At publish**, a claimed message whose `Delay` or `ScheduledAt` plus the replay window outlives `Retention` throws `InvalidOperationException` before anything is uploaded or stored. Send it sooner, or raise `Retention`.

These windows are not computable, so `Retention` does not cover them. Size it with margin for each one that applies:

- A consume retry policy whose delays add up past the replay window.
- A message that waits in the broker longer than the window, such as a broker with long native retention and a stopped consumer.
- An operator re-send of a published row, a re-execute of a held or failed received row, or an orphaned row picked up late. Each replays the stored reference, so the body must still exist.
- Another application that consumes the same messages with longer windows. The publishing application owns the container and its retention.

### Cleanup and lifecycle rules

Give every host that shares a container the same `Retention`, sized to the longest replay window of any of them. The host that holds the cleanup duty deletes by its own `Retention`, so a host with a shorter one deletes bodies another host still needs.

With `Cleanup.Enabled` (the default), one host of the cluster lists up to `Cleanup.MaxBatchesPerRun` pages of the `headless-claim-check/` prefix every `Interval` within `Cleanup.MaxRunDuration` and deletes each body older than `Retention`, stopping the pass early after 5 consecutive pages whose deletes all fail. The first pass runs one interval after the host starts. A body whose store reports neither a created nor a modified time is kept, never deleted. A pass that deletes bodies logs EventId 4301 with the count, a failed pass logs EventId 4302, and a pass whose store refused some deletes logs EventId 4303 with the count and the first error. Each tries again next interval. With cleanup disabled, the host logs EventId 4300 once at start.

An object-store lifecycle rule is cheaper than listing. To use one, set `Cleanup.Enabled = false` and add an expiration rule scoped to the `headless-claim-check/` prefix of the container, at least `Retention` days: an S3 lifecycle rule with that prefix filter, or an Azure Blob Storage lifecycle management rule with that `prefixMatch`. `Retention` is still checked at startup.

Never purge or delete the container through `resources`: both are refused, because every message that refers to a claimed body would be lost.

### Consume behavior

The body is read when the attempt runs, after the inbox admits the delivery, so a duplicate delivery reads nothing.

| What happens | Outcome |
| --- | --- |
| The body is gone, or its length or SHA-256 does not match, or the header is malformed, or the location points outside the message's own folder | `MessageClaimCheckException`: the message ends `Failed` with no retry and no budget spent, fingerprint `v1:claim-check-missing`, and `OnTerminal` fires with `PermanentFailure`. The handler never runs. |
| The store throws (unreachable, throttled), the host has no claim check, or the location names another container | `MessageClaimCheckUnavailableException` or the store's exception: retried under the consumer's failure policy, like a handler exception. |
| One row of a batch fails either way | Only that row fails; the rest of the batch runs. |

A batch consumer reads its rows' bodies one at a time and holds them all until the batch completes, so a batch holds up to batch size × body size in memory. Lower the batch size of a consumer of large claimed messages.

Replies from `IRequestClient` responders are never claimed: keep a reply under the broker's limit. The request itself is claimed when its lane opts in.

A `content` search in the dashboard matches the stored envelope only, so it never finds text inside a claimed body. Search by correlation id instead.

### Dashboard

The Messaging dashboard shows a claimed message's reference to every user who may open it, and its body only on request to a user with the payload permission. See [Claimed messages](dashboard.md#claimed-messages).

### Roll out and roll back

1. Deploy `UseClaimCheck`, the blob provider, and the container to every consumer of the message first, then to the publishers. A consumer without the claim check retries a claimed message under its failure policy until it is deployed.
2. Then add `ClaimCheck(threshold)` to the lane in the publishers.
3. To stop claiming, remove `ClaimCheck(threshold)` from the lane, then keep `UseClaimCheck` deployed for at least `Retention` so already claimed messages still resolve. Remove the package after that.

Changing `Container` strands every body in the old container: a consumer reading a reference to another container retries it. Change it only after the old messages have expired.
