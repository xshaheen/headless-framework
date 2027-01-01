---
domain: Unit of Work
packages: UnitOfWork.Abstractions, UnitOfWork, UnitOfWork.EntityFramework
---

# Unit of Work

> An explicit unit of work, opened from a singleton factory, that lets Messaging, Jobs, and other stores write inside the caller's transaction and dispatch only after it commits. Nothing ambient carries it: code reaches the unit through the handle or the object the unit was begun on.

## Orientation

You run the business work as a block with `RunAsync`, and publish messages and schedule jobs **through the unit** the block receives. Everything enlisted inside commits atomically with the transaction and dispatches after the commit.

The entry point is `IUnitOfWorkFactory`, a **singleton**. A controller, a consumer, a hosted service, and a background job all inject the same object and call `RunAsync(...)` on it. There is no `Current`. The unit is the `IUnitOfWork` handle the block receives, and other code reaches it in one of three ways:

- It receives the handle as a parameter.
- It reads the handle from the object the unit was begun on: `db.UnitOfWork()`, `connection.UnitOfWork()`, or `ConsumeContext.UnitOfWork` in a consumer.
- It wraps its own work in `RunAsync(db, …)` or `RunAsync(connection, …)` on that same object, which by default **joins** the live unit instead of opening a second one. A service that wraps itself this way composes under any caller that already opened the transaction on the same context or connection.

`RunAsync` is the only call that begins a unit's transaction. `RunAsync(operation, ct)` with no resource runs the block as a coordination window with no transaction. The provider packages add `RunAsync(db, …)` for EF Core and `RunAsync(connection, …)` for raw ADO, which begin the transaction, run the block, and commit (**owned mode**): the post-commit work runs in order after the commit, and a block that throws or returns a failed result rolls back. `Enlist(db, transaction)` or `Enlist(connection, transaction)` is the advanced entry point for code that commits the transaction itself (**observed mode**): you get the handle, you commit, and `CompleteAsync` only runs the post-commit work.

On EF Core, a block that only saves may leave the unit out: `factory.RunAsync(db, async ct => { ... }, cancellationToken)`. It commits, rolls back, joins, and replays like the block that receives the unit, and it takes an isolation level too. Take the unit, `async (unit, ct) =>`, as soon as the block publishes a message, schedules a job, or passes a replay policy or `UnitOfWorkScopeOption`. A raw connection has no such form, because its block reads the transaction from the unit.

Pick a provider by what owns the transaction:

- EF Core owns it (`DbContext`): `Headless.UnitOfWork.EntityFramework`.
- Raw ADO on PostgreSQL: `Headless.Sql.PostgreSql`, which ships the `NpgsqlConnection` overloads.
- Raw ADO on SQL Server: `Headless.Sql.SqlServer`, which ships the `SqlConnection` overloads.
- Raw ADO on SQLite: `Headless.Sql.Sqlite`, which ships the `SqliteConnection` overloads.
- No relational resource (a script spanning several independent saves, a test harness): the resource-less `RunAsync(operation, ct)` on `Headless.UnitOfWork`.

The receiver at the call site decides whether a write enlists:

