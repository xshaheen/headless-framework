---
domain: Jobs (Background Jobs)
packages: Jobs
---

# Jobs (Background Jobs)

> Background job scheduler for .NET: one-off, delayed, and cron jobs declared as classes, registered by the project's generated module, stored in memory or in PostgreSQL, SQL Server, or SQLite, and coordinated across nodes.

## Orientation

Use `Headless.Jobs` for every background job in an app built on Headless. Do not add Hangfire or Quartz.

| Package | Role | Install when |
| --- | --- | --- |
| `Headless.Jobs` | The scheduler, `AddHeadlessJobs`, the in-memory store, health checks, the host manifest section, and OpenTelemetry | Always |
| `Headless.Jobs.PostgreSql` / `.SqlServer` | The durable job store on that database | Jobs must survive a restart or run on several nodes (the usual case) |
| `Headless.Jobs.Sqlite` | The durable job store on an embedded database file | One host must keep its jobs across restarts |
| `Headless.Jobs.Sql` | The relational store that the three database packages share | Never by name. Each database package brings it |
| `Headless.Jobs.Dashboard` | The Jobs module of the unified dashboard | Operators need to see and act on runs |
| `Headless.Jobs.Testing` | In-process `JobWorkflowTestHarness` with controllable clock, step stubs, and invocation counts | Unit-testing workflows without external infrastructure |
| `Headless.Jobs.Abstractions` | The contracts, `[Job]`, and `ConfigureJobs` | In a project that declares jobs or schedules them, when its host owns the scheduler |

The default path:

1. Declare a job as a class that implements `IJob` (no arguments) or `IJob<TArgs>` and carries `[Job("owner.name")]`. Add `Cron = "0 0 2 * * *"` for a recurring job: six fields, seconds first. State its failure policy, on the attribute or as the host default.
2. Declare each project's module (`public sealed partial class AppModule : IModule;`), add it with `services.AddModule<MyApp.AppModule>()`, register a coordination provider and then Jobs with `AddHeadlessJobs`, and pick the store with `UsePostgreSql(...)`, `UseSqlServer(...)`, or `UseSqlite(...)`.
3. Schedule work with the injected `IJobScheduler`, or with `unit.Jobs` when the job must commit with your business writes.
4. Run `seed` (or `deploy`) as a deploy step so declared cron jobs exist.

## Agent Rules

