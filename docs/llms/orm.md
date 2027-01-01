---
domain: ORM
packages: EntityFramework.Primitives, EntityFramework, EntityFramework.PostgreSql, EntityFramework.SqlServer, EntityFramework.Messaging, Couchbase
---

# ORM

> Persistence through EF Core (`Headless.EntityFramework`, with `Headless.EntityFramework.Primitives` and the `Headless.EntityFramework.Messaging` outbox bridge) or Couchbase (`Headless.Couchbase`).

## Orientation

Choose by storage model:

- `Headless.EntityFramework`: the default for any relational store (PostgreSQL, SQL Server, SQLite). It provides `HeadlessDbContext` with audit fields, EF model-driven audit-log capture, soft delete, tenant filters, domain and integration events, and a save pipeline that joins the unit of work. Unit-of-work support is built in: `IUnitOfWorkFactory.RunAsync(db, …)` and `Enlist(db, transaction)` work with no extra package. [Unit of Work](unit-of-work.md) owns that contract.
- `Headless.EntityFramework.Primitives`: provider-neutral EF Core converters, primitive mappings, and query helpers, with no `HeadlessDbContext` and no save pipeline. Reference it alone when you need only those helpers.
- `Headless.EntityFramework.Messaging`: an add-on to `Headless.EntityFramework`, never an alternative. It supplies `IHeadlessOutboxDispatcher`, so integration events that entities emit are written to the messaging outbox in the same transaction as the business rows. Add it when entities emit integration events.
- `Headless.EntityFramework.PostgreSql` or `Headless.EntityFramework.SqlServer`: an add-on for any EF Core context on that engine. It enables `ForUpdate` and `ForShare` row-lock queries. Add it when a transaction must read rows and hold them against other writers.
- `Headless.Couchbase`: document storage through `CouchbaseBucketContext`, `IBucketContextProvider`, `ICouchbaseClustersProvider`, `DocumentSetExtensions`, and `ICouchbaseManager`. It has no global filters, no auditing, and no events.

For raw SQL connection factories and Dapper-style access, use the [SQL](sql.md) packages.

### The two-tier event model

`HeadlessDbContext` collects two kinds of events during `SaveChanges` and dispatches each through its own interface:

