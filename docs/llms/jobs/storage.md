---
domain: Jobs (Background Jobs)
packages: Jobs.EntityFramework, Jobs.EntityFramework.PostgreSql, Jobs.EntityFramework.SqlServer
---

# Store jobs durably

> Part of [Jobs](../jobs.md). Choose and wire the Entity Framework Core store, its PostgreSQL and SQL Server claim packages, the schema, and keyed-scheduling storage.

## Choose a store

Without a store package, `AddHeadlessJobs` keeps jobs in memory: one process, lost on restart, and cron rows reseeded only by `AddDeployStepsOnStartup`. Use the EF store for anything durable or multi-node. A host outside `Development` and `Test` that keeps the in-memory store fails to start on the `Jobs.InMemoryPersistence` [development-only rule](../utilities.md#development-only-rules) until you configure a store or allow the rule.

| Store | Use when | Avoid when | Trade-off |
| --- | --- | --- | --- |
| In-memory (default) | Tests, local development, one process that may lose jobs | Jobs must survive a restart or run on several nodes | No setup, nothing durable |
| `UsePostgreSql<TContext>` | The application database is PostgreSQL 14 or later | The database is not PostgreSQL | `FOR UPDATE SKIP LOCKED` claims let nodes take disjoint due rows in one round trip |
| `UseSqlServer<TContext>` | The application database is SQL Server 2022 or later, or Azure SQL | Page-lock contention or escalation dominates and you cannot address it operationally | `READPAST` skips row locks, but page locks can still block |
| EF optimistic CAS (`UsePortableClaims(dialect)`) | PostgreSQL, SQL Server, or SQLite with low contention, or claim SQL must stay portable | Many workers race for the same due rows, or any job sets `ClusterMaxConcurrency` | Losing claimers waste a compare-and-swap round trip |

The PostgreSQL and SQL Server packages extend the EF store. They replace how rows are claimed and fix the row-id ordering for their database. They do not change the scheduler, leases, retries, or the persistence contract.

### Backend support

- **Generic EF claims** support PostgreSQL, SQL Server, and SQLite. Any other EF provider fails during model creation with `NotSupportedException`.
- **Runtime cron creation** (`ICronJobManager.AddAsync`, `AddBatchAsync`, and `ScheduleRecurringAsync`) needs the database's current-statement clock, which only PostgreSQL (`clock_timestamp()`) and SQL Server (`SYSUTCDATETIME()`) provide. On any other backend it throws `NotSupportedException`. Time jobs, attribute-seeded cron definitions, and `IJobPersistenceProvider.InsertCronJobsAsync(jobs, ct)` still work there.
- **Run-now and delayed due times** on another backend come from the host's `TimeProvider` instead of the database. On an embedded database such as SQLite that is the store's clock anyway. On a server database the stamp carries the node's skew.
- **Native AOT.** The EF store is not AOT-compatible.

---

## Headless.Jobs.EntityFramework

The durable, multi-node Jobs store on Entity Framework Core. It persists time jobs, cron definitions, occurrences, attempt history, and idempotency reservations, and judges leases with the database clock.

### Setup

```bash
dotnet add package Headless.Jobs.EntityFramework
```

The base store installs no database driver. Each native claim package supplies its own EF Core provider and SQL dialect. PostgreSQL hosts do not need `Microsoft.Data.SqlClient`.

Prefer the application-context path in [Headless.Jobs.EntityFramework.PostgreSql](#headlessjobsentityframeworkpostgresql) or [Headless.Jobs.EntityFramework.SqlServer](#headlessjobsentityframeworksqlserver). Use `UseEntityFramework` directly for a dedicated Jobs context, a separately configured coordination store, custom entities, or custom pool and model settings. Register coordination first, then choose one claim strategy for the context.

```csharp
using Headless.Hosting;
using Headless.Jobs;
using Microsoft.EntityFrameworkCore;

var conn = builder.Configuration.GetConnectionString("DefaultConnection");

// 1. Register Coordination first: it supplies the node identity and dead-node recovery.
builder.Services.AddHeadlessCoordination(c => c.UseSqlServer(conn));

// 2. Register Jobs with the durable store.
builder.Services.AddModule<MyApp.AppModule>();
builder.Services.AddHeadlessJobs(options =>
{
    options.UseEntityFramework(ef =>
    {
        ef.UseJobsDbContext<JobsDbContext>(db => db.UseSqlServer(conn));
        ef.UseSqlServerClaims();
        ef.SetDbContextPoolSize(512); // default: 1024
    });
});
```

For portable compare-and-swap claims, install the matching EF Core provider and dialect package. Replace the native claim call with the one for your database. Each dialect type lives in the namespace of its package.

| Database | Dialect package | Call |
| --- | --- | --- |
| PostgreSQL | `Headless.Sql.PostgreSql` | `ef.UsePortableClaims(PostgreSqlDialect.Instance)` |
| SQL Server | `Headless.Sql.SqlServer` | `ef.UsePortableClaims(SqlServerDialect.Instance)` |
| SQLite | `Headless.Sql.Sqlite` | `ef.UsePortableClaims(SqliteDialect.Instance)` |

If you previously omitted the claim call, add the portable call to keep the same behavior. Registering a context with zero or multiple strategies throws `InvalidOperationException`. Building a model with a mismatched dialect also throws `InvalidOperationException`.

Create the Jobs tables from the EF model before you start workers or schedule anything. Jobs never creates or alters the schema at run time.

On SQLite, also run `PRAGMA journal_mode=WAL;` once on the database file. In WAL mode, a call that stores a job waits only for other writers. Without it, the call also waits for every read in progress on the file, so every call you make inside an `await foreach` over a query on that file fails. When a wait exceeds the connection's `Default Timeout` (30 seconds), the call throws `SqliteException` and stores nothing. The scheduler waits the same way to claim a due job, to confirm the claim before the job starts, and to renew the lease of a running job. A read that outlasts the timeout, or `LeaseRenewalInterval` when that is shorter, keeps a claimed job from starting until its lease expires (`LeaseDuration`, 5 minutes by default). See [sql.md](../sql.md#sqlite-in-the-kit) for the trade-offs of WAL mode.

**Verify:** the `jobs-storage-{DbContext full name}` readiness check is `Healthy` (it runs `Database.CanConnectAsync` and writes nothing). Without a coordination provider, startup throws:

```text
InvalidOperationException: The durable Jobs operational store requires a coordination provider.
Register one with AddHeadlessCoordination(...) before AddHeadlessJobs(... UseEntityFramework(...)).
```

### Choose the context

- **`UseJobsDbContext<TDbContext>(dbOptions)`** registers a dedicated `JobsDbContext` that maps only the Jobs tables. A `JobsDbContext` subclass needs a public constructor that takes its `DbContextOptions`.
- **`UseApplicationDbContext<TDbContext>(ConfigurationType)`** shares an existing application `DbContext`. Jobs creates that context outside any request scope, so it needs a public constructor that takes only `DbContextOptions<TDbContext>`. The call throws `InvalidOperationException` otherwise. A `HeadlessDbContext` or `HeadlessIdentityDbContext` works, registered with `AddHeadlessDbContext` or `AddHeadlessDbContextPool`: the context opens a private DI scope for its save pipeline.
- **Scoped context options** (the default of `AddDbContext` and `AddHeadlessDbContext`) are resolved once and kept for the host's lifetime. Every scoped service the options callback resolves, such as a scoped interceptor, is then shared by the Jobs store rather than created per scope.
- **Audit.** Jobs maps its tables with `ExcludeFromAudit()`, so a context with `AuditLogOptions.AuditByDefault = true` writes no audit rows for scheduler bookkeeping.
- **Context factory.** Jobs registers a pooled singleton `IDbContextFactory<TContext>` with `TryAdd`, so a factory you registered first wins. It must be a singleton. A scoped or transient factory fails startup with `InvalidServiceLifetimeException`.

### Configuration

| Setting | Default | Notes |
| --- | --- | --- |
| `options.ConfigureStorage(storage => storage.Schema = "...")` | `"headless"` | The database schema for every Jobs table, including the idempotency reservation table, on every path. `ConfigureStorage(configuration.GetSection("Headless:Jobs:Storage"))` binds it from configuration. The value is validated at startup. Both forms compose, last call wins. See [sql.md](../sql.md#shared-connection-and-schema-for-storage-features) |
| `ef.SetDbContextPoolSize(n)` | 1024 | The Jobs context pool size |
| `scheduler.DeadNodeReconcileInterval` | `null` (half the coordination `DeadRetentionWindow`) | See [execution.md](execution.md#node-identity-and-recovery) |

- **Object names follow the database.** On PostgreSQL every Jobs object is snake_case: tables `time_jobs`, `cron_jobs`, `cron_job_occurrences`, `time_job_idempotency_reservations`, `workflow_instances`, and `job_values`, with columns, keys, and indexes to match. SQL Server and other providers use PascalCase (`TimeJobs`, `WorkflowInstances`, `JobValues`, `ScheduledAt`). Your own `ToTable` and `HasColumnName` mappings still apply, including in the claim SQL.
- **Time columns hold UTC instants.** They are `timestamp with time zone` on PostgreSQL and `datetimeoffset(7)` on SQL Server, always written with offset zero. In your own SQL Server queries, compare them with a `datetimeoffset` value and read them with `GetFieldValue<DateTimeOffset>`: `SqlDataReader.GetDateTime` throws on them.
- **SQLite keeps time columns in three forms.** Most hold UTC text without an offset or trailing zeros, such as `2027-01-10 07:00:00.25`. `ScheduledAt`, `ExecutedAt`, `CreatedAt`, `UpdatedAt`, and `ChangedAt` of a run are among them. `LeaseExpiresAt`, `ProgressUpdatedAt`, `WaitArmedAt`, and `SavedAt` end in `+00:00`. An `INTEGER` time column, such as a workflow's `DeadlineAt`, holds UTC ticks. When your own SQL writes a run, keep the form of each column. SQLite compares the values as text, so a pending run whose `UpdatedAt` has another form is never claimed.
- **Cron last-run index.** The `(CronJobId, ScheduledAt DESC, Id DESC)` occurrence index (`ix_cron_job_occurrences_cron_job_id_scheduled_at_id` on PostgreSQL), which also carries `Status` and `ExecutedAt`, hands the dashboard's last-run-per-cron-job read its rows already in order on PostgreSQL and SQL Server, so that read scans the occurrence history once and never sorts it.
- **Status and time indexes.** On `TimeJobs` and `CronJobOccurrences`, the `(Status, ScheduledAt)` index leaves out `Succeeded` runs. On `CronJobOccurrences`, and on `TimeJobs` on PostgreSQL and other providers, `(ScheduledAt, Id, Status)` serves reads over every run; on SQL Server, `IX_TimeJobs_ScheduledAt_Id` indexes `(ScheduledAt, Id)` without `Status` so time-job claims do not update that index and deadlock with the scheduler's due-time read when `READ_COMMITTED_SNAPSHOT` is off. When your own query filters by status on SQL Server, compare with a `JobStatus` constant or wrap the variable in `EF.Constant`: SQL Server ignores a filtered index for a status passed as a parameter. No index leads with `TenantId`, so if your app lists runs by tenant, add one to your model.
- **Retention indexes.** `TimeJobs` and `CronJobOccurrences` each carry a filtered `(Status, ExecutedAt, Id)` index (`ix_time_jobs_retention` and `ix_cron_job_occurrences_retention` on PostgreSQL), so the [finished-run purge](operations.md#finished-run-retention) reads the oldest expired runs without scanning the history.
- **Workflow instances and membership.** `WorkflowInstances` (`workflow_instances` on PostgreSQL) stores one row per `JobWorkflow` enqueue (`Id` equal to the root job's id, `Name`, `RootFunction`, `Status`, `TenantId`, `CorrelationId`, `CancelRequested`, `RetentionSeconds`, `PurgeAfter`, `CreatedAt`, `CompletedAt`, `ChangedAt`), with indexes on `(Status, CreatedAt)`, `(ChangedAt, Id)`, and a filtered `(PurgeAfter, Id)` index (`ix_workflow_instances_purge_after` / `IX_WorkflowInstances_PurgeAfter`) limited to `PurgeAfter IS NOT NULL` and the five final statuses (`Succeeded`, `Failed`, `Cancelled`, `Compensated`, `Resolved`). `TimeJobs` carries `WorkflowId`, `StepName`, `ResultName`, `ResultVersion`, `DecisionPath`, `SelectedDecisionPath` (nullable, `JobContract.NameMaxLength`, ordinal collation), and `DeclaredDecisionPaths`, with filtered indexes on `WorkflowId` (`ix_time_jobs_workflow_id` / `IX_TimeJobs_WorkflowId`), `(WorkflowId, ResultName)` where both are non-null (`ix_time_jobs_workflow_id_result_name` / `IX_TimeJobs_WorkflowId_ResultName`), and `ParentId` where `Status = 'Idle'` and `ParentId IS NOT NULL` (`ix_time_jobs_parent_id_idle` / `IX_TimeJobs_ParentId_Idle`).
- **Durable step results and checkpoints (`JobValues`).** `JobValues` (`job_values` on PostgreSQL) stores both immutable workflow step results (`ValueKind = StepResult`) and replaceable per-job checkpoints (`ValueKind = Checkpoint`) keyed by `(OwnerKind, OwnerId, ValueKind, Name)` with ordinal collation on `Name` and `Version`, `Payload` bytes, and store-clock `SavedAt`. Claims never join or load `JobValues`. Because `JobValues` has polymorphic owners without a foreign key, every owner-deletion path (time job delete, bulk delete, cron definition delete, occurrence delete, workflow delete, and retired seed delete) deletes matching `JobValues` rows in the same transaction. Fresh `Succeeded`/`DueDone` settlements clear checkpoints and persist any buffered step result atomically; replayed settlements write nothing. In-place edits changing `Function`, `ContractVersion`, or `Request` and keyed supersedes clear the affected row's checkpoints in the same transaction.
- **Fan-out columns.** `TimeJobs` carries `JoinId` (the join's id, on each branch) and `JoinPolicy` (stored as text, on the join), with a filtered index on `JoinId` where it is not null (`ix_time_jobs_join_id` on PostgreSQL). The claim reads that index to hold a join until its whole group has ended.
- **Culture columns.** `TimeJobs`, `CronJobs`, and `CronJobOccurrences` each carry nullable `Culture` and `UICulture` columns (max 128 characters; `culture` and `ui_culture` on PostgreSQL). Custom `IJobPersistenceProvider` implementations must persist and project both columns on time jobs, cron definitions, cron occurrences, claim reads, and `JobRun` summaries, preserving stored culture on ordinary time-job updates.
- **Attempt history tables** are `TimeJobAttempts` and `CronJobOccurrenceAttempts` (snake_case on PostgreSQL). A model without them keeps working with no attempt history.
- **Cron-expression cache.** The store reuses the host's `ICache` (`Headless.Caching.InMemory`, `.Redis`, or `.Hybrid`) when one is registered. Do not install a Jobs-specific cache package. Without an `ICache`, cron expressions are read from the database. Cache failures fall back to the database.

### Design-time contexts

If your design-time factory runs outside the Jobs host, register `JobsStorageOptions` with the runtime schema and `new JobsSqlDialect(PostgreSqlDialect.Instance)` as singletons in the service provider passed to `UseApplicationServiceProvider`. Substitute the dialect from the table above for SQL Server or SQLite. A factory that uses the host's Jobs registration already has both services.

**Verify:** Build the model and call `context.Set<TimeJobEntity>().WhereLeaseLive(job => job.Lease).ToQueryString()`. The predicate uses `clock_timestamp()` on PostgreSQL, `SYSUTCDATETIME()` on SQL Server, or `strftime` on SQLite.

### Model you manage yourself

With `UseApplicationDbContext<TContext>(ConfigurationType.IgnoreModelCustomizer)`, or a `JobsDbContext` subclass whose model is built without the customizer (such as from a design-time factory), you add the Jobs mappings yourself and call `modelBuilder.FinalizeJobsModel<TTimeJob>(this)` at the end of `OnModelCreating`, after every Jobs and application mapping. It builds the filtered indexes, the keyed indexes, and the check constraint from the final names. It changes only the EF model, never the database.

```csharp
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var collation = Database.ProviderName switch
        {
            "Npgsql.EntityFrameworkCore.PostgreSQL" => "C",
            "Microsoft.EntityFrameworkCore.SqlServer" => "Latin1_General_100_BIN2",
            _ => throw new NotSupportedException("This store does not support keyed Jobs."),
        };
        // snake_case names on PostgreSQL, PascalCase elsewhere; must match the database the model targets.
        var style = HeadlessStorageNaming.ForProvider(Database.ProviderName);
        modelBuilder.ApplyConfiguration(new TimeJobConfigurations<TimeJobEntity>("jobs", style, collation));
        modelBuilder.ApplyConfiguration(new CronJobConfigurations<CronJobEntity>("jobs", style, collation));
        modelBuilder.ApplyConfiguration(new CronJobOccurrenceConfigurations<CronJobEntity>("jobs", style, collation));

        modelBuilder.Entity<TimeJobEntity>().ToTable("scheduled_jobs", "application");
        modelBuilder.Entity<TimeJobEntity>().Property(job => job.BusinessKey).HasColumnName("business_key");
        modelBuilder.FinalizeJobsModel<TimeJobEntity>(this);
    }
}
```

- Pass `HeadlessStorageNaming.ForProvider(Database.ProviderName)` (namespace `Headless.Hosting`) as the naming style, so names match the database.
- Configure the PostgreSQL `C` or SQL Server `Latin1_General_100_BIN2` collation on time-job `Function`, `TenantId`, and `BusinessKey` for keyed scheduling, through the configurations' `contractCollation` argument or a matching model default.
- `FinalizeJobsModel` also maps the attempt tables, reading the cron occurrence type from the model.
- Keyed operations reject a model without finalization, or with a different collation, before touching a key. Ordinary operations keep working.
- **Workflow signal keys (`JobSignalKeys` / `job_signal_keys`) and quota buckets (`JobSignalQuotaBuckets` / `job_signal_quota_buckets`).** `JobsModelCustomizer` and `FinalizeJobsModel` map `JobSignalKeyEntity` with a narrow surrogate primary key `Id` (`Guid`) and a nonclustered unique index on `(ScopeKey, SignalName, Occurrence)` under the required ordinal collation (`C` on PostgreSQL, `Latin1_General_100_BIN2` on SQL Server) so maximum-width Unicode keys fit SQL Server's 900-byte clustered key ceiling, alongside filtered indexes on `OwnerJobId`, `WorkflowId`, `(ScopeKey, SignalName, EarlyReplyExpiresAt)` for unmatched quota counts, `(ReceivedAt, ScopeKey, SignalName, Occurrence)` for cursor-paged unmatched listings, `EarlyReplyExpiresAt`, and `TombstoneExpiresAt`. `JobSignalQuotaBuckets` holds a per-`(ScopeKey, SignalName)` revision row touched on unmatched admission to fence stale snapshots under PostgreSQL `REPEATABLE READ` and SQL Server `SNAPSHOT`. On SQLite, signal-key `DateTimeOffset?` columns store UTC ticks so comparisons and ordering translate natively. `TimeJobs` also maps `SignalName`, `SignalVersion`, `SignalOccurrence` (ordinal collation), `WaitTimeoutTicks`, `WaitArmedAt`, and `HasDirectWaitChild`. A bounded background sweep deletes expired unmatched early replies and expired detached tombstones without touching keys owned by live waits.

### Runtime behavior

- **Database-clock leases.** Lease expiry is judged and stamped with the database's statement clock (`clock_timestamp()` on PostgreSQL, `SYSUTCDATETIME()` on SQL Server), inside the statement that uses it. Cross-node clock skew cannot reclaim a healthy job.
- **Integration tests.** Use the [PostgreSQL test clock](../testing.md#postgresql-test-clock) to advance the scheduler, due times and leases together. Key lock contention still times out in real time.
- **Execution strategy.** Every store write that opens its own transaction runs inside the context's execution strategy, so a context configured with `EnableRetryOnFailure` works. Under a retrying strategy, a transient fault before the commit replays the whole transaction on a fresh context. A replayed insert starts from the values you passed, so what a save interceptor rewrote in the failed attempt is not rewritten twice. A fault once the commit started, or a command that ran past its timeout, surfaces unchanged and is never replayed. A write enlisted in your unit of work never retries on its own: your unit owns replay. Reads and other single-statement writes also run under the strategy, with the same exception (a lease renewal and a running job's own state write do not: the store retries only their deadlocks, within a bound): a command that ran past its timeout surfaces after one attempt, although Npgsql calls it transient.
- **Deadlock retries on renewals and reads.** `RenewTimeJobLeaseAsync` (including its waiting-descendant lease slide) and `RenewCronJobOccurrenceLeaseAsync` retry database deadlocks (SQL Server error `1205` and PostgreSQL `40P01`) within `LeaseRenewalInterval`, re-evaluating ownership, the generation fence, the store clock, cancellation grace, and compensation attempt timeouts on each attempt. Read-only EF store queries and standalone pre-write probes retry database deadlocks and serialization conflicts on fresh contexts, up to five attempts, except the periodic retention sweeps (`PurgeFinishedJobsAsync`, `PurgeExpiredWorkflowsAsync`, which re-run on the next sweep). Neither renewals nor reads retry on a connection that carries your transaction, or after a configured execution strategy exhausts its own retry limit. An open `TransactionScope` does not stop the retry, because a store call runs outside it.
- **Deadlock retries on writes.** These writes retry a database deadlock up to five attempts, each in a fresh transaction: a requeue; a cron definition pause, resume, delete, or `UpdateCronJobsAtomicallyAsync` edit; an occurrence insert or delete; a time-job edit; a keyed or idempotent schedule or cancel; a cancellation request; saving a checkpoint; post-commit change-marker restamps; a run's completion; the delete of finished cron occurrences; the release of a waiting join or workflow completion; a workflow or signal transaction; the passes that reclaim the runs of a stalled lease or a dead node; and the passes that skip stranded children (`SkipStrandedTimedChildrenAsync` among them). A deadlock victim's transaction is rolled back, so the retry evaluates every eligibility rule again and can return another outcome, such as `Conflict`. The release of a waiting join or workflow completion runs its statements without a shared transaction: what it wrote before the deadlock stays, and the retry repeats the release from the start. The entities you passed change only after the commit.
- **Writes without a deadlock retry.** The store itself does not retry `UpdateCronJobsAsync`; an insert of time jobs, cron definitions, or a workflow; opening an attempt; releasing a claimed run that never started; the cron seed, materialization, recovery, and schedule advance; or the idempotency and signal key sweeps. The scheduler or the next sweep repeats the background ones. For the others, configure `EnableRetryOnFailure` or retry the call. No write retries inside your own transaction, because the database already ended that transaction, and the deadlock reaches you.
- **Your execution strategy has the last word.** When a configured strategy exhausts its own retry limit, the store throws its `RetryLimitExceededException` and starts no further round. This holds for every deadlock retry above, workflow and signal transactions, and chain deletes. A context whose services have no `JobsSqlDialect` runs reads and writes without the store's deadlock retry.
- **Key locks.** Keyed and idempotency locks take one database command per acquisition, in sorted order for a batch, with one 30-second contention budget and a 60-second command timeout. Contention throws `TimeoutException` without aborting your transaction. Locks already taken stay owned by that transaction until it ends.
- **Cancellation.** A cancelled store call throws `OperationCanceledException` on every database, including when the cancel interrupts a statement running on SQL Server, such as a wait on a key or run lock. Catch `OperationCanceledException`, not `SqlException`, to detect a cancel.
- **Chain deletes.** Deleting a time job deletes its whole descendant subtree in one read-committed transaction, deepest first. A foreign-key violation, deadlock, serialization failure, or transient error retries the whole delete up to three times with jittered backoff. Exhausting those retries leaves the tree intact and returns a failed `JobResult`. The cleanup of finished time jobs retries each batch of chains within the same limit. A commit failure, or a command that ran past its timeout, is never retried. Reissuing the delete is safe and returns zero rows if the first commit succeeded.
- **Cron materialization.** One transaction locks the definition, inserts or recognizes the one `Idle` occurrence for the instant, and advances the schedule, so a crash leaves exactly one claimable occurrence and never a skipped tick.
- **CAS fallback.** With portable claims, overdue roots are processed at most 100 per sweep, in scheduled-time and id order.

### Contract storage

Every executable row stores its own `(Function, ContractVersion, Request bytes)`. A cron occurrence copies its definition's tuple when it is created and keeps those exact bytes across retries and restarts.

| Entity | Stored contract and context |
| --- | --- |
| `TimeJobEntity` | Required function and version; nullable request bytes, correlation, causation, and tenant |
| `CronJobEntity` | Required function and version; nullable request bytes and lineage. Always system scope |
| `CronJobOccurrenceEntity` | Its own required function and version; nullable request bytes, correlation, causation, and tenant. Always system scope |

- `Function` holds 1 to 200 UTF-16 code units and `ContractVersion` 1 to 100. Both compare ordinally and case-sensitively. Edge whitespace, control characters, and invalid surrogates are rejected without trimming. Embedded spaces are allowed.
- PostgreSQL maps `varchar(200)` and `varchar(100)` with `COLLATE "C"`. SQL Server maps `nvarchar(200)` and `nvarchar(100)` with `COLLATE Latin1_General_100_BIN2`.
- `CorrelationId` and `CausationId` use your model's column collation, so a case-insensitive collation such as SQL Server's default treats `C-42` and `c-42` alike in the database. The dashboard's correlation read and the runs-list correlation filter still return only runs whose id matches character for character. The `CorrelationId` index serves the lookup.
- `JobContract.InitialVersion` (`"1"`) is a CLR default, not a database default. Every writer must supply a version.
- EF converters validate normal writes. Raw SQL and custom writers must apply the same validation. Constructing a `JobFunctionDescriptor` validates a name and version without registering it.

### Keyed scheduling storage

Keyed scheduling ([scheduling.md](scheduling.md#keyed-deadlines)) uses five nullable time-job columns:

| Column | Meaning |
| --- | --- |
| `BusinessKey` | The ordinal caller key, at most 200 UTF-16 code units |
| `IntentFingerprint` | SHA-256 of the durable intent, 64 lowercase hex characters |
| `FingerprintAlgorithm` | The recorded algorithm. The current writer uses `v1`. At most 16 characters |
| `Generation` | A positive generation within tenant or system scope, function, and business key |
| `IsCurrentGeneration` | Marks the current generation, independent of execution status |

- Ordinary jobs have all five null. Only the keyed API sets a business key. A run id, description, correlation id, or argument field never becomes one.
- A check constraint requires all five null, or all five set with a positive generation. Keyed rows have no parent and no run condition.
- Four unique filtered indexes enforce one current generation and unique generation history per key, separately for system and tenant scope.
- Raw SQL and custom writers must follow the whole keyed protocol. Never fill keyed metadata by hand, and never recompute a stored fingerprint with a newer serializer.
- Keyed rows never expire. Include them in storage sizing and backups.

---

## Headless.Jobs.EntityFramework.PostgreSql

Atomic PostgreSQL claims for the EF Jobs store, plus a one-call setup that reuses the application's PostgreSQL `DbContext`.

### Setup

```bash
dotnet add package Headless.Jobs.EntityFramework.PostgreSql
```

```csharp
using Headless.Hosting;
using Headless.Jobs;
using Microsoft.EntityFrameworkCore;

builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddModule<MyApp.AppModule>();
builder.Services.AddHeadlessJobs(jobs =>
{
    jobs.UsePostgreSql<AppDbContext>(coordination => coordination.ConfigureOptions(o => o.ClusterName = "orders"));
    jobs.ConfigureJob<OrderReminderRequest>(new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed });
});
```

`UsePostgreSql<TContext>` adds the Jobs mappings to your context's model (in the Jobs schema, default `headless`), selects native claims, registers PostgreSQL cluster membership, and registers the EF Core unit-of-work provider, so `unit.Jobs` enlists. Create the combined application and Jobs schema from that model before you start workers.

**Verify:** the `jobs-storage-{AppDbContext full name}` readiness check is `Healthy`. A context configured for another database fails at startup.

### Configuration

- Register `AppDbContext` first, with a public constructor that takes only `DbContextOptions<AppDbContext>`. The call rejects a context configured for another backend.
- **Coordination.** The call selects PostgreSQL coordination with its default storage options, including coordination-table initialization at startup. Do not also call `AddHeadlessCoordination`: duplicate provider configuration fails. The callback receives `HeadlessCoordinationSetupBuilder` for `ConfigureOptions`, `ConfigureStorage`, and `DisableMembershipHeartbeat`. Do not call a `Use*` provider method on it.
- **Connection.** When the context holds an Npgsql data source (one passed to `UseNpgsql`, or one EF builds for a plugin such as NetTopologySuite or `ConfigureDataSource`), membership shares that data source, with its authentication callbacks. Otherwise membership uses the context's connection string.
- **One fixed database.** The call targets the standard `TimeJobEntity` and `CronJobEntity` store and one database. Per-request or per-tenant database selection is not supported.
- **Advanced composition.** For a separate coordination store, custom provider options, custom Jobs entities, a dedicated Jobs context, schema or pool settings, or a custom model customizer, use `UseEntityFramework(ef => ...)` with `ef.UsePostgreSqlClaims()`. `UsePostgreSqlClaims()` has no options. For portable claims use `ef.UsePortableClaims(PostgreSqlDialect.Instance)` instead.
- `modelConfiguration: ConfigurationType.IgnoreModelCustomizer` keeps an application-owned model customizer. You then add the Jobs mappings yourself ([model you manage yourself](#model-you-manage-yourself)).

### Runtime behavior

- Claims time jobs and cron occurrences with `UPDATE ... RETURNING` over a `FOR UPDATE SKIP LOCKED` candidate query, at most 100 winners per transaction. Skipped or excess work stays eligible for the next pass.
- Claims a root and its descendants in one transaction, and returns work only after commit.
- Enforces `ClusterMaxConcurrency` inside each claim with `pg_try_advisory_xact_lock` per limited job.
- Retries a claim that failed with a transient fault before its commit (deadlock `40P01`, serialization failure `40001`, or anything Npgsql reports as transient), in a fresh transaction, up to three attempts, and logs event `JobsClaimTransientRetry` (20102) per retry. A commit fault, or a statement that ran past its command timeout, is never retried. The read that loads the claimed rows after the commit is retried the same way.
- Keys every Jobs row with UUIDv7.
- Inside `factory.RunAsync(db, ...)`, application writes, `unit.Outbox` publishes on the same database, and `unit.Jobs` schedules share one transaction ([atomic-enqueue.md](atomic-enqueue.md)). Job execution after the commit stays at-least-once.

---

## Headless.Jobs.EntityFramework.SqlServer

Atomic SQL Server claims for the EF Jobs store, plus a one-call setup that reuses the application's SQL Server `DbContext`.

### Setup

```bash
dotnet add package Headless.Jobs.EntityFramework.SqlServer
```

```csharp
using Headless.Hosting;
using Headless.Jobs;
using Microsoft.EntityFrameworkCore;

builder.Services.AddDbContext<AppDbContext>(options => options.UseSqlServer(connectionString));
builder.Services.AddModule<MyApp.AppModule>();
builder.Services.AddHeadlessJobs(jobs =>
{
    jobs.UseSqlServer<AppDbContext>(coordination => coordination.ConfigureOptions(o => o.ClusterName = "orders"));
    jobs.ConfigureJob<OrderReminderRequest>(new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed });
});
```

`UseSqlServer<TContext>` adds the Jobs mappings to your context's model (in the Jobs schema, default `headless`), selects native claims, registers SQL Server cluster membership, and registers the EF Core unit-of-work provider, so `unit.Jobs` enlists. Create the combined application and Jobs schema from that model before you start workers.

**Verify:** the `jobs-storage-{AppDbContext full name}` readiness check is `Healthy`. A connection whose credentials no connection string carries fails at startup with an error naming the cause.

### Configuration

- Register `AppDbContext` first, with a public constructor that takes only `DbContextOptions<AppDbContext>`. The call rejects a context configured for another backend.
- **Coordination.** The call selects SQL Server coordination with its default storage options, including coordination-table initialization at startup. Do not also call `AddHeadlessCoordination`: duplicate provider configuration fails. The callback receives `HeadlessCoordinationSetupBuilder` for `ConfigureOptions`, `ConfigureStorage`, and `DisableMembershipHeartbeat`. Do not call a `Use*` provider method on it.
- **Connection.** Membership uses the context's connection string, checked by `GetReusableConnectionString` ([sql.md](../sql.md#headlesssqlsqlserver)). A connection that authenticates with credentials no connection string carries (an access token, an access-token callback, a `SqlCredential`, or a password SqlClient removed from an opened connection) fails at startup. A token an interceptor attaches while the connection opens is invisible to that check. For such a host, configure coordination explicitly through `UseEntityFramework(ef => ...)`.
- **One fixed database.** The call targets the standard `TimeJobEntity` and `CronJobEntity` store and one database. Per-request or per-tenant database selection is not supported.
- **Advanced composition.** Use `UseEntityFramework(ef => ...)` with `ef.UseSqlServerClaims()` for the same cases as PostgreSQL. `UseSqlServerClaims()` has no options. For portable claims use `ef.UsePortableClaims(SqlServerDialect.Instance)` instead.
- `modelConfiguration: ConfigurationType.IgnoreModelCustomizer` keeps an application-owned model customizer. You then add the Jobs mappings yourself.

#### Turn on `READ_COMMITTED_SNAPSHOT`

Run Jobs on a database with `READ_COMMITTED_SNAPSHOT` on. With it off, a plain read takes shared locks, so the store's reads and its job updates can deadlock with each other under load. The scheduler's search for the next due run skips a locked candidate, and so does the count of live runs it makes for a job with `ClusterMaxConcurrency`, so neither deadlocks with the start of the run it has just claimed. Other reads still can, such as the dashboard's or the read of due cron definitions. The store retries whichever of the two loses, but SQL Server can take about five seconds to end a deadlock, and both wait for that long.

- EF Core turns the setting on when it creates the database (`Migrate` or `EnsureCreated`), and Azure SQL Database has it on by default. A SQL Server database that a script or an administrator created has it off unless they turned it on.
- The setting covers the whole database. Your own reads also stop waiting for uncommitted writes and return the last committed row. Before you turn it on, check any code that relies on that wait, such as a read that decides a later write.
- Stop every host first. The change waits until no other connection uses the database.

```sql
ALTER DATABASE [orders] SET READ_COMMITTED_SNAPSHOT ON;
```

**Verify:** `SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = DB_NAME();` returns `1`.

### Runtime behavior

- Selects claim candidates with `UPDLOCK`, `READPAST`, `ROWLOCK`, and `READCOMMITTEDLOCK`, and returns winners through `OUTPUT inserted...`, at most 100 per transaction. Claims behave the same with or without `READ_COMMITTED_SNAPSHOT`.
- **The scheduler's search skips locked rows.** The scheduler looks for the next due time job, cron occurrence, and workflow deadline without waiting for a candidate another transaction has locked, with or without `READ_COMMITTED_SNAPSHOT`. With the setting off, the read leaves such a candidate out, and still waits for a row the candidate depends on, such as a locked parent job or cron definition. If your own transaction updates a waiting run's row while the scheduler looks, and nothing wakes the scheduler after the commit, the fallback sweep can start that run up to `FallbackIntervalChecker` plus one second late, about 31 seconds by default. Keep such transactions short. With the setting on, the read sees the last committed rows, so it waits for nothing and misses nothing. For a job with `ClusterMaxConcurrency`, the search also leaves locked runs out of its count of live runs. That can cost one spare poll, but never a run over the limit, because the claim counts again and waits for those runs.
- **The cleanup sweeps skip locked rows.** The deletion of finished runs and expired workflows, the sweeps of expired idempotency reservations and signal keys, and the orphan sweep's list of lease owners leave out a row another transaction has locked. The next pass picks it up, so a workflow retry, a requeue, or a completion that runs at the same moment does not deadlock with the search. With `READ_COMMITTED_SNAPSHOT` on, a search can still return a run or workflow that is locked, and the step that then locks it waits for the other transaction and checks it again.
- `READPAST` skips row locks, not page locks, so page locking or lock escalation can still block claimers. The package does not change `LOCK_ESCALATION`. Measure contention and lock memory before changing database settings.
- Claims a root and its descendants in one transaction, and returns work only after commit.
- Enforces `ClusterMaxConcurrency` inside each claim with a transaction-owned `sp_getapplock` per limited job.
- Retries a claim that failed with a transient fault before its commit (deadlock victim 1205, lock timeout 1222, or a connection fault in EF Core's SQL Server retry set), in a fresh transaction, up to three attempts, and logs event `JobsClaimTransientRetry` (20102) per retry. A commit fault, or a statement that ran past its command timeout, is never retried. The read that loads the claimed rows after the commit is retried the same way.
- Keys every Jobs row with a sequential SQL Server comb GUID, so clustered primary keys do not fragment.
- Inside `factory.RunAsync(db, ...)`, application writes, `unit.Outbox` publishes on the same database, and `unit.Jobs` schedules share one transaction. On SQL Server without `READ_COMMITTED_SNAPSHOT`, a call on the injected scheduler or managers that changes a row the same unit inserted blocks until it times out ([atomic-enqueue.md](atomic-enqueue.md#what-enlists-and-what-does-not)).
