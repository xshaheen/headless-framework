---
domain: Audit Log
packages: AuditLog.Abstractions, AuditLog, AuditLog.Storage.EntityFramework, AuditLog.Storage.PostgreSql, AuditLog.Storage.PostgreSql.EntityFramework, AuditLog.Storage.SqlServer, AuditLog.Storage.SqlServer.EntityFramework
---

# Audit Log

> Property-level audit rows for EF Core entity changes, plus explicit business events (PII reveals, cross-tenant access, denied requests), stored through EF Core in the saving transaction or through raw PostgreSQL or SQL Server storage.

## Orientation

Install `Headless.AuditLog` and exactly one storage package:

| Package | Use when |
|---|---|
| `Headless.AuditLog.Abstractions` | You need only the contracts, with no DI setup. Every other package references it. |
| `Headless.AuditLog` | Always. It holds `AddHeadlessAuditLog`, the options, and the storage options. |
| `Headless.AuditLog.Storage.PostgreSql.EntityFramework` | You use EF Core on PostgreSQL. It adds migration helpers for an append-only or partitioned table. |
| `Headless.AuditLog.Storage.SqlServer.EntityFramework` | You use EF Core on SQL Server. It adds the migration helper for an append-only table. |
| `Headless.AuditLog.Storage.EntityFramework` | You use EF Core on any other database. |
| `Headless.AuditLog.Storage.PostgreSql` | You want no EF dependency for audit storage, on PostgreSQL. |
| `Headless.AuditLog.Storage.SqlServer` | You want no EF dependency for audit storage, on SQL Server. |

Inject `IAuditLog<TContext>`, `IAuditLogWriter<TContext>`, and `IReadAuditLog<TContext>`. Never reference a provider type. Automatic capture of entity changes comes from `Headless.EntityFramework` (a `HeadlessDbContext`) with any of the storage packages. To audit authorization denials in an API, call `services.AddHeadlessAuthorizationDenialAudit<TContext>()` from `Headless.Api`.

## Agent Rules