- **A job is a class, never a method.** It is a top-level, non-abstract, non-generic `public` or `internal` class that implements exactly one of `IJob` or `IJob<TArgs>` and carries `[Job("owner.name")]`. The identity is durable and stored with every run.
- **A `[Job]` class needs no registration of its own.** The build adds it to the module its project declares, a `partial` class that implements `IModule`. Call `services.AddModule<MyApp.AppModule>()` once per project that declares jobs, including the host's own, never a call per job or `options.AddModule<...>()` inside `AddHeadlessJobs`. A project that declares no module, or whose module is not added, contributes no jobs. A library adds its own module in its setup method and never calls `AddHeadlessJobs`. See [declaring.md](jobs/declaring.md#register-jobs).
- **There is no `app.UseJobs()`.** `AddHeadlessJobs` registers hosted services that start the scheduler.
- **Schedule through `IJobScheduler`, addressed by type.** `EnqueueAsync(new CloseDayArgs(day), ct)` for a job with arguments, `EnqueueAsync<CloseDayJob>(ct)` for one without. There is no function-name or descriptor overload. Absolute times are `DateTimeOffset`; a `DateTime` does not compile.
- **Pick the receiver for the transaction.** Schedule through `unit.Jobs`, `unit.TimeJobs`, or `unit.CronJobs` to commit the job with the unit's business writes. The injected `IJobScheduler` and managers never enlist, whatever unit is open around them. Cancel, pause, resume, requeue, update, and delete exist only there: call them after the unit's block. See [atomic-enqueue.md](jobs/atomic-enqueue.md).
- **Write handlers for at-least-once execution.** A retry, a crash re-run under `NodeDeathPolicy.Retry`, or a requeue runs the handler again. Use `JobContext.Id`, stable across those runs, as the deduplication key for side effects. A follow-up job scheduled through `unit.Jobs` commits with your writes, not with the job's completion, so key it with `JobOptions.IdempotencyKey` built from `JobContext.Id` plus the step name.
- **Choose `OnNodeDeath` for non-idempotent jobs.** Set `NodeDeathPolicy.MarkFailed` or `Skip`. The default `Retry` re-runs a job after its node crashes.
- **Give every job a failure policy.** Declare `[Job(id, FailurePolicy = typeof(TPolicy))]`, replace it with `Tune(id, j => j.FailurePolicy<TPolicy>())`, or set `options.DefaultFailurePolicy(...)`. A host that registers a job with none of these does not start, even when the host only schedules. For a job that must not retry, use `NoRetryFailurePolicy`. Startup policies (`ConfigureDefaults`, `ConfigureJob<TRequest>`, `Tune(...).Options(...)`) reject `Retries`. See [failures.md](jobs/failures.md#failure-policy).
- **Declare startup-known cron jobs in code.** Use `[Job(..., Cron = ...)]` or `options.SeedRecurringJob(key, ...)`, applied by the `seed` deploy step. `ScheduleRecurringAsync` and `ICronJobManager.AddAsync` insert a new definition on every call, so calling them at startup on N replicas creates N definitions that each fire. See [recurring.md](jobs/recurring.md#seeded-recurring-jobs).
- **Set a distinct `options.SeedOwner("...")` per app** when apps share one Jobs store, and the same owner on every host of one app. Otherwise apps delete each other's seeded rows.
- **Give cron definitions no tenant.** Cron is always system scope. Fan out to tenant-scoped time jobs with an explicit `JobOptions.TenantId`. See [tenancy.md](jobs/tenancy.md).
- **Culture propagates to time jobs by default, never ambiently to cron.** `SchedulerOptionsBuilder.PropagateCulture` (`true` by default) captures `CultureInfo.CurrentCulture` and `CultureInfo.CurrentUICulture` when scheduling non-system time jobs and restores them around handler attempts, retries, and failure callbacks. Cron definitions never capture ambient culture; set `[Job(Culture = ..., UICulture = ...)]` or `RecurringJobOptions.Culture`/`UICulture` explicitly when a recurring job needs a fixed culture. See [scheduling.md](jobs/scheduling.md#culture-propagation).
- **Treat `(Function, ContractVersion, Request bytes)` as a durable contract.** Bump `[Job(ContractVersion = ...)]` when the argument schema changes. Nothing infers it from CLR names.
- **Use a durable store for real work.** Without a database package, jobs live in memory and are lost on restart.
- **Register coordination before a durable store.** Call `AddHeadlessCoordination(c => c.Use…(conn))` before `AddHeadlessJobs`. A store does not register it. Without it, startup throws `InvalidOperationException` naming `AddHeadlessCoordination`.
- **Map no Jobs table in your `DbContext`.** The stores write their own SQL. Add no Jobs entity and no Jobs migration. Create the tables with `resources provision` or `deploy`. To read run state, use `IJobInspector`. See [querying Jobs data](jobs/storage.md#query-jobs-data).
- **Do not install a Jobs cache package.** Cron-expression caching reuses the host's `ICache` when one is registered.
- **Use `ClusterMaxConcurrency` for a cluster-wide limit.** `MaxConcurrency` limits one node, so N nodes run N times the limit. A cluster limit needs the PostgreSQL or SQL Server store, or the in-memory one. See [execution.md](jobs/execution.md#cluster-wide-concurrency).
- **Prevent overlapping cron runs with `OnOverlap = CronOverlapPolicy.Skip`.** A check inside the job sees only its own node.
- **Keep `ShutdownTimeout` equal to `HostOptions.ShutdownTimeout`.** Jobs cannot read the host's timeout.
- **In tests, call `options.DisableBackgroundServices()`** to schedule without executing, and add `DisableStartupInitialization()` to skip store access at startup. See [testing.md](jobs/testing.md).
- **Hosts that share one Jobs database share one `Headless:Prefix`**, or use distinct coordination `ClusterName` values. With different prefixes, each host misses the others in its membership view and the orphan sweep reclaims their live rows. Changing the prefix on such a fleet needs a full stop, not a rolling deploy. See [Isolation prefix](utilities.md#isolation-prefix).

## Choose an API

| Task | Use | Not |
| --- | --- | --- |
| Run a job now, after a delay, or at an instant | `IJobScheduler.EnqueueAsync`, `ScheduleAfterAsync`, `ScheduleAsync` | `ITimeJobManager.AddAsync` with a hand-built entity |
| Commit a job with business writes | `unit.Jobs` inside `IUnitOfWorkFactory.RunAsync(db, ...)` | The injected `IJobScheduler` |
| A recurring job known at startup | `[Job(Cron = ...)]` or `SeedRecurringJob`, plus the `seed` step | `ScheduleRecurringAsync` at startup |
| A recurring job a user creates | `ScheduleRecurringAsync` | A seeded declaration |
| Keep jobs off weekends, holidays, or out-of-hours | A [schedule policy](jobs/scheduling.md#schedule-policies) | Checking the calendar inside the handler |
| Deduplicate repeated enqueues for a while | `JobOptions.IdempotencyKey` plus `IdempotencyTtl` | A keyed schedule |
| One deadline per business key, replaceable | `ScheduleKeyedAsync`, `ReplaceKeyedAsync`, `CancelKeyedAsync` | An idempotency key |
| Run step B after A succeeds or fails | `JobWorkflow` with `Then` and `Catch` | Scheduling B from inside A |
| Branch exclusively onto one named workflow path | `Decide(...)`, `JobDecisionPath`, and `context.Decide(path)` | Conditional enqueueing or empty-step flags |
| Pass durable typed data between workflow steps | `JobStepKey<T>`, `Named(key)`, `SetResult`, `GetStepResultAsync`, or typed `FanOut(key, ...)` + `GetJoinBranchResultsAsync` | Stashing results in an ad-hoc table or mutating arguments |
| Pause a workflow for an external reply with a timeout | `JobSignalKey<T>`, `WaitFor`, `IJobScheduler.SignalAsync` (or `unit.Jobs.SignalAsync`), `context.GetSignalAsync` | Polling loops or ad-hoc correlation tables |
| Undo prior workflow steps on unhandled failure, cancellation, or deadline | `CompensateWith`, `context.RegisterCompensationAsync`, `JobCompensationOptions` | Ad-hoc cleanup inside `Catch` or swallowing failures |
| Bound how long a whole workflow may run | `JobWorkflow.Named(...).Deadline(TimeSpan)` or `.Deadline(DateTimeOffset)` | Checking wall-clock time inside handlers or cancelling from a cron job |
| Repair a halted rollback (`CompensationFailed`), retry a failed workflow, or audit transitions | `ResumeCompensationAsync`, `SkipCompensationAsync`, `ResolveWorkflowAsync`, `RetryWorkflowAsync`, `GetWorkflowEventsAsync` | Manually editing database rows or requeuing workflow steps or undo jobs |
| Resume a long job across retries or crashes | `JobCheckpointKey<T>`, `SaveCheckpointAsync`, `GetCheckpointAsync` | Storing progress in static or in-memory state |
| Read run state from application code, or check whether a job is still live | `IJobInspector`, or `unit.JobInspector` inside a unit | `IJobPersistenceProvider` or your own queries on the job tables |
| Remove the stored request data of finished runs | `IJobScheduler.ErasePayloadsAsync` | Deleting the runs, or editing job tables |
| Bring back a failed run | `RequeueAsync` or `RequeueOccurrenceAsync` | Re-enqueueing a copy |
| Fail a run without retrying | `return OrderErrors.Closed();`, the same `Error` a request handler returns | Returning `Result.Success` after a failure, or throwing and letting the retries burn |
| Stop a run with an explicit status (e.g., `Skipped`) without retrying | `throw new TerminateExecutionException(...)` | Swallowing the exception and returning |

## Headless.Jobs

The scheduler: `AddHeadlessJobs`, background services, the bounded worker pool, the in-memory store, health checks, the host manifest section, and OpenTelemetry instrumentation.

### Setup

```bash
dotnet add package Headless.Jobs
dotnet add package Headless.Jobs.PostgreSql
dotnet add package Headless.Coordination.PostgreSql
dotnet add package Headless.UnitOfWork.EntityFramework
```

Declare a job, register Jobs on PostgreSQL, and schedule:

```csharp
using Headless.Hosting;
using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;
using Microsoft.EntityFrameworkCore;

builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
// Lets unit.Jobs commit a job in the context's own transaction.
builder.Services.AddEntityFrameworkUnitOfWork();
// Node identity and dead-node recovery for the durable store. Register it before Jobs.
builder.Services.AddHeadlessCoordination(setup => setup.UsePostgreSql(connectionString));
// Registers what this project declares, its [Job] classes included. One line per project.
// The project declares it once, in namespace MyApp: public sealed partial class AppModule : IModule;
builder.Services.AddModule<MyApp.AppModule>();
builder.Services.AddHeadlessJobs(options =>
{
    // Every job needs a failure policy. This one covers each job that declares none.
    options.DefaultFailurePolicy(policy => policy.Delayed(3, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10)));
    options.UsePostgreSql(connectionString);
});

// A recurring job without arguments: six cron fields, seconds first. The next run repeats a failed one, so it never retries.
[Job("maintenance.cleanup", Cron = "0 */5 * * * *", FailurePolicy = typeof(NoRetryFailurePolicy))]
public sealed class CleanupJob(ILogger<CleanupJob> logger) : IJob
{
    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken ct)
    {
        logger.LogInformation("Running cleanup");
        return ValueTask.FromResult(Result.Success);
    }
}

// A job with an argument; OrderRequest addresses it.
[Job("orders.process")]
public sealed class ProcessOrderJob(IOrderService orders) : IJob<OrderRequest>
{
    public async ValueTask<Result> ExecuteAsync(JobContext<OrderRequest> context, CancellationToken ct)
    {
        await orders.ProcessAsync(context.Request, ct);

        return Result.Success;
    }
}

public sealed class OrderService(IJobScheduler scheduler)
{
    public Task<Guid> ScheduleAsync(OrderRequest request, CancellationToken ct) =>
        scheduler.EnqueueAsync(request, new JobOptions { Description = "process-order" }, ct);
}
```

Run `dotnet MyApp.dll deploy` before workers start. It creates the Jobs tables and gives `maintenance.cleanup` its cron row. [storage.md](jobs/storage.md) covers SQL Server, SQLite, and the store options. For in-memory jobs (tests, local development), omit the store call and the coordination call.

**Verify:**

- `dotnet MyApp.dll describe` lists `maintenance.cleanup` and `orders.process` in the `jobs` section, with `runState` `runs-here`.
- The `jobs` and `jobs-storage-postgresql` readiness checks report `Healthy` once the host has started.
- An `EnqueueAsync` call returns an id, and the handler runs. An argument type no added module declares throws `JobFunctionNotFoundException`.

### Configuration

Scheduler settings, with their defaults:

```csharp
using System.Text.Json;

builder.Services.AddHeadlessJobs(options =>
{
    options.ConfigureScheduler(scheduler =>
    {
        scheduler.MaxConcurrency = 10; // default: processor count
        scheduler.IdleWorkerTimeOut = TimeSpan.FromMinutes(1); // default: 1 min
        scheduler.LeaseDuration = TimeSpan.FromMinutes(5); // default: 5 min
        scheduler.LeaseRenewalInterval = null; // null → LeaseDuration / 3
        scheduler.ShutdownTimeout = TimeSpan.FromSeconds(30); // default: 30s; keep equal to HostOptions.ShutdownTimeout
        scheduler.ProgressReportInterval = TimeSpan.FromSeconds(2); // default: 2s; least time between progress writes
        scheduler.FallbackIntervalChecker = TimeSpan.FromSeconds(30); // default: 30s
        scheduler.SchedulerTimeZone = TimeZoneInfo.Utc; // default: UTC; must be an IANA zone, the same on every node
        scheduler.DeadNodeReconcileInterval = null; // durable store; null → coordination DeadRetentionWindow / 2 (15s)
        scheduler.StartMode = JobsStartMode.Immediate; // or Manual
        scheduler.MaxChainDepth = 10; // default: 10; range 1..JobWorkflow.MaxStructuralDepth (64)
        scheduler.MaxWorkflowNodes = 512; // default: 512; total nodes allowed per workflow enqueue
        scheduler.MaxDecisionPaths = 64; // default: 64; maximum declared paths per decider step
        scheduler.MaxUnmatchedSignalReplies = 1_000; // default: 1,000; active unmatched early replies per (scope, signal)
        scheduler.MaxCompensationsPerStep = 32; // default: 32; descriptors allowed on one workflow step
        scheduler.MaxCompensationsPerWorkflow = 512; // default: 512; descriptors allowed across one workflow
        scheduler.MaxCompensationPayloadBytes = 64 * 1024; // default: 64 KiB uncompressed per undo payload
        scheduler.MaxWorkflowCompensationBytes = 8 * 1024 * 1024; // default: 8 MiB cumulative undo payload bytes per workflow
        scheduler.NodeId = "my-node"; // in-memory store only; the durable store uses the coordination owner tag
    });
    options.SetSignalEarlyReplyLifetime(TimeSpan.FromHours(24)); // default: 24 hours
    options.SetSignalTombstoneRetention(TimeSpan.FromDays(30)); // default: 30 days
    options.SetDefaultCompensationAttemptTimeout(TimeSpan.FromMinutes(5)); // default: 5 min per undo attempt
    options.SetWorkflowCancellationGrace(TimeSpan.FromMinutes(2)); // default: 2 min before store force-terminates cancelled steps
    options.SetWorkflowDispatchGrace(TimeSpan.FromMinutes(10)); // default: 10 min before unclaimed workflow members expire Failed

    options.ConfigureStorage(storage => storage.Schema = "background"); // default: "headless"
    options.ConfigureRetention(retention =>
    {
        retention.Succeeded = TimeSpan.FromDays(1); // default: null (kept forever); also DueDone, Cancelled, Skipped
        retention.Failed = TimeSpan.FromDays(15); // default: null (kept forever)
        retention.CronOccurrenceSucceeded = TimeSpan.FromDays(15); // default: null (follows Succeeded)
        retention.CronOccurrenceFailed = TimeSpan.FromDays(30); // default: null (follows Failed)
    });
    options.SetWorkflowRetention(TimeSpan.FromDays(7)); // default: off (null); deletes expired final workflows automatically
    options.SetMaxJobValueBytes(64 * 1024); // default: 64 KiB before compression; caps step results and checkpoints
    options.SetExceptionHandler<MyJobExceptionHandler>();
    options.UseGZipCompression(); // compress stored arguments; decompression capped at 64 MiB
    options.SeedOwner("billing"); // default: "default"; distinct per app that shares the Jobs store
    options.ConfigureRequestJsonOptions(json =>
    {
        json.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    });
});
```

| Setting | Where it is described |
| --- | --- |
| `MaxConcurrency`, `MaxLongRunningConcurrency`, priorities, `DefaultTimeout`, execution timeouts | [execution.md](jobs/execution.md#concurrency-and-priority-on-one-node) |
| `LeaseDuration`, `LeaseRenewalInterval`, `CancellationObservationInterval`, `FallbackIntervalChecker` | [execution.md](jobs/execution.md#leases) |
| `ShutdownTimeout` | [execution.md](jobs/execution.md#shutdown-and-drain) |
| `SchedulerTimeZone`, `DefaultMissedRunPolicy`, `DefaultMissedRunGraceSeconds`, `DefaultOverlapPolicy`, `FingerprintSweepInterval`, `FingerprintSweepBatchSize` | [recurring.md](jobs/recurring.md) |
| `MaxChainDepth` | [scheduling.md](jobs/scheduling.md#typed-job-workflows) |
| `DefaultFailurePolicy`, `ConfigureRetries`, `SetExceptionHandler` | [failures.md](jobs/failures.md) |
| `ConfigureDefaults`, `ConfigureJob<TRequest>` | [scheduling.md](jobs/scheduling.md#set-startup-defaults) |
| `Tune`, `RunOnly`, `Headless:Jobs:Jobs:{identity}` | [declaring.md](jobs/declaring.md#tune-jobs-and-filter-what-a-host-runs) |
| `SeedRecurringJob`, `SeedOwner`, `IgnoreSeedDefinedCronJobs`, `UseJobsSeeder` | [recurring.md](jobs/recurring.md#seeded-recurring-jobs) |
| `ConfigureStorage`, `UsePostgreSql`, `UseSqlServer`, `UseSqlite` | [storage.md](jobs/storage.md) |
| `ConfigureRetention`, `SetWorkflowRetention` | [operations.md](jobs/operations.md#finished-run-retention) |
| `DisableBackgroundServices`, `DisableStartupInitialization` | [testing.md](jobs/testing.md) |

- `UseGZipCompression()` caps decompression at 64 MiB. Use `UseGZipCompression(maxDecompressedBytes)` only when the app deliberately supports a different bounded size.
- `ConfigureStorage(configuration.GetSection("Headless:Jobs:Storage"))` binds the storage options from configuration.
- Configure Jobs tenancy only through `AddHeadlessTenancy(tenancy => tenancy.Jobs(...))`.

### Runtime behavior

- Registers `IJobScheduler`, `ITimeJobManager`, `ICronJobManager`, and `IJobInspector` as singletons, plus the `unit.Jobs`, `unit.TimeJobs`, `unit.CronJobs`, and `unit.JobInspector` accessors on `IUnitOfWork`.
- Accepts one durable store per host. A second registration on the same builder throws `InvalidOperationException`; with none, the in-memory store is used.
- Registers the scheduler, fallback, and execution hosted services unless `DisableBackgroundServices()` is called, and a post-commit worker always.
- Registers `TimeProvider.System` and a Version 7 `IGuidGenerator` as replaceable defaults. Jobs never reads an ambient clock or creates random GUIDs itself.
- Builds one frozen job registry per host from the modules that host added, resolved against that host's `IConfiguration`, so several hosts in one process do not interfere.
- Adds the `jobs` and `jobs-scheduler` readiness checks when background services run, and the `jobs` host manifest section always ([operations.md](jobs/operations.md)).
- Adds the tenancy schedule and execute middleware, which do nothing until tenancy is enabled ([tenancy.md](jobs/tenancy.md)).

## Generator diagnostics

The build reports a mistake in a `[Job]` class or in Jobs middleware as one of `HF001`–`HF027`. All are compile errors except `HF026` and `HF027`, which warn that a request gets no schema and leave the job registered. [Headless diagnostics](diagnostics.md#hf001) explains each one with the wrong code, the fix, and what suppressing it loses. The module still holds every job no rule reports, except when two jobs clash (`HF005`, `HF011`), so one broken job causes no second error where the host names the module. A project that declares no module gets no `HF` rule either, because none of its jobs are registered.

## Topics

Read this file on every Jobs task. Read a topic file when its row matches the task.

| Read when | Topic |
| --- | --- |
| Declaring a job class, registering a project's or a library's jobs, tuning a job per host, splitting jobs between hosts with `RunOnly`, versioning job arguments, adding Jobs middleware, or publishing trimmed or native AOT | [declaring.md](jobs/declaring.md) |
| Scheduling a job now, later, or at an instant; setting per-call or startup options; deduplicating enqueues; restricting jobs to a business calendar (schedule policies); scheduling a keyed deadline; cancelling a job; building a job chain; or using `ITimeJobManager` or `ICronJobManager` | [scheduling.md](jobs/scheduling.md) |
| Committing a job in the same transaction as business writes, or deciding between `unit.Jobs` and the injected scheduler | [atomic-enqueue.md](jobs/atomic-enqueue.md) |
| Running jobs in a multi-tenant host, or fanning a cron job out per tenant | [tenancy.md](jobs/tenancy.md) |
| Adding a cron job, seeding recurring jobs, creating one at run time, publishing a message from one, pausing or resuming one, or handling missed runs, overlap, time zones, or DST | [recurring.md](jobs/recurring.md) |
| Configuring retries and failure policies, handling exceptions, alerting on failed runs, choosing what a node crash does, or requeueing a failed run | [failures.md](jobs/failures.md) |
| Limiting concurrency per node or across the cluster, reporting progress, sizing leases, draining on shutdown, or diagnosing node identity and dead-node recovery | [execution.md](jobs/execution.md) |
| Choosing or wiring the PostgreSQL, SQL Server, or SQLite store, creating its tables, or querying Jobs data | [storage.md](jobs/storage.md) |
| Wiring readiness checks, reading the `describe` manifest, adding OpenTelemetry, deleting finished runs after a retention window, reading attempt history or failure fingerprints, inspecting runs from code, erasing stored payloads, or adding the Jobs dashboard | [operations.md](jobs/operations.md) |
| Unit-testing a job handler or configuring a test host that uses Jobs | [testing.md](jobs/testing.md) |
| Implementing your own `IJobPersistenceProvider` | [custom-persistence.md](jobs/custom-persistence.md) |
