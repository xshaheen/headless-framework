---
domain: Jobs (Background Jobs)
packages: Jobs.Sql, Jobs.PostgreSql, Jobs.SqlServer, Jobs.Sqlite
---

# Store jobs durably

> Part of [Jobs](../jobs.md). Choose and wire the PostgreSQL, SQL Server, or SQLite job store, create its tables, query them, and size keyed-scheduling storage.

## Choose a store

Without a store package, `AddHeadlessJobs` keeps jobs in memory: one process, lost on restart, and cron rows reseeded only by `AddDeployStepsOnStartup`. Use a durable store for anything that must survive a restart or run on several nodes. A host outside `Development` and `Test` that keeps the in-memory store fails to start on the `Jobs.InMemoryPersistence` [development-only rule](../utilities.md#development-only-rules) until you configure a store or allow the rule.

| Store | Use when | Avoid when | Trade-off |
| --- | --- | --- | --- |
| In-memory (default) | Tests, local development, one process that may lose jobs | Jobs must survive a restart or run on several nodes | No setup, nothing durable |
| `UsePostgreSql` | The application database is PostgreSQL 14 or later | The database is not PostgreSQL | `FOR UPDATE SKIP LOCKED` claims let nodes take disjoint due rows |
| `UseSqlServer` | The application database is SQL Server 2022 or later, or Azure SQL | Page-lock contention or escalation dominates and you cannot address it operationally | `READPAST` skips row locks, but page locks can still block |
| `UseSqlite` | One host with an embedded database file | Many writers, keyed scheduling, idempotency keys, or `ClusterMaxConcurrency` | One writer at a time for the whole file |

The durable stores write SQL themselves and use no `DbContext`. Your `DbContext` maps no Jobs table, and your EF Core migrations contain none. Pick one durable store for a host. A second `Use*` store call throws `InvalidOperationException`.

### Backend support

| Capability | PostgreSQL | SQL Server | SQLite |
| --- | --- | --- | --- |
| Time and cron jobs, workflows, signals, compensation, inspection, payload erasure | Yes | Yes | Yes |
| Keyed scheduling and idempotency keys | Yes | Yes | No |
| `ClusterMaxConcurrency` | Yes | Yes | No |
| Clock for due times and leases | Database (`clock_timestamp()`) | Database (`SYSUTCDATETIME()`) | The host's `TimeProvider` |

On SQLite, a keyed or idempotent write throws `NotSupportedException`. A host that runs background services and has a job that sets `ClusterMaxConcurrency` fails to start. A host built with `DisableBackgroundServices()` starts.

---

## Headless.Jobs.Sql

The relational job store that the three database packages share. It owns the tables, claims, leases, inspection, and payload erasure. You do not install it or call it: each database package brings it.

### Setup

Install one database package and a coordination provider for the same database. The coordination provider supplies the node identity and dead-node recovery. Register it before Jobs:

```bash
dotnet add package Headless.Jobs.PostgreSql
dotnet add package Headless.Coordination.PostgreSql
```

The [PostgreSQL](#headlessjobspostgresql), [SQL Server](#headlessjobssqlserver), and [SQLite](#headlessjobssqlite) sections show the registration. If the unit of work must enlist from an EF Core context, also install `Headless.UnitOfWork.EntityFramework` and call `AddEntityFrameworkUnitOfWork()`. A Jobs store does not register it.

Create the tables with `dotnet MyApp.dll resources provision`, or `deploy`, before workers start. A host start only verifies them, and Jobs never creates or alters a table at run time. In a development or test host, call `AddDeployStepsOnStartup()`. To review the DDL or apply it yourself, export it with the [schema runner](../sql.md#schema-runner-apply-verify-and-deploy-time-scripts).

**Verify:** `dotnet MyApp.dll resources verify -k Schema` reports `Ok` for the `Jobs` resource, such as `PostgreSql/headless/Jobs`. Without a coordination provider, the start throws `InvalidOperationException` with a message that names `AddHeadlessCoordination(...)`.

### Configuration

Each database package binds one options class with these members:

| Option | Default | Notes |
| --- | --- | --- |
| `ConnectionString` | Required | The database that holds the Jobs tables |
| `CommandTimeout` | 30 seconds | Greater than zero and at most one hour, rounded up to whole seconds. It does not apply to the DDL that the schema runner runs |

The other settings belong to `JobsOptionsBuilder`:

| Setting | Default | Notes |
| --- | --- | --- |
| `options.ConfigureStorage(storage => storage.Schema = "...")` | `"headless"` | The database schema for every Jobs table. `ConfigureStorage(configuration.GetSection("Headless:Jobs:Storage"))` binds it. Both forms compose, and the last call wins. The value is validated at startup. See [shared schema](../sql.md#shared-connection-and-schema-for-storage-features) |
| `scheduler.DeadNodeReconcileInterval` | `null` (half the coordination `DeadRetentionWindow`) | See [node identity and recovery](execution.md#node-identity-and-recovery) |

If an `ICache` is registered (`Headless.Caching.InMemory`, `.Redis`, or `.Hybrid`), the store caches cron expressions in it. Without one, it reads them from the database. A cache failure falls back to the database. Install no Jobs-specific cache package.

### Tables and columns

Names follow the database. PostgreSQL uses snake_case, such as `time_jobs.scheduled_at`. SQL Server uses PascalCase, such as `TimeJobs.ScheduledAt`. SQLite has no schemas, so the schema is a name prefix, such as `headless_time_jobs`.

| Rows | PostgreSQL and SQLite | SQL Server |
| --- | --- | --- |
| Time jobs | `time_jobs` | `TimeJobs` |
| Cron definitions | `cron_jobs` | `CronJobs` |
| Cron runs | `cron_job_occurrences` | `CronJobOccurrences` |
| Schedule policies | `schedule_policies` | `SchedulePolicies` |
| Attempt history | `time_job_attempts`, `cron_job_occurrence_attempts` | `TimeJobAttempts`, `CronJobOccurrenceAttempts` |
| Idempotency reservations | `time_job_idempotency_reservations` | `TimeJobIdempotencyReservations` |
| Workflows | `workflow_instances`, `job_workflow_events`, `job_compensation_descriptors` | `WorkflowInstances`, `JobWorkflowEvents`, `JobCompensationDescriptors` |
| Step results, checkpoints, and signals | `job_values`, `job_signal_keys`, `job_signal_quota_buckets` | `JobValues`, `JobSignalKeys`, `JobSignalQuotaBuckets` |

- **Time columns hold UTC instants.** PostgreSQL uses `timestamptz`, and SQL Server uses `datetimeoffset(7)` with offset zero. Read a SQL Server value with `GetFieldValue<DateTimeOffset>`, because `SqlDataReader.GetDateTime` throws on it. SQLite stores text as `yyyy-MM-dd HH:mm:ss.ffffff+00:00`, so text order is time order.
- **A `resources purge` keeps `cron_jobs` and `schedule_policies`.** Both tables are host state.
- **Status and time indexes** serve due-time and retention reads. The `(Status, ScheduledAt)` index leaves out `Succeeded` runs. When your own SQL Server query filters by status, compare with a literal: SQL Server ignores a filtered index for a parameter.
- **No index leads with `TenantId` for run lists.** If your app lists runs by tenant over a long history, add an index with your own script after `resources provision`.
- **Finished-run retention** reads a filtered `(Status, ExecutedAt, Id)` index, so the [purge](operations.md#finished-run-retention) reads the oldest expired runs without scanning the history.
- **Step results and checkpoints.** `job_values` holds immutable workflow step results and replaceable per-job checkpoints. Every delete of an owner (a time job, a cron definition, an occurrence, or a workflow) deletes its values in the same transaction. A successful completion clears the checkpoints. An edit that changes `Function`, `ContractVersion`, or `Request`, and a keyed supersede, clear them too.

### Query Jobs data

Jobs tables stay unmapped in your `DbContext`. Store a job id on your own row as a plain column, with no foreign key: the retention purge deletes finished runs, and a key would block the purge or delete your rows.

- **Look up runs through the inspector.** `IJobInspector` answers batch questions, such as which of these job ids are still live, and `unit.JobInspector` answers them inside your unit of work. See [inspect runs](operations.md#inspect-runs-from-code).
- **Join in SQL only when the inspector cannot answer.** Run the query on your context's connection. Raw SQL skips EF Core query filters, so filter `TenantId` on both sides yourself, and apply your own soft-delete predicate. Jobs tables have no soft-delete column.
- **Bind every value as a `DbParameter`.** Never build the statement with string interpolation or concatenation.
- **Only read the Jobs tables.** Change them through the Jobs APIs.

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

await db.Database.OpenConnectionAsync(ct);

await using var command = db.Database.GetDbConnection().CreateCommand();
command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
command.CommandText = """
    SELECT o.id, t.status
    FROM orders AS o
    JOIN headless.time_jobs AS t ON t.id = o.confirmation_job_id AND t.tenant_id = o.tenant_id
    WHERE o.tenant_id = @tenant_id AND t.tenant_id = @tenant_id AND NOT o.is_deleted
    """;

var tenant = command.CreateParameter();
tenant.ParameterName = "tenant_id";
tenant.Value = tenantId;
command.Parameters.Add(tenant);

await using var reader = await command.ExecuteReaderAsync(ct);
```

The statement is for PostgreSQL with an `orders` table of your own. `status` is the `JobStatus` name as text.

### Runtime behavior

- **Database-clock leases.** On PostgreSQL and SQL Server, lease expiry is judged and stamped with the database's statement clock, inside the statement that uses it. Clock skew between nodes cannot reclaim a healthy job. To drive due times and leases in a test, use the [PostgreSQL test clock](../testing.md#postgresql-test-clock) and pass its connection string to `UsePostgreSql`.
- **Claims** take at most 100 rows per transaction, claim a root and its descendants together, and return work only after the commit. Skipped or excess work stays eligible for the next pass.
- **Cluster limits.** PostgreSQL and SQL Server enforce `ClusterMaxConcurrency` inside each claim with a transaction-owned lock per limited job.
- **Retries of store calls.** A call outside your unit runs on its own transaction. A transient fault before the commit, such as a deadlock or a dropped connection, is retried on a new connection, up to three attempts. A fault once the commit started, or a command that ran past `CommandTimeout`, surfaces unchanged and is never replayed. A call never joins your `TransactionScope`. See [autonomous calls](../sql.md#store-statement-kit-for-provider-authors).
- **Writes inside your unit never retry, commit, or take a savepoint.** Your unit owns the replay.
- **Cancellation.** A cancelled store call throws `OperationCanceledException` on every database, including when the cancel interrupts a SQL Server statement. Catch `OperationCanceledException`, not `SqlException`.
- **Key locks.** Keyed and idempotency locks take one command per acquisition, in sorted order for a batch, with one 30-second contention budget and a 60-second command timeout. Contention throws `TimeoutException` without aborting your transaction. Locks already taken stay owned by that transaction until it ends.
- **Chain deletes.** Deleting a time job deletes its whole descendant subtree in one transaction. A child appended at the same moment makes the delete fail on the foreign key, and the store retries it up to three more times with jittered backoff. If the retries run out, the tree stays intact and the call returns a failed `JobResult`. The finished-run purge retries each batch of chains the same way. Reissuing the delete is safe.
- **Cron materialization.** One transaction locks the definition, inserts or recognizes the one `Idle` occurrence for the instant, and advances the schedule. A crash leaves exactly one claimable occurrence and never a skipped tick.

### Contract storage

Every executable row stores its own `(Function, ContractVersion, Request bytes)`. A cron occurrence copies its definition's tuple when it is created and keeps those exact bytes across retries and restarts.

| Row | Stored contract and context |
| --- | --- |
| Time job | Required function and version. Nullable request bytes, correlation, causation, and tenant |
| Cron definition | Required function and version. Nullable request bytes and lineage. Always system scope |
| Cron occurrence | Its own required function and version. Nullable request bytes, correlation, causation, and tenant. Always system scope |

- `Function` holds 1 to 200 UTF-16 code units and `ContractVersion` 1 to 100. Both compare ordinally and case-sensitively. Edge whitespace, control characters, and invalid surrogates are rejected without trimming. Embedded spaces are allowed.
- `CorrelationId` also compares character for character, so `C-42` and `c-42` are different. Its index serves the lookup.
- `JobContract.InitialVersion` (`"1"`) is a CLR default, not a database default. Every writer must supply a version.
- Constructing a `JobFunctionDescriptor` validates a name and version without registering it.
- Each run also stores nullable `Culture` and `UICulture` values of at most 128 characters.

### Keyed scheduling storage

Keyed scheduling ([scheduling.md](scheduling.md#keyed-deadlines)) uses five nullable time-job columns. The names below are the SQL Server ones. PostgreSQL uses snake_case:

| Column | Meaning |
| --- | --- |
| `BusinessKey` | The ordinal caller key, at most 200 UTF-16 code units |
| `IntentFingerprint` | SHA-256 of the durable intent, 64 lowercase hex characters |
| `FingerprintAlgorithm` | The recorded algorithm. The current writer uses `v1`. At most 16 characters |
| `Generation` | A positive generation within tenant or system scope, function, and business key |
| `IsCurrentGeneration` | Marks the current generation, independent of execution status |

- Ordinary jobs have all five null. Only the keyed API sets a business key. A run id, description, correlation id, or argument field never becomes one.
- A check constraint requires all five null, or all five set with a positive generation. Keyed rows have no parent, run condition, or workflow.
- Four unique filtered indexes enforce one current generation and unique generation history per key, separately for system and tenant scope.
- Keyed rows never expire. Include them in storage sizing and backups.

---

## Headless.Jobs.PostgreSql

The job store on PostgreSQL, with `SKIP LOCKED` claims.

### Setup

```bash
dotnet add package Headless.Jobs.PostgreSql
dotnet add package Headless.Coordination.PostgreSql
```

```csharp
using Headless.Hosting;
using Headless.Jobs;

builder.Services.AddHeadlessCoordination(setup =>
{
    setup.UsePostgreSql(connectionString);
    setup.ConfigureOptions(o => o.ClusterName = "orders");
});
builder.Services.AddHeadlessJobs(jobs =>
{
    jobs.UsePostgreSql(connectionString);
    jobs.ConfigureJob<OrderReminderRequest>(new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed });
});
```

Add the module of each project that declares jobs, as in [Jobs setup](../jobs.md#headlessjobs). Then run `dotnet MyApp.dll resources provision`.

**Verify:** the `jobs-storage-postgresql` readiness check is `Healthy`. It runs `SELECT 1` and writes nothing. When the application already has a `sql-postgresql` or `dbcontext-*` check on the same database, that check keeps its name and takes over the `jobs` tag.

### Configuration

`UsePostgreSql` has these forms:

| Call | Connection |
| --- | --- |
| `UsePostgreSql(connectionString)` | The given string |
| `UsePostgreSql(configuration)` | Binds `PostgreSqlJobsOptions` from the section you pass |
| `UsePostgreSql(options => ...)` or `UsePostgreSql((options, provider) => ...)` | What the callback sets |
| `UsePostgreSql()` | Binds `Headless:Jobs:PostgreSql` when present, else the connection that `AddPostgreSqlSql` registered ([shared connection](../sql.md#shared-connection-and-schema-for-storage-features)) |

`PostgreSqlJobsOptions.DataSource` takes a `NpgsqlDataSource` that you own. It takes precedence over `ConnectionString`, and the store never disposes it. Use it for password rotation, plugins, or a shared pool. Size that pool for every consumer of it, as [sql.md](../sql.md#shared-connection-and-schema-for-storage-features) describes.

To enlist in `unit.Jobs`, the unit of work and the store must use the same database.

### Design and runtime behavior

- Claims time jobs and cron occurrences with `FOR UPDATE SKIP LOCKED`, so nodes take disjoint rows.
- Enforces `ClusterMaxConcurrency` with `pg_try_advisory_xact_lock` per limited job.
- Keys every Jobs row with UUIDv7.
- The package is marked `IsAotCompatible`. The parameterless and `IConfiguration` overloads bind configuration and carry the usual trimming warnings.

---

## Headless.Jobs.SqlServer

The job store on SQL Server and Azure SQL.

### Setup

```bash
dotnet add package Headless.Jobs.SqlServer
dotnet add package Headless.Coordination.SqlServer
```

```csharp
using Headless.Hosting;
using Headless.Jobs;

builder.Services.AddHeadlessCoordination(setup =>
{
    setup.UseSqlServer(connectionString);
    setup.ConfigureOptions(o => o.ClusterName = "orders");
});
builder.Services.AddHeadlessJobs(jobs =>
{
    jobs.UseSqlServer(connectionString);
    jobs.ConfigureJob<OrderReminderRequest>(new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed });
});
```

Add the module of each project that declares jobs, as in [Jobs setup](../jobs.md#headlessjobs). Then run `dotnet MyApp.dll resources provision`, and turn on [`READ_COMMITTED_SNAPSHOT`](#turn-on-read_committed_snapshot).

**Verify:** the `jobs-storage-sqlserver` readiness check is `Healthy`. It runs `SELECT 1` and writes nothing. When the application already has a `sql-sqlserver` or `dbcontext-*` check on the same database, that check keeps its name and takes over the `jobs` tag.

### Configuration

`UseSqlServer` has the same forms as [`UsePostgreSql`](#headlessjobspostgresql): a connection string, an `IConfiguration` section, an options callback with or without the service provider, and a parameterless form. The parameterless form binds `Headless:Jobs:SqlServer` when present, and else uses the connection that `AddSqlServerSql` registered. `SqlServerJobsOptions` has only `ConnectionString` and `CommandTimeout`.

### Turn on `READ_COMMITTED_SNAPSHOT`

Run Jobs on a database with `READ_COMMITTED_SNAPSHOT` on. With it off, a plain read takes shared locks, so reads and job updates can deadlock under load. The scheduler's search for the next due run and its count of live runs skip locked rows, but other reads, such as `IJobInspector.GetRunAsync`, do not. The store retries the loser, but SQL Server can take about five seconds to end a deadlock, and both sides wait that long.

- EF Core turns the setting on when it creates the database, and Azure SQL Database has it on by default. A database that a script or an administrator created has it off.
- The setting covers the whole database. Your own reads stop waiting for uncommitted writes and return the last committed row. Before you turn it on, check any code that relies on that wait, such as a read that decides a later write.
- Stop every host first. The change waits until no other connection uses the database.

```sql
ALTER DATABASE [orders] SET READ_COMMITTED_SNAPSHOT ON;
```

**Verify:** `SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = DB_NAME();` returns `1`.

### Design and runtime behavior

- Selects claim candidates with `UPDLOCK`, `READPAST`, `ROWLOCK`, and `READCOMMITTEDLOCK`. Claims behave the same with or without `READ_COMMITTED_SNAPSHOT`.
- **The scheduler's search skips locked rows** when it looks for the next due time job, cron occurrence, or workflow deadline. With the setting off, it leaves a locked candidate out. If your own transaction updates a waiting run while the scheduler looks, and nothing wakes the scheduler after the commit, the fallback sweep can start that run up to `FallbackIntervalChecker` plus one second late, about 31 seconds by default. Keep such transactions short.
- **Cleanup sweeps skip locked rows.** The next pass picks them up.
- `READPAST` skips row locks, not page locks, so page locking or lock escalation can still block claimers. The package does not change `LOCK_ESCALATION`. Measure contention and lock memory before you change database settings.
- Enforces `ClusterMaxConcurrency` with a transaction-owned `sp_getapplock` per limited job.
- Keys every Jobs row with a sequential SQL Server comb GUID, so clustered primary keys do not fragment.
- Without `READ_COMMITTED_SNAPSHOT`, a call on the injected scheduler or managers that changes a row the same unit inserted blocks until it times out ([what enlists](atomic-enqueue.md#what-enlists-and-what-does-not)).
- The package is marked `IsAotCompatible`.

---

## Headless.Jobs.Sqlite

The job store on SQLite, for one host with an embedded database file.

### Setup

```bash
dotnet add package Headless.Jobs.Sqlite
dotnet add package Headless.Coordination.Sqlite
```

```csharp
using Headless.Hosting;
using Headless.Jobs;

const string sqlite = "Data Source=app.db";

builder.Services.AddHeadlessCoordination(setup => setup.UseSqlite(sqlite));
builder.Services.AddHeadlessJobs(jobs => jobs.UseSqlite(sqlite));
```

Add the module of each project that declares jobs, as in [Jobs setup](../jobs.md#headlessjobs). Then run `dotnet MyApp.dll resources provision`. Use a file, not `:memory:`, because the store opens connections of its own.

**Verify:** the `jobs-storage-sqlite` readiness check is `Healthy`.

### Configuration

`UseSqlite` has the same forms as [`UsePostgreSql`](#headlessjobspostgresql). The parameterless form binds `Headless:Jobs:Sqlite` when present, and else uses the connection that `AddSqliteSql` registered. `SqliteJobsOptions` has only `ConnectionString` and `CommandTimeout`.

### Design and runtime behavior

- **The store takes the host's `TimeProvider` as its clock.** Run every process that opens the file on the host that holds it.
- **Writers are serialized per file.** Run `PRAGMA journal_mode=WAL;` once on the file. In the default journal mode, a commit waits for every read in progress, so a call that stores a job can throw `SqliteException` after the connection's `Default Timeout` (30 seconds). The scheduler waits the same way to claim a job and to renew a lease. See [SQLite in the kit](../sql.md#sqlite-in-the-kit).
- **Keyed scheduling, idempotency keys, and `ClusterMaxConcurrency` are not supported.** See [backend support](#backend-support).
- Keys every Jobs row with UUIDv7.
- The package is marked `IsAotCompatible`.
