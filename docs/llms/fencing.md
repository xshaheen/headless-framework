---
domain: Fencing
packages: Fencing.Abstractions, Fencing, Fencing.Sql, Fencing.InMemory, Fencing.PostgreSql, Fencing.SqlServer, Fencing.Sqlite, Fencing.EntityFramework, Leases.Dashboard
---

# Fencing

> A relational fenced-lease primitive: grant a lease on `(tenant, kind, resource)`, hand its generation to any executor, and refuse that executor's write once a later grant replaces it.

## Orientation

To choose between a fenced lease, a distributed lock, idempotent admission, and membership, read [Choosing a coordination primitive](#choosing-a-coordination-primitive) first.

Register exactly one provider and use the lease either autonomously or enlisted:

```csharp
builder.Services.AddHeadlessFencing(setup => setup.UsePostgreSql(connectionString)); // or setup.UseSqlServer(...)
// tests, local development, one instance: builder.Services.AddHeadlessFencing(setup => setup.UseInMemory());
```

- **Autonomous**: inject `IFencedLeases` and call `GrantAsync`, `RenewAsync`, `SettleAsync`, `ReleaseAsync`, `SweepExpiredAsync`, or `PurgeAsync`. Each call is its own transaction and commits before it returns.
- **Enlisted**: `unit.Leases` (namespace `Headless.UnitOfWork`, added by `Headless.Fencing.Abstractions`) runs `GrantAsync`, `RenewAsync`, `SettleAsync`, `ReleaseAsync`, and `FenceAsync` inside the caller's own transaction, so a rollback undoes them.

A typical external-executor handoff:

```csharp
var grant = await leases.GrantAsync("exports", "order-42", TimeSpan.FromMinutes(5), ct); // GrantAsync
if (!grant.IsAcquired) { /* grant.Status == Held: someone else owns it */ }

SendToExecutor(grant.Lease!); // (resource, generation); the executor can be an external process

// the executor heartbeats, optionally recording how far it got:
await leases.RenewAsync(lease, TimeSpan.FromMinutes(5), ct);
await leases.RenewAsync(lease, TimeSpan.FromMinutes(5), new LeaseProgress(cursorBytes, "exports.cursor/v1"), ct);

// the executor posts its result; fence it inside the unit that writes it:
await factory.RunAsync(db, async (unit, ct) =>
{
    await unit.Leases.FenceAsync(lease, ct);   // throws StaleLeaseException if a later grant replaced it
    // ... write the result ...
    await unit.Leases.SettleAsync(lease, ct);  // same transaction
});

// a cron or hosted service recovers abandoned attempts:
await leases.SweepExpiredAsync("exports", async (expired, unit, ct) =>
{
    await unit.Outbox.PublishAsync(ExportTopics.Abandoned, new ExportAbandoned(expired.Resource), ct);
}, limit: 100, ct);
```

**Verify:** on a relational provider, `dotnet MyApp.dll resources provision -k Schema` reports `Ok` for the `<Provider>/headless/Fencing` resource, and a host started before that fails naming it. In a test, a second `GrantAsync` on the same live lease answers `Held`, and `unit.Leases.FenceAsync` with a replaced generation throws `StaleLeaseException`.

## Agent Rules

- Fence the write, not the read that decided to write. Call `unit.Leases.FenceAsync(lease)` immediately before the writes it guards, inside the same unit that commits them. It locks the lease row until the unit ends, so nothing can grant, renew, settle, or sweep the lease out from under that transaction.
- Never treat holding a `FencedLease` value as proof of anything. It is a plain record `(TenantId, Kind, Resource, Generation)`. Only the store's answer to a grant, renew, settle, or fence call means the caller still owns it.
- An enlisted `GrantAsync` that answers `Held` keeps the lease row locked (read for update) until the caller's transaction ends, blocking the live holder's renew and settle for that long. Use the autonomous `IFencedLeases.GrantAsync` for a plain contention check, and reach for the enlisted `unit.Leases.GrantAsync` only when the grant itself must roll back with the caller's other writes.
- A long-running fenced transaction blocks every other verb on that lease (grant, renew, settle, sweep) for as long as it stays open, including the holder's *own* renew issued from another connection. Keep the window between `FenceAsync` and commit short; renew before fencing, not after.
- `SweepExpiredAsync`'s handler must write its handoff through the unit it receives (`unit.Outbox`, `unit.Jobs`, or raw ADO/Dapper on the unit's connection). An EF `DbContext` cannot join a unit a raw-ADO call already owns. A handler that throws rolls back only its own claim; that lease stays expired and is offered again by a *later* call, never retried in a loop by the same call. To hand off through EF Core, run your own loop: begin a unit over the context (`factory.RunAsync(db, …)`), call `unit.Leases.ClaimExpiredAsync(kind, after)`, write your rows, and let the unit commit.
- Grant with `LeaseTakeover.AfterSweep` when an attempt may already have had an external effect (a call to a provider, an email, a payment). An expired attempt then answers `Expired` instead of being taken over, and only your sweep handler, which can mark the work for review, ends it. The default, `LeaseTakeover.Allowed`, is for work that is safe to repeat or resumes from its progress.
- `GetStatusAsync(lease)` is a lockless read for dropping late work early (a result from an attempt already replaced). It runs one statement on its own connection with no transaction, so it costs about one round trip and suits a per-request liveness check. On SQLite it takes no write lock. On SQL Server without read committed snapshot isolation it can still wait behind an uncommitted writer. Code that already holds a connection to the lease database (an EF Core context's `Database.GetDbConnection()`) passes it: `GetStatusAsync(lease, connection, transaction, ct)` runs the same statement there and skips the pool checkout, which is most of the cost. It never guards a write: the answer can change as soon as it returns, so a write that depends on the lease still runs `unit.Leases.FenceAsync` in its own unit.
- Name the holder on every grant a worker may retry: `GrantAsync(kind, resource, duration, new LeaseGrantOptions { Holder = "cluster/node-1@3" }, ct)`. A retried grant whose first response was lost then gets its own live lease back (same generation, same expiry) instead of `Held`. Make the tag unique per process incarnation, because any grant carrying the same tag gets the live lease back.
- For a per-request liveness check, read `GetCurrentAsync(kind, resource)`. It is one primary-key read with no lock that returns the generation, state, expiry, and holder, so you do not need to keep your own copy of them. Like `GetStatusAsync`, it never guards a write.
- `RevokeAsync(kind, resource)` ends whatever attempt is active (cancel or pause from code that never held the token) and returns the lease it ended. The worker learns of it at its next renewal, settlement, or fence, which answers `Revoked`, so stop the work there.
- Expiry is always decided by the database clock, inside the statement that checks it, never by comparing `DateTimeOffset.UtcNow` on the caller's machine. A skewed application clock cannot make a live lease look expired or an expired one look live. The in-memory provider is the one exception: its registered `TimeProvider` is the clock, read after the key's lock is held.
- `PurgeAsync` deletes only terminal rows (`Settled`, `Released`, `Abandoned`, `Revoked`) older than the cutoff. It never weakens the generation guarantee: a lease granted again after its row is purged still gets a generation above every one issued before the purge.
- Progress is a resume cursor, not a result store. `LeaseProgress` is at most `FencingFieldLimits.ProgressMaxBytes` (64 KiB) of payload and `ProgressContractMaxLength` (256) characters of portable key text for its contract (no surrounding white space, NUL, or unpaired UTF-16 surrogates); a larger or non-portable value throws `ArgumentException` before any SQL runs. Check the contract tag before decoding the bytes a grant hands back. A `Holder` is at most `HolderMaxLength` (200) characters and must not be blank. Each is checked before any SQL runs.
- Read `TakeoverCount` on every grant and on every `ExpiredLease` a sweep hands you. A count above 0 means earlier holders expired without finishing; a count that keeps rising for one resource means the work never gets through, and resuming from the same progress will not fix it on its own.
- `kind`, `resource`, and the current tenant id are validated against `FencingFieldLimits` (`KindMaxLength` 64, `ResourceMaxLength` 256, `TenantIdMaxLength` 128) before any SQL runs; a value over the limit, or one no provider stores unchanged (leading or trailing whitespace, a NUL character, or an unpaired UTF-16 surrogate), throws `ArgumentException` immediately, on every provider including in-memory. Case, accents, surrogate pairs, and other control characters are distinct keys everywhere.

## Choosing a coordination primitive

A fenced lease answers "who owns this work, at which generation, until when?". It is one of four primitives that answer four different questions. Choose by the question, not by the words "lock" or "lease". This section is the canonical comparison; the other guides link here.

| Question | Primitive | Held as | What refuses a stale holder |
| --- | --- | --- | --- |
| May this process run now? | Distributed lock: `IDistributedLock` ([Distributed Locks](distributed-locks.md)) | A live in-process handle (`IDistributedLease`). It cannot be handed to another process. | Nothing by default. The protected resource must check `FencingToken`, or the lock must be transaction-coupled. |
| Who owns this work, at which generation, until when? | Fenced lease: `IFencedLeases`, `unit.Leases` (this guide) | A durable row that any process carries as `(resource, Generation)`. | The database, inside the writer's transaction: `unit.Leases.FenceAsync`. |
| Has this operation already happened, and what was its result? | Idempotent admission: `IIdempotentOperations`, `unit.Idempotency`; `Headless.Idempotency.ResponseReplay` for HTTP ([Idempotency](idempotency.md)) | A record per tenant-scoped key and request fingerprint, with its own lease and generation. | The store: `CompleteAsync` and `unit.Idempotency.FenceAsync` refuse a superseded generation (in the database, or by compare-and-swap in the cache with `UseCache`, which has no `FenceAsync`). |
| Which node incarnations are alive? | Membership: `INodeMembership` ([Coordination](coordination.md)) | A cluster-qualified owner tag (`cluster/node@incarnation`) that the consumer stamps on its own rows. | The consumer's recovery write, guarded by owner identity. Membership owns nothing. |

A lock's fencing token and a fenced lease's generation come from separate sequences: lock backends issue their own, and Fencing draws generations from one store-wide sequence. Comparing one with the other silently rejects valid writes or accepts stale ones. The type system keeps them apart: `IDistributedLease.FencingToken` is a `LockFencingToken` that compares only with its own kind, so comparing it with `FencedLease.Generation` does not compile. A resource guarded by both must record the highest lock token and the highest generation separately.

### Why each primitive exists

- **Distributed lock.** Cheap mutual exclusion while the holder is alive. Use it to avoid duplicate work (efficiency) when the work runs in one live process and a duplicate run only wastes effort, or take a transaction-coupled lock whose lifetime is the transaction. Redis locks expire by TTL. PostgreSQL and SQL Server locks are session-scoped advisory or application locks with no TTL: they live as long as the holding connection. The optional `FencingToken` is a `LockFencingToken` the protected resource itself must check; the lock does not check it for you.
- **Fenced lease.** A lock handle dies with its process and connection. A fenced lease is a database row instead, so an external executor with no connection to the framework can hold it, heartbeat it, and post a result hours later. The database checks the generation for you, inside the caller's own transaction, at the moment the write happens, not by convention at the call site. Expiry uses the database clock, and `SweepExpiredAsync` hands abandoned work to a durable handler (`unit.Outbox`, `unit.Jobs`) in the same transaction that marks the lease abandoned.
- **Idempotent admission.** Retries must replay a result, not repeat the operation. `AdmitAsync` returns `Admitted`, `InFlight`, `Replay`, or `Conflict` for one tenant-scoped key and fingerprint, and the stored result replays from any entry point. The record carries its own lease and generation; it does not use the Fencing table. It answers "once per key", not "one holder at a time per resource".
- **Membership.** Recovery needs to know which process runs died. Membership reports liveness only and never records ownership. Consumers stamp the `cluster/node@incarnation` owner tag on their own rows and reclaim rows of their own cluster whose owner is no longer live.

### Work that already has a row

Jobs and Messaging need none of these for their own rows. Each work row carries its lease in its own columns, claimed and renewed by guarded updates on the database clock. The row is the work: the claim, the renewal, and the result update the same row, so there is no second table and no lock order. Idempotency's records carry their own lease the same way (see [idempotency.md](idempotency.md)). Follow that pattern when your work already has a row you own; [Lease on your own row](#lease-on-your-own-row) gives it a generation, a fence, and the lease table's answers without writing the SQL yourself. Use a fenced lease when the work has no row, or when the lease must outlive the row.

Jobs keyed scheduling guards its own rows the same way, with its own generation column: `ReplaceKeyedAsync(key, observedGeneration, ...)` advances only while the row is pending and unclaimed, and reports `StaleGeneration` when a lost-response replay names a generation Jobs already moved past (see [jobs.md](jobs.md)). That check protects exactly one table, Jobs' own. A fenced lease is the same generation guard extracted into a reusable primitive: it fences any caller-owned write, on any table, for any resource a caller names.

### Fence, token, and lease

- **Lease:** time-bounded ownership that ends unless renewed. Expiry alone never stops a paused holder from writing after it resumes.
- **Token:** a number that identifies one grant: `IDistributedLease.FencingToken`, `FencedLease.Generation`, `IdempotentAdmission.Generation`, `NodeIncarnation`. A token protects nothing until something compares it.
- **Fence:** the comparison that refuses a write carrying a superseded token, done atomically with that write. Fencing and Idempotency fence in the database inside your transaction. A lock's `FencingToken` is fenced only if your resource stores the last accepted token and rejects anything not greater than it.

A lock alone never protects data: a holder can pause (garbage collection, a network partition), lose its lock or lease, and resume writing without knowing. Protect a correctness invariant with a fence at the write: a transaction-coupled lock, a fenced lease, an admission generation, or a guarded row update. The classic (Kleppmann) failure a fenced lease catches:

```text
t0  Holder A grants the lease on "order-42", gets generation 1, starts a long GC pause or network partition.
t1  A's lease expires (database clock). A is still paused; it does not know yet.
t2  Holder B grants the lease, takes it over, gets generation 2, does the work, settles it.
t3  A resumes, unaware it lost the lease, and tries to write with generation 1.
    unit.Leases.FenceAsync(leaseAtGen1) reads the row, sees the current generation is 2, and throws
    StaleLeaseException. A's write never lands.
```

Nothing about `t3` depends on A noticing anything: the refusal happens at the database, inside A's own transaction, before A's write commits.

**The limit.** A fence refuses a stale *write*. It cannot recall a side effect A already produced outside the database before `t3`: an email already sent, an external API already called, a message already published to a system this lease does not cover. Design any such side effect to be safe to repeat (idempotent at its own boundary), or gate it behind the fenced write itself (write first, act in a post-commit callback or a relay that only fires from the committed row).

## Core Concepts

### Lease identity and generation

A lease is identified by `(TenantId, Kind, Resource)`: the tenant from `ICurrentTenant.Id` (host scope is `null`), a `kind` that groups leases for sweeping and purging, and a `resource` within that kind. Every successful grant issues a `Generation` strictly greater than any generation ever issued for that identity, including across a purge of the row, because generations come from one store-wide sequence. Generations have gaps (a rolled-back grant leaves one). Compare a generation only for equality with the current one, never by arithmetic.

### Lease state

State is `Active | Settled | Released | Abandoned | Revoked`. "Expired" is never stored: it is `Active` with an expiry at or before the database clock, evaluated fresh inside each statement.

```mermaid
stateDiagram-v2
    [*] --> Active: grant (new generation)
    Active --> Active: renew(g) while live
    Active --> Active: grant over expired (takeover, new generation; refused as Expired under AfterSweep)
    Active --> Settled: settle(g) while live
    Active --> Released: release(g) while live
    Active --> Revoked: revoke(key), live or expired
    Active --> Abandoned: sweep claims expired
    Settled --> Active: grant (new generation)
    Released --> Active: grant (new generation)
    Abandoned --> Active: grant (new generation)
    Revoked --> Active: grant (new generation)
    Settled --> [*]: purge
    Released --> [*]: purge
    Abandoned --> [*]: purge
    Revoked --> [*]: purge
```

`GrantAsync` reads the row and decides. No row, or a terminal row → `Granted` with a new generation; a live `Active` row → `Held` with the current holder's generation and expiry, unless the grant names the holder the row stores (see [Holder](#holder)). An `Active` row past its expiry → `Takeover`, a new generation, and the previous generation in the result. With `LeaseTakeover.AfterSweep`, an `Active` row past its expiry instead answers `Expired` with that attempt's generation and expiry and writes nothing; the lease becomes grantable once a sweep abandons the attempt, the attempt settles or releases, or code revokes it. `RenewAsync`, `SettleAsync`, and `ReleaseAsync` all take the generation they act on and report `Stale` whenever a newer grant replaced it, whichever terminal state ended it otherwise, or (for renew) `Expired` when the generation is current but the lease already lapsed.

### Progress and resume

An executor can record how far it got on each heartbeat: `RenewAsync(lease, duration, progress, ct)` takes a `LeaseProgress(payload, contract)`, opaque bytes plus a contract tag that says how to read them. The progress is written in the same guarded statement that extends the lease, so it is stored only when the renewal succeeds: an `Expired`, `Stale`, `Settled`, `Released`, or `Abandoned` renewal writes nothing, and a stale executor can never overwrite a newer holder's progress. The overload without progress keeps whatever was recorded.

The row keeps the last recorded progress until the work ends:

| Event | Progress on the row | Returned |
| --- | --- | --- |
| Successful renewal with progress | Replaced | — |
| `Takeover` grant | Kept | `LeaseGrantResult.Progress` |
| Sweep abandons the lease | Kept | `ExpiredLease.Progress` |
| `Granted` over an abandoned lease | Kept | `LeaseGrantResult.Progress` |
| Settle, release, or revoke | Cleared | — |
| `Granted` over a settled, released, or revoked lease, or a new lease | None | `null` |

Keeping progress across a takeover means a holder that takes over and crashes before its first heartbeat does not lose the previous holder's cursor. Keeping it across an abandonment means the attempt a sweep handler routes the work to resumes rather than restarts.

```csharp
var grant = await leases.GrantAsync("exports", "order-42", TimeSpan.FromMinutes(5), ct);
if (!grant.IsAcquired) return;

var cursor = grant.Progress is { Contract: "exports.cursor/v1" } progress
    ? ExportCursor.Decode(progress.Payload.Span)   // resume where the last attempt got to
    : ExportCursor.Start;                          // new work, or bytes this version cannot read

await foreach (var batch in export.ReadFromAsync(cursor, ct))
{
    await WriteBatchAsync(batch, ct);
    var renewed = await leases.RenewAsync(
        grant.Lease, TimeSpan.FromMinutes(5), new LeaseProgress(batch.Next.Encode(), "exports.cursor/v1"), ct);
    if (!renewed.IsRenewed) return;               // lost the lease: stop, the next holder resumes
}
```

The resumed attempt must tolerate repeating the work between the last recorded progress and the point the previous holder died, because that work may or may not have landed. Fence the writes that must not repeat.

### Takeover count

Each lease row counts how many times its work was taken from an expired holder since it last settled, was released, or was revoked (the Kubernetes `Lease` `leaseTransitions` signal). A `Takeover` grant adds one, and a sweep that marks the lease `Abandoned` adds one. A `Granted` grant over an abandoned lease adds nothing, because the sweep already counted that abandonment. Settle, release, and revoke reset it to 0. `LeaseGrantResult.TakeoverCount` reports it on every grant (for `Held`, the live holder's count), and `ExpiredLease.TakeoverCount` reports it after the abandonment.

A rising count means executors keep losing the lease before they finish: a crash loop, a renewal cadence too slow for the lease duration, a GC pause or partition longer than the lease, or two workers flapping over one resource. Alert on it one of two ways:

- Set `FencingOptions.TakeoverWarningThreshold`. Every takeover grant or committed sweep abandonment whose count reaches the threshold logs a structured warning (event `FencedLeaseTakeoverThresholdReached` or `FencedLeaseAbandonThresholdReached`, with `Kind`, `Resource`, `TenantId`, `TakeoverCount`, and the generations). Route those events to your alerting. An enlisted grant logs when it returns, so a unit that then rolls back can leave a warning for a takeover that did not commit.
- Read the count yourself from the grant result or the sweep handler, and dead-letter, back off, or page when it passes a budget that fits the work.

The fencing packages emit no metrics.

### Holder

A grant can pass `LeaseGrantOptions` (`Takeover`, `Holder`). Each grant that acquires the lease (`Granted`, `Takeover`, or the first insert) stores the holder on the row, or NULL when the options leave it out. It describes that generation. Renewal, settlement, release, a sweep's abandonment, and a revoke leave it unchanged. A holder follows the key rules: a blank, oversized, or non-portable holder (NUL, an unpaired surrogate, surrounding white space) throws `ArgumentException` before anything is written, on every provider.

- `Holder` is an owner tag such as `cluster/node@incarnation`. A grant that names the holder of a live attempt (ordinal match, judged by the database clock on the row it holds locked) returns `Granted` with that attempt's lease, expiry, takeover count, and progress. It writes nothing and does not extend the expiry. That makes a grant retried after a lost response idempotent, in both takeover modes and inside a unit. Any other grant still answers `Held`, and once the attempt expires the same holder gets a `Takeover` with a new generation.

### Current attempt and revoke

`GetCurrentAsync(kind, resource)` reads the key's row with one clocked statement and no lock. It returns `null` when the key has no row. Otherwise it returns a `LeaseSnapshot` (`Lease`, `Status`, `ExpiresAt`, `Holder`, `TakeoverCount`, `GrantedAt`, `EndedAt`, `ProgressSizeBytes`, `ProgressContract`) that judges the row's own generation by the database clock: `Current` (active and unexpired, so `IsLive` is true), `Expired`, `Settled`, `Released`, `Abandoned`, or `Revoked`, never `Stale`. The tenant comes from `ICurrentTenant`, as for a grant. A per-request check drops the request when the attempt is not live. `GetCurrentAsync(kind, resource, connection, transaction = null, ct)` runs the same statement on the caller's connection, under the same rules as `GetStatusAsync(lease, connection, …)`.

`RevokeAsync(kind, resource)` ends the key's active attempt, live or expired, as `Revoked`, its own state, so a reader can tell an attempt that code outside it stopped from one its holder gave up. It runs one fenced transition on its own transaction and returns the lease it ended, or `null` when no attempt is active (no row, or a row already ended). Like a release, it resets the takeover count and clears the progress, and it keeps the holder. After a revoke, the revoked generation gets these answers:

| Call by the revoked generation | Answer | Writes |
| --- | --- | --- |
| `unit.Leases.FenceAsync` | Throws `StaleLeaseException` with `Reason` `Revoked` | Nothing |
| `GetStatusAsync` | `LeaseFenceStatus.Revoked` | Nothing |
| `RenewAsync` | `LeaseRenewalStatus.Revoked` | Nothing |
| `SettleAsync`, `ReleaseAsync` | `LeaseSettlementStatus.Revoked`, never success, because the attempt did not end itself | Nothing |
| `GetCurrentAsync` | `Status` `Revoked`, with the holder kept and a takeover count of 0 | Nothing |
| `GrantAsync` (any caller) | `Granted` (not `Takeover`) with a new generation, a takeover count of 0, and no progress | The new attempt |

`PurgeAsync` deletes a revoked row once it ended at least `olderThan` ago, as it does a settled or released one.

### The fence

`FenceAsync` is a locking read of the lease row. It throws `StaleLeaseException` unless the generation is current, the lease is `Active`, and it has not expired. The row lock holds that answer true until the caller's transaction ends, so no concurrent grant, renew, or sweep can invalidate it under the still-open write. `LeaseFenceStatus` on the exception says why: `Stale`, `Expired`, `Settled`, `Released`, `Abandoned`, or `Revoked`.

`IFencedLeases.GetStatusAsync(lease)` answers the same question without a lock and outside any unit: `Current` while the generation is current, active, and unexpired by the database clock, otherwise the same reasons. A settlement or release ends the generation, so a token handed to another process (in a message, a JWT claim, a result payload) reads as `Settled` or `Released` afterwards, and as `Stale` once a later grant replaced it. Use it to drop late results and events early; keep the fence for the write itself.

`GetStatusAsync(lease, connection, transaction = null, ct)` gives the same answer on a connection the caller holds. It refuses a connection of another provider's type or to another database, before any statement, and a transaction not bound to that connection. A closed connection is opened for the read and closed again; an open one stays open. Pass the connection's open transaction when it has one: SQL Server refuses a command on such a connection that does not name it, and the read then sees that transaction's own uncommitted writes. The read never retries, because the caller owns the connection. The in-memory provider ignores both arguments.

A relational provider remembers, in process, up to 10,000 generations a status read found replaced by a later grant, and answers `Stale` for them again without a round trip. An absent row is never remembered.

### Sweep and purge

`SweepExpiredAsync(kind, handler, limit)` claims up to `limit` expired `Active` leases of one kind, one per its own owned transaction, marks each `Abandoned` in the same statement that claims it, skipping leases another sweeper holds, and hands it to the handler before committing. Concurrent sweepers never hand one lease to two handlers, and a handler that throws rolls back only its own claim. The sweep never redispatches within one call. Run it from your own cadence (a Jobs cron or hosted service); there is no built-in scheduler.

`unit.Leases.ClaimExpiredAsync(kind, after)` is one claim of the same sweep inside a unit you began, so your handoff can use any writer that joins that unit, EF Core included. It claims the next expired `Active` lease of the kind across every tenant (skipping one another transaction holds), marks it `Abandoned`, and returns it, or `null` when none is left after `after`. Pass the previous result as `after` to continue. The abandonment commits or rolls back with your unit, and the takeover-count warning is logged only once it commits.

`PurgeAsync(kind, olderThan)` deletes `Settled`, `Released`, `Abandoned`, and `Revoked` rows of that kind that ended at least `olderThan` ago, by the database clock, in bounded batches controlled by `FencingOptions.Retention` (`BatchSize`, `MaxBatchesPerRun`, `MaxRunDuration`). Live and expired-but-still-`Active` leases are never touched. For scheduled retention across kinds, configure `FencingOptions.Retention.KindWindows` (opt-in; empty by default), which enables the registered `IRetentionTarget` named `fencing.leases` (run automatically by `headless.retention` when `Headless.Jobs` is installed, or via `retention run --target fencing.leases`).

### Inspect leases

Inject `IFencedLeaseInspector` for an operator view: a dashboard, an admin endpoint, or a support script. `AddHeadlessFencing` registers it with every provider. It reads; it never grants, renews, releases, or deletes. To delete ended leases, call `IFencedLeases.PurgeAsync(kind, olderThan)`. There is no force-release: a new grant's generation already fences the old holder, and releasing a live lease cannot stop what its holder is doing outside the database.

```csharp
var page = await inspector.ListAsync(
    new FencedLeaseQuery { Kind = "exports", State = FencedLeaseStateFilter.Expired, ResourcePrefix = "order-" },
    after: null,          // pass page.Next for the next page
    pageSize: 50,
    ct);

var counts = await inspector.CountAsync(new FencedLeaseQuery { Kind = "exports" }, ct);
var kinds = await inspector.ListKindsAsync(ct);                       // for a kind filter; cache it briefly
var one = await inspector.GetAsync(tenantId: "acme", "exports", "order-42", ct);
```

- **Tenant.** The inspector never reads `ICurrentTenant`. `FencedLeaseQuery.Tenant` is `LeaseTenantFilter.Any` (the default: every tenant and the host scope), `LeaseTenantFilter.Host` (leases granted with no current tenant), or `LeaseTenantFilter.Of(tenantId)`. `GetAsync(tenantId, kind, resource)` takes `null` for the host scope. Use `GetAsync` for a tenant you name, and `IFencedLeases.GetCurrentAsync` for the current tenant.
- **State.** `FencedLeaseStateFilter` is `All`, `Live` (active and unexpired), `Expired` (active past its expiry, waiting for a takeover or a sweep), or `Ended` (settled, released, abandoned, or revoked, the rows `PurgeAsync` deletes). `Live`, `Expired`, and `Ended` partition the rows. The database clock decides `Live` against `Expired` when the statement runs; the caller's clock never does. Each `LeaseSnapshot` says the same through `Status`, `IsLive`, `IsExpired`, and `IsEnded`.
- **Order and paging.** Leases list by tenant (the host scope first), kind, and resource, each ordinal. The position is the lease key, which no write changes, so a page never repeats or skips a lease that changed state since the last page. `pageSize` is 1 to `FencedLeasePage.MaxPageSize` (500); `page.Next` is `null` on the last page.
- **Resource prefix.** `ResourcePrefix` matches case-sensitively and literally on every provider: `%`, `_`, `[`, `*`, and `?` are ordinary characters. It may end in white space (`"report "`) but not start with it. An empty prefix matches every resource.
- **Counts.** `CountAsync(query)` returns `FencedLeaseCounts(Live, Expired, Ended)` and `Total`, each a `LeaseCount(Count, Capped)`, from one statement on one clock instant. Each state stops at `LeaseCount.DefaultCap` (10,000) on its own, so a capped `Live` never hides an exact `Ended`. A state stops reading after one row past the cap, but the database may still scan many rows of other states to find a rare one, so a count over a large table is not free. `Total` is their sum and is `Capped` when any part is. A query `State` other than `All` keeps only that state's count. The number of kinds is `ListKindsAsync().Count`.
- **Kinds.** `ListKindsAsync()` returns every kind with at least one row, of any tenant or state, in ordinal order. A kind whose rows were all purged disappears. It runs a `DISTINCT` over the whole lease table, so a dashboard caches the result for a short time (say a minute) instead of calling it on every page load or keystroke.
- **Progress.** A snapshot carries `ProgressSizeBytes` and `ProgressContract`, never the bytes. Show the size and contract; the payload stays in the store, and only a takeover grant returns it.
- **Holder.** A snapshot carries the `Holder` the grant stored, or `null` when the grant named none.
- **Locking.** Every call is one statement with no transaction and no row lock, so it never delays a grant, fence, or sweep. On SQL Server a list or count skips a row another transaction holds locked (`READPAST`), so it can miss a lease being written at that moment. Invalid arguments (a `null` query, a page size out of range, an undefined state, an empty tenant id, a kind or resource no lease can have) throw before any statement runs.

**Verify:** in a test, grant a lease, expire it, and list with `State = FencedLeaseStateFilter.Expired`: the page holds it with `IsExpired` `true`, and `CountAsync` reports `Expired` `1` for its kind.

### Enlistment

Enlisted calls (`unit.Leases.*`) follow the same rules as `unit.Sequences` (see [unit-of-work.md](unit-of-work.md)):

- The unit must carry a live transaction, on its own connection, on the same database as the configured provider. The in-memory provider instead refuses any unit over a database connection and accepts a resource-less unit (`IUnitOfWorkFactory.RunAsync(operation, ct)`).
- Grant, renew, settle, release, and `ClaimExpiredAsync` mark an *observed*-mode unit non-retryable before they run. The fence read does not.
- Enlisted calls are never retried. A refused call runs no statement and leaves the unit retryable.

Autonomous calls open their own connection at READ COMMITTED and retry only a deadlock or serialization failure raised before the commit (PostgreSQL `40P01`/`40001`, SQL Server 1205/3960), in a fresh transaction, up to three attempts, waiting a jittered delay (`n × 10–50 ms` before retry `n`, on the registered `TimeProvider`) between them.

[HF2004](diagnostics.md#hf2004) reports an `IFencedLeases` grant, renew, settle, or release made while a unit of work is in scope, and its code fix moves the call onto `unit.Leases`. `SweepExpiredAsync`, `GetStatusAsync`, `GetCurrentAsync`, `RevokeAsync`, and `PurgeAsync` are not reported; `RevokeAsync` has no enlisted form.

## Lease on your own row

`FencedRows` (in `Headless.Fencing.Sql`) runs the lease store's transitions on five columns of a table you own, so the work's own final write and the lease's end are one fenced statement on one row. It needs no registration: every call takes the table descriptor, your `DbConnection`, and optionally your open `DbTransaction`.

| Use | When |
| --- | --- |
| The lease table (`IFencedLeases`) | The work has no row of its own, the lease must outlive or precede the row, you need progress or purge, or the lease must join a unit on the configured provider's database |
| A lease on your own row (`FencedRows`) | The work is a row you already write (a job, an import, an order step), and you want its claim, renewals, and final status update fenced by one generation with no second table and no lock order |

**Columns.** Add five columns to the table: `lease_generation` (bigint, default 0), `lease_state` (smallint, default 0, holding `RowLeaseState`: `Idle` 0, `Active`, `Settled`, `Released`, `Abandoned`, `Revoked`), `lease_expires_at` (nullable instant), `lease_holder` (nullable text, at most 200 characters unless the table sets its own limit), and `lease_takeover_count` (int, default 0). `FencedRowColumns` renames any of them. Your own migrations own the DDL; the helper never creates or inserts rows. On SQL Server, the key columns must lead a primary key or an unfiltered index, and text key columns must use `nvarchar` (text parameters bind as `nvarchar`), or transitions fail with SQL Server error 8622 (`FORCESEEK`).

```csharp
var table = FencedRowTable<Guid>.Create(
    PostgreSqlDialect.Instance, "public", "work_items",
    FencedRowKey<Guid>.Scalar("id", SqlColumnType.Guid),
    generationSequence: "work_item_generations"); // optional; see the key-reuse rule

var grant = await FencedRows.GrantAsync(table, connection, null, itemId, TimeSpan.FromMinutes(5),
    new LeaseGrantOptions { Holder = "cluster/node-1@3" }, ct);
if (grant is not { IsAcquired: true }) return;          // null: no row has the key

// ...do the work, renewing with FencedRows.RenewAsync(table, connection, null, grant.Row, duration, ct)...

var settled = await FencedRows.SettleAsync(table, connection, null, grant.Row,
    new FencedRowWrite(Set: "status = @Done",
        Bind: cmd => PostgreSqlDialect.Instance.AddParameter(cmd, "Done", SqlColumnType.Text(32), "done")), ct);
// Settled: the status and the settlement committed together. Stale or Expired: neither was written.
```

**API.** Build a `FencedRowTable<TKey>` once (`Create(dialect, schema, table, key, columns = null, generationSequence = null, holderMaxLength = null, commandTimeoutSeconds = null)`; a `null` schema names the table, and its sequence, unqualified, so the database resolves them as it resolves any unqualified name, and the descriptor's `Name` is the table name alone; a blank schema throws; `commandTimeoutSeconds` bounds each statement, the wait on a row another transaction holds included, and `null` keeps the provider's default). `holderMaxLength` is the width of your holder column, `FencingFieldLimits.HolderMaxLength` (200) by default and at most 850, so a SQL Server index on an `nvarchar` holder stays under the 1700-byte key limit; a value outside 1 to 850 throws `ArgumentOutOfRangeException`. Every grant, claim, `GrantScope.Bind`, and `RevokeHeldByAsync` checks a holder against the table's `HolderMaxLength` and binds it at that width, with `FencedRowKey<TKey>.Scalar(column, type)` or `Composite(parts, read)`. A token is `FencedRow<TKey>(Table, Key, Generation)`, a plain record safe to hand to another process; every call checks that its `Table` names this descriptor and throws `ArgumentException` otherwise.

- `GrantAsync(table, connection, transaction, key, duration, options, ct)` → `FencedRowGrantResult<TKey>?` with the lease table's grant answers (`Granted`, `Held`, `Takeover`, `Expired`, the same-holder rule, `AfterSweep`), or `null` when no row has the key.
- `ClaimAsync(table, connection, transaction, FencedRowClaim(filter, orderBy, batchSize, duration, holder, takeover, bind), ct)` grants up to `batchSize` rows your filter selects that no live attempt holds, each under its own next generation, and returns their tokens.
- `RenewAsync`, `SettleAsync`, `ReleaseAsync`, and `GetStatusAsync` answer as the lease table's verbs do; `AbandonExpiredAsync(batchSize)` abandons up to `batchSize` expired attempts and returns a token for each, carrying the generation it ended; `RevokeAsync(key)` returns the revoked token, or `null` when no attempt was active, idempotency and refusal reasons included. `SettleAsync` and `ReleaseAsync` take an optional `FencedRowWrite` whose `Set` commits with the settlement. `ReleaseAsync(table, connection, transaction, rows, write, ct)` releases a batch in one transaction, in key order, each token judged on its own by its own statement (one round trip per row), and returns the statuses in input order; its optional `FencedRowWrite` (`Set` and `Bind` only) lands on each row its release ends. `RevokeAsync(key, write)` and its batch form `RevokeAsync(table, connection, transaction, keys, write, ct)` (key order, one transaction, the revoked tokens or `null` in input order), and `AbandonExpiredAsync(batchSize, write)`, take an optional `FencedRowWrite` too, so an out-of-band end of an attempt (an operator's cancel, a dead-node or stalled sweep) writes the row's own status in the statement that ends the lease, and the ended attempt's later write is refused. Revoke takes `Set` only; the sweep takes `Set` and a `Condition` that narrows which expired rows it abandons. `RevokeHeldByAsync(table, connection, transaction, holders, batchSize, write, ct)` revokes, in one locked statement that skips rows another transaction holds, up to `batchSize` active attempts (live or expired) whose stored holder is in `holders`, and returns a token for each; its `FencedRowWrite` takes `Set` and a narrowing `Condition`. Call it in a loop until it returns fewer than `batchSize` rows to reclaim a dead node's rows at once. A row it skipped stays leased, so run the loop again on a later pass until those holders have no active attempt left. An empty `holders` returns an empty list without a round trip; a row whose attempt already ended keeps its holder and is not touched.
- `WriteAsync(table, connection, transaction, row, FencedRowWrite(Set, Condition, Returning, Bind), readReturning, ct)` → `SqlFenced<LockedRowLease, TAccepted>`: your write applies only while the generation is current and your `Condition` holds, and keeps the lease active. `Before` is `null` for a missing row; otherwise `Before.Status` is `Current` when the lease was live (so a refusal there means your condition failed) or the reason the lease refused (`Expired`, `Stale`, a terminal state).
- `WriteAndRenewAsync(table, connection, transaction, row, write, duration, readReturning, ct)` is `WriteAsync` that also extends the lease to `duration` from the database clock in the same statement, so the write and the renewal land together or not at all, and `write.Returning` reads the renewed expiry. Use it when an attempt records progress that must not outlive its lease, such as reserving the next attempt of a row a batch claim leased: there is no state where the write landed and the renewal was refused.
- `FenceAsync(table, connection, transaction, row, ct)` locks the row inside your transaction and returns `LeaseFenceStatus`; the lock holds the answer until your transaction ends.
- `SettleAsync` and `ReleaseAsync(table, connection, transaction, row, write, readReturning, ct)` → `SqlFenced<LockedRowLease, TAccepted>` end the attempt the way `WriteAsync` writes: `write.Condition` narrows the fence, `write.Returning` reads columns back, `write.Set` is optional, and `Before.Status` classifies a refusal as `WriteAsync` does (`Current` means your condition failed; `Settled` after a settlement lets a retry tell its first attempt landed). The overloads without `readReturning` reject a `Condition` or `Returning`.
- `GrantScope(table, prefix)` renders grant assignments for a statement you write, such as claiming a job and its subtree: `Assignments(deadlineExpression)` (pass the root's stored expiry so children expire with it), `Bind(command, duration, holder)` (`{prefix}Duration`, `{prefix}Holder`), and `Returning` (key columns, generation, expiry). Each child gets its own generation, so one child's token never fences a sibling. The assignments carry no lease fence: they grant every row your statement selects, a live attempt's included, so your filter must exclude rows a live attempt holds unless the caller already holds them. `RenderClaim(filter, orderBy, set, returning, batchSizeParameter, takeover, deadlineExpression, seek)` renders a whole claim instead, for a consumer that claims rows with columns of its own: the lease's fence (no live attempt, or no active one with `LeaseTakeover.AfterSweep`), the engine's skip-locked locking, the grant plus your `set`, and `Returning` followed by your `returning` columns. Bind it with `Bind` plus your batch size and fragment parameters.

**Sweep handoff.** To act on each expired attempt (move its work to review, append an event, publish a message), call `AbandonExpiredAsync` inside your own transaction and do the handoff for the rows it returns before you commit. The rows stay locked until the transaction ends, concurrent sweepers skip them, and a rollback leaves them expired and `Active` for the next sweep. This is `unit.Leases.ClaimExpiredAsync` for a row lease; a `batchSize` of 1 keeps one failed handoff from rolling back the others. The abandoned attempt then reads `Abandoned` to its own renewal, write, and settlement.

```csharp
await using var tx = await db.Database.BeginTransactionAsync(ct);
var abandoned = await FencedRows.AbandonExpiredAsync(table, db.Database.GetDbConnection(),
    db.Database.CurrentTransaction!.GetDbTransaction(), batchSize: 1, cancellationToken: ct);
if (abandoned is [var row])
{
    var item = await db.WorkItems.SingleAsync(w => w.Id == row.Key, ct);
    item.Status = "needs_review";
    await db.SaveChangesAsync(ct);
}
await tx.CommitAsync(ct);
```

Every transition decides on the database clock after it locks the row, and compares the holder ordinally. With a `null` transaction a writing call opens a READ COMMITTED transaction (and the connection, if closed) and commits it; with your transaction it enlists and never commits. Nothing retries. Your fragments (`Set`, `Condition`, `Filter`, `OrderBy`) are trusted SQL over unqualified columns: never build them from input. Parameter names starting with `Lease`, and `now` and `applied`, are reserved, and a `Bind` that adds one throws `ArgumentException` before any statement runs. `Duration` must be between 1 microsecond and 36,500 days (truncated to whole microseconds); `FencingOptions` bounds do not apply, because nothing here reads options. `RowLeaseRules` holds the same decisions as pure functions over a `RowLeaseSnapshot` and an explicit `now`, for a provider that decides in C#.

**Key reuse.** Without a sequence, each row counts its own generations from the value it stores, so a stale token is refused only while its row lives. Delete a row and insert another under the same key and the new row counts from 0 again: a worker still holding generation 3 of the old row is accepted once the new row reaches generation 3. Never reuse a key while a token for it can still be in flight, or pass `generationSequence`, whose values only grow across the whole table (or every table that shares it). A sequence lives in the table's schema (unqualified when the schema is `null`), under the name you pass unquoted.

**Entity Framework Core.** `Headless.Fencing.EntityFramework` maps the five columns as a `RowLeaseSnapshot` complex property and builds the descriptor from the model, so the table, schema, key, and column names follow whatever naming your context uses. The transitions stay `FencedRows` calls on the context's own connection and transaction, so a settlement commits or rolls back with the context's `SaveChangesAsync` writes:

```csharp
// OnModelCreating
modelBuilder.Entity<WorkItem>().HasRowLease(w => w.Lease);          // RowLeaseSnapshot Lease { get; set; }
modelBuilder.UseFencingDatabaseClock(PostgreSqlDialect.Instance);    // for WhereLeaseLive / WhereLeaseGrantable

// a unit of work
var table = db.FencedRowTable<WorkItem, Guid>(w => w.Lease, PostgreSqlDialect.Instance); // cached per model
await using var tx = await db.Database.BeginTransactionAsync(ct);
item.Status = "done";
await db.SaveChangesAsync(ct);                                       // never writes the lease columns
var settled = await FencedRows.SettleAsync(table, db.Database.GetDbConnection(),
    db.Database.CurrentTransaction!.GetDbTransaction(), row, cancellationToken: ct);
if (settled == LeaseSettlementStatus.Settled) await tx.CommitAsync(ct); // Stale or Expired: roll back
```

`WhereLeaseLive(w => w.Lease)` and `WhereLeaseGrantable(w => w.Lease)` select candidates by the database clock; they decide nothing, and the transition run on a candidate re-checks the lease after its row lock. See [Headless.Fencing.EntityFramework](#headlessfencingentityframework).

**SQLite.** SQLite has no row locks: every write, a claim included, takes the database write lock, so concurrent claimers run one after another instead of skipping each other's rows. A `generationSequence` on SQLite is a one-row table (`id` 1, `value`) whose value a trigger on the generation column raises. Your migrations create both, as they create the lease columns. Every row a single claim or grant scope grants shares one generation, each still above that row's earlier ones, which is all the fence needs.

## Choosing a Provider

| Provider | Use when | Avoid when | Trade-off |
| --- | --- | --- | --- |
| `Headless.Fencing.PostgreSql` | Enlisted callers run their units on PostgreSQL | Callers run on SQL Server | Concurrent sweepers skip each other's claimed rows |
| `Headless.Fencing.SqlServer` | Enlisted callers run their units on SQL Server | Callers run on PostgreSQL | Concurrent sweepers skip each other's claimed rows, with or without read committed snapshot isolation |
| `Headless.Fencing.Sqlite` | Every process that shares the leased work runs on one host and one SQLite file | A lease must be granted inside a caller's unit (`unit.Leases.GrantAsync`), or many writers contend | Every call holds the database write lock; enlisted grant is refused, autonomous grant and every other enlisted call work; the host clock decides expiry |
| `Headless.Fencing.InMemory` | Tests, local development, or a single-instance host with no relational database (for example Redis-only) | Several processes share the leased work, or a fence must guard writes that commit in a database | Leases live in one process and vanish on restart; the registered `TimeProvider` decides expiry; enlisted calls run only on resource-less units, so a fence cannot join a database transaction |

A relational provider must sit on the database enlisted units run on; lease rows are written inside the unit's own transaction, on its own connection.

---

## Headless.Fencing.Abstractions

Consumer contracts: `IFencedLeases`, `FencedLease`, the grant/renewal/settlement/sweep result types, `StaleLeaseException`, and the `unit.Leases` accessor.

### Setup

```bash
dotnet add package Headless.Fencing.Abstractions
```

Reference it from code that grants, renews, or fences leases. Registration lives in `Headless.Fencing` and the provider packages.

**Verify:** nothing to verify alone. Reading `unit.Leases` throws `InvalidOperationException` naming `AddHeadlessFencing` when no provider is registered.

### Design and runtime behavior

- `IFencedLeases`: `GrantAsync(kind, resource, duration, ct)`, `GrantAsync(kind, resource, duration, takeover, ct)`, and `GrantAsync(kind, resource, duration, options, ct)` → `LeaseGrantResult` (`Status`: `Granted` | `Held` | `Takeover` | `Expired`; `Lease`, `ExpiresAt`, `HolderGeneration`, `PreviousGeneration`, `TakeoverCount`, `Progress`, `IsAcquired`). `LeaseTakeover` is `Allowed` (the default: take an expired attempt over) or `AfterSweep` (answer `Expired` until a sweep, settlement, release, or revoke ends it); an undefined value throws `InvalidEnumArgumentException`. `LeaseGrantOptions` carries `Takeover` (default `Allowed`) and `Holder`; a null `options` throws `ArgumentNullException`. `GetCurrentAsync(kind, resource, ct)` and `GetCurrentAsync(kind, resource, connection, transaction = null, ct)` → `LeaseSnapshot?`. `RevokeAsync(kind, resource, ct)` → `FencedLease?`. `GetStatusAsync(lease, ct)` → `LeaseFenceStatus` (`Current` | `Stale` | `Expired` | `Settled` | `Released` | `Abandoned` | `Revoked`), read without a lock; `GetStatusAsync(lease, connection, transaction = null, ct)` → the same, on the caller's `DbConnection`. `RenewAsync(lease, duration, ct)` and `RenewAsync(lease, duration, progress, ct)` → `LeaseRenewalResult` (`Status`: `Renewed` | `Expired` | `Stale` | `Settled` | `Released` | `Abandoned` | `Revoked`; `ExpiresAt`; `IsRenewed`). `SettleAsync` / `ReleaseAsync(lease, ct)` → `LeaseSettlementStatus` (`Settled` | `Released` | `Stale` | `Expired` | `Abandoned` | `Revoked`); both are idempotent for the same generation. `SweepExpiredAsync(kind, handler, limit, ct)` → `LeaseSweepResult(Handled, Failures)`, where `Failures` are `LeaseSweepFailure(Lease, Exception)`. `PurgeAsync(kind, olderThan, ct)` → the row count deleted.
- `FencedLease(TenantId, Kind, Resource, Generation)`: a plain record, safe to persist or hand to another process; `ExpiredLease` adds `ExpiresAt`, `TakeoverCount`, and `Progress` for the value a sweep hands its handler.
- `LeaseProgress(payload, contract)` copies the payload and exposes `Payload` (`ReadOnlyMemory<byte>`) and `Contract`. See [Progress and resume](#progress-and-resume).
- `LeaseSnapshot` has `required init` properties `Lease`, `Status`, `ExpiresAt`, `Holder`, `TakeoverCount`, `GrantedAt`, `EndedAt`, `ProgressSizeBytes`, and `ProgressContract`, and adds `IsLive`, `IsExpired`, and `IsEnded`. It never carries progress bytes. See [Holder](#holder) and [Current attempt and revoke](#current-attempt-and-revoke).
- `unit.Leases` (namespace `Headless.UnitOfWork`) returns a `UnitOfWorkLeases` bound to the unit; repeated reads on one unit return the same instance. It mirrors `IFencedLeases` (grant with no options, a `LeaseTakeover`, or `LeaseGrantOptions`; renew, settle, release) plus `FenceAsync(lease, ct)`, which throws `StaleLeaseException` rather than returning a status, and `ClaimExpiredAsync(kind, after = null, ct)` → `ExpiredLease?`, one sweep claim inside the unit.
- `unit.Leases` throws `InvalidOperationException` naming `AddHeadlessFencing` when no provider registered the feature.
- Leases on a consumer's own row: `FencedRow<TKey>`, `FencedRowGrantResult<TKey>`, `RowLeaseState`, `RowLeaseSnapshot`, `RowLeaseTransition<TStatus>`, and the pure `RowLeaseRules` (`Grant`, `Renew`, `Settle`, `Release`, `Revoke`, `Judge`, `AbandonIfExpired`; every decision that depends on expiry takes an explicit `now`). See [Lease on your own row](#lease-on-your-own-row).

---

## Headless.Fencing

Registration, key resolution, the read-only lease inspector, and the provider seam.

### Setup

```bash
dotnet add package Headless.Fencing
```

Applications reach it through a provider package; call `AddHeadlessFencing` as shown in [Orientation](#orientation).

**Verify:** `AddHeadlessFencing` throws `InvalidOperationException` when no provider or more than one is chosen. A grant or renewal duration outside the configured bounds throws `ArgumentOutOfRangeException`.

### Configuration

| Builder member | Effect |
| --- | --- |
| `ConfigureOptions()` / `ConfigureOptions(IConfiguration)` / `ConfigureOptions(Action<FencingOptions>)` / `ConfigureOptions(Action<FencingOptions, IServiceProvider>)` | Binds `Headless:Fencing` (`FencingOptions.SectionPath`), a custom section, or configures in code: sets `MinimumLeaseDuration` (default 1 second, at least 1 microsecond) and `MaximumLeaseDuration` (default 1 day, at most 36,500 days); every grant and renewal duration must fall within these bounds, and is then applied truncated to whole microseconds (never below `MinimumLeaseDuration` or 1 microsecond), the finest resolution every provider stores, so a lease expires at the same offset from its grant on every provider. Also sets `TakeoverWarningThreshold` (default `null`, off; must be positive when set) and `Retention` (`FencingRetentionOptions`: opt-in `KindWindows` dictionary mapping lease kind to retention window, plus `BatchSize` 500, `MaxBatchesPerRun` 20, `MaxRunDuration` 30s) |
| `ConfigureStorage()` / `ConfigureStorage(IConfiguration)` / `ConfigureStorage(Action<FencingStorageOptions>)` | Binds `Headless:Fencing:Storage` (`FencingStorageOptions.SectionPath`), a custom section, or configures in code: sets `Schema` (default `"headless"`, the schema every Headless feature shares), the schema the lease table and its generation sequence live in (`fencing_leases` and `fencing_lease_generations` on PostgreSQL, `FencingLeases` and `FencingLeaseGenerations` on SQL Server) |

`Headless.Fencing` and the relational provider packages (`Headless.Fencing.PostgreSql`, `Headless.Fencing.SqlServer`, `Headless.Fencing.Sqlite`) ship generated `ConfigurationSchema.json` files for `appsettings.json` completion; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion). Parameterless `UsePostgreSql()`, `UseSqlServer()`, and `UseSqlite()` bind `Headless:Fencing:{Provider}` (`*FencingOptions.SectionPath`) when present and fall back to the shared `Add*Sql` connection when `ConnectionString` is not set there.

### Design and runtime behavior

- `AddHeadlessFencing` requires exactly one `Use…` provider call and throws when there are none, several, or it is called twice.
- It registers `IFencedLeases`, `IFencedLeaseInspector`, and `IUnitOfWorkLeases` as singletons. When the host registered no `ICurrentTenant`, it registers the async-local one, so `ICurrentTenant.Change(...)` changes the tenant a grant sees.
- `IFencedLeaseInspector`: `ListAsync(query, after, pageSize, ct)` → `FencedLeasePage(Items, Next)`, `GetAsync(tenantId, kind, resource, ct)` → `LeaseSnapshot?`, `ListKindsAsync(ct)` → `IReadOnlyList<string>`, and `CountAsync(query, ct)` → `FencedLeaseCounts`. `FencedLeaseQuery` carries `Tenant` (`LeaseTenantFilter`), `Kind`, `ResourcePrefix`, and `State` (`FencedLeaseStateFilter`); `FencedLeasePosition(TenantId, Kind, Resource)` is the page cursor. See [Inspect leases](#inspect-leases).
- `ILeaseStore` is the provider seam. Applications do not call it; see [For store authors](#for-store-authors).
- The relational providers share one lease store; see [Headless.Fencing.Sql](#headlessfencingsql).

### For store authors

To store leases elsewhere, implement `ILeaseStore` and register it from your own `IFencingProviderOptionsExtension`: its `AddServices(services)` registers the store as a singleton (`services.TryAddSingleton<ILeaseStore, TStore>()`) and the unit-of-work factory (`services.AddUnitOfWork()`). Expose a `Use…` extension that calls `setup.RegisterExtension(...)` on `HeadlessFencingSetupBuilder`, so `AddHeadlessFencing` counts it as the one provider. Argument, tenant, duration, and unit-state checks run before a call reaches the store, and every lease is addressed by `LeaseKey(TenantId, Kind, Resource)`.

Rules every store honors:

- **One clock snapshot per decision.** "Expired" is never stored: it means `Active` with an expiry at or before the store clock, read inside the statement that decides, after the row's lock is held.
- **Generations only grow per key**, including after a purge of the row. Draw them from one store-wide counter, and only after the grant holds the row's lock.
- **Progress and takeover count.** A takeover grant and a sweep's abandonment each add one to the count and keep the progress. A grant over an abandoned row keeps both without adding. Settle, release, and revoke clear both. A grant that acquires the lease returns the row's count and, unless the row was settled, released, or revoked, its progress. A `Held` grant returns the holder's count and no progress.
- **Holder.** Every grant that acquires the lease writes the holder from its options, or clears it when the options carry none. Settle, release, abandonment, and revoke keep it. A grant whose holder equals (ordinally) the stored holder of an active, unexpired row returns that row's lease as granted, with its expiry, count, and progress, and writes nothing.
- **Autonomous verbs** commit before they return and retry a transient fault raised before the commit. **Enlisted verbs** (`…EnlistedAsync`) run inside the unit, never commit, and never retry.

| Member | What it must do |
| --- | --- |
| `BeginOwnedUnitAsync(ct)` | Begin a unit that `ValidateEnlistment` accepts, so a sweep can claim a lease and run its handler in one unit the sweep commits. |
| `ValidateEnlistment(unit)` | Throw `InvalidOperationException` when the unit cannot host the store's commands: no live transaction of the store's own provider, another database, or a closed connection. An in-process store refuses a unit whose work commits in a database. |
| `GrantAsync(key, duration, options, ct)` and `GrantEnlistedAsync(unit, …)` | Decide as [Lease state](#lease-state) describes, honoring `options.Takeover` and `options.Holder`, and return `LeaseGrantResult`. The enlisted form keeps the row locked until the transaction ends. |
| `RenewAsync(key, generation, duration, progress, ct)` and `RenewEnlistedAsync(unit, …)` | Extend the lease and, only when the renewal succeeds, store `progress` in the same guarded write. A `null` `progress` keeps the stored one. Return `LeaseRenewalResult`. |
| `SettleAsync(key, generation, ct)` and `SettleEnlistedAsync(unit, …)` | Return `Settled` when the lease settled now or was already settled at this generation, otherwise the refusal. An absent row is `Stale`. |
| `ReleaseAsync(key, generation, ct)` and `ReleaseEnlistedAsync(unit, …)` | Return `Released` when the lease was released now or already at this generation, otherwise the refusal. An absent row is `Stale`. |
| `FenceEnlistedAsync(unit, key, generation, ct)` | Read the row with an update-intent lock that holds until the transaction ends, and report whether the generation is current, active, and unexpired. Never take a shared lock: a waiting grant would take the update lock first and the fencing transaction's own settle would deadlock. |
| `GetStatusAsync(key, generation, ct)` | Answer the same question on the store's own connection without a row lock. |
| `GetStatusAsync(key, generation, connection, transaction, ct)` | Answer it as one statement on the caller's connection, opening it when closed. Never retry. Throw when the connection is another provider's type or reaches another database, or the transaction is not bound to it. A store without a database ignores both arguments. |
| `GetCurrentAsync(key, ct)` and `GetCurrentAsync(key, connection, transaction, ct)` | Return the row's attempt as a `LeaseSnapshot` (generation, state by the store clock, expiry, takeover count, holder, grant and end instants, progress size and contract), or `null` with no row. Never read the progress bytes into the snapshot. The connection overload follows the `GetStatusAsync` connection rules. |
| `ListAsync(filter, after, limit, ct)` | Return at most `limit` snapshots that `LeaseListFilter` matches, in (tenant id, kind, resource) ordinal order, strictly after the stored key `after`, judged on one clock read, with no row lock or transaction. A `null` filter part matches every row; `TenantId` is the stored tenant (empty for the host scope). The resource prefix matches ordinally and literally. |
| `CountAsync(filter, cap, ct)` | Count the live, expired, and ended rows the filter matches in one read, each stopping at `cap` (count at most `cap + 1` rows per state and report the excess as capped). A filter state other than `All` counts only that state. |
| `ListKindsAsync(ct)` | Return every distinct kind with a row, in ordinal order. |
| `RevokeAsync(key, ct)` | End the active attempt, live or expired, as revoked, committed before it returns. Clear progress and takeover count, keep the holder, and return the ended lease or `null`. |
| `ClaimExpiredEnlistedAsync(unit, kind, after, ct)` | Claim one expired, active lease of `kind` inside the unit, skipping rows another transaction holds, and mark it abandoned in the same statement. Visit leases in (expiry, tenant id, resource) order, strictly after `after`; a `null` `after` starts from the earliest expiry. Return the `ExpiredLease` with its count after the abandonment and its last progress, or `null` when none is left. |
| `PurgeAsync(kind, olderThan, ct)` | Delete, in bounded batches on the store's own connection, the settled, released, abandoned, and revoked leases of `kind` that ended at least `olderThan` before the store clock. Return the count deleted. `IFencedLeases.PurgeAsync` and `fencing.leases` drive `PurgeBatchAsync` directly. |
| `PurgeBatchAsync(kind, olderThan, batchSize, ct)` | Delete at most `batchSize` settled, released, abandoned, or revoked leases of `kind` that ended at least `olderThan` before the store clock, in one transaction on the store's own connection, skipping rows held by concurrent transactions. Return the count deleted. |

A relational store can build its statements on the SQL store kit; see [Store statement kit](sql.md#store-statement-kit-for-provider-authors).

**Verify:** with your `Use…` call, `AddHeadlessFencing` resolves `IFencedLeases`. In a test, a second grant of a live lease answers `Held`, a grant after the lease expires answers `Takeover` with a higher `Generation`, and `unit.Leases.FenceAsync` with the earlier generation throws `StaleLeaseException`.

---

## Headless.Fencing.Sql

The relational lease store the PostgreSQL, SQL Server, and SQLite providers share.

### Setup

```bash
dotnet add package Headless.Fencing.Sql
```

Each relational provider package references it, so applications install the provider instead.

**Verify:** see the provider's Verify step. `FencedRows` needs no registration.

### Design and runtime behavior

- Renew, settle, release, and the fence each lock the lease row, waiting out any other holder, and then decide and write in one statement, so the check and the write cannot disagree. A grant draws a generation only when it applies. A first grant of a key never raises a duplicate-key error inside a caller's transaction.
- The database clock is read once per deciding statement, after its locks are held, so a lock wait never makes a lease look live past its expiry.
- Each provider creates its table, indexes, and sequence as one schema step through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts).
- `FencedRows`, `FencedRowTable<TKey>`, `FencedRowKey<TKey>`, `FencedRowColumns`, `FencedRowWrite`, `FencedRowClaim`, `LockedRowLease`, and `FencedRowGrantScope<TKey>` run the same transitions on a consumer's own table; see [Lease on your own row](#lease-on-your-own-row).
- `RelationalFencingOptions`, the options base every relational provider's options derive from (`PostgreSqlFencingOptions`, `SqlServerFencingOptions`, `SqliteFencingOptions`): `ConnectionString` and `CommandTimeout` (positive, at most 1 hour; default 30 seconds).

---

## Headless.Fencing.InMemory

Process-memory storage for tests, local development, and single-instance hosts.

### Setup

```bash
dotnet add package Headless.Fencing.InMemory
```

```csharp
builder.Services.AddHeadlessFencing(setup => setup.UseInMemory());
```

`UseInMemory()` takes no options. A host outside `Development` and `Test` that registers it fails to start until you allow the `Fencing.InMemory` [development-only rule](utilities.md#development-only-rules). It registers `TimeProvider.System` and the unit-of-work factory when the host has not. Register a `FakeTimeProvider` first to drive expiry in tests.

**Verify:** no startup signal. In a test, grant a lease, advance the `FakeTimeProvider` past its duration, and assert a second grant answers `Takeover`.

### Design and runtime behavior

- Leases live in a singleton table in this process and disappear when it stops. They coordinate only the callers of this process: two processes each with `UseInMemory()` each grant the same lease. Use a relational provider for work several processes share.
- The registered `TimeProvider` decides expiry, read once per call after the key's lock is held. A lease whose expiry equals the clock's instant is already expired.
- Every verb takes an exclusive per-key lock, so grants, renewals, settlements, and releases of one key serialize. Generations come from one process-wide counter, so they grow per key across releases, takeovers, and purges, but restart from 1 when the process restarts, when every earlier lease is gone too.
- Enlisted calls (`unit.Leases`) run only on a resource-less unit (`IUnitOfWorkFactory.RunAsync(operation, ct)`); a unit over a database connection or `DbContext` is refused with `InvalidOperationException`, because in-memory state cannot commit or roll back with that transaction. The unit is the commit boundary: the key's lock is held until the unit ends, the call's writes reach the table only when the unit completes, and a rollback or a dispose without completing drops them. One unit may touch the same key again (fence, then settle) without waiting on itself.
- `FenceAsync` holds the key until the unit ends, so no grant, renewal, or sweep in this process changes the lease under the unit. It guards nothing outside the process and is not coupled to any database transaction: writes the unit makes to a database are not fenced atomically.
- Completion callbacks the unit registered before its first lease call run before the lease writes are visible; a callback that waits on the same key there would wait until the unit ends. Register such work after the lease calls, or run it after the unit completes.
- There is no deadlock detection. Units that lock several keys must lock them in one consistent order. Pass a cancellation token that bounds the wait.
- Sweeps skip a key another unit holds (the in-memory form of `SKIP LOCKED`) and visit expired leases in (expiry, tenant id, resource) order, compared ordinally. Each claim runs in a resource-less owned unit, so the handler's handoff must be something that joins such a unit (for example `unit.Outbox` on the in-memory messaging storage) or is idempotent.
- `PurgeAsync` deletes ended leases past the cutoff and skips a key a unit holds; an age reaching past the earliest representable instant deletes nothing.

---

## Headless.Fencing.PostgreSql

PostgreSQL storage.

### Setup

```bash
dotnet add package Headless.Fencing.PostgreSql
```

```csharp
builder.Services.AddHeadlessFencing(setup => setup.UsePostgreSql(connectionString));
// or reuse the connection from services.AddPostgreSqlSql(connectionString): setup.UsePostgreSql();
// or: setup.UsePostgreSql(builder.Configuration.GetSection("Fencing"));
// or: setup.UsePostgreSql(options => { options.ConnectionString = cs; options.CommandTimeout = TimeSpan.FromSeconds(10); });
```

The parameterless overloads and the shared `headless` schema are described in [sql.md § Shared connection and schema for storage features](sql.md#shared-connection-and-schema-for-storage-features).

Enlisted calls need a unit begun over an Npgsql connection or an EF `DbContext` on this same database (`AddUnitOfWork()`, added automatically, or the EF unit-of-work package).

**Verify:** `dotnet MyApp.dll resources provision -k Schema` reports `Ok` for the `PostgreSql/headless/Fencing` resource. A host started before that fails, naming the resource and `resources provision`.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `ConnectionString` | required unless `DataSource` is set | The database that holds the leases and that enlisted units must run on |
| `DataSource` | `null` | Caller-owned `NpgsqlDataSource` (not disposed by Headless). Takes precedence over `ConnectionString`; inherited by parameterless `UsePostgreSql()` when `AddPostgreSqlSql` uses a data source |
| `CommandTimeout` | 30 seconds | Also bounds how long a grant waits behind another transaction's open fence |

The lease row stores progress as `progress bytea` plus `progress_contract varchar(256)` (both null or both set), the count as `takeover_count integer NOT NULL DEFAULT 0`, and the holder as `holder varchar(200) COLLATE "C"`.

### Design and runtime behavior

- The verbs are the shared relational store's (see [Headless.Fencing.Sql](#headlessfencingsql)). Two first grants of one key race safely: the loser rereads the committed row and decides again.
- Sweep claims and purge batches skip a lease another sweeper is already claiming instead of waiting on it.
- The autonomous path opens its own connection at READ COMMITTED and retries a transient fault raised before the commit (a deadlock or serialization failure, `40P01`, `40001`, or anything Npgsql reports as transient) up to 3 attempts with a jittered delay between them, never a fault from the commit or a statement that ran past `CommandTimeout`; the enlisted path runs on the unit's own connection and transaction with no retry.
- The table and sequence are one schema step (`Fencing/1`) that `resources provision` applies through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts). A host start only verifies the step and fails fast when it is missing; see [Resource provisioning](utilities.md#resource-provisioning).

---

## Headless.Fencing.SqlServer

SQL Server storage.

### Setup

```bash
dotnet add package Headless.Fencing.SqlServer
```

```csharp
builder.Services.AddHeadlessFencing(setup => setup.UseSqlServer(connectionString));
// or reuse the connection from services.AddSqlServerSql(connectionString): setup.UseSqlServer();
```

The parameterless overloads and the shared `headless` schema are described in [sql.md § Shared connection and schema for storage features](sql.md#shared-connection-and-schema-for-storage-features).

Enlisted calls need a unit begun over a SqlClient connection or an EF `DbContext` on this same database (`AddUnitOfWork()`, added automatically, or the EF unit-of-work package). Name the database explicitly (`Initial Catalog`) in the connection string.

**Verify:** `dotnet MyApp.dll resources provision -k Schema` reports `Ok` for the `SqlServer/headless/Fencing` resource. A host started before that fails, naming the resource and `resources provision`.

The lease row stores progress as `Progress varbinary(max)` plus `ProgressContract nvarchar(256)` (both null or both set), the count as `TakeoverCount int NOT NULL DEFAULT 0`, and the holder as `Holder nvarchar(200)`. The holder is compared ordinally in the store, never by the column's collation.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `ConnectionString` | required | The database that holds the leases and that enlisted units must run on |
| `CommandTimeout` | 30 seconds | Also bounds how long a grant waits behind another transaction's open fence |

### Design and runtime behavior

- The verbs are the shared relational store's (see [Headless.Fencing.Sql](#headlessfencingsql)). Two first grants of one key serialize on a per-key transaction-owned `sp_getapplock` (without `HOLDLOCK` range locks), so the insert never collides. A caller's `XACT_ABORT ON` transaction is never doomed by a lease statement.
- Sweep claims and purge batches skip rows another transaction holds, with or without read committed snapshot isolation.
- The autonomous path opens its own connection at READ COMMITTED and retries a transient fault raised before the commit (a deadlock or snapshot update conflict, 1205, 3960, a lock timeout, 1222, or a connection fault EF Core's SQL Server retry set covers) up to 3 attempts with a jittered delay between them, never a fault from the commit; the enlisted path runs on the unit's own connection and transaction with no retry.
- The table and sequence are one schema step (`Fencing/1`) that `resources provision` applies through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts).

---

## Headless.Fencing.Sqlite

SQLite storage for fenced leases.

### Setup

```bash
dotnet add package Headless.Fencing.Sqlite
```

```csharp
builder.Services.AddHeadlessFencing(setup => setup.UseSqlite("Data Source=/var/lib/app/app.db"));
// or reuse the connection from services.AddSqliteSql(connectionString): setup.UseSqlite();
```

Use a database file: the store and the schema runner open their own connections. Every process sharing the leases must run on the host that holds the file, because SQLite locking does not work over a network file system. That also makes the host clock the one clock that judges expiry.

**Verify:** `dotnet MyApp.dll resources provision -k Schema` reports `Ok` for the `Sqlite/headless/Fencing` resource. A host started before that fails, naming the resource and `resources provision`.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `ConnectionString` | required | The database file that holds the leases; an enlisted call is accepted only on a SQLite unit whose connection reaches the same file |
| `CommandTimeout` | 30 seconds | Also bounds how long a call waits for another writer's database lock |

### Design and runtime behavior

- **Enlisted grant is refused.** `unit.Leases.GrantAsync` throws `NotSupportedException` before it touches the unit, including the unit an expired-lease sweep passes to its handler. SQLite has no counter that ignores transactions, so a generation drawn in a rolled-back unit would be drawn again and two holders could carry the same token. Use `IFencedLeases.GrantAsync`, which commits before it returns the lease. The unit can still renew, settle, release, or fence a lease granted that way.
- The verbs are the shared relational store's (see [Headless.Fencing.Sql](#headlessfencingsql)). Every transaction begins `IMMEDIATE` and holds the database write lock in place of the row lock, so grants, fences, and settlements of every key serialize on the file, and a sweep never meets a lease another transaction holds.
- A purge never resets generations: a lease granted again after its row was purged still gets a higher generation.
- `SQLITE_BUSY` before the commit is retried in a fresh transaction, like a lock timeout on the other providers. The wait holds a thread-pool thread; see [sql.md § SQLite in the kit](sql.md#sqlite-in-the-kit).
- The sequence table, lease table, indexes, and triggers are one schema step (`Fencing/1`) that `resources provision` applies through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts).

## Headless.Fencing.EntityFramework

Entity Framework Core mapping for a lease on your own row: the lease columns as a complex property, the `FencedRowTable<TKey>` descriptor built from the model, and LINQ candidate filters on the database clock.

### Setup

```bash
dotnet add package Headless.Fencing.EntityFramework
```

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.Entity<WorkItem>(item =>
    {
        item.ToTable("work_items");
        item.HasRowLease(w => w.Lease); // or HasRowLease(w => w.Lease, new FencedRowColumns { State = "LeaseState", ... })
    });
    modelBuilder.UseFencingDatabaseClock(PostgreSqlDialect.Instance);
}
```

No service registration: the package adds model-builder, `DbContext`, and `IQueryable` extensions, and the transitions are the static `FencedRows` methods of [Headless.Fencing.Sql](#headlessfencingsql). Your migrations create the columns, from the mapping like any other property.

**Verify:** the next migration you add creates the five lease columns. `db.FencedRowTable<WorkItem, Guid>(w => w.Lease, dialect)` throws `InvalidOperationException` when the lease is not mapped with `HasRowLease`. In an integration test, `FencedRows.GrantAsync` on an inserted row returns `IsAcquired` `true`, and a second grant answers `Held`.

### Design and runtime behavior

- **Mapping.** `HasRowLease(lease, columns = null)` maps `RowLeaseSnapshot` as a complex property onto `lease_generation` (default 0), `lease_state` (smallint, default `Idle`), `lease_expires_at`, `lease_holder` (at most 200 characters), and `lease_takeover_count` (default 0), or the names `FencedRowColumns` gives. EF Core never writes the five columns on update, so `SaveChangesAsync` on a tracked entity cannot overwrite a lease a transition changed after the entity was read; an insert writes them, and a new entity's default `RowLeaseSnapshot` is an idle lease.
- **Descriptor.** `context.FencedRowTable<TEntity, TKey>(lease, dialect, key = null, generationSequence = null)` reads the table, schema, key column, and lease column names from the relational model, and caches the descriptor per model when `key` is `null`. It throws `ArgumentException` when `dialect` does not run on the context's connection type, and `InvalidOperationException` when the lease was not mapped with `HasRowLease`, the entity maps to more than one table (entity splitting, table-per-type), the primary key has several columns and no `key` is given (pass `FencedRowKey<TKey>.Composite`), or `TKey` is not the primary key's CLR type. A single-column key binds in the type its value converter stores (`Guid`, `long`, `int`, `short`, `string`, or a byte array; anything else throws `NotSupportedException`), so a strongly typed id works as `TKey`. On SQL Server, the mapped key columns must lead a primary key or an unfiltered index (with text keys stored as `nvarchar`, not `IsUnicode(false)`), or transitions fail with error 8622.
- **Addressing.** The table's schema is the one EF Core maps it to: its own (`ToTable(name, schema)`), else the model's `HasDefaultSchema`. With neither, the descriptor names the table without a schema and never guesses one, so PostgreSQL resolves it through `search_path` and SQL Server through the user's default schema, as EF Core's own SQL does. On SQLite, which has no schemas, the table is always unqualified. `generationSequence` follows the table's schema, so on SQLite it names a plain sequence table.
- **Transitions.** Pass `context.Database.GetDbConnection()` and `context.Database.CurrentTransaction?.GetDbTransaction()`. With a transaction the call enlists and the context's commit or rollback decides both; with none it runs in its own transaction, so open the connection first (`OpenConnectionAsync`) when you want it to stay open across calls.
- **Candidate queries.** `WhereLeaseLive` keeps rows that are `Active` and expire after the database clock; `WhereLeaseGrantable` keeps every other row (idle, ended, or expired). The clock is the one `UseFencingDatabaseClock(dialect)` maps (`clock_timestamp()`, `SYSUTCDATETIME()`, or SQLite's `'now'` in the dialect's text format); without it the query fails to translate, and outside a query the clock throws `InvalidOperationException`. A candidate can be granted or expire between the read and the transition, so use these to select work and the transition's answer to decide it.
- **Not provided.** A fenced `ExecuteUpdate`: a write fenced by the generation is `FencedRows.WriteAsync` or the `FencedRowWrite` of a settlement. `IFencedLeaseInspector` does not read leases kept on your own rows; query your entity with `WhereLeaseLive` or `WhereLeaseGrantable` instead.

---

## Headless.Leases.Dashboard

### API and behavior

- The dashboard's Leases module: every fenced lease with its stored status, holder, generation, takeovers, database-clock times, and progress size and contract, and the distributed locks the registered provider lists as held.
- It reads `IFencedLeaseInspector` and the unkeyed `IDistributedLock`. It stores nothing and writes to neither.
- The routes and views are in the [Leases module](dashboards/leases-module.md) topic.

### Install

```bash
dotnet add package Headless.Leases.Dashboard
```

### Setup and use

Add the module inside `AddHeadlessDashboard`. Register Fencing with a provider for the Fenced leases view, and a lock provider for the Distributed locks view; either half alone works, in any order.

```csharp
using Headless.Fencing;
using Headless.Leases;

builder.Services.AddHeadlessFencing(fencing => fencing.UsePostgreSql(connectionString));
builder.Services.AddHeadlessDashboard(dashboard => dashboard.WithHostAuthentication().AddLeases());
```

**Verify:** `{base}/leases` lists your leases; a host with neither Fencing nor a lock provider fails to start naming `AddHeadlessFencing`.

### Configuration

| `LeasesDashboardOptions` member | Default | Description |
| --- | --- | --- |
| `ViewPolicy`, `OperatePolicy` | the shell's | The host policies for reading the module. It has no operate-only action. |

### Runtime behavior

- Read-only. No view releases, revokes, or purges a lease or unlocks a lock: a release cannot stop what the holder is already doing outside the store. Purge ended leases from code with `IFencedLeases.PurgeAsync`.
- Every lease time and state comes from the database clock through the inspector; the browser never derives a state.
- Counts stop at 10,000 and read `10000+`, as `CountAsync` caps them.
- The kinds filter is kept 30 seconds per process, because `ListKindsAsync` scans the whole lease table.
- A `NullDistributedLock` counts as no lock provider. Redis lists every holder; PostgreSQL, SQL Server, and in-memory providers list only this host's handles, and the Distributed locks view says so.