- **Messaging:** `IBus` and `IQueue` are autonomous singletons that take a `SignalTopic<T>`. A publish through them writes a standalone durable row that survives the caller's rollback. To write the message inside the transaction, publish through the unit: `unit.Outbox.PublishAsync(...)` or `unit.Outbox.EnqueueAsync(...)`, an accessor that `Headless.Messaging.Abstractions` adds to `IUnitOfWork`. It takes a `CommittedTopic<T>`, so a message that belongs to a transaction does not compile on `IBus` or `IQueue`. It always enlists, and it throws before any effect when the configured storage cannot join the unit. See [messaging.md § Delivery Modes](messaging/publishing.md#delivery-modes).
- **Jobs:** the injected `IJobScheduler`, `ITimeJobManager`, and `ICronJobManager` are autonomous singletons. A schedule through them writes outside any transaction, and the poller picks it up. To schedule inside the transaction, use `unit.Jobs`, `unit.TimeJobs`, or `unit.CronJobs`, accessors that `Headless.Jobs.Abstractions` adds to `IUnitOfWork`. They have only operations that enlist, and they throw when the unit carries no live relational resource for the job store. No option or policy overrides the receiver. To read job runs inside the same transaction, use `unit.JobInspector`. See [Guarantee Matrix](#guarantee-matrix).
- **Permissions, settings, and features:** a write on the injected `IPermissionManager`, `ISettingManager`, or `IFeatureManager` commits before it returns and ends in `AndCommitAsync`. The same write inside the transaction is on `unit.Permissions`, `unit.Settings`, or `unit.Features`, without `AndCommit` in its name. See [Names of writes that commit alone](#names-of-writes-that-commit-alone).
- **Distributed locks:** `IDistributedLock` and `IDistributedReadWriteLock` hand out leases that never enlist, so the lease lives and dies independently of your transaction or `TransactionScope`. For a lock that ends with the transaction, call `unit.TransactionLocks.AcquireAsync(resource, acquireTimeout?)`, `TryAcquireAsync(resource, acquireTimeout?)`, `AcquireSharedAsync(resource, acquireTimeout?)`, or `TryAcquireSharedAsync(resource, acquireTimeout?)`, an accessor that `Headless.DistributedLocks.Abstractions` adds and the PostgreSQL and SQL Server lock providers implement. Concurrent shared holders coexist while exclusive and shared acquires on the same resource contend. Both return a `TransactionLockHandle`. `TryAcquire*` returns `null` on contention. `Acquire*` throws `LockAcquisitionTimeoutException` when its wait (30 seconds by default) elapses. `AcquireAllAsync` and `TryAcquireAllAsync` take either `IEnumerable<string>` (exclusive) or `IEnumerable<DistributedReadWriteLockRequest>` (mixed shared and exclusive, with `Write` winning over `Read`), and `AcquireAllSharedAsync` / `TryAcquireAllSharedAsync` take a uniform shared set, all sorted ordinally by resource name with one wait budget, all or nothing, so two units that lock overlapping sets cannot deadlock. Each form has a synchronous twin (`Acquire`, `TryAcquire`, `AcquireShared`, `TryAcquireShared`, `AcquireAll`, `TryAcquireAll`, `AcquireAllShared`, `TryAcquireAllShared`) for a `SavingChanges` interceptor, which reads the unit with `db.UnitOfWork()`. The accessor throws, before any command, for a unit with no relational resource, a transaction from another provider, or a unit that is no longer active. A host using Redis or InMemory for `IDistributedLock` (or no lease provider at all) enables `unit.TransactionLocks` by calling `services.AddHeadlessPostgreSqlTransactionLocks()` or `services.AddHeadlessSqlServerTransactionLocks()`; without a relational lock provider or standalone registration, the accessor throws. See [distributed-locks.md § Locks inside a unit of work](distributed-locks.md#locks-inside-a-unit-of-work).

See [Choosing a Provider](#choosing-a-provider) for the selection table.

### Names of writes that commit alone

A call shows whether it joins the transaction:

- A write on `unit.…` joins the unit. It commits or rolls back with the block.
- A permission, setting, or feature manager write that ends in `AndCommitAsync` commits before it returns, even inside a unit. Drop `AndCommit` and call it on the unit to join: `settings.SetForTenantAndCommitAsync(...)` becomes `unit.Settings.SetForTenantAsync(...)`.
- Job cancel, pause, resume, requeue, workflow repair, update, and delete have no transactional form, so `unit.Jobs`, `unit.TimeJobs`, and `unit.CronJobs` do not have them. Call them on the injected scheduler or manager after the block.

```csharp
await factory.RunAsync(
    db,
    async (unit, ct) =>
    {
        db.Set<Order>().Add(new Order(orderId));
        await db.SaveChangesAsync(ct);
        await unit.Settings.SetForTenantAsync(BillingSettings.GracePeriodDays, 30, tenantId, ct);
    },
    cancellationToken: cancellationToken
);

// Commits at once, so it runs after the block.
await scheduler.CancelAsync(previousReminderId, cancellationToken);
```

**Verify:** throw at the end of the block. The setting keeps its old value.

## Agent Rules

- Inject `IUnitOfWorkFactory` anywhere. It is a singleton with no scope-bound state, so a hosted service or another singleton depends on it directly, with no `IServiceScopeFactory`. `IBus`, `IQueue`, `IJobScheduler`, and the Jobs managers are also singletons, and all of them are autonomous.
- To enlist a write, call it on the handle: `unit.Outbox.PublishAsync(...)`, `unit.Jobs.ScheduleAsync(...)`, `unit.TimeJobs.AddAsync(...)`. The injected publishers and schedulers never enlist, whatever scope they came from. Read the accessors at each call site; each binds once per unit. An accessor read on a unit that already completed, failed, or rolled back throws, and a binding kept past that point throws on its next use, before anything is stored.
- Do not use a `TransactionScope` to commit a framework call with your own writes. An injected service that stores in a relational database, and a PostgreSQL or SQL Server lock, works on its own connection outside your scope. When your scope rolls back, what the call wrote stays. The call also does not see what your scope has not committed. Use the unit's accessor instead. `IAuditLog<TContext>` is the exception: `LogAsync(request)` follows [the transaction on its context](audit-log.md#transaction-enrollment-on-raw-storage), and `LogAsync(unit, request)` joins [the unit you pass](audit-log.md#write-in-a-unit-of-work-you-hold).
- The build warns about an injected call made while you hold a unit, a send inside a block, and an enqueue after it. The warning names the enlisted receiver, or says that the operation has none and must move after the unit, and a code fix rewrites the one-to-one calls. See [Build warnings for a write that leaves the unit](#build-warnings-for-a-write-that-leaves-the-unit). A `RunAsync(db, …)` on a context that the same method may already have left tracking entities is a warning too, [HF2006](diagnostics.md#hf2006).
- To reach the unit in a callee, take the `IUnitOfWork` as a parameter, read it from the `DbContext` or `DbConnection` it was begun on (`db.UnitOfWork()`, `connection.UnitOfWork()`), call `context.GetRequiredUnitOfWork()` in a transactional consumer (it throws when the attempt runs outside an inbox transaction), or wrap the work in `RunAsync(db, …)` or `RunAsync(connection, …)` to join. Do not call `Enlist` in a callee to "get one": on a context or connection that already carries a live unit, `Enlist` throws and names the join.
- To fail a block, return a failed `Result` or `Result<T>`, or throw. Both roll back everything the block wrote. See [Return an error from a block](#return-an-error-from-a-block).
- To keep a write and still answer with an error (a failed attempt, a payment outcome, a recovery point), return the outcome as a plain value, let the block commit, and turn it into an error after `RunAsync` returns. A block that writes the row and then returns the error loses the row.
- Before you commit a transaction you passed to `Enlist`, read `unit.RollbackOnlyError`. When it is set, roll back and return that error, because a block that joined the unit failed.
- To return any other value without committing, call `await unit.RollbackAsync()` in a block that owns its unit and return immediately. `RunAsync` commits every return value it does not recognize as a failed result. Never call `CompleteAsync` or dispose the unit inside the block. Completing it yourself logs a warning and returns the result. Disposing it instead of rolling back throws `InvalidOperationException` on return. A joined block must leave the owner's unit active.
- Open every unit yourself, except in a message consumer. No mediator behavior or endpoint filter opens one for you: if a handler needs a unit, call `factory.RunAsync(...)`. The transactional inbox opens one unit per consume attempt and passes it as `ConsumeContext.UnitOfWork`.
- In a message consumer, call a command that uses `RunAsync(db, …)` only when messages are stored through EF Core on that `DbContext`. In a durable consumer under the `Transactional` inbox guarantee, the command then joins the attempt's unit and commits with the inbox record. In an every-instance consumer, or under a weaker guarantee, there is no attempt unit and the command commits alone. A raw-connection messaging storage refuses the same command unless its transactional inbox is off. See [Run a command from a consumer](messaging/storage.md#run-a-command-from-a-consumer).
- Two resources are two units. Consecutive or concurrent `RunAsync` calls on *different* resources each open an independent unit with its own resource, post-commit work, and outcome, and every resource-less `RunAsync` is a unit of its own. An `OnCompleted` callback that throws there is logged and does not reach the caller, as on every `RunAsync`. The join is keyed on the resource, never on the factory or a DI scope: `RunAsync` on a bound `DbContext` or `DbConnection` joins by default, `Enlist` on one throws, and a call on any other object is a new unit. A joined block receives the owner's own handle.
- To commit two `DbContext` types over one database atomically, build the second over the first one's connection (the same `DbConnection` in its options, or `SetDbConnection` before first use). The second context then joins the first one's unit on `RunAsync(second, …)`, `second.UnitOfWork()`, or a `HeadlessDbContext` save, by adopting its transaction, and releases it when the unit ends. Two contexts with their own connections are two transactions, even on the same database, and cannot share a unit.
- Call `RunAsync(...)`. No member begins a unit and hands you the handle to complete later, so put the work in the block. Use `Enlist(...)` only when your code already commits the transaction and you need the post-commit work to follow that commit. Most application code never calls it.
- Treat `OnCompleted` callbacks as a fast path, never as durability. They are process-local, run once, receive no cancellation token, and are lost on a crash before they run. Durable delivery is the row committed in the transaction plus the relay or the jobs poller. Never make correctness depend on a callback running.
- Use `OnFailed` only to release a non-transactional resource reserved for the commit (a lock, a reservation). Its exceptions are logged, never thrown. Never report a failed operation from it: the same block can run again and commit, after a replay or a [rehearsal](#rehearsal-in-development-and-test). Report from the code that calls `RunAsync`.
- Open units only through the factory. `RunAsync` and `Enlist` are members of `IUnitOfWorkFactory`, and the provider packages add their overloads as extension members. No context, connection, or helper type has a second spelling, and none of them takes a `services:` parameter.
- Under a retrying EF execution strategy, `factory.RunAsync(db, ...)` runs begin, block, and complete inside the strategy and replays only a failure raised before the commit started. Do not begin a transaction yourself to pass to `Enlist` there: EF Core refuses it, because a transaction you begin cannot survive a strategy replay.
- Load, add, and edit inside a `RunAsync(db, …)` block what the block changes, and begin it on a context that tracks nothing. A block that owns its unit throws `InvalidOperationException` before it opens a transaction when the context already tracks an entity, with or without a retrying strategy, so a SQLite test fails as production does. Before each replay, `RunAsync` clears that context's change tracker, so the block re-reads its rows from the rolled-back database.
  - When the message names unsaved changes, move that write into the block. Do not clear the tracker: that drops the write.
  - When every tracked entity is unchanged (an earlier read, or a previous block on the same context), load it inside the block instead, or read it before the block with `AsNoTracking()`. To reuse a context for a second block, call `db.ChangeTracker.Clear()` between the two and load again inside the second. An entity you still hold from before the clear is detached, so an edit to it saves nothing.
  - A block that joins a live unit runs on whatever its owner tracks.
- Make a plain `DbContext` second context join the unit before it tracks anything, inside the block: do the work inside `RunAsync(second, …)`, or call `second.UnitOfWork()` first. The tracker reset covers only the context `RunAsync` was called with. If a second context still tracks an entity when the attempt fails, the block does not replay and the fault reaches you. A `HeadlessDbContext` second context is detected on its own: once it tracks an entity while the unit is active, the unit counts it, joined or not. A plain `DbContext` that tracked an entity before it joined is invisible to the unit: the block replays, and that context's later save applies both attempts' changes (two inserted rows, a relative update applied twice). A second context that only ran no-tracking reads, `ExecuteUpdate`, or `ExecuteDelete` leaves the block replayable.
- Turn on raw-ADO replay per provider through one spelling: `RunAsync(NpgsqlDataSource, …)`, or `RunAsync(Func<CancellationToken, ValueTask<SqlConnection>>, …)` (`SqliteConnection` on SQLite). These open a connection per attempt and replay under the call's `retry:` argument, else `UnitOfWorkRetryOptions.RetryStrategy`. Neither replays when both are `null`. `RunAsync(connection, …)` never replays. Set `ShouldHandle = UnitOfWorkRetryOptions.DefaultShouldHandle`, or compose with it, because Polly's own default replays every non-cancellation exception. Issue the block's commands on the connection it receives, never on one held from outside.
- To replay an EF block that lost an optimistic-concurrency check, call `RunAsync(db, operation, isolation, retry, ct)` with `retry: EntityFrameworkConflictRetry.Create()`. The block runs again when its save throws `DbUpdateConcurrencyException`, on an empty change tracker and a fresh transaction, at most three times in total. No host default turns it on, and the other `RunAsync(db, …)` overloads never replay a conflict. A call that passes `retry` on a context that already carries a live unit throws `InvalidOperationException` before the block runs, because a joined block cannot replay on its own: pass the policy to the `RunAsync` that owns the unit. Keep every effect of such a block in the unit's transaction (`unit.Outbox`, `unit.Jobs`): a call through an injected publisher, an HTTP request, or a file write repeats on every attempt. Catch `DbUpdateConcurrencyException` for a block that still conflicts on its last attempt.
- Catch `UnitOfWorkInDoubtException` around a `CompleteAsync` or `RunAsync` whose business operation must not apply twice. It means the commit's outcome is unknown, not that it rolled back. Check the operation's durable idempotency key before retrying. Any other commit exception is a certain rollback.
- Expect replay to stop once a write the replay would not repeat has happened. An enlisted publish or Jobs write issued directly in your own `RunAsync(db, …)` block keeps it replayable: the first attempt's rows roll back, and the replayed block writes them again. Two cases end replay, and the fault then reaches you instead:
  - A `SaveChangesAsync` inside your block that dispatched domain or integration events. The save clears the aggregate's events, so a replay would commit the aggregate without the handlers' rows.
  - A domain-event handler that ran during a `HeadlessDbContext` save. The pipeline cannot see what the handler wrote outside its tracker, so it calls `IUnitOfWork.PreventRetry()` once any handler returns.
  
  After replay stops, reconcile an ambiguous fault with a durable idempotency key instead of retrying blind.
- Write every `RunAsync` block so that it can run twice, because a transient database fault makes production run it again. In `Development` and `Test` the framework proves it: a block that owns its transaction runs twice, and only the second run commits. Set up inside the block everything the block changes, the entities it adds included, and send the email, call the other service, or write the file after `RunAsync` returns or from the consumer of a message published through `unit.Outbox`. When a block must never run twice, call `unit.PreventRetry(reason)` in it. Do not turn the rehearsal off to make a failing test pass. See [Rehearsal in Development and Test](#rehearsal-in-development-and-test).
- Watch for event 14 from the `Headless.UnitOfWork` log category. The factory logs it as a warning when a fault the execution strategy or the call's `retry` policy would have replayed reaches you because replay was prevented, and the message names the reason (a command that ran past its timeout is one). Under an EF retrying strategy, a fault counts when the framework classifies it as a transient database fault (`RelationalTransientFaults.IsTransient`). A fault a custom strategy retries for another reason is not logged. To record your own reason, call `unit.PreventRetry(reason)` instead of `unit.PreventRetry()`, and read it back from `unit.RetryPreventedReason`.
- When a helper must own its transaction, pass `UnitOfWorkScopeOption.RejectAmbient` after the operation in `RunAsync`. It throws `InvalidOperationException` before running the block if a unit is already active on the context or connection. For an independent transaction alongside a live unit, use a separate connection.
- When a joined call asks for an isolation level, the owner's transaction must already run at that level or a stronger one. `RunAsync(db, …, IsolationLevel.Serializable, …)` on a context whose unit runs at `ReadCommitted` throws `InvalidOperationException` before the block runs. Begin the owning unit at the level the helper needs.
- Use the typed accessors a package ships: `unit.Outbox`, `unit.Jobs`, `unit.JobInspector`, `unit.TransactionLocks`, `unit.Sequences`, `unit.Leases`, `unit.Idempotency`, `unit.Tabular`, `unit.Notifications`, `unit.Permissions`, `unit.Settings`, `unit.Features`, `unit.Challenges`, `unit.Sessions`, `unit.Totp`. `GetFeature<TFeature>()` is for a package author who adds such an accessor, not for application code.

## Core Concepts

### A singleton factory, a handle you hold

`IUnitOfWorkFactory` is a singleton that creates units and keeps no record of them. A `RunAsync` block receives an `IUnitOfWork` handle, and that handle is the unit's only identity. Whoever holds it can register post-commit work, enlist writes, and roll back the unit. No ambient unit (`AsyncLocal`, a scoped slot) exists, so nothing is lost across an `await`, nothing leaks between requests, and a singleton can depend on the factory safely.

### Owned vs observed mode

`IUnitOfWork` looks the same in both modes.

- **Owned mode** (`RunAsync(...)`): the call begins the transaction, runs the block, and commits when the block returns, then runs `OnCompleted` registrations and disposes unit-local state. A block that throws or returns a failed result rolls back. To discard the work from inside the block, `await unit.RollbackAsync()`; never call `CompleteAsync` there.
- **Observed mode** (`Enlist(resource, transaction)`): you own and commit the transaction. The unit never commits or rolls back the transaction. Read `unit.RollbackOnlyError` before your commit, and roll back when it is set. Call `CompleteAsync` after your commit, or `RollbackAsync` after your rollback. A dispose that follows neither, after the transaction finished, logs a forgotten-completion warning. The durable rows are still recovered by the relay; only the fast-path dispatch is lost.

In observed mode you call `IUnitOfWork.CompleteAsync` after your commit. In owned mode `RunAsync` completes the unit for you.

### Independent units, and the join keyed on the resource

Every `RunAsync` on a resource with no live unit opens a new, independent unit. Two units from one factory share nothing: each has its own resource, registrations, and outcome, and each runs only its own `OnCompleted` work. A call on a *different* resource while another unit is open opens a second unit.

The default `UnitOfWorkScopeOption.JoinIfActive` lets a callee join the caller's transaction through the resource both hold. Pass `scopeOption` immediately after `operation`, before any `isolation`, `retry`, and cancellation token arguments. This works with and without a result. `Enlist` never joins. The data source and connection factory overloads already open their own connections.

| Call on an object that already carries a live unit | Result |
|---|---|
| `RunAsync(db, operation, UnitOfWorkScopeOption.RejectAmbient, ct)` or the same call on a connection | **Throws** before the block runs. A second context sharing the connection does not adopt the transaction. As with a refused isolation level, the owner remains active but cannot replay. |
| `RunAsync(db, …)` / `RunAsync(connection, …)` | **Joins by default.** The block receives the owner's handle and runs inside the owner's transaction (for EF, outside any execution strategy of its own). It neither commits nor rolls back. A failed result it returns marks the unit rollback-only and reaches its caller ([Return an error from a block](#return-an-error-from-a-block)). An exception propagates to the owner's block, which unwinds the unit. The block runs at the owner's isolation level. An `isolation` argument above `ReadCommitted` that the owner's transaction does not meet throws `InvalidOperationException` before the block runs, and so does a `retry` policy on the EF spelling. `Serializable` meets every request. `RepeatableRead` and `Snapshot` each meet only themselves. A request at `ReadCommitted` or below always joins. A joined block that completes, rolls back, or disposes the owner's unit throws `InvalidOperationException` once it returns. If the callee must decide the outcome, hand it the owner's work instead. |
| `RunOrConflictAsync(db, …)` and `RunOrResolveAsync(db, …)` from `Headless.EntityFramework`, which [read the row that won a constraint race](orm.md#read-the-row-that-won) after their own rollback | **Throws** before the block runs, as `RejectAmbient` does. |
| `Enlist(db, tx)` / `Enlist(connection, tx)` | **Throws**, naming the join and the accessor. |
| Default `RunAsync(db, …)`, `db.UnitOfWork()`, or a `HeadlessDbContext` save on a context with no unit of its own, built over the connection of a context that has one | **Joins.** The context receives the owner's handle and adopts the transaction if needed. Its writes commit or roll back with the owner's. The unit releases adoptions it created when the unit ends. A context that already uses the same transaction joins and keeps ownership of its wrapper. A context that uses a different transaction throws. |
| `Enlist(db, tx)` on such a second context | **Throws**, naming the join. The context is left without the unit's transaction. |
| Any EF entry point (`RunAsync(db, …)`, `Enlist(db, tx)`) on a context whose *connection* a raw-ADO unit owns | **Throws** with an EF-specific message. Run the EF block on the outside and let the ADO code join it from the connection, or run the work as an ADO block on that unit. |

### The `DbContext` and `DbConnection` bindings

`RunAsync(db, …)` and `Enlist(db, tx)` bind the `DbContext` to the unit, and `db.UnitOfWork()` returns it. The raw-ADO providers bind the `DbConnection` the same way (`connection.UnitOfWork()`). The EF provider also binds the connection beneath its context, so a raw-ADO helper handed `db.Database.GetDbConnection()` (a Dapper repository, a bulk insert) joins the EF unit through `RunAsync(connection, …)` or reads it through `connection.UnitOfWork()`.

Both accessors return an `Active` unit or `null` when no unit remains bound. Accessors and new work on a bound resource throw `InvalidOperationException` while its unit is `Completing`. A binding also detects an **owned** unit whose transaction ended without going through the unit, such as a pooled context reset or a transaction disposed by hand. The next read abandons that unit (it becomes `Failed`, and a handle still held over it throws `ObjectDisposedException` on registrations), so the next entry point begins fresh instead of writing on a dead transaction. The binding retains an observed unit after its transaction ends so its owner can call `CompleteAsync` after committing or `RollbackAsync` after rolling back. `RunAsync` refuses to join the finished transaction before it runs the block.

A domain-event handler resolved during a `HeadlessDbContext` save reads the binding to enlist (`db.UnitOfWork()?.Outbox.PublishAsync(topic, …)`), and a repository handed a context or connection reads it the same way. A context created through `IDbContextFactory<T>` needs no special treatment, because the binding is on the object, not on a scope. One context per module over one shared connection commits several modules and their outbox rows in one transaction.

### Replay per `RunAsync` overload

Every `RunAsync` follows one replay rule:

- A fault before the commit starts may replay the whole block on a fresh unit and transaction.
- A fault once the commit started (it may already be durable), or after `IUnitOfWork.PreventRetry()`, never replays and reaches the caller.
- A command that ran past its timeout inside the block never replays, whatever the execution strategy, `retry:` policy, or host default says, because a replay would hold the caller for the whole timeout again. On PostgreSQL this overrides Npgsql, which calls that fault transient. A timeout raised in the block by another PostgreSQL connection counts too, also when that connection could not open in time. A timeout while the attempt opens its own connection or begins its transaction still replays.
- A failed result the block returns never replays, whatever the execution strategy or `retry:` policy says. The unit rolls back once and the result reaches the caller.
- An `OnCompleted` fault after the unit completes (a durable commit, or a resource-less unit's block returning) is logged, and the block's result is returned.
- A block that joins a live unit never replays on its own. It runs again only when its owner replays. A join that asks for a replay policy or a stronger isolation level than the owner's throws before the block runs, and the owner's block does not replay that refusal.

What differs per overload is whether a replay can happen and what classifies the fault:

| Overload | Replays | Classified by |
|---|---|---|
| `RunAsync(DbContext, …)` | Yes, when the context's execution strategy retries | EF Core's strategy (`EnableRetryOnFailure` or a custom one). `UnitOfWorkRetryOptions` does not apply. |
| `RunAsync(DbContext, operation, isolation, retry, …)` with a `retry:` policy | Yes: under the execution strategy, and also when the policy handles the fault. `EntityFrameworkConflictRetry.Create()` handles `DbUpdateConcurrencyException`, which on PostgreSQL includes a deadlocked save. | EF Core's strategy for transient faults, and the call's `retry:` for what it handles. No host default. `null` leaves the strategy alone. |
| `RunAsync(NpgsqlDataSource, …)` | Yes, when a policy is configured. Each attempt opens its own connection. | The call's `retry:`, else `UnitOfWorkRetryOptions.RetryStrategy`. Off when both are `null`. |
| `RunAsync(Func<CancellationToken, ValueTask<SqlConnection>>, …)` / `RunAsync(Func<CancellationToken, ValueTask<SqliteConnection>>, …)` | Same as the data-source overload. The factory returns a new connection per attempt. | Same |
| `RunAsync(NpgsqlConnection, …)` / `RunAsync(SqlConnection, …)` / `RunAsync(SqliteConnection, …)` | Never, because you own the connection and it cannot be replaced after it fails. | — |

Replay is off by default, because it repeats any non-transactional effect in the block (an HTTP call, a file write) on every attempt. `UnitOfWorkRetryOptions.DefaultShouldHandle` replays what a whole-transaction replay can cure:

- A failure the driver reports as transient, such as a dropped connection.
- A serialization failure (SQLSTATE `40001`, SQL Server `3960`) or a deadlock (`40P01`, SQL Server `1205`).
- On SQL Server, the error numbers EF Core's `EnableRetryOnFailure` replays (connection drops, Azure throttling, pool limits), read across every error the exception carries, plus an unanswered, refused, reset, or dropped connection. When SqlClient reports that it could not recover a broken connection, its last connection attempt decides.
- On SQLite, `SQLITE_BUSY` and `SQLITE_LOCKED`.

An EF block and a raw-ADO block on the same database therefore replay the same faults. It never replays a cancellation, a constraint violation, a command that ran past its timeout, a rejected server certificate, or anything that is not a database fault. Serializable workloads (CockroachDB, or PostgreSQL at `Serializable`) raise `40001` as normal operation and need this replay.

To write your own retry loop around `RunAsync`, classify faults with `RelationalTransientFaults.IsTransient(exception, cancellationToken)` from `Headless.UnitOfWork`, the same classification. Your loop must still never retry a fault raised by the commit, which may have succeeded on the server. `IsTransient` also returns `true` for a PostgreSQL command that ran past its timeout, because Npgsql reports it exactly like a connection that could not open in time. `RunAsync` never replays such a command, so your loop must not either: note when your block starts, and from then on stop when `RelationalFaults.FindDatabaseException(exception)` from `Headless.Extensions` returns a fault whose `InnerException` is a `TimeoutException`. It also finds the fault inside EF Core's `DbUpdateException`.

A lost optimistic-concurrency check is not transient: the database answered, and the same save would lose again. Only re-reading the row and deciding again can succeed, which the EF `retry:` overload does with `EntityFrameworkConflictRetry.Create()`. See [Headless.UnitOfWork.EntityFramework](#headlessunitofworkentityframework).

### Rehearsal in Development and Test

In a host whose environment is `Development` or `Test`, `RunAsync` runs a block that owns its transaction twice. The first pass is a rehearsal: when the block succeeds, its unit rolls back. The second pass starts from a clean state (a new unit, a new transaction, an empty change tracker, and a new connection on the overloads that open one) and commits. Both passes run inside the same call, so the caller gets the second pass's result. Production runs the block once, and so does any other environment and a container with no `IHostEnvironment`.

A block that cannot be repeated therefore fails on your machine instead of on production's first replay:

```csharp no-compile
var attempts = 0;

await factory.RunAsync(
    db,
    async (unit, ct) =>
    {
        attempts++; // Wrong: 2 after the call. Declare what the block changes inside the block.
        await emailSender.SendAsync(receipt, ct); // Wrong: two emails arrive. Publish through unit.Outbox instead.
        await unit.Outbox.PublishAsync(OrderTopics.Placed, new OrderPlaced(orderId), ct); // Right: one message, from the second pass.
    },
    cancellationToken
);
```

**Create the entities you add inside the block.** An entity created outside it keeps what the rolled-back pass gave it, above all its generated key. The next pass then adds a row with an explicit key: SQL Server refuses it for an `IDENTITY` column, and PostgreSQL stores the key of the first pass. A production replay does the same. When the caller needs the entity, return it from the block:

```csharp
var order = await factory.RunAsync(
    db,
    async (unit, ct) =>
    {
        var added = new Order(orderId);
        db.Orders.Add(added);
        await db.SaveChangesAsync(ct);

        return added;
    },
    cancellationToken: ct
);
```

**Callbacks.** `OnCompleted` callbacks run once, after the second pass commits. `OnFailed` callbacks registered in the first pass run with `UnitOfWorkFailureReason.Rehearsed`, so they release what that pass reserved. The work did not fail, so report nothing for that reason.

**When the second pass fails.** The caller gets the block's own exception or failed result, unchanged. The `Headless.UnitOfWork` category logs event 15 as an error: `A RunAsync block succeeded in its rehearsal and failed when it ran again`, with the ways to fix it. A failed commit, a transient database fault, a timeout of any kind, and a cancellation are not logged as event 15, because they say nothing about whether the block can be repeated. When a retry policy replays the failed second pass, event 15 is logged only if the call still fails.

**Blocks that run once.** The rehearsal repeats only what it can undo:

| Block | Why it runs once |
|---|---|
| A block that joins a live unit | Its owner decides. The joined block runs twice when the owner's block does. |
| `RunAsync(connection, …)`, and a transaction passed to `Enlist` | You own the connection or the transaction, and production never replays it. |
| `RunAsync(operation, ct)` with no resource | It has no transaction to roll back. |
| A block that throws, returns a failed `Result`, or ends its own unit in the first pass | That is the outcome of the call. |
| A block whose `HeadlessDbContext` save dispatched domain or integration events | The save cleared the aggregate's events, so a second pass would commit without them. |
| A block that left entities tracked on a second context | Only the context `RunAsync` was called with is cleared. |
| A block that called `unit.PreventRetry(reason)` | You said it must not repeat. Production does not replay it either. |

The last three log event 16 at `Debug` with the reason.

**What a rehearsal does not find or undo:**

- An effect outside the transaction happens twice: an email, an HTTP call, a file, a cache entry, and an owned `RunAsync` on another connection. That is the defect the rehearsal shows you, but it raises no error, so look for the duplicate.
- A write that commits alone runs twice **and commits twice**, because rolling back the first pass does not reach it. That is a manager write that ends in `AndCommitAsync`, or any call on an injected `IBus`, `IQueue`, `IJobScheduler`, `ITimeJobManager`, or `ICronJobManager`. The build names these calls before the rehearsal runs them. For [HF2001](diagnostics.md#hf2001), [HF2002](diagnostics.md#hf2002), and [HF2010](diagnostics.md#hf2010), call the same operation on the unit. For [HF2008](diagnostics.md#hf2008), the unit has no such operation, so call it after the block.
- A second pass that commits something different from the first raises no error: a list that grew, a counter that doubled, or a branch taken because a captured flag was already set. New ids and timestamps differ in every correct block too, so the framework cannot tell the two apart. Assert the committed rows in a test.
- Sequence and identity values that the first pass took are not returned, so expect gaps in generated keys.
- A constraint the database checks only at commit (`DEFERRABLE INITIALLY DEFERRED`) is not checked in the first pass, because that pass never commits.
- A fault that depends on another transaction, such as a deadlock or a lost concurrency check, does not appear, because both passes run one after the other.
- An `IUnitOfWorkFactory` you implement yourself does not rehearse.

Message consumers on the transactional inbox are rehearsed too, with their own opt-out. See [Rehearsal of a consumer](messaging/storage.md#rehearsal-of-a-consumer). To turn both off for a host, see [Configuration](#configuration). For what a test sees, see [testing.md](testing.md#rehearsed-blocks-and-consumers).

### The failure hook and rollback

`IUnitOfWork.OnFailed(Func<UnitOfWorkFailure, ValueTask>)` runs after the unit fails: an explicit `RollbackAsync`, a failed result the block returned, a dispose without completing, a commit fault, or a `CompleteAsync` on a unit marked rollback-only. `UnitOfWorkFailure.Reason` is `RolledBack`, `Abandoned`, `Faulted`, `InDoubt`, or, in `Development` and `Test` only, `Rehearsed`. `Exception` carries the originating fault when one exists. A `RunAsync` block that throws before its commit is rolled back explicitly on every provider, so its `OnFailed` sees `RolledBack`, and so does the `OnFailed` of a block that returns a failed result. When the unit was marked rollback-only and its owner still completed it, the reason is `RolledBack` and `Exception` is the `UnitOfWorkRollbackOnlyException`. `Abandoned` means a handle was disposed without a completion verb. `OnFailed` exceptions are logged and never thrown, so a cleanup callback cannot hide the real failure.

`RollbackAsync()` is idempotent and legal in both modes. In owned mode it rolls back. In observed mode it records that your own transaction rolled back and suppresses the forgotten-completion warning. A commit fault moves the unit to `Failed` before the exception propagates, so a second `CompleteAsync` throws the "already failed" message instead of committing again.

#### Return an error from a block

A `RunAsync` block that returns a failed `Result` or `Result<T>` leaves nothing behind: its rows, `unit.Outbox` messages, and `unit.Jobs` writes roll back, `OnCompleted` callbacks do not run, and `OnFailed` callbacks do. `RunAsync` returns the block's result and never replays it.

```csharp
using Headless.Primitives;

public Task<Result<OrderId>> PlaceAsync(PlaceOrder command, CancellationToken ct) =>
    factory.RunAsync<Result<OrderId>>(db, async (unit, ct) =>
    {
        var order = new Order(command.OrderId);
        db.Orders.Add(order);
        await db.SaveChangesAsync(ct);
        await unit.Outbox.PublishAsync(OrderTopics.Placed, new OrderPlaced(order.Id), ct);

        var reserved = await stock.ReserveAsync(order.Id, ct); // joins this unit through RunAsync(db, …)

        if (reserved.TryGetError(out var error))
        {
            return error; // the order row and the message roll back too
        }

        return order.Id;
    }, ct);
```

**A block that joined someone else's unit cannot roll back.** When it returns a failed result, `RunAsync` marks the unit rollback-only, keeps the first error in `unit.RollbackOnlyError`, and hands the result to its caller. The unit stays `Active`, but it can no longer commit. What happens next depends on the owner:

| The unit's owner | Returns an error or throws | Goes on as if the block succeeded |
|---|---|---|
| A `RunAsync` block | Rolls back. The owner's own error or exception reaches the caller. | Rolls back and throws `UnitOfWorkRollbackOnlyException`, with no replay. |
| A `HeadlessDbContext` save that owns its transaction (the block ran in an event handler) | The handler's exception rolls the save back. | `SaveChanges` rolls back and throws `UnitOfWorkRollbackOnlyException`, with no replay. |
| A transactional consumer | The handler's exception rolls the attempt back. | The attempt rolls back and fails with `UnitOfWorkRollbackOnlyException`. Its error decides whether the message retries: see [retries.md § Classification](messaging/retries.md#classification). |
| Your own transaction, passed to `Enlist` | Roll it back and call `RollbackAsync`. | Read `unit.RollbackOnlyError` before your commit. The framework cannot stop that commit, and `CompleteAsync` after it throws and runs only the `OnFailed` callbacks. |

`UnitOfWorkRollbackOnlyException` carries the joined block's error (`IHasError.Error`), so the API error handler answers with that error. When that error asks for a wait, Messaging and Jobs hold the next attempt back for it. It still marks a bug in the owner: read the joined block's result and return its error.

- **Only a failed `Result`, `Result<T>`, or another `IResultOutcome` counts.** So does the `ApiErrorHttpResult` that `error.ToHttpResult()` returns, but not the `Results<...>` that a `Result` converts to. A failure inside a tuple or a record, a `bool`, and an ASP.NET Core result such as `TypedResults.Conflict()` are ordinary values, and the block commits, also when the block returns `IResult`. The build warns with [`HF3003`](diagnostics.md#hf3003) about a block that returns `Results<...>` or an MVC action result, because neither shows its error to the unit. Return the `Result` itself from the block and map it to a response after `RunAsync`.
- **An exception your code catches does not mark the unit.** When a joined block throws and the owner swallows the exception, the owner still commits what the joined block wrote. Return a failed result, or let the exception reach the owner.
- **A block that ended its own unit keeps that outcome.** A failed result returned after the block called `CompleteAsync` itself rolls nothing back, because the commit already happened, and the usual warning is logged.
- **`IUnitOfWork.MarkRollbackOnly(error)`** refuses the commit from code that holds the unit but does not own it, such as a guard in a shared service. It throws once the unit is no longer active.
- **The EF Core context is empty afterward.** An owned `RunAsync(db, …)` block that does not commit, for any reason, clears that context's change tracker, so a later save cannot store what the block rolled back, and the next block starts. An entity you still hold is detached. A committed block keeps its entities tracked. A joined block, an `Enlist(db, tx)` unit, and a second context that joined the unit are not cleared: clear them yourself or discard the context.

**Keep a write and still answer with an error.** Some rows must survive the failure, such as a declined charge or a counted sign-in attempt. Return the outcome as a value the block commits, and decide after it:

```csharp
using Headless.Primitives;
using Microsoft.EntityFrameworkCore;

public async Task<Result> RecordChargeAsync(Guid paymentId, PaymentStatus outcome, CancellationToken ct)
{
    var status = await factory.RunAsync(db, async (unit, ct) =>
    {
        var payment = await db.Payments.SingleAsync(x => x.Id == paymentId, ct);
        payment.Record(outcome); // approved or declined: both are stored
        await db.SaveChangesAsync(ct);
        return payment.Status; // a value, so the block commits
    }, ct);

    return status is PaymentStatus.Declined ? PaymentErrors.Declined() : Result.Success;
}
```

**Verify:** in an integration test, return an error after the save and the publish, and assert that a fresh context finds neither the row nor the outbox row. For the second form, assert that the declined payment is stored and the caller still gets the error.

#### Return a result without committing

For a value that is not a failed result, such as a `bool`, roll back yourself. When validation depends on tentative writes, require ownership so the block cannot roll back a caller's transaction. Await `RollbackAsync()` before returning. It ends the transaction immediately. Further writes would run outside it.

```csharp
var accepted = await factory.RunAsync(
    db,
    async (unit, token) =>
    {
        var order = new Order(orderId);
        db.Orders.Add(order);
        await db.SaveChangesAsync(token);
        if (!await CanReserveAsync(order.Id, token))
        {
            await unit.RollbackAsync();
            return false;
        }

        return true;
    },
    UnitOfWorkScopeOption.RejectAmbient,
    ct
);
```

On explicit rollback, `RunAsync` skips `CompleteAsync`, runs only the failure callbacks with `RolledBack`, and returns the block's result without replay. A rollback fault propagates. A joined block that calls `RollbackAsync` has already rolled back its owner's unit when `RunAsync` reports the misuse.

The owned `RunAsync(db, …)` call clears the context's change tracker when the block did not commit. After an `Enlist(db, tx)` unit that rolled back, EF Core still tracks its entities: use a fresh context, or call `db.ChangeTracker.Clear()`. Otherwise the next `RunAsync` on the context throws, and a later save outside a block can write pending edits or collide with a reused key.

**Verify:** on the rejection path, assert that the result is `false`, a fresh context finds no order, and no `OnCompleted` callback ran.

#### Commit outcome guarantees

Once `CompleteAsync` claims the unit, `State` is `Completing` while the commit and resource cleanup settle. Enlistment and registration require `Active`. On a successful commit, the state becomes `Completed` before `OnCompleted` runs. The framework's in-memory stores (sessions, TOTP, idempotency, fencing, and tabular imports) apply their writes and release their row locks as part of that commit, so every `OnCompleted` callback sees and can lock those rows, whatever order it registered in. On a commit fault, it becomes `Failed` and exposes `Failure` before `OnFailed` runs.

A commit lands, fails for certain, or leaves its outcome unknown. The caller of `CompleteAsync`, or of any `RunAsync`, learns which from the exception type:

| Commit outcome | Unit | `CompleteAsync` / `RunAsync` | `OnCompleted` | `OnFailed` | Enlisted `unit.Outbox` / `unit.Jobs` rows |
|---|---|---|---|---|---|
| Committed | `Completed` | Returns. An `OnCompleted` fault after the commit is logged by `RunAsync` and by a pipeline-owned `SaveChanges`, and thrown by `CompleteAsync`. | Runs | — | Durable. Dispatched now, or by the relay and the poller. |
| Refused: the unit is marked rollback-only, because a block that joined it returned an error | `Failed(RolledBack)` | Rolls back and throws `UnitOfWorkRollbackOnlyException`. Nothing is sent to the database as a commit. | Never | Receives `RolledBack` | Rolled back |
| Definite failure: the database answered the commit with an error (a `40001` at a `Serializable` commit, a deferred constraint), or the commit was never sent | `Failed(Faulted)` | Throws the commit's own exception | Never | Receives `Faulted` | Rolled back |
| In doubt: the commit operation failed without establishing whether the transaction committed | `Failed(InDoubt)` | Throws `UnitOfWorkInDoubtException` (an `InvalidOperationException`) with the original fault as `InnerException`, and the factory logs a warning (event ID 7). A `HeadlessDbContext` pipeline-owned `SaveChanges` reports its own commit the same way. | Never | Receives `InDoubt` | Committed or rolled back with the transaction. If they committed, the relay and the poller deliver them. |

`RunAsync` never replays a failure from `CompleteAsync`. After `Faulted`, the transaction did not commit, so retrying the business operation is safe. After `InDoubt`, a retry can apply the operation twice: check its durable idempotency key first (`IIdempotentOperations.PeekAsync`, or admit the key again) and retry only when the first attempt is known not to have committed. Enlisted outbox and job rows need no reconciliation: they share the transaction's fate.

Before a Headless-owned PostgreSQL commit, `CompleteAsync` and a pipeline-owned `SaveChanges` check transaction health. A transaction whose last statement succeeded costs no query. If an earlier statement aborted the transaction, the check asks the server and surfaces PostgreSQL error `25P02` so the unit rolls back and skips `OnCompleted`. A fault on the check occurs before the framework sends the commit. A connection that the server closed after the last statement fails at the commit itself, so the outcome is in doubt. For an observed transaction you commit yourself, report success to `CompleteAsync` only after confirming that it committed.

The classification errs toward in doubt, because a false in-doubt costs one idempotency check while a false rollback invites a double apply. In doubt covers a transport fault (`IOException`, `SocketException`, `TimeoutException`) under the driver's exception, a driver fault with no server state that the driver marks transient, a SqlClient timeout (`-2`) or connection-closing severity (class 20 and above) on any error the exception carries, a SQLSTATE in class `08` or `57P`, and a cancellation that arrives while the commit is in flight. A token already cancelled when the commit begins sends nothing, so that is a definite failure.

EF Core also runs notifications and connection cleanup in its commit call. On an owned EF unit of work, a server-rejected commit (such as PostgreSQL `40001` or a deferred constraint) still reports a definite failure (`Faulted`) even though the driver ends the transaction; a fault raised after the provider transaction committed (during EF commit notifications or connection cleanup) is reported as in doubt. Once the commit operation returns successfully, resource cleanup failures are logged and completion callbacks still run. `RunAsync` preserves the original outcome even if disposing its per-attempt connection fails. A pipeline-owned `SaveChanges` returns its saved count if post-commit tracker cleanup fails and logs that the affected context should be discarded.

Synchronous `SaveChanges` starts asynchronous domain handlers and unit callbacks on the thread pool when the caller has a synchronization context or a custom task scheduler. Use `SaveChangesAsync` when the caller must remain responsive during those callbacks.

Always `await using` the handle. No scope owns a unit, so a unit that is never completed or disposed holds its transaction open until the handle is collected or the connection dies.

### Typed features on a unit (`GetFeature`)

A package exposes behavior on a unit through a **singleton** service that implements the `IUnitOfWorkFeature` marker. `IUnitOfWork.GetFeature<TFeature>()` resolves that type from the container the factory was built in, or returns `null` when none is registered. Only types that implement the marker resolve. A scoped or transient feature registration throws `InvalidOperationException` naming the type and the lifetime, in every environment. `GetFeature` throws `ObjectDisposedException` on a disposed handle. A factory constructed outside DI resolves no features. To write a feature that binds state to the unit, take the handle as a method argument and store the state with `unit.GetOrAdd(...)`, the shape `unit.Jobs` uses.

The first-party features and the setup call that registers each:

| Accessor | Package | Registered by | See |
|---|---|---|---|
| `unit.Outbox` | `Headless.Messaging.Abstractions` | `AddHeadlessMessaging` | [messaging.md § Delivery Modes](messaging/publishing.md#delivery-modes) |
| `unit.Jobs`, `unit.TimeJobs`, `unit.CronJobs` | `Headless.Jobs.Abstractions` | `AddHeadlessJobs` | [Guarantee Matrix](#guarantee-matrix). Only the operations that join the unit. |
| `unit.JobInspector` | `Headless.Jobs.Abstractions` | `AddHeadlessJobs` | [jobs/operations.md](jobs/operations.md#inspect-runs-from-code). Reads job runs inside the unit's transaction. |
| `unit.TransactionLocks` | `Headless.DistributedLocks.Abstractions` | `AddHeadlessPostgreSqlTransactionLocks`, `AddHeadlessSqlServerTransactionLocks`, or `UsePostgreSql` / `UseSqlServer` on `AddHeadlessDistributedLocks` | [distributed-locks.md § Locks inside a unit of work](distributed-locks.md#locks-inside-a-unit-of-work) |
| `unit.Sequences` | `Headless.Sequences.Abstractions` | `AddHeadlessSequences` | |
| `unit.Leases` | `Headless.Fencing.Abstractions` | `AddHeadlessFencing` | |
| `unit.Idempotency` | `Headless.Idempotency.Abstractions` | `AddHeadlessIdempotency` | |
| `unit.Permissions` | `Headless.Permissions.Abstractions` | `AddHeadlessPermissions` | [permissions.md § Writing grants inside a unit of work](permissions.md#writing-grants-inside-a-unit-of-work). Clears the grant cache only after the unit commits. |
| `unit.Settings` | `Headless.Settings.Abstractions` | `AddHeadlessSettings` | [settings.md § Writing settings inside a unit of work](settings.md#writing-settings-inside-a-unit-of-work) |
| `unit.Features` | `Headless.Features.Abstractions` | `AddHeadlessFeatures` | [features.md § Writing feature values inside a unit of work](features.md#writing-feature-values-inside-a-unit-of-work) |
| `unit.Challenges`, `unit.Sessions`, `unit.Totp` | `Headless.Authentication.Abstractions` | `AddChallenges`, `AddSessions`, `AddTotp` on `AddHeadlessAuthentication` | [authentication.md § Writing challenges, sessions, and TOTP inside a unit of work](authentication.md#writing-challenges-sessions-and-totp-inside-a-unit-of-work). Challenge and TOTP verification join; a wrong challenge code stays counted when the unit rolls back. Challenge peeking and listing and impersonation never join. A session revoked for a replayed refresh token stays revoked when the unit rolls back. |
| `unit.Notifications` | `Headless.Notifications.Abstractions` | `AddHeadlessNotifications` | [notifications.md](notifications.md). Writes send-ledger rows and their queued deliveries, through `unit.Outbox` or `unit.Jobs`, in the unit's transaction. |
| `unit.Tabular` | `Headless.Tabular.Imports.Abstractions` | `AddHeadlessTabularImports` | [tabular.md § Preview-then-confirm import pipeline](tabular.md#preview-then-confirm-import-pipeline-headlesstabularimports) |

All accessors are in the `Headless.UnitOfWork` namespace.

### Handle liveness

`State` reports the unit's lifecycle. `OnCompleted`, `OnFailed`, and `GetOrAdd` on a unit that reached a terminal state throw `InvalidOperationException`, and every member throws `ObjectDisposedException` after the handle is disposed. An enlisted publish registers on the handle first, so a dead handle is refused before any row is stored.

### The Jobs guarantee matrix

A Jobs write enlists when, and only when, it goes through `unit.Jobs`, `unit.TimeJobs`, or `unit.CronJobs`. Those receivers have no operation that commits on its own. No per-call option, per-function policy, or host default changes that, as with Messaging (`IBus` and `IQueue` versus `unit.Outbox`).

#### Guarantee Matrix

| Receiver | Write |
|---|---|
| `unit.Jobs` / `unit.TimeJobs` / `unit.CronJobs` over a unit with a live, same-database relational resource | On the unit's transaction. Dispatch, scheduler restart, and notification wait until after the commit. |
| `unit.Jobs` over a resource-less unit, or one whose resource is dead or belongs to another database | Throws |
| Injected `IJobScheduler` / `ITimeJobManager` / `ICronJobManager` | Autonomous durable write in the store's own transaction. The poller picks it up. |

`unit.JobInspector` reads on the unit's transaction, so it sees the unit's own uncommitted jobs. It needs a live, same-database relational resource too, and throws without one. An injected `IJobInspector` reads committed state. See [Inspect runs from code](jobs/operations.md#inspect-runs-from-code).

The enlisted receivers never fall back to an autonomous write: a unit that cannot host the write throws with a message naming the fix. The autonomous receivers never inspect a unit. A job chain is atomic through either receiver: with the unit, or in the store's own transaction.

Messaging follows the same rule: an enlisted publish throws whenever the configured storage cannot join the unit, and an autonomous publish never consults a unit. See [messaging.md § Delivery Modes](messaging/publishing.md#delivery-modes).

### Database identity and several databases

A host has one Jobs store and one primary messaging storage, plus one additional messaging outbox for each other database registered with `setup.AddOutbox(name)`, each name unique within the host. An enlisted write lands only when the unit's connection reaches a database its receiver is configured for. The relational messaging storages and the relational Jobs stores decide "same database" with one check:

- The connection type must match.
- The database name must match exactly.
- The data source must match after a conservative normalization: the host compares case-insensitively, a `tcp:` or `tcp://` prefix is ignored, and `localhost`, `127.0.0.1`, `::1`, `[::1]`, `.`, and `(local)` name the same host. Ports, instance names, and Unix-socket paths compare exactly.
- A multi-host Npgsql source (`Host=pg1,pg2`) matches when the unit's connection reaches one of the listed hosts, each with its inline port or the shared `Port`. The database name must still match.
- On SQLite, files compare by their real path: both the configured path and the path an open connection reports have every symbolic link along them resolved, so a store and a unit that reach one file through different links (the macOS temp directory, `/var` and `/private/var`) share it. A relative path resolves against the process working directory, as SQLite opens it. On Windows the comparison ignores case. An in-memory (`:memory:` or `Mode=Memory`) or `file:` URI data source names no comparable file and is refused.

So spell a database the same way in every connection string. A false match would commit a row into a database whose relay or poller never reads it, so the check refuses anything it cannot prove and names the mismatch.

With several `DbContext` types, each on its own database, register an additional outbox for each database whose units publish: `setup.AddOutbox("billing").UsePostgreSqlEntityFramework<BillingDb>()` (or `UseSqlServerEntityFramework<BillingDb>()`). `unit.Outbox` then writes to the outbox whose database matches the unit, and a unit on a database with no outbox throws. Two outboxes, the primary included, that resolve to the same database fail host startup. The inbox, retry state, and dashboard stay on the primary storage. See [messaging.md § Additional outboxes](messaging/storage.md#additional-outboxes).

Jobs has no per-database store. `unit.Jobs` enlists only on the Jobs database. A unit on another database that must schedule a job atomically publishes a message through `unit.Outbox` and schedules the job from that message's consumer, with the consumer's own unit on the Jobs database. Publishing from `OnCompleted` or after the commit also works when the loss window of an autonomous write is acceptable.

### Message catalogue

Every illegal transition throws with a message that names the fix:

| Condition | Message |
|---|---|
| `Enlist(db, tx)` on a context that already carries a live unit | `This DbContext already carries an active unit of work. Run the block with RunAsync(db, …) to join it, or pass that unit to the code that needs it (read it with db.UnitOfWork()), instead of beginning a second one on the same context.` |
| `Enlist(db, tx)` on a second context whose connection carries another context's live unit | `The connection beneath this DbContext already carries an active unit of work begun on another DbContext over the same connection. Run the block with RunAsync(db, …) to join it, or read it with db.UnitOfWork(), instead of beginning a second one on the same connection.` |
| A second context that already uses a different transaction on the unit's connection | `The connection beneath this DbContext carries an active unit of work, but the context already uses a different transaction, so it cannot join that unit. Do not begin a transaction on a context that shares a unit of work's connection; let it join the unit through RunAsync(db, …) or db.UnitOfWork().` |
| `Enlist(connection, tx)` on a connection that already carries a live unit (the ADO providers, and EF for the connection beneath its context) | `This connection already carries an active unit of work. Run the block with RunAsync(connection, …) to join it, or pass that unit to the code that needs it (read it with connection.UnitOfWork()), instead of beginning a second one on the same connection.` |
| `RunAsync(db, …)` that begins its own unit, on a context with an open transaction no unit owns. `RunAsync` checks this before tracked entities, because a block that joins the enlisted transaction keeps them | `The DbContext already has an active transaction. Let IUnitOfWorkFactory.RunAsync(db, …) begin the transaction, or call IUnitOfWorkFactory.Enlist(db, transaction) for a transaction you commit yourself.` |
| `RunAsync(db, …)` that begins its own unit on a context with an added, modified, or deleted entity | `{Context} tracks unsaved changes to {N} entities ({types}), made before RunAsync began. RunAsync must begin on a context that tracks no entities, because a replay of the block cannot repeat a change made outside it. Move the write into the block: load, add, edit, or remove these entities inside it.` |
| `RunAsync(db, …)` that begins its own unit on a context whose tracked entities are all unchanged | `{Context} already tracks {N} entities ({types}), loaded or saved before RunAsync began. RunAsync must begin on a context that tracks no entities, because the block could save a value it read before its transaction. Load these entities inside the block, or before it with AsNoTracking() when you only read them. If nothing they hold is still needed, call ChangeTracker.Clear() before RunAsync and load them again inside the block.` |
| `RunAsync` with `RejectAmbient` on a bound resource | `RunAsync with RejectAmbient requires its own transaction, but this resource already carries an active unit of work. Use a separate connection or allow the block to join with JoinIfActive.` |
| An owned block returns after abandoning the unit or catching a commit or rollback fault | `The RunAsync block ended its unit without completing or rolling it back successfully. To discard the work and return a result, await unit.RollbackAsync() before returning.` |
| `RunAsync(db, …)` that begins its own unit, or a `HeadlessDbContext` save outside a transaction, in a consumer on the transactional inbox of a raw-connection messaging storage ([Run a command from a consumer](messaging/storage.md#run-a-command-from-a-consumer)) | `A DbContext cannot commit inside the transactional inbox of a raw-connection messaging storage: its writes would commit apart from the inbox record, and a redelivered message would write them again. To commit both in one transaction, store messages with UsePostgreSqlEntityFramework<TContext>() or UseSqlServerEntityFramework<TContext>(), or write through the transaction of ConsumeContext.GetRequiredUnitOfWork(). To let them commit apart, set EnableTransactionalInbox = false on PostgreSqlMessagingOptions or SqlServerMessagingOptions, and MessagingOptions.MinimumInboxGuarantee = InboxGuarantee.Durable.` |
| `CompleteAsync` after `Completed` | `The unit of work has already completed. Begin a new unit of work for further work.` |
| `CompleteAsync` after `Failed` | `The unit of work has already failed ({Reason}) and cannot be completed. Begin a new unit of work.` |
| A block that joined the unit returned an error, and the owner completed it | `UnitOfWorkRollbackOnlyException`: `A block that joined this unit of work returned a failed result ({Code}: {Message}), but the unit's owner went on as if the block had succeeded, so the unit did not complete. Read the joined block's result and return its error from the block that owns the unit. If you commit the transaction yourself, read IUnitOfWork.RollbackOnlyError before the commit and roll back when it is set.` |
| `MarkRollbackOnly` on a unit that is no longer active | `The unit of work is {State}; it can be marked rollback-only only while it is Active.` |
| `OnCompleted`/`OnFailed`/`GetOrAdd` after a terminal state | `The unit of work is {State}; registrations are accepted only while it is Active.` |
| A member call after dispose | `ObjectDisposedException("UnitOfWork")` |
| A caller-owned transaction saved with integration events but no unit bound to the context | `SaveChanges ran inside a caller-owned transaction that no unit of work owns, so integration events and jobs would dispatch non-atomically. Run the work in IUnitOfWorkFactory.RunAsync(db, …), which begins the transaction, or enlist the transaction you began with Enlist(db, transaction).` |
| `unit.Outbox` in a host that never called `AddHeadlessMessaging` | `No messaging outbox is registered for this unit of work. Call AddHeadlessMessaging during startup to register it.` |
| `unit.Jobs` in a host that never called `AddHeadlessJobs` | `No Jobs feature is registered for this unit of work. Call AddHeadlessJobs during startup to register it.` |
| `unit.Features` in a host that never called `AddHeadlessFeatures` | `No features storage is registered for this unit of work. Call AddHeadlessFeatures during startup with UsePostgreSql, UseSqlServer, or UseSqlite.` |
| `unit.Settings` in a host that never called `AddHeadlessSettings` | `No settings storage is registered for this unit of work. Call AddHeadlessSettings during startup with UsePostgreSql, UseSqlServer, or UseSqlite.` |
| `unit.Permissions` in a host that never called `AddHeadlessPermissions` | `No permissions storage is registered for this unit of work. Call AddHeadlessPermissions during startup with UsePostgreSql, UseSqlServer, or UseSqlite.` |
| An enlisted publish into a unit the messaging storage cannot join | `Publishing '{MessageType}' cannot join the active unit of work ({Mismatch}): {detail}. {advice}`. For example: `… (MissingRelationalCapability): the active unit of work exposes no relational resource for the messaging storage to write into. Begin the unit of work over a relational resource for the messaging database, or publish without coordination.` |
| `unit.Jobs` over a unit with no live relational resource | `Scheduling '{Function}' through unit.Jobs requires the unit of work to carry a live relational resource for the job store, but this one has none. Begin the unit of work on the job store's database (RunAsync(db, …)), or schedule through an injected scheduler for an autonomous write.` |
| `unit.Jobs` over an incompatible or dead resource | `The active unit of work's transaction belongs to another database or is no longer live (closed, completed, or changed), so the Jobs write cannot enlist. Use the same database, or schedule through an injected scheduler for an autonomous write.` |
| A relational unit of work, but the configured Jobs store cannot write inside it, such as the in-memory store | The message starts `An active unit of work has a joinable relational resource but the configured job persistence provider does not support coordinated writes.` |
| A read through `unit.JobInspector` on a unit with no live relational resource | `Reading through unit.JobInspector requires an active unit of work with a live relational resource for the job store. Use an injected IJobInspector to read committed state.` |
| A commit whose connection failed after it may have reached the database | `UnitOfWorkInDoubtException`: `The unit of work's commit may have reached the database, but the connection failed before the outcome was known, so the transaction may or may not have committed. Check the operation's durable idempotency key before retrying it; the inner exception is the driver's fault.` The factory also logs a warning (event ID 7) that names `IIdempotentOperations.PeekAsync` as the check. |
| Observed unit disposed without `CompleteAsync`/`RollbackAsync` after its transaction finished | `A unit of work enlisted with Enlist(...) was disposed without CompleteAsync or RollbackAsync after its transaction completed; the after-commit work was discarded and durable rows will be recovered by the relay.` (warning) |

## For store authors

Read this section only when you write storage that joins a caller's unit of work, such as a custom outbox, a job store, or a relational store whose writes take an `IUnitOfWork`. Application code never calls these members. All of them are in namespace `Headless.UnitOfWork`, and each refusal is an `InvalidOperationException` thrown before any command runs, naming what the caller must change. Pass `owner` (your store's package) and `operation` (what the call is, such as `"fenced lease"`); both appear only in those messages.

| Member | Package | Use it to |
| --- | --- | --- |
| `UnitOfWorkTransactions.RequireTransaction<TTransaction>(unitOfWork, operation)` | `Headless.UnitOfWork.Abstractions` | Get the unit's live provider transaction for an operation that must run inside it, such as a transaction-scoped lock or a gap-free sequence. |
| `RelationalEnlistment.RequireLive(unitOfWork, connectionType, transactionType, owner, operation)` | `Headless.UnitOfWork` | Get the unit's open connection and live transaction, checked against your provider's types. |
| `RelationalEnlistment.RequireSameDatabase(...)` | `Headless.UnitOfWork` | Refuse a unit whose connection reaches a database your store is not configured for. |
| `RelationalDatabaseIdentity.IsSameDatabase(...)` | `Headless.UnitOfWork` | Ask the same question without throwing. |
| `EntityFrameworkEnlistment.RunAsync(dbFactory, unitOfWork, owner, operation, work, cancellationToken)` | `Headless.UnitOfWork.EntityFramework` | Run your store's EF Core work on a context that borrows the unit's connection and transaction for one call. |

### Require a live transaction

`RequireTransaction<TTransaction>` returns the unit's transaction as `TTransaction`. It throws `ArgumentNullException` for a null unit, and `InvalidOperationException` when the unit is not `Active`, carries no `IRelationalUnitOfWorkResource`, its transaction already completed, or the transaction is not a `TTransaction`.

`RequireLive` makes the same checks and returns `(DbConnection Connection, DbTransaction Transaction)`. It also refuses a transaction that is not a `transactionType`, a connection that is not an open `connectionType`, and a transaction no longer bound to the connection, which also catches a committed or rolled-back transaction.

Run `RequireLive` on every enlisted call, not only the first. The caller may have ended the transaction or closed the connection since, and a statement on either would run outside the unit.

### Refuse another database

A store must check that the unit's connection reaches the database it is configured for, because a row committed into another database is never read by the store's relay or poller. The check is the one in [Database identity and several databases](#database-identity-and-several-databases): same connection type, exact database name, and a conservatively normalized data source. A store that is configured from a connection string builds an unopened connection for the comparison. The check never opens it.

| Overload | Behavior |
| --- | --- |
| `RelationalDatabaseIdentity.IsSameDatabase(configured, candidate)` | Returns `false` when the two differ, or when either leaves the data source or database name empty. Throws `ArgumentNullException` for a null connection. |
| `RelationalDatabaseIdentity.IsSameDatabase<TConfiguration>(unitOfWork, configuration, createConfigured, candidate)` | The same answer, with a per-unit cache. See below. |
| `RelationalEnlistment.RequireSameDatabase(configured, candidate, owner, operation)` | Throws `InvalidOperationException` naming both databases and data sources when they differ. |
| `RelationalEnlistment.RequireSameDatabase<TConfiguration>(unitOfWork, configuration, createConfigured, candidate, owner, operation)` | The throwing form with the per-unit cache. |

**Per-unit cache.** A store checks the same unit on every enlisted call, and neither side changes during the unit's life. The overloads that take `unitOfWork` and `configuration` remember a match on the unit, so later calls with the same configuration and connection in that unit return without calling `createConfigured` or comparing again. `configuration` is the cache key, compared by reference, so pass your store's long-lived options or store object, which builds the same connection for as long as the unit lives. Only a match is cached. A unit that is no longer active is checked without the cache.

### Run EF Core work inside the unit

`EntityFrameworkEnlistment.RunAsync<TContext, TResult>` creates a context from your store's `IDbContextFactory<TContext>`, points it at the unit's connection and transaction, runs `work`, then gives the context its own connection back before disposing it, so a pooled context does not keep a connection it does not own. The unit can be an EF Core unit or a raw-ADO unit on the same database. `work` must not commit, roll back, or change the context's connection. `RunAsync` throws `InvalidOperationException` when:

- the unit is not active or carries no live relational transaction (the `RequireLive` checks);
- the context's options supply a connection the context owns. Configure the context with a connection string, or with `contextOwnsConnection: false`;
- the context's database differs from the unit's (the `RequireSameDatabase` check).

A context that retries on failure (`EnableRetryOnFailure`) does not retry inside the call, because a transient fault takes the unit's transaction with it. The fault reaches the code that runs the unit. Begin the unit with a `RunAsync` overload that replays its block when you want a retry.

The context releases the unit's transaction even when `work` is cancelled.

### Own a unit for an autonomous call

A store contract that asks you for a unit of its own, such as `BeginOwnedUnitAsync` on a lease or idempotency store, has no block to run in. Begin the transaction, wrap it in an `IUnitOfWorkResource` whose `IsOwned` is `true` and whose `CommitAsync` and `RollbackAsync` end it, and return `factory.Enlist(resource)`. The caller's `CompleteAsync` then commits your transaction, and a rollback or a dispose rolls it back.

**Verify:** in an integration test, call your store's enlisted write inside a `RunAsync` block that returns a failed result. The row is absent. Call it inside a block on a second database and assert that it throws `InvalidOperationException` naming both databases.

## Choosing a Provider

| Provider | Use when | Avoid when | Trade-off |
|---|---|---|---|
| `Headless.UnitOfWork.EntityFramework` | EF Core owns the transaction (`DbContext`). | The unit is raw ADO. | `RunAsync(db, …)` refuses a context that already tracks entities. Works with any `DbContext`, not only `HeadlessDbContext`. |
| `Headless.Sql.PostgreSql` | Raw `NpgsqlConnection` transactions. | EF owns the transaction (use the EF provider). | In observed mode you must call `CompleteAsync` or `RollbackAsync` yourself, or a forgotten completion is logged. Replay only through `RunAsync(NpgsqlDataSource, …)`, which opens a connection per attempt. |
| `Headless.Sql.SqlServer` | Raw `SqlConnection` transactions. | EF owns the transaction (use the EF provider). | Same explicit completion as PostgreSQL. Replay only through `RunAsync(connectionFactory, …)`, because SqlClient ships no `DbDataSource`. |
| `Headless.Sql.Sqlite` | Raw `SqliteConnection` transactions, for the Headless stores that have a SQLite provider. | Many concurrent writers: SQLite admits one writer per file. | Same explicit completion as PostgreSQL. Every unit begins `IMMEDIATE` and holds the database write lock until it ends. Replay only through `RunAsync(connectionFactory, …)`. |
| The resource-less core (`Headless.UnitOfWork`, no provider) | A coordination window with no transaction of its own: a test harness, or a script whose post-commit work should run once at the end. | Any relational write must enlist: none can enlist on a resource-less unit, and a `RunAsync` on a database inside it is an independent unit. | Each resource-bearing operation inside opens and commits its own transaction. Messaging's in-memory storage is the one participant that can join it. |

---

## Headless.UnitOfWork.Abstractions

The public unit-of-work contracts: the singleton factory, the unit handle, the resource contracts, and the `IUnitOfWorkFeature` marker.

### Setup

```bash
dotnet add package Headless.UnitOfWork.Abstractions
```

```csharp
using Headless.UnitOfWork;  // IUnitOfWorkFactory and the unit.Outbox / unit.Jobs accessors
// using Headless.Messaging; // only when you pass OutboxOptions

public sealed class PlaceOrderHandler(IUnitOfWorkFactory factory, AppDbContext db, TimeProvider time)
{
    public async Task<OrderId> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var dueAt = time.GetUtcNow().AddMinutes(15);

        // The EF provider's overload: it commits when the block returns, then dispatches both.
        return await factory.RunAsync(db, async (unit, ct) =>
        {
            var order = new Order(cmd.OrderId); // inside, because the block can run again
            db.Orders.Add(order);
            await db.SaveChangesAsync(ct);
            await unit.Outbox.PublishAsync(OrderTopics.Placed, new OrderPlaced(order.Id), ct);              // row inside this unit's transaction
            await unit.Jobs.ScheduleAsync(new ExpireReservation(order.Id), dueAt, ct);  // job row inside the same transaction
            return order.Id;
        }, ct);
    }
}
```

`unit.Outbox` comes from `Headless.Messaging.Abstractions` (registered by `AddHeadlessMessaging`), and `unit.Jobs` from `Headless.Jobs.Abstractions` (registered by `AddHeadlessJobs`). Publishing the same message through an injected `IBus`, or scheduling through an injected `IJobScheduler`, would store a standalone row that outlives a rollback of this unit.

**Verify:** in an integration test, throw at the end of the block and assert that neither the order row nor the outbox row exists, then run it without the throw and assert that both rows exist. A missing `AddHeadlessMessaging` or `AddHeadlessJobs` throws on the first `unit.Outbox` or `unit.Jobs` read (see the [Message catalogue](#message-catalogue)).

### Design and runtime behavior

- `IUnitOfWorkFactory` (singleton): the resource-less `RunAsync(operation, ct)`, with a `TResult` overload, and `Enlist(resource)`, which store authors use. The provider packages add the resource overloads of both as extension members.
- `IUnitOfWork`: `State`, `Failure`, `Resource`, `OnCompleted(Func<ValueTask>)`, `OnFailed(Func<UnitOfWorkFailure, ValueTask>)`, `GetOrAdd<TState>` (two overloads), `GetFeature<TFeature>()`, `PreventRetry()`, `PreventRetry(reason)`, `IsRetryPrevented`, and `RetryPreventedReason`, `MarkRollbackOnly(error)` and `RollbackOnlyError`, `CompleteAsync(ct)`, idempotent `RollbackAsync()`, and both dispose forms.
- `IUnitOfWorkFeature`: the marker a package's singleton feature implements. See [Typed features on a unit](#typed-features-on-a-unit-getfeature).
- `IUnitOfWorkResource` (`IsOwned`, `IsTransactionCompleted`, `CommitAsync`, `RollbackAsync`) and `IRelationalUnitOfWorkResource` (`Connection`, `Transaction`, non-null while active). Cast `unit.Resource` to `IRelationalUnitOfWorkResource` to issue raw commands on the unit's transaction.
- `UnitOfWorkState` (`Active`, `Completed`, `Failed`). `UnitOfWorkFailure` with `UnitOfWorkFailureReason` (`Unspecified`, `RolledBack`, `Abandoned`, `Faulted`, `InDoubt`, `Rehearsed`). `UnitOfWorkInDoubtException`, which `CompleteAsync` throws for an in-doubt commit, and `UnitOfWorkRollbackOnlyException`, which it throws for a unit marked rollback-only. See [Commit outcome guarantees](#commit-outcome-guarantees) and [Return an error from a block](#return-an-error-from-a-block).

---

## Headless.UnitOfWork

The singleton `IUnitOfWorkFactory` implementation, `AddUnitOfWork()`, the host replay options, and the `DbConnection` accessor.

### Setup

```bash
dotnet add package Headless.UnitOfWork
```

```csharp
using Headless.UnitOfWork;

services.AddUnitOfWork();

await factory.RunAsync((unit, ct) =>
{
    unit.OnCompleted(async () => await cache.RemoveAsync(key));
    return Task.CompletedTask;
}, ct);
```

**Verify:** resolve `IUnitOfWorkFactory` from the built provider. A host without `AddUnitOfWork()` (or a setup that calls it) fails resolution with `InvalidOperationException`. In a test, assert that the `OnCompleted` callback ran after `RunAsync` returned and did not run when the block threw.

### Configuration

`UnitOfWorkRetryOptions`, through the options pattern. It applies only to `RunAsync(NpgsqlDataSource, …)` and to the connection-factory `RunAsync` overloads on SQL Server and SQLite. A call's own `retry:` argument overrides it.

```csharp
using Polly;
using Polly.Retry;

services.Configure<UnitOfWorkRetryOptions>(options =>
    options.RetryStrategy = new RetryStrategyOptions
    {
        MaxRetryAttempts = 3,
        Delay = TimeSpan.FromMilliseconds(50),
        BackoffType = DelayBackoffType.Exponential,
        UseJitter = true,
        ShouldHandle = UnitOfWorkRetryOptions.DefaultShouldHandle,
    }
);
```

| Option | Default | Effect |
|---|---|---|
| `RetryStrategy` | `null` | No replay. When set, Polly decides how often and after what delay a faulted attempt replays, and validates the options on the first replaying call. Delays wait real time, not the application's `TimeProvider`. |
| `DefaultShouldHandle` (static) | — | The framework's transient classification. Compose it into a custom `ShouldHandle` instead of replacing it. |

`UnitOfWorkRehearsalOptions` turns off the [rehearsal](#rehearsal-in-development-and-test) of blocks and consumers for one host:

```csharp
services.Configure<UnitOfWorkRehearsalOptions>(options => options.Enabled = false);
```

| Option | Default | Effect |
|---|---|---|
| `Enabled` | `true` | Runs repeatable blocks and transactional-inbox consumers twice in `Development` and `Test`. It has no effect in any other environment, so it cannot make production run a block twice. The `Headless.UnitOfWork.Rehearsal` runtime switch sets this default for a whole process. |

**Verify:** a host that rehearses logs event 3 from the `Headless.UnitOfWork` category at `Information` when it first resolves `IUnitOfWorkFactory`, naming the environment. A host that does not rehearse logs nothing.

### Design and runtime behavior

- `AddUnitOfWork()`: idempotent registration of the singleton `IUnitOfWorkFactory`. `AddHeadlessMessaging`, `AddHeadlessJobs`, `AddHeadlessDbContextServices`, and `AddEntityFrameworkUnitOfWork` all call it, so one registration exists whichever setup runs first. It also registers the options infrastructure, so `services.Configure<UnitOfWorkRetryOptions>(…)` works before or after it. The factory resolves from the root and from any scope.
- `UnitOfWorkRetryOptions`: the host's default replay policy for the per-attempt-connection `RunAsync` overloads. See [Configuration](#configuration).
- `connection.UnitOfWork()`: an extension on `DbConnection` declared in `System.Data.Common`, so it is in scope wherever the connection type is. It reads the binding created by any provider's `RunAsync` or `Enlist`, including the connection beneath an EF context. See [The `DbContext` and `DbConnection` bindings](#the-dbcontext-and-dbconnection-bindings).
- `RelationalTransientFaults.IsTransient(exception, cancellationToken)`: the replay classification that `UnitOfWorkRetryOptions.DefaultShouldHandle` applies. Use it in a hand-written retry loop. See [Replay per `RunAsync` overload](#replay-per-runasync-overload).
- A synchronous `Dispose` of an uncompleted unit blocks until the rollback and the `OnFailed` callbacks finish, so code that keeps using the same context or connection after the dispose never races the rollback. It cannot deadlock on a captured `SynchronizationContext`. `DisposeAsync` does the same work asynchronously.
- A row written inside a savepoint that rolled back disappears, and its `OnCompleted` callback has nothing to dispatch. Durability is the committed row, not the callback.

---

## Headless.UnitOfWork.EntityFramework

Unit-of-work entry points for any EF Core `DbContext`: an execution-strategy-safe block, an observed enlist, and the `db.UnitOfWork()` accessor for code that only has the context.

### Setup

```bash
dotnet add package Headless.UnitOfWork.EntityFramework
```

```csharp
using System.Data;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;

services.AddDbContext<MyDbContext>(options => options.UseNpgsql(connectionString));
services.AddEntityFrameworkUnitOfWork();

// Owned mode: begins the transaction, runs the block, commits, and drains. Under a retrying execution
// strategy the same call replays the whole block.
await factory.RunAsync(
    db,
    async (unit, ct) =>
    {
        var order = new Order(orderId); // inside, because the block can run again
        db.Orders.Add(order);
        await db.SaveChangesAsync(ct);
        await unit.Outbox.PublishAsync(OrderTopics.Placed, new OrderPlaced(order.Id), ct); // row in this transaction, dispatched after commit
    },
    cancellationToken: ct
);

// Handed only the context (a domain-event handler, a repository)? Read the bound unit:
if (db.UnitOfWork() is { } bound)
{
    await bound.Outbox.PublishAsync(OrderTopics.Placed, new OrderPlaced(orderId), ct);
}

// Or wrap your own work in RunAsync as if you owned the transaction: under a caller that already opened one on
// this context, the block joins that unit (receives the same handle, commits nothing itself); with no caller
// unit, it begins and commits its own. To call it several times on one context, or after a tracked read, open one
// outer RunAsync and do all of it inside: a block that owns its unit refuses a context that already tracks entities.
public sealed class StockService(IUnitOfWorkFactory factory, MyDbContext db)
{
    public Task ReserveStockAsync(OrderId id, DateTimeOffset dueAt, CancellationToken ct) =>
        factory.RunAsync(db, async (unit, ct) =>
        {
            db.Reservations.Add(new Reservation(id));
            await db.SaveChangesAsync(ct);
            await unit.Jobs.ScheduleAsync(new ReleaseReservation(id), dueAt, ct);
        }, cancellationToken: ct);
}

// Read, decide, and save under a concurrency token? Opt in to a replay when another writer got there first.
// The block re-reads the row on every attempt, and the publish is in the transaction, so it happens once.
await factory.RunAsync(
    db,
    async (unit, ct) =>
    {
        var account = await db.Accounts.SingleAsync(x => x.Id == accountId, ct);
        account.Withdraw(amount);
        await db.SaveChangesAsync(ct); // DbUpdateConcurrencyException when the row changed since the read
        await unit.Outbox.PublishAsync(AccountTopics.Withdrawn, new MoneyWithdrawn(accountId, amount), ct);
    },
    IsolationLevel.ReadCommitted,
    retry: EntityFrameworkConflictRetry.Create(),
    ct
);
```

The same calls work on a `HeadlessDbContext`, a `HeadlessIdentityDbContext`, and a plain `DbContext`. The receiver is always the singleton `IUnitOfWorkFactory`, never the context.

For a message that is a post-commit notification and must not be atomic with the write, use `unit.OnCompleted(async () => await bus.PublishAsync(…))`. The message is lost if the process dies before the callback runs.

**Verify:** in an integration test, assert that `db.UnitOfWork()` is the block's handle inside `RunAsync(db, …)` and `null` after it returns.

### Design and runtime behavior

- **Overloads come in pairs, never with an optional isolation level.** One overload begins at `ReadCommitted`. The other takes an explicit `IsolationLevel` before the token. Pass the token positionally: `RunAsync(db, operation, ct)`, `RunAsync(db, operation, IsolationLevel.Serializable, ct)`. A third overload, `(…, isolation, retry, ct)`, takes a per-call replay policy. To use it at `ReadCommitted`, pass `IsolationLevel.ReadCommitted` explicitly. This applies to every provider's `RunAsync`.
- `IUnitOfWorkFactory.Enlist(db, transaction)`: observed mode for a transaction you commit. Read `unit.RollbackOnlyError` before your commit. `CompleteAsync` runs the post-commit work without committing. `RollbackAsync` reports your rollback. Binds the context and its connection to the unit. Throws for a context (or its connection) that already carries a live unit.
- `IUnitOfWorkFactory.RunAsync(db, operation, ct)` and `RunAsync(db, operation, isolation, ct)`, with `TResult` overloads: owned mode. On a context that already carries a live unit, the block joins it by default (see the join table in [Independent units](#independent-units-and-the-join-keyed-on-the-resource)). On a context whose connection a raw-ADO unit owns, it throws before the strategy runs, and so it does on a context that already tracks an entity or already has a transaction no unit owns. Otherwise it runs begin, block, and complete inside `db.Database.CreateExecutionStrategy()`. A retriable failure before the commit rolls the attempt back (`OnFailed` sees `RolledBack`) and replays with a fresh transaction and unit. Once the commit started, after `PreventRetry()`, or when a command ran past its timeout, the fault is rethrown outside the strategy, so EF cannot replay a block that may have committed. When replay was prevented and the strategy would have retried the fault, the factory logs warning event 14 with the reason. An `OnCompleted` fault after a durable commit is logged and the block's result is returned, because throwing would invite a retry that applies a committed block twice.
- `IUnitOfWorkFactory.RunAsync(db, operation, isolation, retry, ct)`, with a `TResult` overload: the same block with a Polly `RetryStrategyOptions` for this call. A fault the policy handles before the commit started rolls the attempt back, waits the policy's delay in real time, clears the change tracker, and runs the block again. `retry: null` behaves as the overload without it. A joined call that passes a policy throws `InvalidOperationException` before the block runs. The policy cannot override a refusal: there is no replay once the commit started, after `PreventRetry()`, after a command ran past its timeout, after the block ended its own unit, or when a second context the unit knows (one that joined, or any `HeadlessDbContext` that tracked inside the unit) still tracks an entity. A cancelled token ends the loop. A block that exhausts the policy throws its last fault unchanged.
- `EntityFrameworkConflictRetry.Create(maxAttempts = 3)`: the policy for a lost optimistic-concurrency check. It handles `DbUpdateConcurrencyException` only. On PostgreSQL that includes a save that hit a deadlock or serialization failure; on SQL Server those throw other exceptions, so enable `EnableRetryOnFailure` to replay them. It runs the block at most `maxAttempts` times in total (two or more), and waits a jittered exponential delay between attempts (25 ms base, 500 ms ceiling). Each call returns a new `RetryStrategyOptions` you may adjust. `EntityFrameworkConflictRetry.DefaultShouldHandle` is its predicate, for a policy you build yourself. When each of N writers contending for one row must succeed, set `maxAttempts` to at least N: each lost attempt means another writer committed.
- `db.UnitOfWork()`: an extension on `DbContext` declared in `Microsoft.EntityFrameworkCore`, so it is in scope wherever the context type is. Returns the unit bound to this context while it is `Active`, else `null`. On a second context built over a bound context's connection, it returns that unit and adopts its transaction.
- `AddEntityFrameworkUnitOfWork()`: idempotent. Calls `AddUnitOfWork()` and registers nothing else: no interceptor, no hosted service, no options.

**One live unit per context, and `RunAsync` is the join.** An `Enlist(db, tx)` while a unit is bound and active throws. `RunAsync(db, …)` on that context joins unless you pass `UnitOfWorkScopeOption.RejectAmbient`. Once the bound unit ends, a new unit is accepted.

**A `retry:` policy and a retrying strategy add, never multiply.** The policy's replays count for the whole call. With a policy of `MaxRetryAttempts` P and a strategy that retries R times, the block runs at most 1 + P + R times: `EntityFrameworkConflictRetry.Create()` (P = 2) under `EnableRetryOnFailure()` at its default of six retries runs at most nine times. Once the policy's replays are spent, a later fault goes to the strategy, which retries it only if it is transient.

**Conflict replay needs a concurrency token and a block that reads inside itself.** The replay cures a conflict only because the block re-reads the row. An entity loaded before `RunAsync` would keep its stale token, so the call refuses a context that already tracks one. Without a concurrency token (`IsConcurrencyToken()`, `IsRowVersion()`, or the provider's native row version), EF Core raises no conflict and the last writer silently wins, so the policy has nothing to handle. The second-context rules in [Agent Rules](#agent-rules) apply here too.

**A pooled context never carries a stale unit.** `db.UnitOfWork()` returns only an `Active` unit. An owned unit tracks the context's `DbContextId` lease and underlying connection binding generation: once a pooled context resets onto a new lease or a newer unit binds the connection, any leaked handle from the earlier lease reports its transaction as completed, refuses completion with `InvalidOperationException`, and turns late rollback or disposal into a no-op so it cannot touch the active lease's transaction.

**Single-pool PostgreSQL setup with `AddHeadlessDbContextPool<T>`:** build one caller-owned `NpgsqlDataSource`, pass it to both `UseNpgsql(dataSource, npgsql => npgsql.EnableRetryOnFailure())` on `AddHeadlessDbContextPool<T>` and `services.AddPostgreSqlSql(dataSource)`, and wire raw PostgreSQL Headless stores with parameterless `UsePostgreSql()`. EF Core owns each `RunAsync(db, …)` transaction inside its execution strategy, and enlisted `unit.*` writes (`unit.Settings`, `unit.Permissions`, `unit.Outbox`, `unit.Sequences`, etc.) execute on that same connection and transaction without opening a second pool. See [sql.md § Shared connection and schema for storage features](sql.md#shared-connection-and-schema-for-storage-features) for pool headroom guidance.

---

## Raw ADO on PostgreSQL

The raw-ADO overloads ship in [`Headless.Sql.PostgreSql`](sql.md#headlesssqlpostgresql), beside its connection factory, and register through the core `AddUnitOfWork()`. Outbox rows and job rows written inside the transaction commit with it, dispatch after it commits, and are discarded when it rolls back.

Npgsql reuses a single `NpgsqlTransaction` instance per physical connection across consecutive transactions. Units opened through `IUnitOfWorkFactory` track the connection's binding generation so a stale or leaked unit handle cannot roll back, dispose, or commit a newer factory-managed unit's reused transaction. Bypassing `IUnitOfWorkFactory` with a direct `NpgsqlConnection.BeginTransactionAsync()` on a connection that still has an undisposed unit handle cannot be detected client-side through Npgsql's public API; always dispose the earlier unit first.

### Setup

```bash
dotnet add package Headless.Sql.PostgreSql
```

```csharp
using Headless.UnitOfWork;
using Npgsql;

services.AddUnitOfWork();

// factory is the singleton IUnitOfWorkFactory.
await factory.RunAsync(
    connection,
    async (unit, ct) =>
    {
        var tx = (NpgsqlTransaction)((IRelationalUnitOfWorkResource)unit.Resource!).Transaction;
        await using var command = new NpgsqlCommand("INSERT INTO orders (id) VALUES (@id)", connection, tx);
        command.Parameters.AddWithValue("id", orderId);
        await command.ExecuteNonQueryAsync(ct);
        await unit.Outbox.PublishAsync(OrderTopics.Placed, new OrderPlaced(orderId), ct); // enlisted; an injected IBus would not be
    },
    ct
);
```

A replayable block, for a `Serializable` workload that expects `40001`. Each attempt gets its own connection; issue every command on it:

```csharp
using System.Data;
using Headless.UnitOfWork;
using Npgsql;

await factory.RunAsync(
    dataSource,
    async (unit, connection, ct) =>
    {
        var tx = (NpgsqlTransaction)((IRelationalUnitOfWorkResource)unit.Resource!).Transaction;
        await using var command = new NpgsqlCommand("UPDATE accounts SET balance = balance - 10 WHERE id = @id", connection, tx);
        command.Parameters.AddWithValue("id", accountId);
        await command.ExecuteNonQueryAsync(ct);
        await unit.Outbox.PublishAsync(AccountTopics.Debited, new AccountDebited(accountId), ct); // rolled back and written again on a replay
    },
    IsolationLevel.Serializable,
    ct // no retry argument, so the host's UnitOfWorkRetryOptions applies
);
```

Observed mode, for a transaction you own:

```csharp
await using var tx = await connection.BeginTransactionAsync(ct);
await using var unit = factory.Enlist(connection, tx);
// ... raw-ADO work + unit.Outbox publishes ...
if (unit.RollbackOnlyError is not null) // a block that joined the unit returned an error
{
    await tx.RollbackAsync(ct);
    await unit.RollbackAsync();
    return; // answer your caller with unit.RollbackOnlyError
}

await tx.CommitAsync(ct);
await unit.CompleteAsync(ct); // required — nothing completes the unit for you
```

**Verify:** in an integration test, assert that `connection.UnitOfWork()` returns the block's unit inside the block, and that a block that throws leaves neither the `orders` row nor the outbox row. In observed mode, a dispose after your commit without `CompleteAsync` logs the forgotten-completion warning.

### Design and runtime behavior

- `IUnitOfWorkFactory.Enlist(connection, transaction)`: observed mode for a transaction you commit yourself. Read `unit.RollbackOnlyError` before your commit. Call `CompleteAsync` after your commit or `RollbackAsync` after your rollback; nothing completes the unit for you. Binds the connection to the unit and throws on a connection that already carries a live unit.
- `IUnitOfWorkFactory.RunAsync(connection, operation, ct)` and the `isolation` overload: on a connection that already carries a live unit (begun by this provider, or by EF over the same connection), joins it by default. Pass `UnitOfWorkScopeOption.RejectAmbient` to refuse the join. Otherwise owned mode: opens a closed connection, binds the unit to it, and runs begin, operation, and complete in one call. A throwing operation rolls back and rethrows its own exception, and a returned failed result rolls back and is returned. Never replays.
- `IUnitOfWorkFactory.RunAsync(dataSource, operation, ct)`, the `isolation` overload, and the `isolation, retry` overload, with `TResult` overloads: each attempt opens a connection from the `NpgsqlDataSource`, begins an owned unit on it, and hands the block `(unit, connection, ct)`. A fault before the commit that the policy classifies as transient replays the block on a fresh connection, transaction, and unit. The attempt's connection is disposed once its unit ends. The policy is `retry`, else `UnitOfWorkRetryOptions.RetryStrategy`. With neither, the block runs once.
- No provider-specific registration and no provider options. `AddUnitOfWork()` registers the factory.

---

## Raw ADO on SQL Server

The raw-ADO overloads ship in [`Headless.Sql.SqlServer`](sql.md#headlesssqlsqlserver), beside its connection factory, and register through the core `AddUnitOfWork()`. Outbox rows and job rows written inside the transaction commit with it, dispatch after it commits, and are discarded when it rolls back.

### Setup

```bash
dotnet add package Headless.Sql.SqlServer
```

```csharp
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;

services.AddUnitOfWork();

// factory is the singleton IUnitOfWorkFactory; RunAsync opens a closed connection.
await using var connection = new SqlConnection(connectionString);
await factory.RunAsync(
    connection,
    async (unit, ct) =>
    {
        var tx = (SqlTransaction)((IRelationalUnitOfWorkResource)unit.Resource!).Transaction;
        await using var command = new SqlCommand("INSERT INTO orders (id) VALUES (@id)", connection, tx);
        command.Parameters.AddWithValue("@id", orderId);
        await command.ExecuteNonQueryAsync(ct);
        await unit.Outbox.PublishAsync(OrderTopics.Placed, new OrderPlaced(orderId), ct); // enlisted; an injected IBus would not be
    },
    ct
);
```

A replayable block with a per-call policy (overriding any host default):

```csharp
using System.Data;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Polly.Retry;

await factory.RunAsync(
    ct => ValueTask.FromResult(new SqlConnection(connectionString)),
    async (unit, connection, ct) =>
    {
        var tx = (SqlTransaction)((IRelationalUnitOfWorkResource)unit.Resource!).Transaction;
        await using var command = new SqlCommand("UPDATE accounts SET balance = balance - 10 WHERE id = @id", connection, tx);
        command.Parameters.AddWithValue("@id", accountId);
        await command.ExecuteNonQueryAsync(ct);
    },
    IsolationLevel.Snapshot,
    new RetryStrategyOptions { MaxRetryAttempts = 3, ShouldHandle = UnitOfWorkRetryOptions.DefaultShouldHandle },
    ct
);
```

Observed mode, for a transaction you own:

```csharp
using Microsoft.Data.SqlClient;

await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync(ct);
await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
await using var unit = factory.Enlist(connection, tx);
// ... raw-ADO work + unit.Outbox publishes ...
if (unit.RollbackOnlyError is not null) // a block that joined the unit returned an error
{
    await tx.RollbackAsync(ct);
    await unit.RollbackAsync();
    return; // answer your caller with unit.RollbackOnlyError
}

await tx.CommitAsync(ct);
await unit.CompleteAsync(ct); // required — nothing completes the unit for you
```

**Verify:** the same assertions as on [PostgreSQL](#raw-ado-on-postgresql): `connection.UnitOfWork()` returns the block's unit, and a block that throws leaves no `orders` row and no outbox row.

### Design and runtime behavior

- `Enlist(connection, transaction)` and `RunAsync(connection, operation, …)` behave as on [PostgreSQL](#raw-ado-on-postgresql), with `SqlConnection` and `SqlTransaction`.
- `IUnitOfWorkFactory.RunAsync(connectionFactory, operation, …)`, with the `isolation` and `isolation, retry` overloads and `TResult` overloads: `connectionFactory` is a `Func<CancellationToken, ValueTask<SqlConnection>>` that returns a **new** connection per attempt (a closed one is opened). Each attempt begins an owned unit on it and hands the block `(unit, connection, ct)`. Replay, policy, and disposal behave as in the PostgreSQL data-source overload. SqlClient ships no `DbDataSource`, so the overload takes a delegate.
- No provider-specific registration and no provider options.

---

## Raw ADO on SQLite

The raw-ADO overloads ship in [`Headless.Sql.Sqlite`](sql.md#headlesssqlsqlite), beside its connection factory, and register through the core `AddUnitOfWork()`. Rows that Headless stores write inside the transaction, such as a gap-free sequence value or a fenced lease, commit and roll back with it.

### Setup

```bash
dotnet add package Headless.Sql.Sqlite
```

**Verify:** in a test, inside a `RunAsync(connection, …)` block, call `RunAsync` on another connection to the same file and assert that it fails with `SQLITE_BUSY` after the `Default Timeout`, which proves the `IMMEDIATE` write lock.

### Design and runtime behavior

- `IUnitOfWorkFactory.Enlist(connection, transaction)`: observed mode, with explicit completion as on PostgreSQL. Begin the transaction with `BeginTransaction()` (immediate). A `deferred: true` transaction that reads before it writes can fail with `SQLITE_BUSY` when another writer got there first.
- `IUnitOfWorkFactory.RunAsync(connection, operation, …)`, with `TResult` overloads: joins a live unit on the connection by default. Pass `UnitOfWorkScopeOption.RejectAmbient` to refuse the join. With no live unit the call owns the transaction, as on PostgreSQL. The transaction begins `IMMEDIATE`, so the unit holds the database write lock before the block runs. A second unit waits for it, up to its connection's `Default Timeout`, then fails with `SQLITE_BUSY`. `Microsoft.Data.Sqlite` runs every isolation level except `ReadUncommitted` as serializable. Never replays.
- `IUnitOfWorkFactory.RunAsync(connectionFactory, operation, …)`, with the `isolation, retry` overload and `TResult` overloads: each attempt takes a new `SqliteConnection` from the factory, as on SQL Server. `SQLITE_BUSY` and `SQLITE_LOCKED` before the commit are transient under `UnitOfWorkRetryOptions.DefaultShouldHandle`.
- No provider-specific registration and no provider options. A store and a unit share a database file when their paths resolve to the same real file (see [Database identity](#database-identity-and-several-databases)).

---

## Build warnings for a write that leaves the unit

The build of every project that references a Headless package with these rules warns when a write or a send escapes the unit of work. There is nothing to install: the analyzers arrive with `Headless.Checks`, which every unit-of-work package brings. One more rule, HF2006, reports a unit that would begin on a context already tracking entities.

| Rule | Reports |
|---|---|
| [HF2001](diagnostics.md#hf2001)–[HF2005](diagnostics.md#hf2005), [HF2010](diagnostics.md#hf2010) | A write through an injected service while a unit is in scope. The message names the enlisted receiver, and a code fix rewrites the call where the two are one-to-one. A message has none: its topic must become a `CommittedTopic<T>` first. |
| [HF2006](diagnostics.md#hf2006) | A unit that would begin on a context that may already track entities, which throws at run time. |
| [HF2007](diagnostics.md#hf2007) | An email, SMS, or push send, or an HTTP write, inside a block that owns a transaction. |
| [HF2008](diagnostics.md#hf2008) | A job operation that has no transactional form, while a unit is in scope. |
| [HF2009](diagnostics.md#hf2009) | A message or a job enqueued after the block, where a stopped process loses it. |

**Verify:** call `IBus.PublishAsync` inside a `RunAsync(db, (unit, ct) => …)` block. The build warns with HF2001.

### When a unit is in scope

HF2001–HF2005, HF2008, and HF2010 report a call only when the code at the call shows a unit:

- An `IUnitOfWork` lambda or method parameter (the `RunAsync(db, (unit, ct) => …)` block), or a local such as `var unit = db.UnitOfWork()`, `connection.UnitOfWork()`, `context.GetRequiredUnitOfWork()` or `context.UnitOfWork` in a consumer, or the handle `factory.Enlist(db, transaction)` returns. A unit captured from an enclosing method or lambda counts at any depth.
- The unit is declared before the call and definitely assigned there.
- The compiler's nullable flow state for the unit at the call is not-null. `db.UnitOfWork()`, `connection.UnitOfWork()`, and `context.UnitOfWork` return `IUnitOfWork?`, so the call counts only after a check such as `if (unit is null) return;`, `?? throw`, or `is { } unit`. `context.GetRequiredUnitOfWork()` returns `IUnitOfWork` and needs none. Where nullable analysis is off, the unit counts.
- A consumer that keeps no unit in a local counts where it shows that it has one: after a null check of `context.UnitOfWork`, or where `context.GetRequiredUnitOfWork()` always runs before or after the call. A call on a branch that returns first does not count.
- Inside a callback passed to `OnCompleted` or `OnFailed` (a lambda, or a local function that is passed as a method group or called from the lambda), a unit declared outside the callback does not count: the callback runs after the transaction ends, where the autonomous call is correct and the enlisted receiver refuses the write.
- Inside a `static` lambda or local function, an outer unit does not count.
- After a statement that always runs before the call and completes, rolls back, or disposes the unit, the unit does not count. An `if` with an `else`, a `switch` with a `default`, and a `try` count when each branch ends the unit or leaves the method. A rollback inside an early-exit branch (`if (!valid) { await unit.RollbackAsync(); return; }`) leaves the unit live on the path that reaches the call, so the call is still reported.
- In the `catch` or `finally` of a `try` block that ends the unit, the unit does not count, because it may have ended.
- Fields, properties, and primary-constructor parameters are not units in scope.
- A local that NSubstitute, Moq, or FakeItEasy made, such as `Substitute.For<IUnitOfWork>()`, does not count. No rule reports a call that sets up or verifies a mock, such as `queue.Received(1).EnqueueAsync(...)`.
- When several units are eligible, the message names the one declared last.

### Known limits

- **A consumer that never mentions its unit is not reported.** `IConsume<T>` does not say whether a delivery has a unit: the host's inbox guarantee, the message storage, and every-instance delivery decide it. Call `context.GetRequiredUnitOfWork()` first in a consumer that depends on the unit. It throws where there is none, and the rules then cover the rest of the method.
- A unit declared as a `foreach` iteration variable is not counted, so calls in the loop body are not reported.
- A local function declared before the unit cannot capture it, so a call inside it is not reported even when the function runs later.
- HF2007 and HF2009 see the block and the method around it, not a method they call.
- The analyzer cannot see provider topology. Where a provider refuses enlistment, the enlisted receiver throws: the cache idempotency provider refuses every `unit.Idempotency` call, SQLite idempotency refuses enlisted admission, and `unit.Outbox` refuses a unit on a different database from the messaging storage. On such a host, do not apply the fix: set that rule's severity to `none`, or suppress the call with a reason.
- HF2006 reads one method at a time. It does not see entities that a caller, a repository, or a helper method left tracked, so the run-time check still decides.
- HF2006 follows a context held in a local, a parameter, or a field or property of the current instance, and is silent while any unit is in scope, because the block may join it. It cannot see a unit your caller holds, or a context set to `NoTracking` by default: suppress the call with a reason there.
- Where nullable analysis is off, the code fix can write `unit.Outbox` in a branch where the unit is null at run time.

### Severity and suppression

Every one of these rules is a warning by default. To fail the build on one, set its severity to `error`. Some autonomous calls inside a unit are correct, such as a lock that must outlive the transaction, or a notification that must go out even if the unit rolls back. Keep each one with an inline reason: `#pragma warning disable HF2001 // The alert must go out even when the order rolls back.` No attribute or option marks a call site or a message type as autonomous: the receiver at the call site is the declaration.

Where a rule does not fit a whole host, change it by ID in `.editorconfig`:

```ini
[*.cs]
dotnet_diagnostic.HF2005.severity = none
```