- Configure capture in the EF model, not on the entity class: `modelBuilder.Entity<TEntity>().IsAudited()` opts in, `ExcludeFromAudit()` opts an entity or property out, and `IsAuditSensitive(...)` marks a property sensitive. The methods come from `Headless.EntityFramework.Primitives`, which `Headless.EntityFramework` references.
- Entity policy is tri-state. Explicit `IsAudited()` or `ExcludeFromAudit()` wins. An unconfigured entity follows `AuditLogOptions.AuditByDefault` (default `false`). An owned type follows its root owner. A derived type follows the nearest configured base unless it is configured itself.
- Property policy runs in this order: framework default exclusions, explicit `ExcludeFromAudit()`, then the `PropertyFilter` veto, and only then sensitive handling. A strategy passed to `IsAuditSensitive(...)` overrides `AuditLogOptions.SensitiveDataStrategy`.
- Properties of an EF complex type (`ComplexProperty(...)`, nested ones included) are recorded on the owning entity's row under a dotted path, such as `Shipping.City` or `Shipping.Geo.Latitude`. Configure them with `ExcludeFromAudit()` and `IsAuditSensitive(...)` on the `ComplexTypePropertyBuilder`, or on the `ComplexPropertyBuilder` for the whole complex property (`customer.ComplexProperty(c => c.Contact).ExcludeFromAudit()`). Any excluded ancestor excludes a member. The nearest sensitive marking, from the member outward, sets its strategy. `DefaultExcludedProperties` and `PropertyFilter` see the dotted path. Complex collections are not captured.
- Register once: `services.AddHeadlessAuditLog(setup => setup.Use...)` with exactly one `Use...` call. Put audit behavior in `setup.ConfigureOptions(...)` and table shape in `setup.ConfigureStorage(...)`.
- With EF storage, call the registration for the database the context runs on: `UsePostgreSqlEntityFramework<TContext>()`, `UseSqlServerEntityFramework<TContext>()`, or `UseEntityFramework<TContext>()` for any other database. Startup refuses a mismatch and names the right one. Also register the context, register a singleton `IDbContextFactory<TContext>` (`AddDbContextFactory`, `AddPooledDbContextFactory`, `AddHeadlessDbContext`, or `AddHeadlessDbContextPool`; all default to singleton), and call `modelBuilder.ConfigureHeadlessAuditLog(this)` in `OnModelCreating`. Startup fails when the call is missing, and refuses a scoped or transient factory with `InvalidServiceLifetimeException`. When additional `DbContext` types share the same audit table, register each with `setup.AddAuditContext<TOtherContext>()` alongside the primary `Use*EntityFramework<TPrimary>()` call and map `AuditLogEntry` with `ExcludeFromMigrations()` in the additional context.
- With raw storage, call `setup.UsePostgreSql()` or `setup.UseSqlServer()` to bind `Headless:AuditLog:Storage:PostgreSql` / `Headless:AuditLog:Storage:SqlServer` when present and fall back to the connection from `AddPostgreSqlSql` or `AddSqlServerSql`, or pass a connection string, `IConfiguration`, or delegate. Run `resources provision` to create the table. A host start only verifies it.
- Raw storage stores rows only. Automatic capture and the fluent policy need EF Core. Without EF Core, log explicit events.
- Use `IAuditLog<TContext>` for an explicit event that must commit or roll back with the caller's changes. When you hold an `IUnitOfWork` that `TContext` did not begin, such as in a hook or over a raw connection, pass it: `LogAsync(unitOfWork, request)`. See [Write in a unit of work you hold](#write-in-a-unit-of-work-you-hold). Never insert `AuditLogEntry` rows yourself. In an application with several contexts, pick the logger by `TContext`.
- Use `IAuditLogWriter<TContext>` for an event that must persist even though no `SaveChanges` follows, such as a denied request. It commits at once. On EF storage it needs `IDbContextFactory<TContext>`.
- Query history only through `IReadAuditLog<TContext>`. Page with the continuation token, never with offsets. See [Paging audit history](#paging-audit-history).
- Soft-delete transitions record `entity.soft_deleted` and `entity.restored`, not `entity.updated`.
- Keep `EntityFilter` and `PropertyFilter` pure and deterministic. Their results are cached per type and per `(Type, propertyName)`.
- `IpAddress` and `UserAgent` come from the registered `IAuditClientInfoProvider` whenever the writer leaves them `null`. `AddHeadless()` (`Headless.Api.ServiceDefaults`) registers one that reads the current request. A worker host without it records `null` unless `AuditLogWriteRequest` sets the values.
- Enforce retention by setting `AuditLogRetentionOptions.Window`. To delete rows from your own code, call `IAuditLogRetention<TContext>.PurgeAsync(olderThan, limit)`, never a `DELETE` of your own. Do not write a job that creates or drops the months of a partitioned table: the scheduled retention does both. To make the table append-only, set `AuditLogStorageOptions.AppendOnly = true` with raw storage, or call the database's `migrationBuilder.AddHeadless...AuditLogAppendOnly(...)` helper with EF storage. Never hand-write the trigger. See [Retention and append-only storage](#retention-and-append-only-storage).
- On PostgreSQL, when the application's login must not be able to delete audit rows by itself, use `PurgeAuthority = AuditLogPurgeAuthority.Owner`. See [Who may purge](#who-may-purge).
- A partitioned table has no default partition. The scheduled retention creates the months ahead, so run it at least monthly (`headless.retention`, or `dotnet MyApp.dll retention run`), or audited writes fail once the last partition's month ends. See [Monthly partitions (PostgreSQL)](#monthly-partitions-postgresql).
- On SQLite, replace the default composite key `(CreatedAt, Id)` with a key on `Id`, because SQLite cannot generate values for a composite key.
- Read `OldValues` and `NewValues` values as `JsonElement` after a round trip (`GetDecimal()`, `GetBoolean()`). Keys keep the captured property names, so `NewValues[ChangedFields[0]]` works. Enums are stored by camelCase name (`"active"`). The stored format ignores the host's JSON options. To reproduce the stored text, for example for an integrity hash, serialize with `AuditLogJson.SerializerOptions` (`Headless.AuditLog`).
- `CaptureErrorStrategy` defaults to `Continue`: a capture failure logs an error and the save proceeds. A failure for one entity skips that entity's row. A failure of the whole capture skips the batch. Configuration errors (`OptionsValidationException`, such as a property marked `Transform` without `SensitiveValueTransformer`) always abort the save regardless of strategy. Set `Throw` to abort the save on any capture failure.
- `MissingTransactionStrategy` defaults to `Continue`: when raw storage cannot join the caller's transaction, it writes on its own connection and logs a warning. Set `Throw` when rows for rolled-back work are unacceptable. EF storage ignores the setting. See [Transaction enrollment on raw storage](#transaction-enrollment-on-raw-storage).
- Count committed audit rows with the `headless.audit_log.rows.written` counter. Begin transactions through `IUnitOfWorkFactory`, not `db.Database.BeginTransactionAsync()`, or their rows are not counted. See [Metrics](#metrics).

## Core Concepts

### Two flavors of audit entry

1. **Automatic property-level entries.** A `SaveChanges` on an audited entity writes one row per changed entity with `OldValues`, `NewValues`, `ChangedFields`, and a `ChangeType` of `Created`, `Updated`, or `Deleted`. The action is `entity.created`, `entity.updated`, `entity.deleted`, `entity.soft_deleted`, or `entity.restored`. For `Updated`, capture compares each modified property's original and current values through its EF `ValueComparer` and omits properties whose value did not move, so full-entity updates (`DbContext.Update`, ASP.NET Core Identity's `UserManager.UpdateAsync`) on queried or previously saved entities record only changed columns and write no row when nothing changed. For a detached entity attached without a prior query or save on the current context (for example `DbContext.Update(detached)` or `Attach` plus `IsModified = true`), EF Core has no earlier values from the database, so capture records every modified non-excluded property in `ChangedFields` and `NewValues` (applying the same sensitive-data strategy to `NewValues`) and leaves `OldValues` `null` until that entity has been saved once on the context. Original values that the application sets on such an entity do not count as earlier values either.
2. **Explicit business events.** `IAuditLog<TContext>.LogAsync(request)` records an event with no entity change: a read, a PII reveal, cross-tenant access, a failure. You set every field through `AuditLogWriteRequest`, including `Action` (such as `"pii.revealed"` or `"report.downloaded"`) and an optional `Data` payload. The row has no `OldValues` and no `ChangeType`. `IAuditLogWriter<TContext>.WriteAsync(request)` records the same kind of row but commits it at once. See [Standalone writes](#standalone-writes).

### What gets captured

- **Actor.** `UserId`, `AccountId`, and `TenantId` from `ICurrentUser` and `ICurrentTenant` (automatic EF capture records a blank ambient tenant ID as `null`). `CorrelationId` from `ICorrelationIdProvider`: by default the business correlation ID inside a job run or a message consume, else the W3C trace ID. `IpAddress` and `UserAgent` from the request, else from `IAuditClientInfoProvider`, else `null`.
- **Entity.** `EntityType` is the full CLR type name. `EntityId` is a plain string for a single-column key and a JSON array for a composite key.
- **Change data.** `OldValues` and `NewValues` as `Dictionary<string, object?>`, and `ChangedFields` as `List<string>`.
- **Outcome.** `Success` and an optional `ErrorCode`.
- **Time.** Both explicit writers store `AuditLogWriteRequest.CreatedAt` in UTC. Leave it null to use `TimeProvider.GetUtcNow()`. For historical imports, use a trusted event time. It determines query order and retention eligibility. On a monthly partitioned PostgreSQL table, the partition for that UTC month must already exist.

### Sensitive data handling

A property marked `IsAuditSensitive()` gets a strategy at capture time:

| Strategy | Effect |
|---|---|
| `Redact` (default) | The value becomes `"***"`. The name still appears in `ChangedFields`. |
| `Exclude` | The property is omitted from `OldValues`, `NewValues`, and `ChangedFields`. |
| `Transform` | The value passes through `AuditLogOptions.SensitiveValueTransformer` (hash, mask, tokenize). The transformer receives a `SensitiveValueContext` (`EntityType`, `PropertyName`, `PropertyClrType`, `Value`) and must be pure and synchronous. Startup validation fails when `Transform` is in effect and no transformer is set. When the transformer throws, the value becomes `"***"` and a warning names the entity, property, and exception type; the exception itself is not logged, because its message can contain the value. |

An explicitly excluded property or a `PropertyFilter` veto is never treated as sensitive, because exclusion runs first.

For explicit events, register the JSON names to protect with `setup.ConfigureOptions(o => o.SensitiveDataKeys.Add("email"))`. EF model annotations do not apply to `Data`. Both writers match whole names ignoring case at every depth, including objects in arrays. A match applies the strategy to the entire value. JSON embedded in a string stays opaque.

With any keys configured, the writer snapshots `Data` in the audit JSON format before enrichment. For `Transform`, the callback receives the matched `JsonElement` (including JSON null), the original property name, and the request's `EntityType` or, when absent, its `Action`. Return a safe replacement. A thrown exception aborts the explicit write. With no keys configured, the payload passes through unchanged.

**Verify:** log an event containing a nested `Email` and a sibling `EmailCount`. With the rule above and the default strategy, read back `"***"` for `Email` and the original number for `EmailCount`.

### Testing audit coverage

`model.GetAuditPolicies(options)` and `entityType.GetAuditPolicy(options)` (`Headless.EntityFramework.Primitives`, namespace `Microsoft.EntityFrameworkCore`) return the resolved policy from a built model. Capture uses the same rules, so a test asserts what a save records. Pass the `AuditLogOptions` the host resolves:

```csharp
var options = host.Services.GetRequiredService<IOptions<AuditLogOptions>>().Value;

db.Model.GetAuditPolicies(options)
    .Where(p => p.ConfiguredIsAudited is null)
    .Should().BeEmpty("every entity needs an explicit IsAudited() or ExcludeFromAudit()");
```

- `AuditEntityPolicy.IsAudited` is the effective answer: the explicit configuration on the type or its nearest base, else `AuditByDefault`, unless `EntityFilter` vetoes it. `ConfiguredIsAudited` is the explicit part alone, `null` when unconfigured. `GetAuditPolicies` returns one policy per entity type, owned types included.
- `AuditEntityPolicy.PolicyEntityType` is the type whose configuration decides: the entity itself, or the root owner for an owned type. At save time an owned entry follows its runtime owner, so a derived owner's override shows on the derived owner's policy.
- `AuditPropertyPolicy.Path` is the recorded name: the property name, or the dotted path for a complex type's property. `Properties` lists the entity's own properties, then its complex types' properties depth first.
- `AuditPropertyPolicy.IsSensitive`, `SensitiveDataStrategy` (effective, `null` when not sensitive), and `IsCaptured` (`false` for an explicit exclusion, a default exclusion, a `PropertyFilter` veto, or an unconfigured shadow property). A sensitive property with the `Exclude` strategy is captured but records no value.

### Scope and unit-of-work

With EF storage, audit rows join the same `DbContext` and commit in the same transaction as the entity changes. A rollback removes both. When every row's entity id is known at capture (client-assigned keys, updates, deletes), the rows save in the same `SaveChanges` call. Rows for store-generated keys save in a second call after the key exists. The `SaveChanges` return value never counts audit rows.

A save with `acceptAllChangesOnSuccess: false` records the generated key too. As in plain EF Core, the entity itself keeps its default key until you accept the changes, so read the key from its entry: `db.Entry(order).Property(x => x.Id).CurrentValue`. When you roll back and repeat such a save, its audit rows record the keys of the repeated save.

With raw storage, atomicity depends on joining the caller's transaction. See the next section.

### Write in a unit of work you hold

`IAuditLog<TContext>.LogAsync(unitOfWork, request, ct)` writes the row in the transaction of the unit you pass, on EF, PostgreSQL, and SQL Server storage alike. The row is written before the call returns, with no `SaveChanges`, and it commits or rolls back with the unit.

```csharp
await unitOfWorkFactory.RunAsync(connection, async (unit, ct) =>
{
    // ... your own commands on the connection
    await auditLog.LogAsync(unit, new AuditLogWriteRequest { Action = "import.completed" }, ct);
}, ct);
```

- The unit can come from `RunAsync(db, …)`, from `RunAsync(connection, …)`, or from a framework callback such as `ITabularImportExecutionHook.OnCompletingAsync`. It must run on the database that holds the audit table.
- The call throws `InvalidOperationException` and writes nothing when the unit is not active, has no relational transaction, or runs on another database. EF storage also refuses a `TContext` whose options supply a connection the context owns: configure a connection string, a data source, or `contextOwnsConnection: false`. `MissingTransactionStrategy` does not apply.
- On EF storage the row goes through a context of its own from `IDbContextFactory<TContext>`. The scope's `TContext` is not saved, and its pending changes stay pending. Enrichers run as usual.
- A `TContext` with `EnableRetryOnFailure` works. A transient fault is not retried inside the call. It reaches the code that runs the unit, which replays the whole unit or fails.
- A `RunAsync` block that replays writes the row again in its new transaction, so the row exists once. On a unit from `Enlist(…)`, whose transaction someone else commits, the call also calls `unitOfWork.PreventRetry()`.
- With `IsEnabled = false` the call does nothing.

### Transaction enrollment on raw storage

PostgreSQL and SQL Server storage write with their own SQL. To commit with the caller, they join the context's current connection and transaction, which `Headless.EntityFramework` exposes.

| Write | Transaction it joins | When there is none |
|---|---|---|
| Automatic entries from a `HeadlessDbContext` save | The saving context's transaction. The save begins one when the caller has none, so a plain `SaveChangesAsync()` is atomic. | Only when `Headless.EntityFramework` is not registered or the context's connection uses another driver (another engine, or a connection wrapped by a profiler). |
| `IAuditLog<TContext>.LogAsync(request)` | The transaction of the scope's `TContext`. The row is written immediately inside it. | Whenever the caller has not begun a transaction or unit of work on that context, or `TContext` is not registered. |
| `IAuditLog<TContext>.LogAsync(unitOfWork, request)` | The transaction of the unit you pass. | Throws. `MissingTransactionStrategy` does not apply. |
| `IAuditLogWriter<TContext>.WriteAsync` | None. It always commits on its own connection. | Not applicable. `MissingTransactionStrategy` does not apply. |

`AuditLogOptions.MissingTransactionStrategy` decides what happens with no transaction to join:

| Strategy | Behavior |
|---|---|
| `Continue` (default) | Writes on a separate connection and commits at once. Logs `AuditLogProviderMissingAmbientTransaction` once per context type, or `AuditLogProviderMismatch` once per connection type. A later failure in the caller's work leaves the audit rows in place. |
| `Throw` | Throws `InvalidOperationException` before any row is written. A `SaveChanges` fails and commits nothing. A `LogAsync` call fails and the caller decides. |

- With `Throw`, startup fails when `Headless.EntityFramework` is not registered, because every write would throw. A driver mismatch throws on the first write.
- With `Throw`, call `LogAsync` inside a transaction or unit of work on the context, such as `IUnitOfWorkFactory.RunAsync(db, …)` or after `db.Database.BeginTransactionAsync()`.
- A row `LogAsync` writes inside a transaction is invisible to other connections until the caller commits, and it is gone after a rollback.
- A `TransactionScope` is not a transaction on the context. With only a scope open, `Continue` commits the row at once, and the row stays when the scope rolls back. `Throw` throws.

Choose by what the trail must guarantee:

- **Rows only for committed work.** Use EF storage, or raw storage with `MissingTransactionStrategy.Throw`.
- **An event recorded even when the caller's work fails or never saves** (a denied request, a failed attempt). Use `IAuditLogWriter<TContext>`.
- **Row-change history only.** Database-level history (SQL Server temporal tables, PostgreSQL triggers) is always atomic but cannot record reads or denied requests.

### Paging audit history

`IReadAuditLog<TContext>.QueryAsync` returns one `ContinuationPage<AuditLogEntryData>` (`Headless.Primitives`). Entries sort by `CreatedAt`, then `Id`, in `AuditLogQuery.Direction`: `NewestFirst` (default) or `OldestFirst`. The `Id` tie-break means no entry is skipped or repeated at a page boundary. `Size` defaults to 100. The page's `ContinuationToken` is `null` when no further entries match. There is no count query.

```csharp
string? token = null;

do
{
    var page = await readAuditLog.QueryAsync(
        new AuditLogQuery
        {
            TenantId = tenantId,
            Action = "authorization.forbidden",
            Size = 100,
            ContinuationToken = token,
        },
        ct
    );

    Render(page.Items);
    token = page.ContinuationToken;
} while (token is not null);
```

- Send a token with the same filters and `Direction` that produced it. The token holds only a position, so a changed filter returns entries after that position under the new filter.
- Treat the token as opaque. It stays valid across providers and process restarts.
- Entries written during a walk appear only when they sort after the current position: at the end of an `OldestFirst` walk, and with `NewestFirst` only when you restart from the first page.
- `QueryAsync` throws `ArgumentException` for a token it did not issue, an undefined `Direction`, both `Action` and `ActionPrefix` set, or an empty `ActionPrefix`. It throws `ArgumentOutOfRangeException` when `Size` is less than 1 or equal to `int.MaxValue`.
- Filters: `Action`, `EntityType`, `EntityId`, `UserId` (the actor), `AccountId`, `TenantId`, `CorrelationId`, `From` (inclusive), and `To` (exclusive). Each common filter has an index ending in `(CreatedAt, Id)`, so a filtered page seeks instead of scanning.
- `ActionPrefix` matches every action that starts with the text, such as `"authorization."`. `%`, `_`, `[`, and `\` in it match themselves. Case sensitivity follows the database's `LIKE`: case-sensitive on PostgreSQL, the column collation on SQL Server (both the same as `Action`), and ASCII case-insensitive on SQLite (unlike `Action`). A prefix reads a range of the tenant-and-action index and sorts the matches, so filter by `TenantId` and a narrow `From`/`To`. On PostgreSQL the index serves the prefix only under the `C` collation.

### Standalone writes

`IAuditLogWriter<TContext>.WriteAsync` records an explicit event and commits it in its own transaction before it returns. Use it when the request ends without a `SaveChanges`, such as an authorization denial or a read-only request that must leave a trail. The row survives a later rollback of the caller's work.

- EF storage writes through a new context from `IDbContextFactory<TContext>`. The caller's scoped context and its pending changes are untouched.
- Raw storage writes on its own connection.
- `WriteAsync` does nothing when `AuditLogOptions.IsEnabled` is `false`.

### Authorization denial entries

`services.AddHeadlessAuthorizationDenialAudit<TContext>()` (`Headless.Api`) writes one row through `IAuditLogWriter<TContext>` each time the authorization middleware challenges or forbids a request. Register audit log storage too, because the writer comes from it.

| Field | Value |
|---|---|
| `Action` | `authorization.challenged` (no or rejected authentication, usually 401) or `authorization.forbidden` (authenticated, a requirement failed, usually 403). |
| `Success` | `false` |
| `UserId`, `AccountId`, `TenantId`, `CorrelationId` | From `ICurrentUser`, `ICurrentTenant`, and `ICorrelationIdProvider`. `UserId` is empty for an unauthenticated caller. |
| `NewValues` | `method` (HTTP method), `route` (the route template, such as `/orders/{id}`, never the request path), and `policies` (the named policies on the endpoint, empty for the default policy). |

- The request body, query string, headers, and raw path are never recorded.
- The row commits before the 401 or 403 response is written. A client disconnect does not cancel the write.
- A failed write logs `AuthorizationDenialAuditWriteFailed` as an error. The denial response proceeds unchanged.
- The registration decorates `IPolicyEvaluator`, so your own `IAuthorizationMiddlewareResultHandler` works in any registration order. An `IPolicyEvaluator` you register after it replaces it and stops the audit.
- Every denial returned by `IPolicyEvaluator.AuthorizeAsync` is audited, including a call your own code makes. To check a policy without recording a denial, call `IAuthorizationService.AuthorizeAsync`.
- Every audited denial costs one insert and commit, including anonymous traffic. Put rate limiting ahead of authorization on endpoints that attract scanners or credential stuffing.
- A denial from MVC's `AuthorizeFilter`, such as one added with `options.Filters.Add(new AuthorizeFilter(policy))`, is audited, because the filter evaluates through `IPolicyEvaluator` too.
- A denial that never goes through `IPolicyEvaluator` is not audited: a `Results.Forbid()` or `Forbid()` returned by an endpoint, or a failed `IAuthorizationService.AuthorizeAsync` call your code makes.

Query denials with `new AuditLogQuery { TenantId = tenantId, Action = "authorization.forbidden" }`, or both kinds with `ActionPrefix = "authorization."`.

**Verify:** in an integration test, send a request that fails a policy, assert a 403, then assert that `IReadAuditLog<TContext>.QueryAsync(new AuditLogQuery { Action = "authorization.forbidden" })` returns one entry with the endpoint's route.

### Field length limits

Every provider truncates string fields to the column limit before it writes, with no error: `Action` 256, `EntityType` 512, `EntityId` 256, `UserId`, `AccountId`, and `TenantId` 128, `CorrelationId` 200, `UserAgent` 512, `IpAddress` 45.

### Retention and append-only storage

`IAuditLogRetention<TContext>.PurgeAsync(olderThan, limit, ct)` deletes up to `limit` entries whose `CreatedAt` is more than `olderThan` before the registered `TimeProvider`'s now, oldest first, in one transaction, returns the count, emits `headless.audit_log.rows.purged` (`{row}`, tagged with `headless.audit_log.storage`) on the `Headless.AuditLog` meter, and writes a count-only Information log when rows are deleted. A non-positive `olderThan` or `limit` throws `ArgumentOutOfRangeException`. Every storage package registers it.

For scheduled retention without writing a custom job wrapper, configure `AuditLogRetentionOptions` (`Headless:AuditLog:Retention`) through `setup.ConfigureRetention()` (canonical section), `ConfigureRetention(IConfiguration)`, `ConfigureRetention(Action<AuditLogRetentionOptions>)`, or `ConfigureRetention(Action<AuditLogRetentionOptions, IServiceProvider>)`:

| `AuditLogRetentionOptions` | Default | Range / Rules |
| --- | --- | --- |
| `Window` | `null` (disabled) | Positive, up to `36,500` days. Must be `>= AuditLogStorageOptions.MinimumRetention` when both are set, or startup validation fails. When `AuditLogPurgeAuthority.Owner` purges the rows of a table that is not partitioned, add a clock-skew buffer above `MinimumRetention`, because the purge cutoff uses `TimeProvider` while the database function checks `pg_catalog.now()`. A partitioned table needs no buffer: see `DropExpiredAsync` under [Monthly partitions](#monthly-partitions-postgresql). |
| `BatchSize` | `500` | `1..4_000` |
| `MaxBatchesPerRun` | `20` | `1..1_000` |
| `MaxRunDuration` | 30 seconds | `(0, 10m]` |

`AddHeadlessAuditLog` registers the `IRetentionTarget` named `audit_log`. It stays disabled while `Window` is `null` so compliance data is never deleted unless explicitly opted in. When `Window` is configured, `headless.retention` (with `Headless.Jobs`) or `dotnet MyApp.dll retention run --target audit_log` drains expired rows in bounded batches through the primary configured storage's `IAuditLogRetention<TContext>`. On a table [partitioned by month](#monthly-partitions-postgresql) it drops the expired months instead and deletes no single row, so the three batch options do not apply.

An append-only table refuses every change to a written row except that purge:

| Statement | PostgreSQL | SQL Server |
| --- | --- | --- |
| `UPDATE` | refused (`42501`, `insufficient_privilege`) | refused (`THROW 50000`) |
| `DELETE` | refused, except the purge | refused, except the purge |
| `TRUNCATE` | refused, on the table and on each partition | not covered: SQL Server fires no trigger on `TRUNCATE`. Deny `ALTER` on the table to the application login. |

| Storage | Switch | Applied by |
| --- | --- | --- |
| `UsePostgreSql`, `UseSqlServer` | `AuditLogStorageOptions.AppendOnly = true` (default `false`) | `resources provision` |
| `UsePostgreSqlEntityFramework`, `UseSqlServerEntityFramework` | `migrationBuilder.AddHeadlessPostgreSqlAuditLogAppendOnly(...)` or `migrationBuilder.AddHeadlessSqlServerAuditLogAppendOnly(...)` | the application's migrations |

- Both paths emit the same SQL. Do not copy the trigger into a migration by hand.
- EF storage rejects `AppendOnly`, `Partitioning`, and `MinimumRetention` at startup. The migration helpers take their place.
- Each helper names its database, so one project can reference both EF packages. A helper throws `NotSupportedException` in a migration for another database. Calling an `Add...` helper again in a later migration is safe. Pass `table:` and `schema:` when `TableName` or `Schema` is set. The helpers live in namespace `Microsoft.EntityFrameworkCore.Migrations`.
- Turning `AppendOnly` on later adds the trigger at the next `resources provision`. Turning it off leaves the trigger in place until you drop it: `{table}_append_only` and `{table}_append_only_truncate` with function `{schema}.{table}_append_only` on PostgreSQL, `TR_{Table}_AppendOnly` on SQL Server. In a migration, `DropHeadlessPostgreSqlAuditLogAppendOnly(...)` or `DropHeadlessSqlServerAuditLogAppendOnly(...)` removes them.

```csharp
// EF storage: in the migration, after the table exists. On SQL Server use
// AddHeadlessSqlServerAuditLogAppendOnly and DropHeadlessSqlServerAuditLogAppendOnly.
protected override void Up(MigrationBuilder migrationBuilder)
{
    migrationBuilder.AddHeadlessPostgreSqlAuditLogAppendOnly(); // schema "headless", the conventional table name
}

protected override void Down(MigrationBuilder migrationBuilder)
{
    migrationBuilder.DropHeadlessPostgreSqlAuditLogAppendOnly();
}
```

**Verify:** run `UPDATE` on one audit row as the application login and expect the error above. Then call `PurgeAsync` with a short `olderThan` in a test database and expect a positive count.

#### Who may purge

`AuditLogStorageOptions.PurgeAuthority` decides what the trigger lets through:

| `PurgeAuthority` | The trigger passes a `DELETE` when | Stops |
| --- | --- | --- |
| `SessionSetting` (default) | the session setting `headless.audit_log_purge` is on. The purge sets it for its own transaction and clears it before it commits. | application code and accidental statements. Any login that can run arbitrary SQL can set the same setting. |
| `Owner` (PostgreSQL only) | the setting is on **and** the deleting role holds the table owner's rights | every login without those rights. Such a login purges only by calling `{schema}.{table}_purge(cutoff, limit)`. |

With `Owner`, the purge function is `SECURITY DEFINER`, owned by whoever provisioned it, and closed to `PUBLIC`. `IAuditLogRetention<TContext>` calls it. Grant it to the login that runs the retention, and to no other:

```sql
GRANT EXECUTE ON FUNCTION "headless"."audit_log_entries_purge" TO app_login;
```

`MinimumRetention` compiles a floor into the function: a cutoff newer than the server's `now()` minus that period is refused with `42501`. Set it when the application login runs the retention, so a compromised login can delete only entries already past the floor.

```csharp
// Raw PostgreSQL storage
setup.ConfigureStorage(options =>
{
    options.AppendOnly = true;
    options.PurgeAuthority = AuditLogPurgeAuthority.Owner;
    options.MinimumRetention = TimeSpan.FromDays(365);
});

// EF storage: the migration installs the function, and the option tells the retention to call it
migrationBuilder.AddHeadlessPostgreSqlAuditLogAppendOnly(
    purgeAuthority: AuditLogPurgeAuthority.Owner,
    minimumRetention: TimeSpan.FromDays(365)
);
setup.ConfigureStorage(options => options.PurgeAuthority = AuditLogPurgeAuthority.Owner);
```

- `Owner` matters only when the application's login is not the table's owner. Provision or migrate with the owner login, and run the host with another.
- On raw PostgreSQL storage, `Owner` needs `AppendOnly`. Turning `Owner` off later leaves the owner check in place, so the retention's own `DELETE` is refused for a non-owner login until you replace the trigger function by hand.
- Changing `MinimumRetention` after `resources provision` fails verification with a checksum mismatch. With EF storage, call the helper again in a new migration.
- A role with the owner's rights, a superuser included, passes the check.
- SQL Server has no equivalent. Its options validation and its migration helper refuse `Owner`.

#### Monthly partitions (PostgreSQL)

A partitioned table keeps one range partition per calendar month of `created_at`, in UTC, named `{table}_YYYY_MM`. Retention then drops a whole month instead of deleting rows, which leaves no dead tuples and no index bloat.

| Storage | Switch | Creates |
| --- | --- | --- |
| `UsePostgreSql` | `AuditLogStorageOptions.Partitioning = AuditLogPartitioning.Monthly` | the partitioned table, the partition functions, and the partitions, all through `resources provision` |
| `UsePostgreSqlEntityFramework` | `migrationBuilder.AddHeadlessPostgreSqlAuditLogPartitions(...)` in the migration that creates the table | the partitioned table from the scaffolded `CreateTable`, the same functions, and partitions from the current month through `monthsAhead` months ahead (default 3) |

With `UsePostgreSql`, `resources provision` creates the partitions as a resource of kind `AuditLogPartitions` (`SetupAuditLogPostgreSql.PartitionsResourceKind`), so `resources provision -k AuditLogPartitions` creates only the missing months.

```csharp
// Raw PostgreSQL storage
setup.ConfigureStorage(options =>
{
    options.Partitioning = AuditLogPartitioning.Monthly;
    options.PartitionMonthsAhead = 6; // default 3, range 0 to 120
});

// EF storage: in Up, after the scaffolded CreateTable and CreateIndex calls of the audit table, left as scaffolded.
migrationBuilder.AddHeadlessPostgreSqlAuditLogPartitions(monthsAhead: 6);
migrationBuilder.AddHeadlessPostgreSqlAuditLogAppendOnly();
migrationBuilder.Sql(PostgreSqlAuditLogPartitionFunctions.GrantExecuteStatement("app_login"));

// In Down, before the scaffolded DropTable.
migrationBuilder.DropHeadlessPostgreSqlAuditLogAppendOnly();
migrationBuilder.DropHeadlessPostgreSqlAuditLogPartitions();
```

The framework keeps the partitions from then on. Your application writes no job for it:

| When | Raw storage | EF storage |
| --- | --- | --- |
| Deployment | `resources provision` creates the missing months | the `seed` step creates them, after the migrations |
| Every [retention run](utilities.md#operational-retention) | the target `audit_log.partitions` creates the missing months | the same |
| Every retention run with `Window` set | the target `audit_log` drops the expired months | the same |

```csharp
setup.ConfigureStorage(options => options.PartitionMonthsAhead = 6);
setup.ConfigureRetention(options => options.Window = TimeSpan.FromDays(730)); // leave it out to drop nothing
```

- **Something must run the retention.** `Headless.Jobs` runs it hourly as `headless.retention`. Without `AddHeadlessJobs`, or with `EnableRetentionJob = false`, run `dotnet MyApp.dll retention run` from an external scheduler at least once a month.
- **Creating months needs no `Window`.** `audit_log.partitions` is a target of its own and runs first, so a disabled, refused, or failed drop never stops it. It deletes nothing. It is `Disabled` on raw storage that is not partitioned.
- **EF storage asks the database.** No option tells it whether the migration partitioned the table, so the target is always `Enabled` and each run reads the catalog. It leaves alone, without an error, a table that is not partitioned, does not exist, or was partitioned without `AddHeadlessPostgreSqlAuditLogPartitions(...)`. The row purge still applies to those tables.
- **`Window` drops whole months.** An entry can outlive the window by up to a month and an hour. A month that holds one day inside the window keeps all its rows.
- **The `seed` step on EF storage.** `UsePostgreSqlEntityFramework<TContext>()` registers a seeder named `AuditLogPartitions` (`SetupAuditLogPostgreSqlEntityFramework.PartitionsSeederName`). `seed verify` reports it `Current` when every month exists or the table is not partitioned, `Stale` when one is missing, and `Unknown` when the table does not exist. A seeder that writes audited rows names it, so the months exist first:

```csharp
public IEnumerable<ISeeder> DependsOn(IReadOnlyList<ISeeder> seeders) =>
    seeders.Where(s => s.Name == SetupAuditLogPostgreSqlEntityFramework.PartitionsSeederName);
```

**Upgrading an application that keeps the partitions with a job of its own:**

- Grant the login that runs the retention and the `seed` step `EXECUTE` on both partition functions, as under **Least privilege** below. Creation is on by default, so without the grant `audit_log.partitions` fails every run with `42501`, and so does the `seed` step.
- Delete your job. Set `Window` to the period it passed to `DropExpiredAsync`. Keeping the job is safe too: a second call finds nothing to do.
- `Window` used to delete rows of a partitioned table one by one. It now drops whole months. Call `PurgeAsync` from your own job when you must delete single rows at the exact period.

`IAuditLogPartitions<TContext>` exposes the same two operations for a test that moves the clock, or a host where nothing runs the retention:

- **Partition horizon health check.** Register `healthChecks.AddPostgreSqlAuditLogPartitions()` (raw storage) or `healthChecks.AddPostgreSqlAuditLogPartitions<TContext>()` (EF storage) to monitor the monthly partition horizon on `pg_inherits` and `pg_class`. It reports `Healthy` when the current month and the configured months ahead exist (with a 24-hour rollover grace window on the first day of a month when the next month is not yet required), `Degraded` when future months are missing or when the current month is missing while a `DEFAULT` partition exists, and `Unhealthy` (or the configured `failureStatus`) when the current month is missing without a `DEFAULT` partition.
- **EF write-failure critical log.** `UsePostgreSqlEntityFramework<TContext>()` automatically registers a `SaveChangesInterceptor` that emits a `LogLevel.Critical` log entry (`EventName = "AuditWriteFailed"`) whenever `SaveChanges` fails with a `PostgresException` targeting the configured audit table or one of its partitions (for example `23514` from a missing monthly partition or `42501` from the append-only trigger), before the exception propagates.
- **No default partition.** A row whose `created_at` falls in no partition fails its insert with `23514`. With EF storage that fails the `SaveChanges` that produced it. Keep the horizon at one month or more, and run the retention.
- **Testing with a fake clock.** Set `HeadlessTestServer<TProgram>.InitialTimeProvider` before starting the host. Raw PostgreSQL provisioning creates partitions for that clock. EF migrations create the initial months on PostgreSQL's real clock. After migrating, run the `seed` step or call `IAuditLogPartitions<TContext>.EnsureAsync` before the first audited save if the fake month is outside that range. On either path, call it again after advancing beyond the provisioned months.
- **`EnsureAsync`** returns how many partitions it created. A second call returns 0. It measures the current month by the registered `TimeProvider`. On an append-only table it also adds the `TRUNCATE` guard to every partition that lacks one.
- **`DropExpiredAsync(olderThan)`** drops every partition whose whole range ended more than `olderThan` plus one hour ago and returns the count. A month with one day still inside the period stays. The hour absorbs clock skew: the cutoff follows `TimeProvider` and `MinimumRetention` follows the server's clock, so a period equal to `MinimumRetention` is accepted while the application's clock is less than an hour ahead. `PurgeAsync` still deletes single rows on a partitioned table.
- **Least privilege.** Both members call `SECURITY DEFINER` functions closed to `PUBLIC`: `{schema}.{table}_ensure_partitions(from, months_ahead)` and `{schema}.{table}_drop_partitions(cutoff)`. A login with no DDL rights keeps the partitions once granted `EXECUTE`. `PostgreSqlAuditLogPartitionFunctions.GrantExecuteStatement(role, table, schema)` (`Headless.AuditLog.Storage.PostgreSql`) returns that grant for both functions. Run it as their owner in a migration or a deploy step. The framework runs it for nobody. `MinimumRetention` (or the helper's `minimumRetention:`) puts the same floor under the drop function.
- **Locks.** Creating or dropping a partition takes an `ACCESS EXCLUSIVE` lock on the table briefly. Both functions set `lock_timeout` to 5 seconds, so a call blocked by a long transaction fails with `55P03` instead of queueing writers. The next retention run repeats the work. On EF storage, a context with a retrying execution strategy (`EnableRetryOnFailure`) first repeats the call as often as that strategy allows, because Npgsql counts `55P03` as transient.
- **Backups.** `pg_dump` holds a lock on every table it dumps until it ends, so creating or dropping a month during a backup can fail with `55P03`. The framework adds no retry of its own, because the hourly run repeats the work. Set `JobsRetentionOptions.ScheduleCron` to hours clear of a long backup to avoid the failed runs.
- **Raw storage.** `resources provision` tops the horizon up on every release, as `EnsureAsync` does. A starting host checks that the current month has a partition and holds the `warmup` readiness check `Unhealthy` until it does. Changing `PartitionMonthsAhead` needs no migration. `EnsureAsync` and `DropExpiredAsync` throw `InvalidOperationException` when `Partitioning` is `None`.
- **EF storage.** The helper turns the scaffolded `CreateTable` in the same migration into a partitioned table. It keeps the scaffolded primary key, unique constraints, foreign keys, and any columns, defaults, check constraints, and comments you added to `AuditLogEntry`. The scaffolded `CreateIndex` calls then run against it. Call it before `AddHeadlessPostgreSqlAuditLogAppendOnly`, and `DropHeadlessPostgreSqlAuditLogPartitions` in `Down`. The table name must leave room for a `_template` suffix within 63 characters. On PostgreSQL 16, an insert aimed at one partition directly must supply `id`. Inserts through the audit table, which is how the store writes, always get one.
- **Later migrations.** PostgreSQL cannot partition an existing table. In a migration that does not create the table, the helper installs the functions only, and fails with `55000` (installing nothing) when the table is not partitioned.
- **Idempotent scripts.** The helpers' statements also work inside `dotnet ef migrations script --idempotent`.
- **Existing tables.** On raw storage, turning `Partitioning` on for a table that exists fails verification with a checksum mismatch. Move the rows by hand, or start with a new table name.
- SQL Server partitioning is not provided. Its options validation refuses `Partitioning`, and no `IAuditLogPartitions<TContext>` is registered.

**Verify:** on raw storage, `dotnet app.dll resources verify` reports the `AuditLogPartitions` resource `Ok`. On either storage, a test that calls `EnsureAsync` twice gets 0 from the second call.

### Metrics

Every storage records the rows it committed under the `Headless.AuditLog` meter (`AuditLogDiagnostics.MeterName`). Subscribe with `metrics.AddAuditLogInstrumentation()` (namespace `OpenTelemetry.Metrics`), or with `AddMeter` and the constant. `builder.AddHeadless()` with `OpenTelemetry.Enabled` already subscribes to every `Headless.*` meter. Nothing is recorded until something subscribes.

| Instrument | Kind | Unit | Attributes | Meaning |
| --- | --- | --- | --- | --- |
| `headless.audit_log.rows.written` | Counter | `{row}` | `headless.audit_log.storage` (`postgresql`, `sqlserver`, `entity_framework`) | Audit rows whose transaction committed: automatic entity rows, `LogAsync` events, and `WriteAsync` events alike. |

A row counts when its transaction commits, never when it is written, so a rollback adds nothing:

- A write that commits on its own counts at once: `IAuditLogWriter<TContext>.WriteAsync`, a `MissingTransactionStrategy.Continue` fallback, and a save with no transaction open.
- A write inside a unit of work counts when the unit commits. This covers `IUnitOfWorkFactory.RunAsync(db, …)`, a unit from `Enlist(db, transaction)`, any unit you pass to `LogAsync(unitOfWork, request)` (one over a raw connection included), and the transaction a `HeadlessDbContext` save begins for itself.
- A write inside a transaction you began without a unit of work, such as `db.Database.BeginTransactionAsync()`, is not counted, because nothing reports that commit. To count those rows, run the work in `IUnitOfWorkFactory.RunAsync(db, …)` instead.
- With EF storage, a `LogAsync(request)` row counts when the `SaveChanges` that writes it commits. A row the caller never saves is never counted.

No measurement carries a user id, a tenant id, an action, or an entity key. For per-tenant or per-action numbers, query the table through `IReadAuditLog<TContext>`.

**Verify:** run the host with `metrics.AddAuditLogInstrumentation()` and the console or OTLP exporter, call `IAuditLogWriter<TContext>.WriteAsync` once, and read one `headless.audit_log.rows.written` point of `1` with your storage's `headless.audit_log.storage` value. In a test, record the meter with `TelemetryRecorder(AuditLogDiagnostics.MeterName)` from `Headless.Testing`, log two events inside `IUnitOfWorkFactory.RunAsync(db, …)`, and assert that the counter sums to `2` after the call returns.

### Schema setup

Raw storage contributes the table, its indexes, and, when enabled, the append-only trigger, the owner purge function, and the partition functions, as schema steps. Run `resources provision` (or `deploy`) in the deployment to create them. A host start only verifies them and fails when a step is missing. See [Resource provisioning](utilities.md#resource-provisioning) and the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts).

- `JsonColumnType`, `CreatedAtColumnType`, `Partitioning`, and `MinimumRetention` shape the DDL. Changing one after `resources provision` fails startup with a checksum mismatch.
- A configured `TableName` is part of the step's history id, so a second table gets its own steps.
- When a migration tool owns the schema, run `resources provision` anyway. Every step is idempotent, so it only records history for objects that already exist.

| Step | PostgreSQL | SQL Server |
| --- | --- | --- |
| `1` | Create the table. | Create the table. |
| `2` | Create the read indexes. | Create the read indexes. |
| `3` | Append-only trigger, when `AppendOnly` is on. | Append-only trigger, when `AppendOnly` is on. |
| `4` | Owner purge function, when `PurgeAuthority` is `Owner`. | Widen `CorrelationId` to 200 characters. It drops `IX_{table}_Correlation`, widens the column, and recreates the index with the same name and columns. |
| `5` | Partition functions, when `Partitioning` is `Monthly`. | |
| `6` | Widen `correlation_id` to 200 characters. A catalog-only change that reaches every partition. | |
| `7` | Update `{table}_ensure_partitions` to verify attachment through `pg_inherits`, when `Partitioning` is `Monthly`. | |
| `8` | Update the append-only trigger function to emit `SCHEMA` and `TABLE` error metadata, when `AppendOnly` is on. | |
| `9` | Update the owner append-only trigger function to emit `SCHEMA` and `TABLE` error metadata, when `PurgeAuthority` is `Owner`. | |

**Upgrade from a release with a 128-character `CorrelationId`:** run `resources provision` (or `deploy`) before the new build starts. It applies only the widening step (`6` on PostgreSQL, `4` on SQL Server). A new host started first fails with `ResourceProvisioningException`: `Steps 6 of AuditLog are not applied` (`4` on SQL Server), naming `resources provision`. A configured `TableName` joins the feature id in that message. Hosts of the earlier build keep starting after the step runs, because they report the new history row as unknown, never as a failure. On SQL Server the step rebuilds the correlation index, so run it in a quiet window on a large table. On PostgreSQL deployments with `Partitioning.Monthly`, `AppendOnly`, or `PurgeAuthority.Owner`, `resources provision` also applies steps `7`, `8`, and `9` before the new build starts.

## Choosing a Provider

| | EF Core | PostgreSql | SqlServer |
|---|---|---|---|
| **Use when** | You use EF Core and want rows to commit with the entity changes, with migrations managing the table. | You are on PostgreSQL and want no EF dependency for audit storage, or native `jsonb` columns. | You are on SQL Server and want no EF dependency for audit storage. |
| **Atomicity** | Always: same `DbContext`, same transaction. | When the saving context uses Npgsql. `IAuditLog` only inside a caller transaction. Otherwise a separate connection, or an exception under `MissingTransactionStrategy.Throw`. | When the saving context uses SqlClient. Same rules as PostgreSql. |
| **Schema** | EF migrations. | `resources provision`. | `resources provision`. |
| **JSON columns** | String columns by default. Opt into `jsonb` or `json` with `AuditLogJsonColumnType`. | `jsonb` by default. `Json` accepted. `NvarcharMax` rejected. | `nvarchar(max)` only. |
| **Change capture** | With `Headless.EntityFramework`. | With `Headless.EntityFramework`, or explicit events only. | Same as PostgreSql. |
| **Extra columns** | Yes, through `IAuditLogEntryEnricher`. | No. The table is fixed. | No. The table is fixed. |
| **Append-only, owner purge, partitions** | Through the database's EF package and migration helpers. | `AppendOnly`, `PurgeAuthority.Owner`, `Partitioning.Monthly`. | `AppendOnly` only. |

---

## Headless.AuditLog.Abstractions

The audit log contracts. It registers no services.

### API and behavior

- `IAuditLog<TContext>`: explicit events that commit with the caller's work. `TContext` picks the logger in a multi-context application. `LogAsync(request)` follows the scope's `TContext`. `LogAsync(unitOfWork, request)` follows the unit you pass. See [Write in a unit of work you hold](#write-in-a-unit-of-work-you-hold).
- `IAuditLogWriter<TContext>`: explicit events committed at once. See [Standalone writes](#standalone-writes).
- `IReadAuditLog<TContext>`: keyset-paged queries returning `ContinuationPage<AuditLogEntryData>`. See [Paging audit history](#paging-audit-history).
- `IAuditLogRetention<TContext>`: `PurgeAsync(olderThan, limit)`, the only sanctioned delete. See [Retention and append-only storage](#retention-and-append-only-storage).
- `IAuditLogPartitions<TContext>`: `EnsureAsync()` and `DropExpiredAsync(olderThan)`, PostgreSQL only. See [Monthly partitions (PostgreSQL)](#monthly-partitions-postgresql).
- `AuditLogWriteRequest`: required `Action`, optional `CreatedAt`, `EntityType`, `EntityId`, `Data`, `Properties`, `Success` (default `true`), `ErrorCode`, `IpAddress`, and `UserAgent`.
- `AuditLogQuery`: the filters, `Direction` (`AuditLogSortDirection.NewestFirst` or `OldestFirst`), `Size` (default 100), and `ContinuationToken`.
- `AuditLogEntryData`: the stored entry. `OldValues` and `NewValues` are `Dictionary<string, object?>`.
- `AuditLogOptions`, `SensitiveDataStrategy`, `SensitiveValueContext`, `AuditChangeType`, and `MissingTransactionStrategy`.
- `IAuditClientInfoProvider`: the `IpAddress` and `UserAgent` used when a writer leaves them unset. `Headless.Api.ServiceDefaults` registers the request-backed one. Register your own to supply client info in another kind of host.

### Install

```bash
dotnet add package Headless.AuditLog.Abstractions
```

### Setup and use

Log an explicit event:

```csharp
await auditLog.LogAsync(
    new AuditLogWriteRequest
    {
        Action = "pii.revealed",
        EntityType = typeof(Patient).FullName,
        EntityId = id.ToString(),
        Data = new Dictionary<string, object?> { ["requestedBy"] = currentUser.UserId },
    }
);
```

Query history:

```csharp
var page = await readAuditLog.QueryAsync(
    new AuditLogQuery
    {
        EntityType = typeof(Patient).FullName,
        EntityId = patientId.ToString(),
        Size = 50,
    },
    ct
);
// page.Items holds the entries. Pass page.ContinuationToken to fetch the next page.
```

**Verify:** in a test, call `LogAsync` (then `SaveChangesAsync` on EF storage), and assert that `QueryAsync` with the same `Action` returns the entry.

### Configuration

`AuditLogOptions`, set through `setup.ConfigureOptions(...)`:

| Option | Default | Description |
|---|---|---|
| `IsEnabled` | `true` | Master switch. `false` disables capture and explicit writes. |
| `AuditByDefault` | `false` | Policy for entities with no explicit `IsAudited()` or `ExcludeFromAudit()`. |
| `SensitiveDataStrategy` | `Redact` | Strategy for `SensitiveDataKeys` and default for properties marked `IsAuditSensitive()`. |
| `SensitiveDataKeys` | Empty | JSON property names to protect in explicit `Data` on every provider. |
| `SensitiveValueTransformer` | `null` | Required when the effective strategy is `Transform`. Pure and synchronous. |
| `EntityFilter` | `null` | Returns `true` to exclude a type. Cached per type. |
| `PropertyFilter` | `null` | Returns `true` to exclude a property. Receives the dotted path for a complex type's property. Cached per `(Type, propertyName)`. |
| `DefaultExcludedProperties` | `ConcurrencyStamp`, `CreatedAt`, `UpdatedAt`, `DeletedAt`, `RestoredAt`, `CreatedById`, `UpdatedById`, `DeletedById`, `RestoredById` | Property names capture skips. Add or remove entries. |
| `CaptureErrorStrategy` | `Continue` | `Continue` logs an error and saves. `Throw` aborts the save. Configuration errors (`OptionsValidationException`) always abort the save. |
| `MissingTransactionStrategy` | `Continue` | Raw storage only. See [Transaction enrollment on raw storage](#transaction-enrollment-on-raw-storage). |

---

## Headless.AuditLog

The registration, the options, and the storage options.

### API and behavior

- `AddHeadlessAuditLog(setup => setup.Use...)` (namespace `Headless.AuditLog`) is the only entry point. It requires exactly one storage registration.
- The setup builder exposes `ConfigureOptions(...)` for `AuditLogOptions` (parameterless `ConfigureOptions()` binds `Headless:AuditLog`, plus `IConfiguration` and delegate overloads) and `ConfigureStorage(...)` for `AuditLogStorageOptions` (parameterless `ConfigureStorage()` binds `Headless:AuditLog:Storage`, plus `IConfiguration` and `Action<AuditLogStorageOptions>` overloads).
- `AuditLogJson.SerializerOptions` is the fixed format of the JSON columns. Use it only to reproduce stored text.
- `AuditLogDiagnostics.MeterName` names the meter of the committed-row counter, and `metrics.AddAuditLogInstrumentation()` subscribes to it. See [Metrics](#metrics).

### Install

```bash
dotnet add package Headless.AuditLog
```

### Setup and use

```csharp
services.AddHeadlessAuditLog(setup =>
{
    setup.ConfigureOptions(options =>
    {
        options.SensitiveDataStrategy = SensitiveDataStrategy.Redact;
    });

    setup.ConfigureStorage(options =>
    {
        options.Schema = "compliance"; // default: "headless"
        options.TableName = "compliance_audit"; // default: audit_log_entries on PostgreSQL, AuditLogEntries elsewhere
    });

    setup.UseEntityFramework<AppDbContext>();
});
```

**Verify:** `AddHeadlessAuditLog` throws `InvalidOperationException` at registration when no or several `Use...` calls are made. `dotnet app.dll check` validates options like a start, so it fails when `Transform` has no transformer.

### Configuration

`AuditLogStorageOptions`:

| Option | Default | Description |
|---|---|---|
| `Schema` | `"headless"` | Shared with every Headless feature. See [sql.md § Shared connection and schema for storage features](sql.md#shared-connection-and-schema-for-storage-features). |
| `TableName` | `null` | `null` uses `audit_log_entries` on PostgreSQL and `AuditLogEntries` elsewhere. A set name is used verbatim, at most 40 characters, and key and index names derive from it, so two audit tables can share a schema. |
| `JsonColumnType` | `null` (provider default) | `Jsonb`, `Json`, or `NvarcharMax`. Each provider accepts only its own types. |
| `CreatedAtColumnType` | `null` (provider default) | Timestamp column type. Defaults: `timestamp with time zone` on PostgreSQL, `datetimeoffset(7)` on SQL Server. |
| `AppendOnly` | `false` | Raw storage only. See [Retention and append-only storage](#retention-and-append-only-storage). |
| `PurgeAuthority` | `SessionSetting` | `Owner` is PostgreSQL only. With EF storage it tells the retention to call the function a migration installed. See [Who may purge](#who-may-purge). |
| `MinimumRetention` | `null` | Raw PostgreSQL only, with `PurgeAuthority.Owner` or `Partitioning.Monthly`. At least one second. EF storage uses the helpers' `minimumRetention:` instead. |
| `Partitioning` | `None` | Raw PostgreSQL only. EF storage uses `AddHeadlessPostgreSqlAuditLogPartitions(...)`. See [Monthly partitions (PostgreSQL)](#monthly-partitions-postgresql). |
| `PartitionMonthsAhead` | `3` | Months after the current one that `EnsureAsync` and `resources provision` keep a partition for. Range 0 to 120. |

---

## Headless.AuditLog.Storage.EntityFramework

EF Core audit storage for any database. On PostgreSQL or SQL Server, use that database's EF package instead.

### API and behavior

- `setup.UseEntityFramework<TContext>()` registers EF storage. Audit rows join the saving `DbContext`.
- `setup.AddAuditContext<TAdditionalContext>()` registers an additional `DbContext` that shares the same audit table. It registers `IAuditLog<TAdditionalContext>`, `IAuditLogWriter<TAdditionalContext>`, and `IReadAuditLog<TAdditionalContext>`, requires a singleton `IDbContextFactory<TAdditionalContext>`, and validates `ConfigureHeadlessAuditLog(this)` and the database provider at startup. Retention (`IAuditLogRetention<TContext>`) and PostgreSQL partitions (`IAuditLogPartitions<TContext>`) remain on the primary context. Calling `AddAuditContext` without EF storage throws `InvalidOperationException` during registration.
- `modelBuilder.ConfigureHeadlessAuditLog(this)` maps `AuditLogEntry`. It reads `AuditLogStorageOptions` from the context's services and names objects in the database's convention: snake_case on PostgreSQL (`audit_log_entries`, `created_at`, `pk_audit_log_entries`, `ix_audit_log_entries_tenant_time`), PascalCase elsewhere (`AuditLogEntries`, `PK_AuditLogEntries`, `IX_AuditLogEntries_TenantTime`). It is idempotent. The `(AuditLogStorageOptions, StorageNamingStyle)` overload takes both explicitly. Pass `HeadlessStorageNaming.ForProvider(Database.ProviderName)` so names match the raw providers.
- `AuditLogEntry` is the mapped entity. `ConfigureHeadlessAuditLog` excludes it from capture. Never call `IsAudited()` on it: audit rows would audit themselves.
- The key is `(CreatedAt, Id)`, ready for range partitioning. Indexes cover tenant+time, tenant+action+time, tenant+entity+time, tenant+actor+time, tenant+account+time, and correlation id, each ending in `(CreatedAt, Id)`.
- `IAuditLogEntryEnricher` fills columns you add to the table. See [Adding columns to the audit table](#adding-columns-to-the-audit-table).
- The retention deletes in a transaction inside the context's execution strategy, so it works with `EnableRetryOnFailure`. A retry runs the whole purge again. A delete that runs past the command timeout is not retried: pass a smaller `limit` or raise the timeout. The same holds for an `IReadAuditLog<TContext>` query and an `IAuditLogWriter<TContext>` write: narrow the query's time range or raise the timeout. This package's retention passes no append-only trigger and throws `NotSupportedException` for `PurgeAuthority.Owner`. The PostgreSQL and SQL Server EF packages replace it.
- This package has no migration helper and no `IAuditLogPartitions<TContext>`.
- At startup, a validator fails when `ConfigureHeadlessAuditLog` was not called, even if `AuditLogEntry` was mapped another way. It also fails when the registration does not match the context's database, and names the one to use.
- JSON columns are strings by default, portable to every EF database. Set `JsonColumnType = AuditLogJsonColumnType.Jsonb` for native `jsonb` on PostgreSQL.
- To write audit rows to a different database or schema than the audited entities, use raw storage. EF storage needs `AuditLogEntry` in the same model.

### Install

```bash
dotnet add package Headless.AuditLog.Storage.EntityFramework
```

### Setup and use

#### DI setup

```csharp
services.AddHeadlessAuditLog(setup =>
{
    setup.ConfigureOptions(o =>
    {
        o.SensitiveDataStrategy = SensitiveDataStrategy.Redact;
    });
    setup.ConfigureStorage(options =>
    {
        options.JsonColumnType = AuditLogJsonColumnType.Jsonb; // for PostgreSQL
    });
    setup.UsePostgreSqlEntityFramework<AppDbContext>(); // Headless.AuditLog.Storage.PostgreSql.EntityFramework
    // setup.UseSqlServerEntityFramework<AppDbContext>(); // Headless.AuditLog.Storage.SqlServer.EntityFramework
    // setup.UseEntityFramework<AppDbContext>();          // any other database
    // setup.AddAuditContext<BillingDbContext>();         // optional additional DbContext sharing the audit table
});
```

Register the same context with EF Core and a singleton `IDbContextFactory<TContext>` (`AddDbContextFactory`, `AddPooledDbContextFactory`, `AddHeadlessDbContext`, or `AddHeadlessDbContextPool`). The startup validator and `IReadAuditLog<TContext>` read through the factory, so the host fails to start without one.

#### DbContext setup

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ConfigureHeadlessAuditLog(this);

        modelBuilder.Entity<Patient>(patient =>
        {
            patient.IsAudited();
            patient.Property(x => x.NationalId).IsAuditSensitive();
            patient.Property(x => x.CreditCardToken).IsAuditSensitive(SensitiveDataStrategy.Exclude);
            patient.Property(x => x.LastComputedAt).ExcludeFromAudit();
        });
    }
}
```

On SQLite, replace the key after `ConfigureHeadlessAuditLog`:

```csharp
modelBuilder.Entity<AuditLogEntry>().HasKey(e => e.Id);
```

Then add a migration that creates the audit table, as for any entity.

On SQLite, also run `PRAGMA journal_mode=WAL;` once on the database file. In WAL mode, `IAuditLogWriter<TContext>.WriteAsync` waits only for other writers. Without it, the call also waits for every read in progress on the file, so every call you make inside an `await foreach` over a query on that file fails. When a wait exceeds the connection's `Default Timeout` (30 seconds), the call throws `SqliteException` and stores nothing. See [sql.md](sql.md#sqlite-in-the-kit) for the trade-offs of WAL mode, and for your own `SaveChangesAsync` calls that write one row, which can lose that row without it.

`ConfigureHeadlessAuditLog` maps `CorrelationId` with a 200-character limit. When your existing audit table has the earlier 128-character column, run `dotnet ef migrations add WidenAuditLogCorrelationId` and apply it before the new build writes. The scaffolded `AlterColumn` widens the column. On SQL Server, check that the generated SQL drops the `IX_{table}_Correlation` index before the `AlterColumn` and recreates it after, because SQL Server refuses to alter a column an index keys on. Until the migration runs, a correlation id longer than 128 characters fails the save.

**Verify:** `dotnet app.dll check` fails with a message naming `modelBuilder.ConfigureHeadlessAuditLog(this)` when the call is missing. In an integration test, save a change to an audited entity and assert that `IReadAuditLog<AppDbContext>.QueryAsync(new AuditLogQuery { Action = "entity.updated" })` returns the entry, with sensitive values as `"***"`.

#### Adding columns to the audit table

The table belongs to your model. Map a property on `AuditLogEntry` after `ConfigureHeadlessAuditLog`, and fill it with an `IAuditLogEntryEnricher`:

```csharp
// OnModelCreating, after ConfigureHeadlessAuditLog
modelBuilder.Entity<AuditLogEntry>(entry =>
{
    entry.Property<string>("Category").HasMaxLength(32).IsRequired();
    entry.HasIndex("TenantId", "Category", "CreatedAt", "Id");
});

public sealed class AuditCategoryEnricher : IAuditLogEntryEnricher
{
    public void Enrich(EntityEntry<AuditLogEntry> entry)
    {
        entry.Property<string>("Category").CurrentValue =
            entry.Entity.Properties?.GetValueOrDefault("category") as string ?? entry.Entity.Action.Split('.')[0];
    }
}

services.AddSingleton<IAuditLogEntryEnricher, AuditCategoryEnricher>();
```

- **When it runs.** Once per row, when the row is added to its `DbContext` and before it is saved. This covers change capture, `IAuditLog<TContext>.LogAsync`, and `IAuditLogWriter<TContext>.WriteAsync`, on all three EF registrations. Enrichers run in registration order, at any lifetime.
- **What it reads.** The row's own fields are set. The `EntityId` of an entity with a database-generated key is not known yet.
- **Event metadata.** `entry.Entity.Properties` holds the explicit request's metadata only while enrichers run. It is null for automatic changes. The writer never adds it to `NewValues`. Only copy safe values into mapped columns, since the sensitive key policy covers `Data` alone.
- **Failure.** An enricher exception fails the write and removes the row from the context, so a caller that catches it and saves anyway writes no half-filled row.
- **Reading.** `AuditLogEntryData` does not carry added columns. Query `DbSet<AuditLogEntry>` and read them with `EF.Property<T>(entry, "Category")`, which also translates in a `Where`.
- **Raw storage.** `UsePostgreSql` and `UseSqlServer` have a fixed table, ignore `Properties` and call no enricher.

#### Explicit event logging

```csharp
await auditLog.LogAsync(new AuditLogWriteRequest
{
    Action = "pii.revealed",
    EntityType = typeof(Patient).FullName,
    EntityId = id.ToString(),
    Properties = new Dictionary<string, object?> { ["category"] = "review" },
});
```

On EF storage the row commits with the next `SaveChanges` on the context. `LogAsync(unitOfWork, request)` needs no `SaveChanges`: it writes at once in the unit's transaction.

#### Query audit entries

```csharp
var page = await readAuditLog.QueryAsync(
    new AuditLogQuery
    {
        Action = "entity.updated",
        EntityType = typeof(Patient).FullName,
        Size = 50,
    },
    ct
);
```

### Configuration

```csharp
setup.ConfigureStorage(options =>
{
    options.TableName = "audit_entries"; // optional, used verbatim, at most 40 characters
    options.Schema = "compliance"; // default: "headless"
    options.JsonColumnType = AuditLogJsonColumnType.Jsonb; // optional
    options.CreatedAtColumnType = "timestamp with time zone"; // optional
});
```

`AppendOnly`, `Partitioning`, and `MinimumRetention` fail startup on EF storage.

### Runtime behavior

- `IAuditLog<TContext>` and `IAuditLogWriter<TContext>` are scoped. `IReadAuditLog<TContext>` and `IAuditLogRetention<TContext>` are singletons.
- The package registers no enricher. It calls every registered `IAuditLogEntryEnricher`.

---

## Headless.AuditLog.Storage.PostgreSql.EntityFramework

EF Core audit storage on PostgreSQL: everything `Headless.AuditLog.Storage.EntityFramework` provides, plus append-only, owner purge, and partitions through migrations.

### API and behavior

- `setup.UsePostgreSqlEntityFramework<TContext>()` registers EF storage with a PostgreSQL retention, `IAuditLogPartitions<TContext>`, the retention target `audit_log.partitions`, and the seeder `SetupAuditLogPostgreSqlEntityFramework.PartitionsSeederName` (`AuditLogPartitions`).
- Migration helpers (namespace `Microsoft.EntityFrameworkCore.Migrations`): `AddHeadlessPostgreSqlAuditLogAppendOnly`, `DropHeadlessPostgreSqlAuditLogAppendOnly`, `AddHeadlessPostgreSqlAuditLogPartitions`, and `DropHeadlessPostgreSqlAuditLogPartitions`. See [Retention and append-only storage](#retention-and-append-only-storage) and [Monthly partitions (PostgreSQL)](#monthly-partitions-postgresql).
- The retention passes the append-only trigger. With `PurgeAuthority.Owner` it calls the `{table}_purge` function instead. `EnableRetryOnFailure` repeats neither a purge nor a partition call that ran past the command timeout.
- The helpers emit the same SQL as raw PostgreSQL storage. Referencing that package registers nothing. Raw storage is selected only by `UsePostgreSql(...)`.

### Install

```bash
dotnet add package Headless.AuditLog.Storage.PostgreSql.EntityFramework
```

### Setup and use

```csharp
services.AddHeadlessAuditLog(setup =>
{
    setup.ConfigureStorage(options => options.JsonColumnType = AuditLogJsonColumnType.Jsonb);
    setup.UsePostgreSqlEntityFramework<AppDbContext>();
});

// In a migration, after the audit table exists.
migrationBuilder.AddHeadlessPostgreSqlAuditLogAppendOnly();
```

The `DbContext` setup, explicit logging, and queries are those of [Headless.AuditLog.Storage.EntityFramework](#headlessauditlogstorageentityframework).

**Verify:** `dotnet app.dll check` passes, and fails naming the right registration when the context does not run on PostgreSQL. After the migration, an `UPDATE` on an audit row fails with `42501`.

### Configuration

`AuditLogStorageOptions`, as in [Headless.AuditLog](#headlessauditlog). `PurgeAuthority` and `PartitionMonthsAhead` apply. `AppendOnly`, `Partitioning`, and `MinimumRetention` fail startup, because the migration helpers take their place.

### Runtime behavior

- `IAuditLogRetention<TContext>` and `IAuditLogPartitions<TContext>` are singletons.
- Startup refuses a context that does not run on PostgreSQL.

---

## Headless.AuditLog.Storage.SqlServer.EntityFramework

EF Core audit storage on SQL Server: everything `Headless.AuditLog.Storage.EntityFramework` provides, plus append-only through a migration.

### API and behavior

- `setup.UseSqlServerEntityFramework<TContext>()` registers EF storage with a SQL Server retention.
- Migration helpers (namespace `Microsoft.EntityFrameworkCore.Migrations`): `AddHeadlessSqlServerAuditLogAppendOnly` and `DropHeadlessSqlServerAuditLogAppendOnly`. See [Retention and append-only storage](#retention-and-append-only-storage).
- The retention passes the append-only trigger and clears its session key before the connection returns to the pool.
- No owner purge and no partitions: startup refuses `PurgeAuthority.Owner`, and no `IAuditLogPartitions<TContext>` is registered.

### Install

```bash
dotnet add package Headless.AuditLog.Storage.SqlServer.EntityFramework
```

### Setup and use

```csharp
services.AddHeadlessAuditLog(setup => setup.UseSqlServerEntityFramework<AppDbContext>());

// In a migration, after the audit table exists.
migrationBuilder.AddHeadlessSqlServerAuditLogAppendOnly();
```

The `DbContext` setup, explicit logging, and queries are those of [Headless.AuditLog.Storage.EntityFramework](#headlessauditlogstorageentityframework).

**Verify:** `dotnet app.dll check` passes, and fails naming the right registration when the context does not run on SQL Server. After the migration, an `UPDATE` on an audit row fails with error 50000.

### Configuration

`AuditLogStorageOptions`, as in [Headless.AuditLog](#headlessauditlog). `AppendOnly`, `Partitioning`, and `MinimumRetention` fail startup.

### Runtime behavior

- `IAuditLogRetention<TContext>` is a singleton.
- Startup refuses a context that does not run on SQL Server.

---

## Headless.AuditLog.Storage.PostgreSql

Raw PostgreSQL audit storage over Npgsql, with no EF Core dependency.

### API and behavior

- `UsePostgreSql` has the overloads `(string connectionString)`, `(IConfiguration)`, `(Action<PostgreSqlAuditLogOptions>)`, and `(Action<PostgreSqlAuditLogOptions, IServiceProvider>)`, plus a parameterless `UsePostgreSql()` that binds `Headless:AuditLog:Storage:PostgreSql` when present and falls back to the connection registered by `AddPostgreSqlSql`.
- Automatic entries join the saving context's Npgsql transaction. `IAuditLog<TContext>` joins the transaction of the scope's `TContext`. Otherwise `MissingTransactionStrategy` applies. See [Transaction enrollment on raw storage](#transaction-enrollment-on-raw-storage).
- `IAuditLogWriter<TContext>` always commits on its own connection.
- The table is `audit_log_entries` (unless `TableName` is set), with snake_case columns, key `pk_{table}`, and indexes `ix_{table}_tenant_time`, `ix_{table}_tenant_action_time`, `ix_{table}_tenant_entity_time`, `ix_{table}_tenant_actor_time`, `ix_{table}_tenant_account_time`, and `ix_{table}_correlation`, each ending in `(created_at, id)`.
- JSON columns are `jsonb` by default. `Json` is accepted. `NvarcharMax` fails options validation.
- `AppendOnly`, `PurgeAuthority.Owner`, `MinimumRetention`, and `Partitioning.Monthly` are all supported.
- `PostgreSqlAuditLogPartitionFunctions.GrantExecuteStatement(role, table, schema)` returns the `GRANT EXECUTE` for both partition functions, for raw and EF storage. Any role name is accepted. The schema and table must be plain PostgreSQL identifiers.

### Install

```bash
dotnet add package Headless.AuditLog.Storage.PostgreSql
```

### Setup and use

```csharp
// Reuse the connection every Headless feature shares:
services.AddPostgreSqlSql(builder.Configuration.GetConnectionString("Default")!);
services.AddHeadlessAuditLog(setup => setup.UsePostgreSql());

// Or give the audit log its own database and schema:
services.AddHeadlessAuditLog(setup =>
{
    setup.ConfigureStorage(options => options.Schema = "compliance");
    setup.UsePostgreSql(builder.Configuration.GetConnectionString("AuditLog")!);
});
```

The other overloads:

```csharp
setup.UsePostgreSql(options =>
{
    options.ConnectionString = connectionString;
    options.CommandTimeout = TimeSpan.FromSeconds(60);
});

setup.UsePostgreSql(); // binds Headless:AuditLog:Storage:PostgreSql when present, falling back to AddPostgreSqlSql

setup.UsePostgreSql(builder.Configuration.GetSection("Headless:AuditLog:Storage:PostgreSql"));

setup.UsePostgreSql((options, sp) =>
    options.ConnectionString = sp.GetRequiredService<IConfiguration>().GetConnectionString("AuditLog")!);
```

Then run `dotnet app.dll resources provision` (or `deploy`) in the deployment. See [sql.md § Shared connection and schema for storage features](sql.md#shared-connection-and-schema-for-storage-features).

**Verify:** `dotnet app.dll resources verify -k Schema` reports the audit log steps `Ok`. Before provisioning, a host start fails naming `resources provision`.

### Configuration

`PostgreSqlAuditLogOptions`:

| Option | Default | Description |
|---|---|---|
| `ConnectionString` | `""` | Npgsql connection string. Required unless `DataSource` is set. |
| `DataSource` | `null` | Caller-owned `NpgsqlDataSource` (not disposed by Headless). Takes precedence over `ConnectionString`; populated automatically by parameterless `UsePostgreSql()` when `AddPostgreSqlSql` uses a data source. |
| `CommandTimeout` | 30 seconds | Applies to every write and read. |

### Runtime behavior

- `IAuditLog<TContext>`, `IAuditLogWriter<TContext>`, `IReadAuditLog<TContext>`, `IAuditLogRetention<TContext>`, and `IAuditLogPartitions<TContext>` are singletons.
- The retention deletes oldest-first on its own connection, after turning on `headless.audit_log_purge` for its transaction. With `PurgeAuthority.Owner` it makes one call to `{table}_purge`.
- With `Partitioning.Monthly`, `resources provision` also runs the `AuditLogPartitions` resource, and the retention target `audit_log.partitions` is enabled.
- If missing, it registers `TimeProvider.System`, null `ICurrentTenant` and `ICurrentUser` fallbacks, and `ActivityCorrelationIdProvider` as `ICorrelationIdProvider`. `AddHeadless()` replaces the tenant and user fallbacks with the HTTP implementations in either call order.

---

## Headless.AuditLog.Storage.SqlServer

Raw SQL Server audit storage over `Microsoft.Data.SqlClient`, with no EF Core dependency.

### API and behavior

- `UseSqlServer` has the overloads `(string connectionString)`, `(IConfiguration)`, `(Action<SqlServerAuditLogOptions>)`, and `(Action<SqlServerAuditLogOptions, IServiceProvider>)`, plus a parameterless `UseSqlServer()` that binds `Headless:AuditLog:Storage:SqlServer` when present and falls back to the connection registered by `AddSqlServerSql`.
- Automatic entries join the saving context's `SqlTransaction`. `IAuditLog<TContext>` joins the transaction of the scope's `TContext`. Otherwise `MissingTransactionStrategy` applies. See [Transaction enrollment on raw storage](#transaction-enrollment-on-raw-storage).
- `IAuditLogWriter<TContext>` always commits on its own connection.
- The table is `AuditLogEntries` (unless `TableName` is set), with PascalCase columns, key `PK_{table}`, and indexes `IX_{table}_TenantTime`, `IX_{table}_TenantActionTime`, `IX_{table}_TenantEntityTime`, `IX_{table}_TenantActorTime`, `IX_{table}_TenantAccountTime`, and `IX_{table}_Correlation`, each ending in `(CreatedAt, Id)`.
- Timestamps keep full precision, as `datetimeoffset` by default or `datetime2` when `CreatedAtColumnType` says so.
- JSON columns are `nvarchar(max)`. `NvarcharMax` is the only accepted `JsonColumnType`.
- `AppendOnly` is supported. The trigger does not cover `TRUNCATE`. `PurgeAuthority.Owner` and `Partitioning` fail options validation. `MinimumRetention` is PostgreSQL only.

### Install

```bash
dotnet add package Headless.AuditLog.Storage.SqlServer
```

### Setup and use

```csharp
// Reuse the connection every Headless feature shares:
services.AddSqlServerSql(builder.Configuration.GetConnectionString("Default")!);
services.AddHeadlessAuditLog(setup => setup.UseSqlServer());

// Or give the audit log its own database and schema:
services.AddHeadlessAuditLog(setup =>
{
    setup.ConfigureStorage(options => options.Schema = "compliance");
    setup.UseSqlServer(builder.Configuration.GetConnectionString("AuditLog")!);
});
```

The other overloads:

```csharp
setup.UseSqlServer(options =>
{
    options.ConnectionString = connectionString;
    options.CommandTimeout = TimeSpan.FromSeconds(60);
});

setup.UseSqlServer(); // binds Headless:AuditLog:Storage:SqlServer when present, falling back to AddSqlServerSql

setup.UseSqlServer(builder.Configuration.GetSection("Headless:AuditLog:Storage:SqlServer"));

setup.UseSqlServer((options, sp) =>
    options.ConnectionString = sp.GetRequiredService<IConfiguration>().GetConnectionString("AuditLog")!);
```

Then run `dotnet app.dll resources provision` (or `deploy`) in the deployment. See [sql.md § Shared connection and schema for storage features](sql.md#shared-connection-and-schema-for-storage-features).

**Verify:** `dotnet app.dll resources verify -k Schema` reports the audit log steps `Ok`. Before provisioning, a host start fails naming `resources provision`.

### Configuration

`SqlServerAuditLogOptions`:

| Option | Default | Description |
|---|---|---|
| `ConnectionString` | (required) | SQL Server connection string. |
| `CommandTimeout` | 30 seconds | Applies to every write and read. |

### Runtime behavior

- `IAuditLog<TContext>`, `IAuditLogWriter<TContext>`, `IReadAuditLog<TContext>`, and `IAuditLogRetention<TContext>` are singletons.
- The retention deletes oldest-first on its own connection, between setting and clearing the `headless.audit_log_purge` session context key.
- If missing, it registers `TimeProvider.System`, null `ICurrentTenant` and `ICurrentUser` fallbacks, and `ActivityCorrelationIdProvider` as `ICorrelationIdProvider`. `AddHeadless()` replaces the tenant and user fallbacks with the HTTP implementations in either call order.