- **Domain events**: payloads that `IDomainEventEmitter` entities emit. They run in process, inside the save transaction, through `IDomainEventDispatcher`, before the business rows are written. A [generated module](core.md#dispatching-domain-events) with a handler registers the dispatcher. `.AddDomainEvents()` (in `Headless.EntityFramework`) registers it in an app without a handler.
- **Integration events**: payloads that `IIntegrationEventEmitter` entities emit. They go to the transactional outbox through `IHeadlessOutboxDispatcher` before commit, and the messaging relay delivers them to the broker after commit. Opt in with `.AddIntegrationEventOutbox()` (in `Headless.EntityFramework.Messaging`).

Neither tier is registered by default. No startup check covers them: a save throws `InvalidOperationException` naming the missing registration, and only when an entity emits an event for that tier.

## Agent Rules

- Register a context with `AddHeadlessDbContext<TDbContext>(...)` or `AddHeadlessDbContextPool<TDbContext>(...)`, not raw `AddDbContext`. Raw registration misses the Headless services, DI-registered interceptor attachment, the `IDbContextFactory<TDbContext>` singleton, request-scope binding, and the compiled-query cache key replacement.
- Prefer `AddHeadlessDbContextPool<TDbContext>` for high-throughput services. A request that saves one entity allocates about 60 KB less than with `AddHeadlessDbContext<TDbContext>`, because creating the context and its options costs more than the save. Use `AddHeadlessDbContext<TDbContext>` when the context constructor or the options callback needs scoped services. See [Registration modes and scope binding](#registration-modes-and-scope-binding).
- Keep no per-request state in fields of a pooled context. The pool does not reset fields you add. A pooled context declares exactly one public constructor that takes its `DbContextOptions` and, optionally, singleton services.
- Declare a subclass as `AppDbContext(DbContextOptions<AppDbContext> options) : HeadlessDbContext(options)`; `protected HeadlessDbContext(DbContextOptions options)` is the only base constructor. Override `public abstract string? DefaultSchema { get; }`: `null` or empty uses the provider default, and a non-empty string calls `modelBuilder.HasDefaultSchema`.
- Call `base.OnModelCreating(modelBuilder)` and `base.ConfigureConventions(configurationBuilder)` in every subclass. Without `ConfigureConventions`, the context loses the audit and concurrency-stamp mapping, client-side Guid keys, `DateTime` normalization, and the soft-delete and tenant filters.
- Pass model-shaping state (a schema or table name, a feature flag, a tenant-specific mapping) through a primary-constructor parameter, a field initializer, a constant property, or the options. `OnModelCreating` runs during the base constructor, before a derived constructor body, so it sees none of that body's assignments. EF Core caches the model per context type for the life of the process.
- Run multi-step atomic work through `IUnitOfWorkFactory.RunAsync(db, (unit, ct) => …)`, not a hand-opened transaction. It is the only API that opens a transaction under a retrying execution strategy (for example, SQL Server `EnableRetryOnFailure`), and every overload begins a unit of work. Write `async ct => …` when the block only saves, and `async (unit, ct) => …` when it also publishes or schedules. Inject the singleton `IUnitOfWorkFactory`. See [Resilient Transactions](#resilient-transactions).
- Chain `.AddDomainEvents()` and `.AddIntegrationEventOutbox()` off `AddHeadlessDbContextServices(...)`, which returns `IHeadlessDbContextBuilder`. `.AddIntegrationEventOutbox()` lives in `Headless.EntityFramework.Messaging` and takes no parameters.
- Keep domain-event handlers replay-safe and keep external effects out of them. After the first handler returns, a pipeline-owned save no longer retries. See [Retry and replay](#retry-and-replay).
- Customize the save pipeline with `options.AddSaveEntryProcessor<TProcessor>(ServiceLifetime)` on `HeadlessDbContextOptions`, and opt out of a built-in processor with `options.RemoveSaveEntryProcessor<TProcessor>()`. Replace `IHeadlessSaveChangesPipeline` only when you need full control of the save.
- Wrap an operation whose rows no signed-in user authored, such as a bulk import inside a request, in `using (stampActor.Change(StampActor.None)) { … }` on the injected `ICurrentStampActor`. Every entity the operation saves then records no `CreatedById`, `UpdatedById`, `DeletedById`, or `RestoredById`, whatever its type, and the timestamps are still stamped. Pass `new StampActor(serviceUserId, null)` instead to attribute the rows to a service account. Do not mark each `Add` call, because an entity type you miss is silently attributed to the signed-in user. Do not change the current principal around the save, because that also removes the actor from the audit log and turns authorization checks inside the operation anonymous. Do not null an actor ID back out in a second save. See [Setting the recorded actor](#setting-the-recorded-actor).
- Declare a member that only the save stamps (`CreatedAt`, `CreatedById`, `UpdatedAt`, `UpdatedById`, `DeletedAt`, `DeletedById`, `RestoredAt`, `RestoredById`, `ConcurrencyStamp`) as a get-only auto-property, `{ get; }`, or keep `{ get; private set; }` when your own code also assigns it. The `HeadlessDbContext` conventions map each of these members by name, so EF Core stores and loads a get-only one through its backing field, and the save writes the stamp through the change tracker. A get-only property that no convention or `entity.Property(...)` call maps is not a column, so map any other EF-written member explicitly or keep a setter on it.
- Configure audit capture in the EF model with `IsAudited()`, `ExcludeFromAudit()`, and `IsAuditSensitive(...)`. Domain entities carry no audit marker or attribute. Unconfigured entities follow `AuditLogOptions.AuditByDefault`.
- Order a paged query explicitly with `OrderBy` and a unique tie-breaker (`ThenBy(x => x.Id)`) before calling `ToIndexPageAsync`, so page boundaries stay stable when rows share a timestamp or display name.
- Page a list query with `ToIndexPageAsync(index, size, ct)`, `ToIndexPageAsync(request, ct)`, `ToIndexPageAsync(selector, index, size, ct)`, or `ToIndexPageAsync(selector, request, ct)`, and give an optional query-string page a default before the call. There is no overload that takes a nullable index, size, or request. The overloads that take no page input read every row: `ToIndexPageAsync(ct)` and `ToIndexPageAsync(selector, ct)`. Call them only on a query you have already bounded. `IDataGridRequest.Page` is required for the same reason.
- Load a soft-deleted row with `IgnoreNotDeletedFilter()`, then call `Restore(...)` or set `IsDeleted = false`. The soft-delete filter hides it otherwise.
- Put `IDeleteAudit` on the root of an inheritance hierarchy. EF Core filters only hierarchy roots, so a derived-only `IDeleteAudit` type is never filtered and `IgnoreNotDeletedFilter()` changes nothing. Model building logs the `HeadlessDerivedDeleteAuditNotFiltered` warning naming the type and its root. If the root must stay hard-deleted, filter `IsDeleted` yourself in each query on the derived set.
- Name your own query filter anything but a Headless filter name: not `HeadlessQueryFilters.NotDeletedFilter` on an `IDeleteAudit` root, and not `HeadlessQueryFilters.MultiTenancyFilter` on a tenant-owned root. Use your own name, for example `entity.HasQueryFilter("ActiveOnly", x => x.IsActive)`. EF Core applies every named filter, so yours and the Headless filter both apply. A filter of your own under a Headless name fails the model build with `InvalidOperationException` naming the entity, because the Headless filter would otherwise replace it.
- Model suspension as your own domain state with your own filter. The framework has no suspension audit or filter.
- Make a navigation to a filtered principal optional, or bypass the filter on that query. A required navigation becomes an inner join and drops the dependent row too.
- Declare tenant ownership of a third-party root with `IsTenantOwned()` after `base.OnModelCreating(modelBuilder)`. `IMultiTenant` and `IMultiTenant<TTenantId>` are the default ownership signals, and `IsNotTenantOwned()` excludes a root.
- Wrap a host or admin write in `ITenantWriteGuardBypass.BeginBypass()` when `GuardTenantWrites()` is on. `IgnoreMultiTenancyFilter()` lifts only the read filter, and the two bypasses are independent.
- Create a fresh `DbContext` for each tenant scope. The tenant filter reads the current tenant on every query, but `FindAsync` can return an entity already tracked under another tenant.
- Add explicit tenant predicates and authorization to raw SQL and stored procedures. They bypass the query filters and the write guard, and `BeginBypass()` has no effect on them. Bulk `ExecuteUpdate` and `ExecuteDelete` apply the query filters but skip the write guard.
- Answer a lost uniqueness race with your own error through `db.SaveChangesOrConflictAsync(indexName, conflict, ct)`, not a hand-written `catch (DbUpdateException)` that parses the provider exception, and not a pre-save existence check alone, which a concurrent writer can pass at the same time. See [Unique conflicts](#unique-conflicts).
- When the conflict error needs the row that won the race (its id, its state), run the insert in `factory.RunOrConflictAsync(db, operation, constraintName, resolve, ct)`, not a query in a `catch` block, which still sees the losing entity in the change tracker and, on PostgreSQL, an aborted transaction. To return that row instead of an error, use `factory.RunOrResolveAsync(db, operation, resolve, ct)`. See [Read the row that won](#read-the-row-that-won).
- Answer a delete of a row that other rows still reference with your own error through `db.SaveChangesOrConflictAsync(foreignKeyName, conflict, ct)`, not a catch filter that matches PostgreSQL `23503` alone, which misses the `23001` a `DeleteBehavior.Restrict` key raises. See [Unique conflicts](#unique-conflicts).
- Answer a write that a PostgreSQL `EXCLUDE` constraint refuses (an overlapping reservation) with your own error through `db.SaveChangesOrConflictAsync(constraintName, conflict, ct)`, not a hand-written catch that reads `PostgresException.SqlState` for `23P01`. See [Unique conflicts](#unique-conflicts).
- Treat a zero-row update or delete as `DbUpdateConcurrencyException`, as EF Core reports it. On PostgreSQL a deadlock or serialization failure in `SaveChanges` throws the same type, with the `PostgresException` inside, while SQL Server throws `DbUpdateException` or `InvalidOperationException` around the `SqlException`. To tell a rolled-back transaction from a lost check on either engine, call `RelationalFaults.IsConcurrencyConflict(exception)`: it is `false` for a lost check. Never translate it into a tenancy exception, and never assume that domain-event handlers did not run.
- Write your own migrations for tenant columns, keys, and indexes. Headless supplies no backfill and no default tenant. See [Tenant schema rollout](#tenant-schema-rollout).
- Leave `ConcurrencyStamp` on ASP.NET Identity entities to Identity. Do not add framework concurrency stamping to them.
- Run SQL Server 2022 or later, or Azure SQL, under an EF Core context on SQL Server. EF Core 11's `UseSqlServer` targets compatibility level 160 and translates `Math.Min`, `Math.Max`, and similar calls to `LEAST` and `GREATEST`, which SQL Server 2019 rejects with "'LEAST' is not a recognized built-in function name". On an older engine, call `UseSqlServer(connection, sql => sql.UseCompatibilityLevel(150))` yourself.
- Install `Microsoft.Data.SqlClient.Extensions.Azure` to connect an EF Core context to SQL Server with Microsoft Entra ID. The driver no longer includes that login. See [SQL Server connection strings](sql.md#sql-server-connection-strings) for this rule, the pool wait, and `MultiSubnetFailover`.
- On PostgreSQL 14 or 15, call `UseNpgsql(connection, npgsql => npgsql.SetPostgresVersion(14, 0))` with your server's version. Npgsql's EF Core 11 provider otherwise writes SQL for PostgreSQL 16: `Regex.Count` becomes `regexp_count`, which PostgreSQL 14 does not have.
- Check a version the client sent with `db.Entry(entity).Property(x => x.Version).RequireConcurrencyToken(expected)` right after the load, not by assigning `OriginalValue`, which reports a stale version only when the save writes the row. See [Stale tokens](#stale-tokens).
- Map concurrency versions natively: a `uint` property to `xmin` with `IsRowVersion()` on PostgreSQL, and a `byte[]` property to `rowversion` on SQL Server. Derive HTTP entity tags at the API boundary. Do not model a provider-neutral `byte[]` as a database-generated row version.
- Lock rows with `query.ForUpdate()`, not `FromSql` with a hand-written `FOR UPDATE` or `UPDLOCK`, which drops the lock from composed queries and needs its own tenant predicate. Enable it with `UsePostgreSqlRowLocks()` or `UseSqlServerRowLocks()`, and run it inside a transaction. See [Row-lock queries](#row-lock-queries).
- Map feature storage tables with the `ModelBuilder` extensions inside `OnModelCreating`: `ConfigureHeadlessAuditLog(...)`.
- Query `LocalizedText` columns in SQL with `LocalizedTextFunctions.Value(e.Name, culture)`, `LocalizedTextFunctions.PickExpression(...)`, `OrderByLocalized`, `ThenByLocalized`, `WhereHasTranslation`, `WhereLocalizedEquals`, and `WhereLocalizedContains` instead of pulling rows into memory to call `.Pick(...)`. On a plain `DbContext` that does not derive from `HeadlessDbContext`, call `configurationBuilder.AddHeadlessLocalizedText(Database.ProviderName)` in `ConfigureConventions` (or call `modelBuilder.HasHeadlessLocalizedText(Database.ProviderName)` in `OnModelCreating` after all entity, owned-type, and complex-type configurations) and add `LocalizedSearchSaveChangesInterceptor` if you use `HasLocalizedSearchColumn`. Pass canonical culture tags (or normalize via `LocalizedText.NormalizeCultureKey`) when calling `LocalizedTextFunctions.Value` with a runtime variable; compile-time constant culture strings are normalized automatically.
- Keep values queried with `LocalizedTextFunctions.Value` under 4,000 characters on SQL Server. SQL Server's `JSON_VALUE` returns `nvarchar(4000)` and yields `NULL` for longer strings; full `LocalizedText` materialization through `LocalizedTextValueConverter` reads the complete `nvarchar(max)` JSON document.
- Clamp a page size that comes from a request before you page with it: `query.ToIndexPageAsync(index, Math.Clamp(size, 1, MaxPageSize), ct)`, not `query.ToIndexPageAsync(index, size, ct)` with the query-string value passed through. Nothing in the framework caps a page size, so `ToIndexPageAsync(0, int.MaxValue, ct)` reads every row. Clamp the `Size` of an `IIndexPageRequest` or a `DataGridRequest.Page` the same way before you pass it to `ToIndexPageAsync(request, ct)` or `ToDataGridAsync(request, ct)`. Choose the cap per endpoint.
- Preserve each `EventContext<object>` in a custom `IHeadlessOutboxDispatcher`: keep its IDs and business context, including a null root cause or system tenant, across save and retry. Never recapture at dispatch.
- For Couchbase, use `CouchbaseBucketContext` with `IBucketContextProvider` and name the cluster and bucket explicitly. `DocumentSetExtensions` accept only `IEntity` models.

## Core Concepts

### HeadlessDbContext conventions

- **Guid keys are generated on the client.** Every `IEntity<Guid>` is mapped `ValueGenerated.Never`, and a value generator assigns the key when the entity becomes `Added`. The key exists before `SaveChanges`, so foreign keys, outbox rows, and domain events in the same unit can use it. The `IGuidGenerator` strategy depends on the provider: `SqlServer` comb on SQL Server and `Version7` elsewhere, both time-ordered to limit index fragmentation.
- **The Guid generator resolves `IGuidGenerator` from the context's application service provider.** A per-scope context resolves a scoped generator per scope. A pooled context uses the root provider, so register a replacement generator as a singleton: a scoped one fails DI scope validation, and without validation one instance serves the whole host.
- **Headless does not generate numeric keys.** An `IEntity<long>` or other numeric key uses your own EF, database, or provider strategy.
- **`DefaultSchema` sets the schema of every entity.** `null` or empty uses the provider default.
- **`ConfigureConventions` adds value converters** for `Money`, `Month`, `AccountId`, `UserId`, `LocalizedText`, `ExtraProperties`, and `DateTime` normalization. `HeadlessDbContext` also registers the `LocalizedText` relational column convention (`jsonb` on PostgreSQL, `nvarchar(max)` on SQL Server, `TEXT` on SQLite), the `LocalizedTextFunctions.Value` SQL translation, and automatic save-time syncing of `HasLocalizedSearchColumn` columns.
- **Entity mapping is a model convention.** For every non-owned `IEntity` it maps the `ICreateAudit`, `IUpdateAudit`, `IDeleteAudit`, `IHasConcurrencyStamp`, and `IHasExtraProperties` columns, maps each audit actor navigation (`CreatedBy`, `UpdatedBy`, `DeletedBy`, `RestoredBy`) as an optional one-way reference with `DeleteBehavior.Restrict`, and adds the Guid key generator. It normalizes `DateTime` properties on every entity type: owned types, TPH-derived properties, complex types (nested ones and complex collections included), shadow properties, and field-backed properties. It also adds `NotDeletedFilter` to `IDeleteAudit` roots. The convention reaches entity types added with `modelBuilder.Entity<T>()` after the base call.
- **Your explicit configuration wins.** Configure a facet before or after `base.OnModelCreating`, and the convention leaves it alone: rename the `IsDeleted` column, map the key as store-generated, or replace a `DateTime` converter. Fluent configuration of an audit actor navigation replaces the Headless one-way reference.
- **`IDbContextFactory<TDbContext>` is registered as a singleton** by both `AddHeadlessDbContext<TDbContext>` and `AddHeadlessDbContextPool<TDbContext>`, so background services create contexts without `AddDbContextFactory`.

### Registration modes and scope binding

A `HeadlessDbContext` does not store its scoped collaborators (save pipeline, audit persistence, save-entry processors). It resolves them from the DI scope bound to the current use. It reads the singleton `ICurrentTenant`, the guard options, and the write-guard bypass on every access, without a scope. That is why the context is safe to pool. A scoped or transient `ICurrentTenant` registration fails host startup with `InvalidServiceLifetimeException`.

| Registration | Instance per scope | `IDbContextFactory<TDbContext>` | Constructor may take |
| --- | --- | --- | --- |
| `AddHeadlessDbContext<TDbContext>(optionsAction, [configureHeadlessOptions], contextLifetime = Scoped, optionsLifetime)` | New instance per scope | Creates a DI scope per context and disposes it with the context | Its options plus scoped or singleton services |
| `AddHeadlessDbContextPool<TDbContext>(optionsAction, [configureHeadlessOptions], poolSize = 1024)` | Leased from the pool, returned when the scope ends | EF Core's `PooledDbContextFactory<TDbContext>` | Exactly one public constructor: its options plus, optionally, singleton services |

- **`contextLifetime` must be `Scoped`**, the default. `Singleton` and `Transient` throw `ArgumentException`, because a domain-event handler that injects a transient context gets a different instance with no unit of work, and `db.UnitOfWork()?.Outbox.PublishAsync(…)` publishes nothing. Use `IDbContextFactory<TDbContext>` outside the request scope.
- **`optionsLifetime` defaults to `Scoped`** on every `AddHeadlessDbContext` overload, the Identity context's included, so the options are built in every scope. Pass `ServiceLifetime.Singleton` to build them once from the root provider and share them across scopes and factory contexts, which saves about 15 KB of options per scope. Each scope still gets a copy bound to that scope, so `new AppDbContext(options)` uses the request scope and a scoped `IGuidGenerator` still resolves per scope.
- **Do not pass `Singleton` options when the options action reads per-request or per-tenant state** (a connection string from a static field or an `AsyncLocal`, a closure over `IHttpContextAccessor`), or creates a connection, an `NpgsqlDataSource`, or an interceptor per call. The action then runs once with the root provider, every scope gets the first build's values, and a database-per-tenant application runs every tenant on the first tenant's connection with no error. Nothing checks this. A scoped `IInterceptor` resolved from the root fails DI scope validation.
- **Pooled options are singletons.** The pooled overloads take `Action<DbContextOptionsBuilder>` or `Action<IServiceProvider, DbContextOptionsBuilder>`, and the provider is the root provider, so the callback must not resolve scoped services.

How a context gets its scope:

- **Resolved from DI** (either Headless registration): bound to the resolving scope. Ending the scope disposes a per-scope context or returns a pooled one. Disposing a scope-resolved pooled context yourself does nothing, as with EF Core's `AddDbContextPool`.
- **Built over per-scope options**: a plain EF `AddDbContext<TDbContext>()` (scoped options by default), or `new` over options with `UseApplicationServiceProvider(scope.ServiceProvider)`. The context uses that scope and does not dispose it. A plain `AddDbContext` with `optionsLifetime: ServiceLifetime.Singleton`, which EF Core requires when `AddDbContextFactory` is registered for the same type, carries the root provider instead and does not see the request's scoped services. Register it with `AddHeadlessDbContext` or `AddHeadlessDbContextPool` to keep the request scope.
- **Created outside any scope**: from a pooled or stock EF `IDbContextFactory`, or `new` over options whose application provider is the root. The context opens a private DI scope the first time it needs a scoped collaborator (the save pipeline on `SaveChanges`), and disposes it when the context is disposed or returned to the pool. A read-only context opens no scope. Under a Headless registration, the context type resolves to the same instance inside that private scope, so a domain-event handler that injects the context gets the instance being saved and reads its unit with `db.UnitOfWork()`.
- **No application service provider**: the first operation that needs services throws `InvalidOperationException` naming three remedies: resolve it from DI, create it through `IDbContextFactory`, or build its options with `UseApplicationServiceProvider(...)`.

`IHeadlessDbContext.ServiceProvider` returns the provider of the bound or private scope.

Plain EF registrations (`AddDbContext<TDbContext>()`, `AddDbContextFactory<TDbContext>()`, `AddPooledDbContextFactory<TDbContext>()`) also work with a `HeadlessDbContext` when you register the Headless services with `AddHeadlessDbContextServices()`. To attach DI-registered interceptors and the host's [enum naming](serialization.md#enum-naming) there, call `options.AddDiRegisteredInterceptors(serviceProvider)` (namespace `Microsoft.EntityFrameworkCore`) from the `(serviceProvider, options)` action.

### Global query filters

| Applies to | Filter name constant | Bypass extension |
| --- | --- | --- |
| `IsTenantOwned()` roots, or `IMultiTenant` / `IMultiTenant<TTenantId>` by default | `HeadlessQueryFilters.MultiTenancyFilter` | `IgnoreMultiTenancyFilter()` |
| `IDeleteAudit` roots | `HeadlessQueryFilters.NotDeletedFilter` | `IgnoreNotDeletedFilter()` |

The constants are EF Core named-filter names (for example, `"MultiTenantFilter"`). Your own filters under other names stay in place. A filter of your own under the Headless name for its root fails the model build: `NotDeletedFilter` on an `IDeleteAudit` root, or `MultiTenantFilter` on a tenant-owned root. A bypass applies to one `IQueryable<T>` chain and writes a `[SECURITY AUDIT]` trace through `Debug.WriteLine` with the caller member and file.

`ExecuteUpdate(...)` and `ExecuteDelete(...)` apply the same filters, so bulk operations are tenant-scoped by default. They skip `SaveChanges`, so they skip the write guard and the tenant concurrency predicates.

### Save pipeline and auditing

`SaveChanges` and `SaveChangesAsync` run `IHeadlessSaveChangesPipeline`, which runs this chain of `IHeadlessSaveEntryProcessor` instances before the EF save:

1. `HeadlessEntitySaveEntryProcessor`: stamps tenant IDs and concurrency stamps. Guid keys were already assigned when the entity was added.
2. `HeadlessAuditSaveEntryProcessor`: stamps the create, update, and delete audit fields of `ICreateAudit`, `IUpdateAudit`, and `IDeleteAudit` entities. Every modified save restamps `UpdatedAt` and `UpdatedById`. An `IsDeleted` transition stamps the delete or restore pair and keeps the opposite pair as history. A non-null value the save set explicitly wins. A delete, restore, or update with no actor, neither given nor resolved, records a null actor ID, not the previous actor; a same-save `Update(now, byId, by)` still wins. The actor comes from `ICurrentStampActor`, which defaults to the ids of `ICurrentUser`. See [Setting the recorded actor](#setting-the-recorded-actor).
3. `HeadlessLocalEventSaveEntryProcessor`: emits the `EntityCreated`, `EntityUpdated`, `EntityDeleted`, and `EntityChanged` lifecycle domain events on `IDomainEventEmitter` entities. With the built-in dispatcher, it emits a lifecycle event only when a handler of that exact type, or of every event, is registered. A custom `IDomainEventDispatcher` receives every lifecycle event.
4. `HeadlessMessageCollectorSaveEntryProcessor`: collects pending domain and integration events.

A processor you add with `AddSaveEntryProcessor<TProcessor>` runs before the last two, so lifecycle events and collected messages see its changes. Processors run during the initial pass and again during domain-event recollection whenever an entity enters a mutating state (`Added`, `Modified`, or `Deleted`) not yet processed in that save (never again when an already-`Modified` entity stays `Modified`). Adding a custom processor also costs every save a second change-tracker scan after the chain finishes, because a custom processor may add entities or write CLR properties without the change tracker seeing them; the pipeline re-syncs localized search columns, rechecks tenant writes, and captures audit rows from that post-processor snapshot once. The built-in chain skips the second scan. Adding the same type again replaces the earlier entry.

#### Setting the recorded actor

The recorded actor is who a row is attributed to: the value the save writes in `CreatedById`, `UpdatedById`, `DeletedById`, and `RestoredById`. It is separate from the acting principal in `ICurrentUser`, which authorization and the audit log read. The save takes the recorded actor from the first of these that applies:

1. An actor ID the save sets explicitly, directly or through `Update`, `Delete`, or `Restore(now, byId, by)`.
2. The entity's own override, set with `entry.StampAs(actor)`.
3. The innermost open `ICurrentStampActor.Change(actor)` scope.
4. The user and account IDs of `ICurrentUser`.

To change the actor for a whole operation, open a scope. `ICurrentStampActor` is in `Headless.Context.Abstractions`, so application code calls it without a reference to EF Core. `AddHeadlessDbContextServices()` and `AddHeadless()` register it.

```csharp
using (stampActor.Change(StampActor.None))
{
    await unitOfWorkFactory.RunAsync(db, async ct =>
    {
        db.Customers.AddRange(importedCustomers); // CreatedById stays null
        db.Orders.AddRange(importedOrders);       // CreatedById stays null
        await db.SaveChangesAsync(ct);            // the audit log still records the signed-in user
    }, cancellationToken);
}
```

- The scope open when `SaveChanges` runs governs the whole save. An entity added inside the scope but saved after it closes records the signed-in user. Save inside the scope.
- The override is total. With `new StampActor(userId, null)`, an entity whose actor IDs are `AccountId` records no actor, never the signed-in account.
- The scope flows with the async context. A unit of work, a mediator send, a domain-event handler that runs during the save, and a save on another context in the same flow all see it. An integration message or a job enqueued inside the scope does not carry it, and its consumer stamps under its own context.
- Disposing the scope restores the outer actor. It also ends the scope in every task the scope started, so a task that outlives the scope records the signed-in user.

To change the actor for one entity, call `StampAs(actor)` on its entry, in namespace `Microsoft.EntityFrameworkCore.ChangeTracking`. Use it when one save must leave one entity's actor null while it stamps the others.

```csharp
db.Tests.Add(imported).StampAs(StampActor.None);
db.Entry(existing).StampAs(new StampActor(serviceUserId, null));
```

- One call covers every actor ID the save stamps on that entity, so a soft delete records a null `DeletedById` and a null `UpdatedById`.
- The override lasts until a save that includes the entity succeeds. A save that throws keeps it, so a retry records the same actor. A save that does not include the entity, because it is unchanged, also keeps it.
- `StampAs` throws `ArgumentException` when the entity implements none of `ICreateAudit<TId>`, `IUpdateAudit<TId>`, or `IDeleteAudit<TId>` with `UserId` or `AccountId`.

**Verify:** in a test, open `Change(StampActor.None)` under a signed-in `TestCurrentUser`, save an insert, and assert the reloaded row's `CreatedById` is null while its `CreatedAt` is set.

An audited save issues one database save when every audit row's entity ID is known at capture: inserts with client-assigned keys, updates, and deletes. Audit rows for inserts whose key the store generates (identity, sequence, database default) follow in a second save. `SaveChanges` returns the count of your rows only, never audit rows. This holds for the EF audit store; the raw ADO.NET audit stores write after the entity save succeeds.

After the audit save, your saved entities keep their saved values and store-generated read-backs (concurrency tokens, computed columns) in the change tracker, so a second `SaveChanges` on the same tracked entity in the same scope succeeds.

EF Core leaves a principal `Unchanged` when only its navigations change (a child added to or removed from a collection). The principal then gets no update stamp, audit row, or `EntityUpdated` event. The child rows carry their own.

Within a pipeline-owned transaction, a save runs in this order:

1. Domain events dispatched through `IDomainEventDispatcher` until no new ones appear, then final audit capture.
2. Business `SaveChanges`.
3. Audit persistence.
4. Integration events enqueued to the outbox through `IHeadlessOutboxDispatcher`.
5. Commit.

### DDD aggregate support

- Handlers of domain events can change more entities in the same `SaveChanges`, because dispatch runs before the business save. Each drain pass picks up newly emitted events, newly tracked entities, already-tracked entities whose state changed (such as `Unchanged` to `Modified`, `Unchanged` to `Deleted`, or `Modified` to `Deleted`), and soft-delete, restore, or first domain-property changes applied to an already-`Modified` entity. Each entity gets audit stamps, concurrency-stamp rotation, and lifecycle events once per save for its state transitions.
- A save rejects more than 1,024 domain events, lifecycle events included, before any business row is written, which stops recursive emission. Final audit capture includes handler changes and newly tracked entities.
- A successful save clears only the batch it captured. Events emitted after the drain stay pending.
- If a save collects a domain event without an `IDomainEventDispatcher`, it throws `InvalidOperationException` before writing the business rows. The message identifies the event type, including the entity type for a lifecycle event. Register the built-in dispatcher with `services.AddHeadlessDbContextServices().AddDomainEvents();` or supply your own.
- With the built-in dispatcher, a domain event that no registered handler observes is not dispatched and does not open a transaction. An aggregate save with no handlers, no integration events, and no audit rows runs as one plain EF Core save, and its pending domain events are still cleared. A [handler of every event](core.md#dispatching-domain-events) counts. A handler that was registered as a plain service, so that the dispatcher has no route to it, throws `InvalidOperationException` before the save writes anything, and the message names the call to add. The container must answer `IServiceProviderIsService`, as the built-in one does.

### Outbox-within-save-transaction bridge

With `Headless.EntityFramework.Messaging` registered, a save writes integration events this way:

1. The save pipeline picks the unit that owns its transaction. With no transaction on the context, it opens one, enlists it with `IUnitOfWorkFactory.Enlist(db, transaction)`, and commits it. With a caller-owned transaction, it uses the unit bound to the context (`db.UnitOfWork()`, set by `RunAsync(db, …)` or `Enlist(db, tx)`), and refuses a save that carries integration events when there is none. The dispatcher also throws on a unit with no resource instead of publishing outside the transaction.
2. The dispatcher publishes each event through that unit's `Outbox`, always durable, so the row is written inside the unit's transaction and nothing is sent to the broker yet. It never uses `IBus`, whose rows would survive a rollback.
3. `IUnitOfWork.CompleteAsync` sends the buffered messages after commit. A rollback, explicit or abandoned, discards them.
4. The messaging relay also sweeps committed rows for crash recovery. On PostgreSQL the relay is the main delivery path with bounded latency; pick the outbox storage provider on `AddHeadlessMessaging` with that in mind.

On a transactional messaging consume path, the same local transaction also completes the inbox entry. The atomic boundary covers enlisted EF state and rows the handler publishes through `context.UnitOfWork.Outbox`. It does not cover handler entry, `IBus` or `IQueue` publishes (which never join the unit), `Direct`, or external effects.

Change Data Capture (for example, Debezium reading the transaction log) is a host-infrastructure alternative that skips this bridge. It is not a package option.

### Retry and replay

These rules apply when the execution strategy retries (for example, SQL Server `EnableRetryOnFailure`).

- **No replay after commit starts.** Both a pipeline-owned `SaveChanges` and `IUnitOfWorkFactory.RunAsync(db, …)` retry eligible failures only before commit. Once commit begins, after `IUnitOfWork.PreventRetry()`, or when a command ran past its timeout, the exception reaches you without replay. A pipeline-owned save whose commit may have reached the database throws `UnitOfWorkInDoubtException` (the driver's fault as `InnerException`), and its unit fails with `InDoubt`. A commit that certainly failed throws its own exception and fails the unit with `Faulted`. Reconcile an in-doubt commit with your own idempotency before you repeat the operation. A fault in an `OnCompleted` callback is logged, and the save returns its count, because the rows are already durable.
- **An event handler whose command failed refuses the save.** When a handler runs a command that joins the save's unit through `RunAsync(db, …)` and the command returns a failed `Result`, a pipeline-owned save rolls back and throws `UnitOfWorkRollbackOnlyException` without a replay, even when the handler ignores the result. Inside your own `RunAsync` block, that block's completion throws instead. See [Return an error from a block](unit-of-work.md#return-an-error-from-a-block).
- **`RunAsync(db, …)` replays on a cleared change tracker.** Each replay starts with an empty tracker, so the block re-reads its rows. A block that owns its unit throws `InvalidOperationException` before it opens a transaction when the context already tracks an entity, whether or not the strategy retries: load and edit inside the block, as [Unit of Work](unit-of-work.md#agent-rules) describes. A block does not replay when a second `HeadlessDbContext` over the unit's connection still tracks an entity as the attempt fails, joined or not, because the replay would save that context's rows twice. The fault then reaches you. A plain `DbContext` second context must join the unit before it tracks anything; see the second-context rule in [Unit of Work](unit-of-work.md#agent-rules).
- **A pipeline-owned save stops replaying once a domain-event handler returns.** A replay re-runs only the save, not the handlers that already returned, so anything such a handler wrote outside the change tracker (`db.Database.ExecuteSql…`, a raw-ADO block on `db.Database.GetDbConnection()`, `unit.TransactionLocks`, a Jobs write, a `unit.Outbox` publish) would be lost while the aggregate commits. The pipeline therefore calls `IUnitOfWork.PreventRetry()` after the first handler returns. A later transient fault (a deadlock in the business save, a dropped connection, a fault in a later handler) reaches you; retry with a fresh context and aggregate graph. A fault before any handler returned, including inside the first handler, still replays, and the handler runs again from its start.
- **Saves that keep replay**: a save whose events have no handlers, a save that carries only integration events, and Jobs or `unit.Outbox` writes issued directly in your own `RunAsync(db, …)` block, because the replay re-runs the block.
- **A caller-owned save that dispatched events ends replay of its `RunAsync` block.** The save clears the emitters, so a replayed block would have nothing to dispatch.
- **Save completion is not commit.** A pipeline-owned save accepts changes only after commit succeeds. Inside a caller-owned transaction, each successful save clears its own event batch before the caller commits, and later saves capture only new events. After a known rollback of the caller's transaction, dispose the context, drop its aggregate graph, and recover through a fresh unit and your own idempotency. Replaying a command can create new event IDs.
- **Delivery stays at-least-once.** The outbox commits atomically with your rows, but broker delivery and external effects can repeat. Make handlers idempotent.

### Row-lock queries

`ForUpdate()` and `ForShare()` lock the rows an EF Core query reads until the current transaction ends. Any statement of another transaction respects them, including raw SQL and other applications. The operators work on any `DbContext` once a provider package enables them: [`Headless.EntityFramework.PostgreSql`](#headlessentityframeworkpostgresql) or [`Headless.EntityFramework.SqlServer`](#headlessentityframeworksqlserver).

```csharp
await factory.RunAsync(db, async (unit, ct) =>
{
    var wallet = await db.Wallets.Where(x => x.Id == id).ForUpdate().SingleAsync(ct);
    wallet.Withdraw(amount);
    await db.SaveChangesAsync(ct);
}, cancellationToken: ct);
```

| Operator | Other transactions cannot | Other transactions can |
| --- | --- | --- |
| `ForUpdate()` | update, delete, or `ForUpdate` the row | read it without a lock; on SQL Server, also `ForShare` it |
| `ForNoKeyUpdate()` (PostgreSQL only) | the same as `ForUpdate()` | also insert rows whose foreign key references the row |
| `ForShare()` | update or delete the row | `ForShare` it |

"Read it without a lock" has one exception: on SQL Server with `READ_COMMITTED_SNAPSHOT` off, a plain read waits for a row that has an uncommitted change.

Each operator takes a `RowLockWait` that decides what happens to a row another transaction holds:

- `RowLockWait.Wait` (the default) waits until that transaction ends. There is no timeout argument: the wait ends with the engine's lock timeout or the command timeout.
- `RowLockWait.SkipLocked` leaves the row out of the result. Use it to claim queue work, never to read a complete set.
- `RowLockWait.NoWait` fails the query at once. Recognize the failure with `RelationalFaults.IsLockNotAvailable(exception)` in `Headless.Extensions`. The unit of work and the retrying EF Core strategies classify it as transient, so with retries on, the operation runs again before the failure reaches you. On PostgreSQL the failure also aborts the transaction.

```csharp
var batch = await db.Jobs.Where(x => x.Status == JobStatus.Pending)
    .OrderBy(x => x.CreatedAt).ForUpdate(RowLockWait.SkipLocked).Take(20).ToListAsync(ct);

var exists = await db.Orders.Where(x => x.Id == id).ForUpdate().Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
```

- **Only the table the query starts from is locked.** Rows of joined and included tables are read without a lock, and so are owned types in their own table. Lock a joined entity with its own query. EF Core cannot query an owned type directly, so lock its owner everywhere you change it. The lock keeps the query's tenant and other filters, its order, and its concurrency column.
- **Rows that `Skip` or `ElementAt` passes over are locked too.** `OrderBy(...).Skip(2).Take(2)` locks at least the first four rows, not two. When a `Take` comes before the lock and another after it, every row of the first `Take` is locked. Page by key (`Where(x => x.Id > lastId)`) to leave earlier rows out of the query.
- **A missing row locks nothing.** Another transaction can insert it. Protect an absent row with a unique index or `unit.TransactionLocks`.
- **An entity the context already tracks keeps its old values.** EF Core returns the tracked instance, not the values the lock read. Lock before the first read of the entity, or call `await db.Entry(entity).ReloadAsync(ct)` after the lock.
- **Lock rows in one order everywhere.** When one query locks several rows, add `OrderBy` on the key, because two transactions that lock the same rows in opposite orders deadlock. Never take `ForShare` on a row you will update: two holders that both update deadlock.
- **A query that cannot lock its rows throws `InvalidOperationException`** when it runs, and never runs unlocked. That covers a call without a transaction, a context that did not enable row locks, SQLite and every other engine, set operations, `Distinct`, `GroupBy`, aggregates and `Any`, `AsSplitQuery`, `ExecuteUpdate` and `ExecuteDelete`, raw SQL, views, temporal history, a lock inside a subquery or on the inner side of a join, and an entity stored in several tables (TPT, TPC, or entity splitting). For an aggregate, lock and load the rows, then compute. A context that splits queries by default still runs a row-lock query as one command.
- **A `TransactionScope` counts when the connection enlists in it.** With `Enlist=false` in a PostgreSQL connection string it does not, and the query throws. `db.Database.EnlistTransaction(...)` counts too.
- **In a compiled query, write the `RowLockWait` as a constant.** `EF.CompileAsyncQuery` with the wait as a parameter throws.

Choose the lock by what you protect. Use a row lock when the protected state is rows that exist in this database, because it also stops writers that know nothing about your locking. Use [`unit.TransactionLocks`](distributed-locks.md#locks-inside-a-unit-of-work) when the state is a name, an absent row, or a rule across many rows; it is cooperative, so it stops only code that asks for the same name.

## Choosing a Provider

| | `Headless.EntityFramework` | `Headless.Couchbase` |
| --- | --- | --- |
| **Storage model** | Relational (PostgreSQL, SQL Server, SQLite) | Document (Couchbase bucket and collections) |
| **Use when** | Strong consistency, rich queries, schema-enforced invariants, auditing, multi-tenancy, DDD aggregates, outbox integration events | Flexible schema, horizontal scaling, key-value access, N1QL queries |
| **Avoid when** | Schema-less documents or extreme horizontal write scale | ACID transactions across many entities, relational queries, or auditing |
| **Global filters** | `IMultiTenant` / `IMultiTenant<TTenantId>` and `IDeleteAudit`, automatic | None; write your own predicates |
| **Auditing** | Automatic through `ICreateAudit`, `IUpdateAudit`, `IDeleteAudit` | None |
| **Events** | Domain events (in process) and integration events (outbox) | None |
| **Transactions** | `IUnitOfWorkFactory.RunAsync(db, …)` under the EF execution strategy | Couchbase Transactions through `ExecuteTransactionAsync(Func<AttemptContext, Task>)` |
| **Registration** | `AddHeadlessDbContext<TDbContext>(...)` | `AddHeadlessCouchbase()`, plus your `ICouchbaseClusterOptionsProvider` and `ICouchbaseTransactionConfigProvider` |

---

## Headless.EntityFramework.Primitives

Provider-neutral EF Core primitives for code that does not use `HeadlessDbContext`.

### Setup

```bash
dotnet add package Headless.EntityFramework.Primitives
```

```csharp
using Headless.EntityFramework;
using Microsoft.EntityFrameworkCore;

public sealed class ScheduledWork
{
    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

modelBuilder.Entity<ScheduledWork>(entity =>
{
    entity.Property(x => x.CreatedAt).HasConversion(new NormalizeDateTimeValueConverter());
    entity.Property(x => x.CompletedAt).HasConversion(new NullableNormalizeDateTimeValueConverter());
});

var page = await dbContext
    .Set<ScheduledWork>()
    .OrderByDescending(x => x.CreatedAt)
    .ThenBy(x => x.Id)
    .ToIndexPageAsync(0, 25, cancellationToken);
```

**Verify:** no startup signal; the package registers nothing. Assert the mapping in a test: `db.Model.FindEntityType(typeof(ScheduledWork))!.FindProperty(nameof(ScheduledWork.CreatedAt))!.GetValueConverter()` is a `NormalizeDateTimeValueConverter`.

### Configuration

Converters accept optional EF Core mapping hints. Query and model helpers need no registration.

### Design and runtime behavior

- Provides converters and comparers for dates, JSON-backed values, `LocalizedText`, extra properties, and Headless primitives; money, phone, and localized-field model configuration; and pagination, ordering, data-grid, date aggregation, and lookup helpers.
- **`Money` and `PhoneNumber` mapping.** Call `entity.HasComplexMoney(x => x.Price)` and `entity.HasComplexPhoneNumber(x => x.Phone)`. Both map the value as an EF Core complex type in the entity's own table, not as an owned type. The default columns are `Amount` and `Currency`, and `PhoneCountryCode` and `PhoneNumber`. Pass the column names when one entity has two values of the same type. Declare the property nullable (`Money?`) for an optional value, and its columns accept `NULL`.
- **`LocalizedText` mapping and querying.** `LocalizedTextValueConverter` and `LocalizedTextValueComparer` map `LocalizedText` to a flat JSON object (`{"ar":"...","en":"..."}`). `configurationBuilder.AddHeadlessLocalizedText(Database.ProviderName)` (registered automatically by `HeadlessDbContext`) installs `HeadlessLocalizedTextModelConvention`, which maps `LocalizedText` properties (including owned and complex types) to `jsonb` on PostgreSQL, `nvarchar(max)` on SQL Server, and `TEXT` on SQLite, and translates `LocalizedTextFunctions.Value(e.Name, culture)` to `jsonb_extract_path_text`, `JSON_VALUE(col, '$."<culture>"')`, and `json_extract(col, '$."<culture>"')`. `PickExpression<TEntity>(selector, culture, defaultCulture)` emits a SQL `COALESCE` chain over `LocalizedText.GetFallbackChain(culture, defaultCulture)` for `Select`, `OrderByLocalized`, and `ThenByLocalized`. `WhereHasTranslation`, `WhereLocalizedEquals`, and `WhereLocalizedContains` filter in SQL on a specific culture (blank values are absent in JSON, so existence checks exclude whitespace).
- **Cross-language search column.** `entity.HasLocalizedSearchColumn(e => e.Name, e => e.NameSearch)` (or the shadow-property overload) syncs a flattened `ToSearchText()` column on every insert and update. `HeadlessDbContext` runs the sync automatically in `HeadlessEntitySaveEntryProcessor`; a plain `DbContext` adds `LocalizedSearchSaveChangesInterceptor` on `DbContextOptionsBuilder`. Query it with `WhereLocalizedSearchContains(e => e.NameSearch, term)` across PostgreSQL, SQL Server, and SQLite. On PostgreSQL, prefer database-generated keys with `Headless.Search.PostgreSql.EntityFramework` (`HasArabicSearchKey` or `HasLocalizedTextSearchKey` with `localized_text_v1`, see [search.md](search.md)) for GIN trigram indexes and Arabic normalization.
- `FirstByIdAsync(id, OrderErrors.NotFound(), ct)` loads an `IEntity<TKey>` by key. `FirstOrNotFoundAsync(OrderErrors.NotFound(), ct)` returns the first element of any query, typically a projection, and requires a reference-type element. When nothing matches, both throw the error you pass as a `NotFoundException`, which the API exception handler answers as 404 with that error's code and message. The error says what was missing and never the key, so log the key yourself when you need it. A row the tenant or soft-delete filter hides is not found either.
- `ToIndexPageAsync(index, size)` and `ToIndexPageAsync(request)` run one `COUNT` and one `Skip`/`Take` query and return that page with `TotalItems`. The `selector` overloads (`ToIndexPageAsync(selector, index, size)` and `ToIndexPageAsync(selector, request)`) count and slice the query before applying `Select(selector)`. Apply `OrderBy` and a unique `ThenBy` tie-breaker on the query before paging. A `null` request or selector throws `ArgumentNullException`, and a size below 1 throws `ArgumentOutOfRangeException`. `ToDataGridAsync(request)` applies `request.Orders`, then pages by `request.Page`.
- `ToIndexPageAsync(index: -1, size: N)` returns the final page, not the last `N` rows, and sets the returned `IndexPage.Index` to the real zero-based page index. EF queries use `Skip` and `Take`, so the provider translates the slice to SQL.
- `ToDataGridAsync(request, ct)` takes an `IDataGridRequest`. Derive your request from `DataGridRequest` and bind it from a JSON body (`{"page":{"index":1,"size":5}}`) or, in MVC, from the query string (`?page.index=1&page.size=5`). `Page` is the concrete, sealed `IndexPageRequest`, so the binder creates it without a converter. `ToDataGridAsync` throws `ArgumentOutOfRangeException` when `Page.Size` is zero or less, which the API exception handler answers with a 500, whatever the binding path. Validate the page with `RuleFor(x => x.Page).IndexPage()` from `Headless.Api.FluentValidation`, so a bad size answers 422. A JSON body whose `page` omits `index` or `size` fails binding with a 400. MVC query-string binding skips `required`, so a missing `page.size` binds as `0` and only the validator rejects it.
- The audit policy extensions `IsAudited()`, `ExcludeFromAudit()`, and `IsAuditSensitive(...)` (`HeadlessAuditPolicyExtensions`, namespace `Microsoft.EntityFrameworkCore`) only write model annotations; `Headless.EntityFramework` reads them at save. `model.GetAuditPolicies(options)` and `entityType.GetAuditPolicy(options)` (`HeadlessAuditModelPolicyExtensions`) return the resolved `AuditEntityPolicy` and `AuditPropertyPolicy` by the same rules capture uses.
- **Optional `Money` and `PhoneNumber` columns.** `HasComplexMoney` and `HasComplexPhoneNumber` follow the property's C# nullability: `Money?` gets nullable columns and `Money` does not. Pass `isRequired: false` or `isRequired: true` to override that for both columns. A row that holds no value reads back as `null`.
- `NormalizeDateTimeValueConverter` is the UTC-normalization converter. It treats `DateTimeKind.Unspecified` as an already-UTC value and does not shift it.
- `ExtraProperties`, `StoredFile`, and `StoredImage` columns compare by stored content. Two `ExtraProperties` bags are equal when they hold the same keys with values that serialize to the same JSON, whatever the key order or boxing. The snapshot deep-copies nested values, so an in-place edit of a nested value is saved and reassigning an equal value issues no `UPDATE`. `StoredFile` and `StoredImage` compare every stored member: `Metadata` regardless of key order, and `UploadedAt` with its offset.
- **Enum naming on a plain `DbContext`.** A plain context does not read the host's [enum naming](serialization.md#enum-naming). Inject `EnumNaming` and pass it in `ConfigureConventions`: `configurationBuilder.AddBuildingBlocksPrimitivesConvertersMappings(naming)`. EF Core builds one model per context type, so every instance of the type passes the same naming.
- `ExtraProperties` values read back as JSON types: strings (dates, times, `Guid`, and `TimeSpan` included), `long`, `decimal` or `double`, `bool`, and `JsonElement` for nested objects and arrays. Read a typed value with `GetProperty<T>(name)`, which converts with the invariant culture: a `decimal` keeps every digit, a UTC `DateTime` keeps `DateTimeKind.Utc`, a `DateTimeOffset` keeps its offset, and an enum reads from its member name in any casing, its snake_case or kebab-case form, or its `[JsonStringEnumMemberName]`. For another naming policy, pass the string to `EnumNaming.TryParse`. `GetProperty(name)` and the indexer return the stored type, so `bag["at"]` is a `string` after a reload even when you wrote a `DateTime`.
- Pair a JSON converter for a mutable reference type (a collection, dictionary, or object) with a value comparer. Without one, EF compares references and never saves in-place edits. Use `JsonValueConverter<T>` with `JsonValueComparer<T>`, and pass the same `JsonSerializerOptions` to both.
- The package depends on no database provider, hosting, tenancy, or save pipeline. Its one audit dependency is `Headless.AuditLog.Abstractions`, for the `SensitiveDataStrategy` that `IsAuditSensitive(...)` takes.

---

## Headless.EntityFramework

`HeadlessDbContext`, its registrations, and the save pipeline for relational stores. It includes `Headless.EntityFramework.Primitives`.

### Setup

```bash
dotnet add package Headless.EntityFramework
```

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : HeadlessDbContext(options)
{
    public DbSet<Product> Products => Set<Product>();

    public override string? DefaultSchema => "app"; // null or "" uses provider default

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder); // required — wires filters, conventions, runtime
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
        modelBuilder.Entity<Product>().IsAudited();
    }
}

// Registration: pooled (high throughput) ...
builder.Services.AddHeadlessDbContextPool<AppDbContext>(options =>
    options.UseNpgsql(connectionString)
);

// ... or one instance per scope, when the constructor or options callback needs scoped services:
// builder.Services.AddHeadlessDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));

// Opt in to event tiers — AddHeadlessDbContextServices(...) returns IHeadlessDbContextBuilder:
builder.Services.AddHeadlessDbContextServices()
    .AddDomainEvents()             // IDomainEventDispatcher for in-process domain events
    .AddIntegrationEventOutbox();  // IHeadlessOutboxDispatcher from the bridge package
```

To apply the context's EF Core migrations as a deploy step, add `services.AddDbContextMigrations<AppDbContext>()`. It registers a [resource provisioner](utilities.md#resource-provisioning) of kind `EntityFramework` (`HeadlessDbContextMigrationsServiceCollectionExtensions.MigrationsResourceKind`), named after the context: `resources provision` (or `AddDeployStepsOnStartup` in development) applies the migrations, `resources verify` names each pending migration, and the host fails to start while one is pending. It runs after every `Schema` resource whatever the registration order, so a migration can reference a framework table or function. For a script-based deploy, apply the exported Headless schema script before the EF migration script or bundle. Purge and delete are unsupported. Registering it twice does nothing. A provisioner of your own that must run after the migrations, such as one that creates views over their tables, selects that constant in its `DependsOn` ([example](utilities.md#add-a-resource)).

**Verify:** the readiness health check `dbcontext-{TDbContext full name}` (tags `ready`, `headless`, `database`) reports healthy; see [Health checks](utilities.md#health-checks). It runs `Database.CanConnectAsync` on a context from its own scope and reports fixed text instead of the driver message on failure. With `AddDbContextMigrations`, `resources verify` lists no pending migration. The event tiers have no startup signal: a save that emits an event for an unregistered tier throws `InvalidOperationException` naming the registration to add.

#### Resilient Transactions

```csharp
// unitOfWork is the singleton IUnitOfWorkFactory; dbContext is captured from the enclosing scope.

// No-return form. The block never uses the unit, so it leaves it out.
await unitOfWork.RunAsync(
    dbContext,
    async ct =>
    {
        dbContext.Products.Add(new Product { Name = "Widget" });
        await dbContext.SaveChangesAsync(ct);
    },
    cancellationToken: ct
);

// Return-value form
var productId = await unitOfWork.RunAsync(
    dbContext,
    async (unit, ct) =>
    {
        var product = new Product { Name = "Widget" };
        dbContext.Products.Add(product);
        await dbContext.SaveChangesAsync(ct);
        return product.Id;
    },
    cancellationToken: ct
);
```

`RunAsync(db, …)` begins a unit of work on the context inside the execution strategy and passes it to the operation as `unit`. Work enlisted on `unit` (outbox rows, job writes, `OnCompleted` registrations) commits with the entity rows and runs or sends after commit. It works the same for a `HeadlessDbContext`, a `HeadlessIdentityDbContext`, and a plain `DbContext`, and `RunAsync(connection, …)` covers `SqlConnection` and `NpgsqlConnection`.

`RunAsync(db, …)` joins a live unit by default. An operation that returns a failed `Result` rolls everything back and returns it, and leaves the context tracking nothing; a joined operation makes its owner roll back ([Return an error from a block](unit-of-work.md#return-an-error-from-a-block)). Pass `UnitOfWorkScopeOption.RejectAmbient` when a service needs to own the transaction, for example to call `await unit.RollbackAsync()` and return a value that is not a failed result. Code that receives only the context reads the unit with `db.UnitOfWork()`. A raw-ADO helper that receives `db.Database.GetDbConnection()` joins the same unit through `RunAsync(connection, …)`. Replay rules are in [Retry and replay](#retry-and-replay); the full contract is in [Unit of Work](unit-of-work.md).

**Verify:** in an integration test, throw inside the operation after `SaveChangesAsync` and assert that the row is absent afterward.

### Configuration

#### Global Filters

```csharp
// Read soft-deleted entities for admin purposes
var all = await dbContext.Products.IgnoreNotDeletedFilter().ToListAsync(ct);

// Restore a soft-deleted entity: the filter hides it, so bypass it to load the row
var product = await dbContext.Products.IgnoreNotDeletedFilter().FirstByIdAsync(id, ProductErrors.NotFound(), ct);
product.Restore(now, byId);
await dbContext.SaveChangesAsync(ct);

// Project a single row, with the same not-found failure as FirstByIdAsync
var view = await dbContext.Products
    .Where(x => x.Id == id)
    .Select(x => new ProductView { Id = x.Id, Name = x.Name })
    .FirstOrNotFoundAsync(ProductErrors.NotFound(), ct);

// Read across tenants (host/admin path only)
var allTenants = await dbContext.Products.IgnoreMultiTenancyFilter().IgnoreNotDeletedFilter().ToListAsync(ct);
```

[Global query filters](#global-query-filters) lists the filters and their bypass rules.

#### Automatic Audit Policy

Configure audit capture on entity and property metadata in `OnModelCreating` or an `IEntityTypeConfiguration<TEntity>`:

```csharp
modelBuilder.Entity<Patient>(patient =>
{
    patient.IsAudited();
    patient.Property(x => x.NationalId).IsAuditSensitive();
    patient.Property(x => x.CreditCardToken).IsAuditSensitive(SensitiveDataStrategy.Exclude);
    patient.Property(x => x.LastComputedAt).ExcludeFromAudit();
});

modelBuilder.Entity<InternalJob>().ExcludeFromAudit();
```

- Entity policy has three states: explicit `IsAudited()` or `ExcludeFromAudit()` wins, and an unconfigured entity follows `AuditLogOptions.AuditByDefault`. Owned entries inherit eligibility from their root owner. Derived types inherit the nearest configured base policy unless they override it.
- Property precedence: framework default exclusions, then explicit `ExcludeFromAudit()`, then the `PropertyFilter` veto, then sensitive handling. A strategy passed to `IsAuditSensitive(...)` overrides the global `SensitiveDataStrategy`. `IsEnabled` is the master switch, and `EntityFilter` is the final entity veto.
- The raw PostgreSQL and SQL Server audit packages are storage providers for this capture. They do not define a second policy.

**Verify:** read the resolved policy from the built model in a test, with the options the host runs with:

```csharp
var options = host.Services.GetRequiredService<IOptions<AuditLogOptions>>().Value;
var policies = db.Model.GetAuditPolicies(options);

policies.Where(p => !p.EntityType.IsOwned() && !p.IsAudited).Should().BeEmpty();
policies.SelectMany(p => p.Properties).Where(p => p.Property.Name.Contains("NationalId") && !p.IsSensitive).Should().BeEmpty();
```

`AuditEntityPolicy.IsAudited` is the effective answer. `ConfiguredIsAudited` is `null` for an entity no `IsAudited()` or `ExcludeFromAudit()` call covers, so a test can require an explicit decision for every entity. `AuditPropertyPolicy` reports `IsSensitive`, the effective `SensitiveDataStrategy`, and `IsCaptured`. An owned type reports the root owner its metadata names (`PolicyEntityType`). At save time an owned entry follows its runtime owner, so a derived owner's override shows only on the derived owner's own policy.

#### Tenant Write Guard

Off by default. `TenantGuardOptions.GuardWrites` is read-only; turn the guard on through the tenancy builder:

```csharp
builder.AddHeadlessTenancy(tenancy => tenancy.EntityFramework(ef => ef.GuardTenantWrites()));
```

- With the guard on, a missing tenant is stamped from `ICurrentTenant.Id` when the entry becomes `Added`, including a detached-to-Added transition. A supplied tenant value is kept. Adding under tenant A and saving under tenant B fails instead of changing ownership.
- A missing ambient tenant, or a missing required tenant on an `Added` entry, throws `MissingTenantContextException`. A cross-tenant write, or a mismatch between an existing row's original and current tenant, throws `CrossTenantWriteException`. This covers updates, physical deletes, soft deletes, and changes inside supported owned graphs. A required tenant key can fail during tracking, before `SaveChanges`.
- Entities owned only through metadata (`IsTenantOwned()` with no `IMultiTenant` or `IMultiTenant<TTenantId>`) are stamped only under the guard. Without it, assign the tenant property before tracking. Without the guard, save-time stamping covers only `IMultiTenant` and `IMultiTenant<TTenantId>` entities.
- The first guard check runs before domain-event handlers. When a handler or custom processor runs, the guard checks the resulting writes again before EF Core persists them. A final guard error or SQL concurrency failure can occur after handlers ran. A failed save prevents the outbox rows from persisting, but does not undo local or external handler effects.

For an intentional host or admin write, use `ITenantWriteGuardBypass.BeginBypass()`:

```csharp
var bypass = serviceProvider.GetRequiredService<ITenantWriteGuardBypass>();

using (bypass.BeginBypass())
{
    await dbContext.SaveChangesAsync(ct);
}
```

`BeginBypass()` turns off only the in-memory guard. SQL tenant predicates, required columns, and database constraints still apply, and the bypass does not supply a valid original tenant value.

The tenant property of every tenant-owned root is a concurrency token alongside your own tokens, with or without the guard. Generated updates and deletes match the original tenant, detached writes included, so a forged tenant that matches the ambient one cannot target another tenant's row. When SQL affects zero rows, EF throws `DbUpdateConcurrencyException` unchanged.

**Verify:** in a test with the guard on and no current tenant, saving a new tenant-owned entity throws `MissingTenantContextException`.

#### Tenant Read Guard

Off by default and independent of the write guard. `TenantGuardOptions.GuardReads` is read-only:

```csharp
builder.AddHeadlessTenancy(tenancy => tenancy.EntityFramework(ef => ef.GuardTenantReads()));
```

- With the guard on, a query over an entity with a required tenant column throws `MissingTenantContextException` at execution when `ICurrentTenant.Id` is null or white space, instead of returning no rows. This covers materializing queries, `ExecuteUpdate`, `ExecuteDelete`, `Include`, and navigation loads. The exception reaches you unwrapped.
- Entities with a nullable tenant column are not guarded and keep returning host rows. Among framework entities, only tenant-owned Identity is affected.
- `IgnoreMultiTenancyFilter()` lifts the guard for that query. `ITenantWriteGuardBypass.BeginBypass()` does not. Raw SQL and `FindAsync` hits on tracked entities run no filter, so the guard does not apply to them.
- A later registration that resolves the options to disabled fails host startup with `HEADLESS_TENANCY_EF_READ_GUARD_DISABLED`. See [EF Tenant Read Guard](multi-tenancy/entity-framework.md#ef-tenant-read-guard).

**Verify:** in a test with the guard on and no current tenant, a query over a required-tenant entity throws `MissingTenantContextException`.

#### Tenant ownership

Declare ownership after the base model call. The declarations take effect at model finalization, after your mappings:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
	base.OnModelCreating(modelBuilder);
	var row = modelBuilder.Entity<TenantRow>();
	row.IsTenantOwned(nameof(TenantRow.Owner));
	row.Property(x => x.Owner).HasColumnName("tenant_key").HasMaxLength(41);
	row.Property(x => x.Code).HasMaxLength(100);
	row.HasIndex(x => x.Code).IsUnique().HasDatabaseName("TenantCodeIndex").IsTenantScoped();

	modelBuilder.Entity<ShadowTenantRow>().IsTenantOwned();
	modelBuilder.Entity<ShadowTenantRow>().Property<string>("TenantId").HasMaxLength(41);
}
```

`TenantRow` has `Id`, `Owner`, and `Code` properties. `ShadowTenantRow` has an `Id` and no tenant CLR member. Neither needs `IMultiTenant`.

- `IsTenantOwned(propertyName = "TenantId")` and `IsNotTenantOwned()` work on generic and non-generic entity builders. Explicit root configuration overrides interface defaults. The metadata readers `IsTenantOwned()`, `GetTenantPropertyName()`, and `GetTenantOwnerEntityType()` return the resolved policy.
- Roots owned only through metadata require a tenant. `IMultiTenant` and `IMultiTenant<TTenantId>` keep the tenant property's own nullability outside tenant-owned Identity, so a non-nullable key (`IMultiTenant<OrganizationId>`, `IMultiTenant<string>`) is required and a nullable key (`IMultiTenant<OrganizationId?>`, `IMultiTenant`) allows host rows.
- Configure ownership on the hierarchy root. Shared-row and JSON owned graphs inherit it and cannot declare their own.
- Supported roots are keyed, non-shared CLR types mapped to one table, with TPH for inheritance. Model finalization rejects keyless or shared CLR types, TPT and TPC, table fragments, separate roots sharing a table, and separately stored owned entities. The tenant property must be a `string`, or a [strongly typed key](#strongly-typed-tenant-keys) whose value converter stores a string. It must not be database-generated.
- `IsTenantScoped()` adds the tenant column once, ascending, to one selected unique index. It keeps the index's property order, directions, names, filters, uniqueness, and supported annotations. Other indexes, primary keys, and relationships stay unchanged. The index can list scalar properties and scalar members of complex properties, nested ones included, so `row.HasIndex(x => x.Address.City).IsUnique().IsTenantScoped()` makes the city unique per tenant. A whole complex property, or a member of one stored as JSON, fails model validation. An unsupported positional provider annotation fails model validation instead of changing the index.
- You configure tenant column types, conversions, collations, and database validation in your own model and migrations. Headless picks no collation, adds no check constraint, rejects no trailing spaces, and never trims or normalizes non-blank tenant IDs; empty or whitespace-only ambient tenant IDs (and blank entity tenant values during multi-tenant stamping) are treated as no tenant (`null`) across `TenantId`, query filters, stamping, and audit capture. The write guard compares IDs ordinally in memory, while queries, concurrency predicates, unique indexes, and foreign keys use database equality, so make sure distinct IDs stay distinct under that equality.

**Verify:** in a test, `db.Model.FindEntityType(typeof(TenantRow))!.GetTenantPropertyName()` returns `"Owner"`.

#### Strongly typed tenant keys

Use a typed tenant property when tenant-owned rows reference an entity whose primary key is a strongly typed ID. EF rejects a foreign key between a `string` property and a typed key, so with a `string` tenant property it cannot model the relationship or order the inserts.

Give the key a value converter that stores a string, then declare `IMultiTenant<OrganizationId>` (or `IMultiTenant<OrganizationId?>` for host-optional rows) when the property is named `TenantId`, or `IsTenantOwned(nameof(Member.OrganizationId))` when it has another name:

```csharp
public sealed class Order : AggregateRoot<OrderId>, IMultiTenant<OrganizationId>
{
    public required OrganizationId TenantId { get; init; }
}

protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
{
    base.ConfigureConventions(configurationBuilder);
    configurationBuilder.Properties<OrganizationId>().HaveConversion<OrganizationIdConverter>().HaveMaxLength(41);
}

protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    base.OnModelCreating(modelBuilder);
    modelBuilder.Entity<Order>().HasOne<Organization>().WithMany().HasForeignKey(x => x.TenantId);

    var member = modelBuilder.Entity<Member>();
    member.IsTenantOwned(nameof(Member.OrganizationId));
    member.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
}

public sealed class OrganizationIdConverter()
    : ValueConverter<OrganizationId, string>(id => id.Value, value => new OrganizationId(value));
```

`Organization.Id`, `Order.TenantId`, and `Member.OrganizationId` are all of type `OrganizationId`. `Organization` defines the tenant, so leave it unowned.

- `ICurrentTenant.Id` stays a string. Headless converts it to the key for the query filter and for stamping, and converts the key back for the write guard.
- The converter must return every tenant ID unchanged: ID to key to the same string, compared ordinally. When it throws, changes the ID (for example by lowercasing it), or drops it, queries and stamping under that tenant throw `InvalidOperationException`. They never fall back to an unfiltered query or to host rows.
- `HasConversion<string>()` works for types EF Core converts itself, such as `Guid`. EF Core writes a `Guid` in lowercase with hyphens, so `ICurrentTenant.Id` must use that format.
- A struct key's default value means "no tenant assigned", like `null` on a string, so the struct's `Equals` must treat two default values as equal. For host rows, make the property nullable (`OrganizationId?`) and implement `IMultiTenant<OrganizationId?>`.
- `IMultiTenant` inherits `IMultiTenant<string?>`. Implement `IMultiTenant<OrganizationId>` (required) or `IMultiTenant<OrganizationId?>` (host-optional) directly instead of writing an explicit `string? IMultiTenant<string?>.TenantId` wrapper. Write LINQ against the typed property.
- A property type with no converter, or one that stores anything but a string, fails the model build with `InvalidOperationException` naming the property.
- Tenant-owned Identity accepts only `string` tenant properties.

**Verify:** in a test inside `currentTenant.Change("a")`, add a `Member` before the `Organization` with ID `a`, then save once. The save succeeds, and a query inside `currentTenant.Change("b")` returns no members.

#### Tenant schema rollout

You own migrations and tenant assignment. For existing data:

1. Add new tenant columns as nullable.
2. Backfill from verified application ownership. Do not assign a default tenant.
3. Validate tenant identity, equality, lengths, and your ID format. Resolve duplicate business names within each tenant and parent-child tenant mismatches.
4. Apply required columns, storage rules, alternate keys, composite foreign keys, and tenant-scoped unique indexes. Review the generated SQL for your provider before you enable the new model.

Existing `IMultiTenant` columns become concurrency tokens with no change to their types, collations, or constraints.

#### Module Model Mapping

Each feature-storage EF package exposes a `ModelBuilder` extension. Call it in `OnModelCreating` after `base.OnModelCreating(modelBuilder)`:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    base.OnModelCreating(modelBuilder);
    modelBuilder.ConfigureHeadlessAuditLog(_auditLogStorage.Value);
}
```

Each extension reads `Schema` and the `*TableName` values from its validated `*StorageOptions`.

#### Custom Save Processors

```csharp
using Microsoft.EntityFrameworkCore.ChangeTracking;

public sealed class AppSaveEntryProcessor : IHeadlessSaveEntryProcessor
{
    public void Process(EntityEntry entry, HeadlessSaveEntryContext context)
    {
        // Applied to every tracked entity before SaveChanges.
    }
}

builder.Services.AddHeadlessDbContextServices(options =>
{
    options.AddSaveEntryProcessor<AppSaveEntryProcessor>(ServiceLifetime.Scoped);
    // options.RemoveSaveEntryProcessor<HeadlessAuditSaveEntryProcessor>(); // opt out of built-in
});
```

Custom processors run before the lifecycle-event and message-collector processors. See [Save pipeline and auditing](#save-pipeline-and-auditing).

#### Event Dispatch

[Save pipeline and auditing](#save-pipeline-and-auditing) gives the order inside a save. A custom `IHeadlessOutboxDispatcher` receives `IReadOnlyList<EventContext<object>>` in both of its methods. Keep each snapshot through retries: the Messaging bridge uses `EventId` as `MessageId` and publishes `Payload` with the captured correlation, causation, and tenant.

A completed local drain is not repeated by a persistence retry, but a failed local handler can run again. The outbox commits atomically with your rows; it does not make delivery or external effects exactly-once.

#### Enum columns

An enum property is stored as its C# member name in a text column. On a host that calls `AddHeadlessEnumNaming(policy, storage)`, the `storage` argument decides whether application enums follow the policy instead (`SamePolicy`) or keep the member name (`MemberName`). A `HeadlessDbContext` or `HeadlessIdentityDbContext` reads the naming from the host, filters included. An explicit `HasConversion(...)` on a property wins. Do not combine `SamePolicy` with an EF Core compiled model (`dotnet ef dbcontext optimize`), which cannot hold the naming. [Enum naming](serialization.md#enum-naming) covers existing rows.

**Verify:** save one entity and read the column with raw SQL.

#### Value Converters

```csharp
modelBuilder.Entity<Order>().Property(o => o.Total).HasConversion<MoneyAmountValueConverter>();

// Or apply globally across all matching CLR types:
configurationBuilder.Properties<MoneyAmount>().HaveConversion<MoneyAmountValueConverter>();
```

#### Unique conflicts

A handler that checks that no other row holds a value can still lose to a concurrent writer that takes the value before the save. The unique index decides the race. Without a mapping, the Headless API exception handler answers the violation with the generic 409 `g:unique_violation`. To return your own error, save through `SaveChangesOrConflictAsync` (namespace `Microsoft.EntityFrameworkCore`) and name the index:

```csharp
// The model names the index, so the database reports the same name.
modelBuilder.Entity<Member>().HasIndex(x => x.Email).IsUnique().HasDatabaseName("IX_Members_Email");

// In the handler: the existence check gives the common case a clean error, the save covers the race.
if (await db.Members.AnyAsync(x => x.Email == command.Email, ct))
{
    throw MemberErrors.EmailTaken();
}

db.Members.Add(member);
await db.SaveChangesOrConflictAsync("IX_Members_Email", MemberErrors.EmailTaken(), ct);
```

- A violation of the named constraint or unique index throws `ConflictException` with your error, and the provider failure as `InnerException`. The Headless API exception handler returns it as 409 with your `error.code`.
- The error is a `ConflictError`, so file the entry under `conflict` in your error catalog. An entry of another kind does not compile.
- Pass an `IReadOnlyDictionary<string, ConflictError>` to map several names in one save. The dictionary's comparer matches the reported name; use `StringComparer.Ordinal`.
- Pass `Func<ConstraintViolation, ConflictError?>` when the conflict error is built from the failed save itself (such as naming the duplicate value held by `violation.Entries` or matching `violation.Kind`: `ConstraintViolationKind.Unique`, `Reference`, `Check`, or `Exclusion`, including unnamed violations where `ConstraintName` is `null`); returning `null` lets the original exception propagate.
- A violation of any other constraint, and every other failure, propagates unchanged, so the generic 409 still answers a unique violation.
- Name a foreign key the same way to answer a refused delete of a row still in use, such as a category a product references: `db.SaveChangesOrConflictAsync("FK_Products_Categories_CategoryId", CatalogErrors.CategoryInUse(), ct)`. The key refuses the delete even when a referencing row was added after your check. Name the key with `HasConstraintName(...)`, or use EF's default `FK_<Dependent>_<Principal>_<Column>`. The match covers PostgreSQL `23503` and `23001` and SQL Server `547`; under a localizing SQL Server language no name is read, and the failure propagates. Without a mapping, the Headless API exception handler answers a foreign-key violation with 500.
- Name a PostgreSQL `EXCLUDE` constraint the same way to answer a row that conflicts with an existing one, such as two overlapping bookings of one room: `db.SaveChangesOrConflictAsync("EX_Bookings_Room_During", BookingErrors.RoomTaken(), ct)`. EF Core has no model API for an exclusion constraint, so declare it in a migration with `migrationBuilder.Sql(...)` and give it an explicit name there; `CONSTRAINT "EX_Bookings_Room_During" EXCLUDE USING gist ("RoomId" WITH =, tstzrange("StartsAt", "EndsAt") WITH &&)` needs the `btree_gist` extension for the `=` on a plain column. The match covers SQLSTATE `23P01`, and the violation's `Kind` is `ConstraintViolationKind.Exclusion`. SQL Server and SQLite have no exclusion constraints and never report it. Without a mapping, the Headless API exception handler answers an exclusion violation with 500.
- Name the constraint as the database holds it: `HasDatabaseName(...)` for an index, `HasName(...)` for a key or alternate key. EF's default names (`IX_<Table>_<Column>`, `AK_...`, `PK_...`) work too, but a naming convention such as snake_case rewrites them.
- For custom handling, read the constraint name with `RelationalFaults.IsUniqueViolation`, `RelationalFaults.IsReferenceViolation`, `RelationalFaults.IsCheckViolation`, or `RelationalFaults.IsExclusionViolation` in `Headless.Extensions`. PostgreSQL reports it in its own field. SQL Server reports it in the English message for errors `2627`, `2601`, and `547`. Localized SQL Server messages and SQLite failures propagate unchanged because the helpers return no constraint name.

**Verify:** in an integration test against your engine, insert a row, add a second row with the same value, and assert that `SaveChangesOrConflictAsync` throws `ConflictException` whose `Error.Code` is your code.

#### Read the row that won

`SaveChangesOrConflictAsync` describes the conflict before the transaction rolls back, so its callback cannot query the row that won. When the error needs that row, let `RunOrConflictAsync` (namespace `Headless.UnitOfWork`, on `IUnitOfWorkFactory`) own the unit of work:

```csharp
await factory.RunOrConflictAsync(
    db,
    async (unit, ct) =>
    {
        db.Members.Add(new Member { Email = command.Email });
        await db.SaveChangesAsync(ct); // not SaveChangesOrConflictAsync, which would answer first
    },
    "IX_Members_Email",
    async (db, ct) =>
    {
        var winner = await db.Members.AsNoTracking().SingleOrDefaultAsync(x => x.Email == command.Email, ct);

        return winner is null ? null : MemberErrors.EmailTakenBy(winner.Id);
    },
    ct
);
```

To return the winner instead of an error (create a row, or get the one another writer created first), use `RunOrResolveAsync`. Its resolver also receives the `ConstraintViolation`, so it can answer several constraints, or a violation the engine reports without a name:

```csharp
var member = await factory.RunOrResolveAsync(
    db,
    async (unit, ct) =>
    {
        var added = new Member { Email = command.Email };
        db.Members.Add(added);
        await db.SaveChangesAsync(ct);

        return added;
    },
    async (db, violation, ct) => violation.ConstraintName switch
    {
        "IX_Members_Email" => await db.Members.SingleOrDefaultAsync(x => x.Email == command.Email, ct),
        "IX_Members_Phone" => MemberErrors.PhoneTaken(),
        _ => null,
    },
    ct
);
```

- The resolver of `RunOrResolveAsync` returns a `ConstraintResolution<TResult>?` (namespace `Headless.EntityFramework`). A `TResult` and an `Error` convert to it implicitly: the value becomes the call's result, and the error is thrown as its exception. `null` declines, an entity the query did not find included.
- For a value type such as an id, a missing row is `default`, not `null`, and would become the result. Query a nullable value and decline yourself: `await db.Members.Where(x => x.Email == command.Email).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct) is { } id ? id : null`.
- When `TResult` is an interface, return `row is null ? null : new(row)`, because C# converts no interface implicitly.
- `RunOrResolveAsync` calls the resolver for every unique, foreign-key, CHECK, and exclusion violation, so return `null` for a constraint it does not answer. `RunOrConflictAsync` calls it for the named constraint only. An error is thrown with the violation as `InnerException`.
- SQLite and localized SQL Server messages report no constraint name, so `RunOrConflictAsync` never matches there. In `RunOrResolveAsync`, `ConstraintName` is then `null`; decide by `violation.Kind`.
- The resolver runs only after the database confirmed the rollback. It receives the same context with an empty change tracker and no transaction. `violation.Entries` is empty.
- The original exception propagates when the resolver returned `null`, the rollback could not be confirmed, or the commit itself reported the violation.
- PostgreSQL checks a `DEFERRABLE INITIALLY DEFERRED` constraint at the commit. That failure surfaces as `UnitOfWorkInDoubtException` with the violation as `InnerException`, and never reaches the resolver. To resolve it, run `SET CONSTRAINTS ALL IMMEDIATE` as the last statement of the block, so the check fails before the commit.
- Return `null` when the row is gone: the other writer may have deleted it before the resolver ran. An exception the resolver throws replaces the violation.
- An entity the resolver returns is not part of any unit. A later change to it commits on its own save.
- Both calls refuse a context or connection that already carries a unit, with `InvalidOperationException`, because only that unit's owner can roll back. Call them from the outermost handler.
- The context must track no entities when the call starts, or it throws `InvalidOperationException`, as [`RunAsync(db, …)`](#retry-and-replay) does. Load and add entities inside the block.
- The unit runs at `ReadCommitted` and replays under the context's execution strategy, as [`RunAsync(db, …)`](#retry-and-replay) does.

**Verify:** in an integration test against your engine, commit a row through a second context, insert the same value through `RunOrConflictAsync`, and assert that the `ConflictException` carries the committed row's id. With `RunOrResolveAsync`, assert that the call returns the committed row.

#### Stale tokens

A handler that returns early when a request changes nothing sends no update, so a stale request succeeds and the client never learns that its version is old. Check the version it sent as soon as the row is loaded, with `RequireConcurrencyToken` (namespace `Microsoft.EntityFrameworkCore.ChangeTracking`):

```csharp
var order = await db.Orders.SingleAsync(x => x.Id == command.Id, ct); // a tracking query

db.Entry(order).Property(x => x.Version).RequireConcurrencyToken(command.ExpectedVersion);

if (order.Note == command.Note)
{
    return; // a stale request never reaches this line
}

order.Note = command.Note;
await db.SaveChangesAsync(ct); // still throws when another writer committed after the load
```

- A mismatch throws `DbUpdateConcurrencyException` and leaves the entry unchanged. The exception's `Entries` is empty, because no save failed. The Headless API exception handler [answers it](api/errors-and-localization.md) with 412 after an accepted `If-Match` tag, and with 409 otherwise.
- A match makes the expected value the token's `OriginalValue`, marks nothing as modified, and sends no query. A later save still compares the token with the database row.
- The check reads the value that was loaded, not the database. When nothing is saved, a writer that commits after the load goes unnoticed.
- The comparison uses the property's mapped `ValueComparer`, so a `byte[]` `rowversion` compares by content.
- The entity must be loaded and tracked. A detached or added entity (an `AsNoTracking` result, a new row) throws `InvalidOperationException`, and so does a property that is not mapped with `IsConcurrencyToken()` or `IsRowVersion()`.
- Do not put the check in a `RunAsync` block that replays conflicts with `EntityFrameworkConflictRetry`. The replay loads the row again, but the client's version stays stale, so every attempt fails.

**Verify:** in an integration test, read a row's version, update the row through a second context, and assert that `RequireConcurrencyToken` with the first version throws `DbUpdateConcurrencyException` on a request that changes nothing.

### Design and runtime behavior

- `IHeadlessDbContext` is implemented by `HeadlessDbContext` and `HeadlessIdentityDbContext`.
- Registers `IHeadlessSaveChangesPipeline` and the default processor chain (`HeadlessEntitySaveEntryProcessor`, `HeadlessAuditSaveEntryProcessor`, `HeadlessLocalEventSaveEntryProcessor`, `HeadlessMessageCollectorSaveEntryProcessor`).
- Registers `IDbContextFactory<TDbContext>` as a singleton. Under `AddHeadlessDbContext`, each factory context gets its own DI scope, disposed with it. Under `AddHeadlessDbContextPool`, a factory context opens a private scope only when it first needs a scoped service.
- Attaches every DI-registered `IInterceptor` to the context options, for `AddHeadlessDbContext` and for your own `AddDbContext`. Interceptors resolve from the provider the options are built from: scoped options (the `AddHeadlessDbContext` default) take a scoped interceptor from their scope, while singleton or pooled options resolve from the root, where a scoped interceptor fails scope validation.
- Registers the singleton `IUnitOfWorkFactory` (through `Headless.UnitOfWork.EntityFramework`).
- `.AddDomainEvents()` registers `IDomainEventDispatcher`. `.AddIntegrationEventOutbox()` registers `IHeadlessOutboxDispatcher`.
- Registers `TenantGuardOptions` and `ITenantWriteGuardBypass` always, with both guards off. The bypass registration is `TryAddSingleton`, shared with `AddHeadlessTenancy`, so your earlier registration wins.
- Registers with `TryAddSingleton`, so your own registration wins: `TimeProvider.System`; keyed `IGuidGenerator` strategies (`Version7` and `SqlServer`) plus an unkeyed `Version7` default; `ICurrentTenantAccessor`; `ICurrentUser` as `NullCurrentUser`, which `AddHeadless()` replaces with the HTTP user in either call order; `ICurrentStampActor` as `CurrentStampActor`; and `ICorrelationIdProvider`.
- Registers `ICurrentTenant` as `CurrentTenant`, replacing only the framework fallback `NullCurrentTenant` and keeping your own implementation.
- Registers `IAmbientDbTransactionAccessor` and `IAuditChangeCapture`, which reads the audit policy from the finalized EF model.
- One compiled query plan serves every tenant; the tenant filter passes the current tenant as a query parameter.

---

## Headless.EntityFramework.PostgreSql

Enables [row-lock queries](#row-lock-queries) for an EF Core context on PostgreSQL.

### Setup

```bash
dotnet add package Headless.EntityFramework.PostgreSql
```

```csharp
builder.Services.AddHeadlessDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString).UsePostgreSqlRowLocks()
);
```

A plain `DbContext` registered with `AddDbContext` takes the same call.

**Verify:** no startup signal. Assert the SQL in a test: `db.Orders.ForUpdate().ToQueryString()` ends with `FOR UPDATE OF` and the table alias. A context without the call throws `InvalidOperationException` ("could not be translated") from the same line.

### Design and runtime behavior

- `ForUpdate`, `ForNoKeyUpdate`, and `ForShare` add `FOR UPDATE`, `FOR NO KEY UPDATE`, and `FOR SHARE` with `OF` the queried table.
- Prefer `ForNoKeyUpdate()` for a parent row. `ForUpdate()` blocks every insert of a child row, because the foreign-key check takes a key-share lock on the parent.
- `ForUpdate()` and `ForShare()` block each other.
- After a wait, PostgreSQL checks the filter again on the new row version, so a row that no longer matches is left out. It does not sort again, so a row whose `OrderBy` column changed during the wait can come back out of order.
- The call replaces EF Core's `IQuerySqlGeneratorFactory` with one derived from an Npgsql internal type. Upgrade `Npgsql.EntityFrameworkCore.PostgreSQL` only to a version this package was released for. When another package replaces the same service, the row-lock query throws.

---

## Headless.EntityFramework.SqlServer

Enables [row-lock queries](#row-lock-queries) for an EF Core context on SQL Server.

### Setup

```bash
dotnet add package Headless.EntityFramework.SqlServer
```

```csharp
builder.Services.AddHeadlessDbContext<AppDbContext>(options =>
    options.UseSqlServer(connectionString).UseSqlServerRowLocks()
);
```

A plain `DbContext` registered with `AddDbContext` takes the same call.

**Verify:** no startup signal. Assert the SQL in a test: `db.Orders.ForUpdate().ToQueryString()` contains `WITH (UPDLOCK, ROWLOCK)`. A context without the call throws `InvalidOperationException` ("could not be translated") from the same line.

### Design and runtime behavior

- `ForUpdate` adds `UPDLOCK, ROWLOCK` and `ForShare` adds `REPEATABLEREAD, ROWLOCK` to the queried table. It also joins the table to its own clustered index on the primary key with the same hints, because SQL Server otherwise locks only the entry of a nonclustered index that covers the query, and an `UPDATE` of the row goes through. `SkipLocked` adds `READPAST` (with `REPEATABLEREAD` for `ForUpdate`), and `NoWait` adds `NOWAIT`. `ForNoKeyUpdate` throws: use `ForUpdate`.
- `ForUpdate` admits `ForShare` readers. When readers must wait for the writer, have them use `ForUpdate` too.
- Lock tables whose primary key is the clustered index, the EF Core default. With another clustered index, the lock scans that index. A table with no clustered index fails with SQL error 307, and an entity without a key throws `InvalidOperationException`.
- Index the columns the lock query filters and orders by. SQL Server locks rows as it reads them, before a sort or `Take`, so without the index the query can lock, or wait for, rows it does not return.
- A lock query that seeks a nonclustered index can deadlock (error `1205`) with an `UPDATE` that changes a column of that index. Run the operation through `RunAsync` with retries, or look the row up by its primary key.
- A transaction that holds about 5,000 locks on one table can escalate to a table lock, which blocks every other writer. Lock in small batches.
- The locks add no range lock, so another transaction can insert a new row that matches the filter. `ForShare` and `SkipLocked` name their own isolation level for the locked table, so that holds in a `Serializable` transaction too, which is the `TransactionScope` default. `ForUpdate()` and `ForUpdate(RowLockWait.NoWait)` keep the transaction's level and its range locks.
- In a `Snapshot` transaction, `ForShare` and `SkipLocked` return the last committed values, not the snapshot's. `ForUpdate()` fails with error `3960` when the row changed after the snapshot began. `RelationalFaults.IsConcurrencyConflict` recognizes it.
- The call replaces EF Core's `IQuerySqlGeneratorFactory` with one derived from an internal type of the SQL Server provider. Upgrade `Microsoft.EntityFrameworkCore.SqlServer` only to a version this package was released for. When another package replaces the same service, the row-lock query throws.

---

## Headless.EntityFramework.Messaging

Supplies `IHeadlessOutboxDispatcher`, so integration events from EF entities are written to the messaging outbox in the save transaction.

### Setup

```bash
dotnet add package Headless.EntityFramework.Messaging
```

```csharp
// Chain after AddHeadlessDbContextServices:
builder
    .Services.AddHeadlessDbContextServices()
    .AddDomainEvents() // IDomainEventDispatcher for in-process domain events
    .AddIntegrationEventOutbox(); // IHeadlessOutboxDispatcher — this package

// A messaging setup with an outbox storage provider is required:
builder.Services.AddHeadlessMessaging(setup =>
{
    setup.UseInMemory(); // broker
    setup.UsePostgreSqlEntityFramework<AppDbContext>(); // outbox storage; a consumer's save commits with its inbox record
});
```

`.AddIntegrationEventOutbox()` takes no parameters, and the dispatcher has no options. Configure broker, storage, and retries on `AddHeadlessMessaging`; see [Messaging](messaging.md).

Every integration event type needs a [`CommittedTopic<T>`](messaging/publishing.md#topics), because the event is saved with the entity. The dispatcher finds the topic by the event's type:

```csharp
public sealed record OrderShipped(Guid OrderId);

public static class OrderTopics
{
    // CommittedTopic, not SignalTopic: a save that emits an event whose topic is a signal throws.
    public static readonly CommittedTopic<OrderShipped> Shipped = new("orders.shipped");
}
```

**Verify:** in an integration test, save an entity that emits an integration event. Without this registration the save throws `InvalidOperationException` naming `.AddIntegrationEventOutbox()`. Without the topic it throws `InvalidOperationException` naming the event type. With both, the save succeeds and the message reaches a consumer of that event type after commit.

### Configuration

None. Configure messaging through `AddHeadlessMessaging`.

### Design and runtime behavior

- Registers `IHeadlessOutboxDispatcher` as scoped with `TryAdd`. The dispatcher is stateless and publishes through the `Outbox` of the unit the save pipeline passes to it. It throws before publishing when that unit has no resource. See [Outbox-within-save-transaction bridge](#outbox-within-save-transaction-bridge).
- Keeps each `EventContext<object>`: `EventId` becomes the Messaging `MessageId`, and correlation, immediate causation, and tenant stay the values captured at emission (from `EventEmissionScope`, else the entity's `IMultiTenant<string?>.TenantId` on `AggregateRoot` or `new EventBuffer(this)`, else the ambient tenant in `AsyncLocalCurrentTenantAccessor.Instance`). A non-null captured `TenantId` is passed as `OutboxOptions.TenantId`, so the outbox row carries `Headers.TenantId` (and is validated against `MessageOptions.TenantIdMaxLength`) even when `PropagateTenant()` is off; restoring `ICurrentTenant` in consumers still requires `PropagateTenant()` or manual `ICurrentTenant.Change(...)`. Each durable publish sets `SuppressAmbientBusinessContext = true`, so consume or tenant state at save time cannot replace a captured null root cause or explicit system tenant. `TenantContextRequired = true` still rejects an occurrence captured with `TenantId = null`.
- Publishes each event under the name of its type's committed topic, at the version of its contract. Handlers that derive new facts get new event IDs with the domain parent as causation; forwarding an existing event keeps its ID.
- Sends a save's integration events in one batch: on PostgreSQL and SQL Server the rows go to the database as one batch of insert statements (split under SQL Server's parameter limit), in event order, while the save's transaction holds its locks. A store failure surfaces from `SaveChanges` as the driver exception, before commit. SQLite, and any provider without `DbBatch`, sends one statement per row.
- Your publish middleware turns batching off for the publishes it wraps. Such a publish is stored on its own, after the rows held before it. Middleware registered for one message type (`AddPublishMiddlewareFor<TMiddleware, TMessage>`) wraps only that type, so the save's other events stay batched. Bus-lane publish middleware, registered through the messaging builder or straight into DI, wraps every message type, so it turns batching off for the whole save. Messaging tenant propagation (`tenancy.Messaging(m => m.PropagateTenant())`) keeps batching on: its middleware only stamps the tenant, and each batched row carries the tenant header.
- Retry inside a pipeline-owned save reuses the captured IDs and the completed local drain. [Retry and replay](#retry-and-replay) covers recovery after rollback or an in-doubt commit.

---

## Headless.Couchbase

Document access through bucket contexts, Couchbase Transactions, and scope, collection, and index management.

### Setup

```bash
dotnet add package Headless.Couchbase
```

```csharp
// Supply the two application-specific providers (or register the shipped defaults):
services.AddSingleton<ICouchbaseClusterOptionsProvider, MyClusterOptionsProvider>();
services.AddSingleton<ICouchbaseTransactionConfigProvider, MyTransactionConfigProvider>();

// Register the framework-owned providers in one call:
services.AddHeadlessCouchbase();
```

```csharp
using Couchbase;
using Couchbase.Linq;
using Couchbase.Client.Transactions;

// Define a typed bucket context; the provider wires each attributed IDocumentSet<T> property to its collection
public sealed class AppBucketContext(
    IBucket bucket,
    Transactions transactions,
    ILogger<CouchbaseBucketContext> logger
) : CouchbaseBucketContext(bucket, transactions, logger)
{
    [CouchbaseCollection("_default", "products")]
    public IDocumentSet<Product> Products { get; set; } = null!;
}

// Resolve context via the provider (typically injected via ICouchbaseClustersProvider + IBucketContextProvider)
var context = await bucketContextProvider.GetAsync<AppBucketContext>(
    clusterKey: "default",
    bucketName: "app",
    defaultScopeName: null // use each document set's declared scope
);

// KV operations via DocumentSetExtensions
var product = await context.Products.GetAsync<Product, string>("product-123");
await context.Products.UpsertAsync(product);

// N1QL query
var results = context.Query<Product>("_default", "products")
    .Where(p => p.IsActive)
    .ToList();

// Couchbase Transaction — returning commits, throwing rolls back
await context.ExecuteTransactionAsync(async attempt =>
{
    // perform transactional KV operations
});
```

Bootstrap scopes, collections, and indexes with `ICouchbaseManager` from a deploy step, such as an `IResourceProvisioner` that `resources provision` runs. Its operations are idempotent.

**Verify:** invalid `CouchbaseManagerOptions` fail host startup. Connection has no startup signal: a cluster that is not ready logs `Failed to connect to the cluster {ClusterKey}` on first access, and the operation then fails at call time. Prove the wiring with a first `IBucketContextProvider.GetAsync` call and a document read in an integration test.

### Configuration

- Implement and register `ICouchbaseClusterOptionsProvider` to supply cluster options (connection string, credentials) per cluster key.
- Implement and register `ICouchbaseTransactionConfigProvider` to supply transaction configuration per cluster key.
- Tune the manager's retry policy with `CouchbaseManagerOptions` under the canonical `Headless:Couchbase` section (`CouchbaseManagerOptions.SectionPath`, bound automatically by parameterless `AddHeadlessCouchbase()` when `IConfiguration` is registered) or through the `AddHeadlessCouchbase(IConfiguration)`, `AddHeadlessCouchbase(Action<CouchbaseManagerOptions>)`, or `AddHeadlessCouchbase(Action<CouchbaseManagerOptions, IServiceProvider>)` overload. `Headless.Couchbase` ships a generated `ConfigurationSchema.json` for IDE completion; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion):

| Option | Default | Validation |
| --- | --- | --- |
| `MaxRetries` | 3 | Greater than 0 |
| `RetryDelay` | 500 ms | Zero or more |
| `Timeout` | 10 s | Over 10 ms and under 24 h |

### Design and runtime behavior

- `AddHeadlessCouchbase()` registers `ICouchbaseClustersProvider`, `IBucketContextProvider`, `ICouchbaseManager`, and `ICouchbaseAssemblyCollectionsReader` as singletons with `TryAdd`, so your own registration wins. It does not register `ICouchbaseClusterOptionsProvider` or `ICouchbaseTransactionConfigProvider`.
- `CouchbaseBucketContext` exposes `Query<T>(scope, collection)` for N1QL and `ExecuteTransactionAsync(Func<AttemptContext, Task>)` for Couchbase Transactions. `IBucketContextProvider` resolves a typed context per cluster key, bucket name, and default scope.
- `DocumentSetExtensions` cover key-value operations (`GetAsync`, `ExistsAsync`, `UpsertAsync`, `InsertAsync`, `ReplaceAsync`, `RemoveAsync`, `UnlockAsync`, `TouchAsync`, `GetAndLockAsync`, `GetAnyReplicaAsync`, `GetAllReplicasAsync`, `LookupInAsync`, `MutateInAsync`, `ScanAsync`) on `IEntity` models, keyed by `IEntity.GetKey()`, formatting non-null `TId` keys with `CultureInfo.InvariantCulture`.
- `ICouchbaseManager` provides `CreateScopeAsync`, `CreateCollectionsAsync`, `CreateSecondaryIndexAsync`, and `BuildDeferredIndexesAsync`. It caches scope and collection specs per cluster key and bucket name in memory, clears the cache whenever a scope or collection is created (including on `ScopeExistsException`), prevents stale reads from overwriting a newer invalidation, and applies `CouchbaseManagerOptions.Timeout` as an overall timeout wrapping all retries as well as index-creation requests. `CouchbaseEventingFunctionsSeeder` seeds eventing functions from embedded resources.
- `ICouchbaseClustersProvider.GetClusterAsync` returns a `CouchbaseClusterConnection` (cluster and transaction manager). Each cluster connects lazily on first access and is cached per provider instance (one per container) by cluster key. First access waits up to 1 minute for readiness; a readiness failure is logged and does not throw. Failed connection attempts evict themselves before completing so subsequent callers retry, and `DisposeAsync` disposes `Transactions` before `Cluster` with isolated error handling.
- The manager's retry back-off, its `Timeout`, and its pause between creating a collection and its primary index use the system clock. A test host with a `FakeTimeProvider` still retries and times out in real time.
- `ExecuteTransactionAsync` commits when the operation returns and rolls back when it throws. The SDK reruns the whole operation on transient conflicts, so keep side effects outside the transaction out of it. It logs `Information` on success and `Error` on failure. The transaction types come from `CouchbaseNetClient`, namespace `Couchbase.Client.Transactions`.

### Cancellation (Couchbase)

- `ICouchbaseClusterOptionsProvider.GetAsync`, `ICouchbaseTransactionConfigProvider.GetAsync`, `ICouchbaseClustersProvider.GetClusterAsync`, `IBucketContextProvider.GetAsync`, and `CouchbaseBucketContext.ExecuteTransactionAsync` accept an optional trailing `CancellationToken`.
- `DocumentSetExtensions.GetAllReplicasAsync` returns an `IAsyncEnumerable<IGetReplicaResult>` that yields each replica's result as it answers, the active node included. Read it with `await foreach`, not by collecting tasks. Pass the token through `GetAllReplicasOptions.CancellationToken(...)`.
- The token passed to `GetClusterAsync` governs only the attempt that first connects a cluster. A caller that gets a cached cluster completes without observing it.
- `IBucketContextProvider.GetAsync` observes the token before it opens the bucket, not during, because `ICluster.BucketAsync` has no cancellation overload.
- `ExecuteTransactionAsync` observes the token only before the transaction begins, because the SDK's `Transactions.RunAsync` has no cancellation hook. Bound the transaction's duration with `PerTransactionConfig` (timeout and durability) instead.
