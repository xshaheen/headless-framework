---
domain: Jobs (Background Jobs)
packages: Jobs.Dashboard
---

# Operate and observe jobs

> Part of [Jobs](../jobs.md). Readiness checks, the `describe` host manifest, OpenTelemetry traces and metrics, finished-run retention, attempt history, failure fingerprints, reading runs from code, payload erasure, and the Jobs dashboard module.

## Readiness and host manifest

### Health checks

Jobs registers its readiness checks itself. There is no `AddJobsHealthChecks()` call. Each check carries the `ready`, `headless`, and `jobs` (`HeadlessHealthCheckTags.Jobs`) tags. `jobs` and `jobs-scheduler` also carry `host-state` (`HeadlessHealthCheckTags.HostState`), so the [`check` command](../utilities.md#health-check-command) skips them before the host starts. Each follows the rules in [Health checks](../utilities.md#health-checks), and `RemoveHealthChecks` removes one.

| Check | Registered when | Failure status | Fails when |
| --- | --- | --- | --- |
| `jobs` | Background services run (no `DisableBackgroundServices()`) | `Unhealthy` | Activation has not finished (the cron fingerprint drain after start is still running or retrying a failure), or host shutdown has begun. The host stops claiming work at shutdown, so a load balancer stops routing to it before the drain |
| `jobs-scheduler` | Background services run | `Degraded` | The scheduler loop is not running: someone called `IJobsHostScheduler.StopAsync`, or `StartMode = JobsStartMode.Manual` and nothing started it. The host stays in rotation while the check reports it dispatches nothing |
| `jobs-storage-postgresql`, `jobs-storage-sqlserver`, or `jobs-storage-sqlite` | `UsePostgreSql`, `UseSqlServer`, or `UseSqlite`; also tagged `database` | `Unhealthy` | The store cannot open a connection and run `SELECT 1`. The probe writes nothing. On the application's own database it [folds into](../utilities.md#health-checks) that database's `sql-*` or `dbcontext-*` check |

A scheduling-only host (`DisableBackgroundServices()`) gets only the storage check. To make `jobs-scheduler` fail readiness, call `ConfigureHeadlessHealthCheck("jobs-scheduler", o => o.FailureStatus = HealthStatus.Unhealthy)`, before or after `AddHeadlessJobs`.

### Host manifest

`AddHeadlessJobs` writes the `jobs` section of the host manifest that `RunHeadlessAsync(args)` prints for `describe` and that `MapHeadlessHostManifest` serves ([utilities.md](../utilities.md#host-manifest)). The section reads the host's frozen job registry, so it shows the tuning configuration applied and this host's `RunOnly` filter. A host without `AddHeadlessJobs` has no `jobs` section.

```json
{
  "functions": [
    {
      "name": "billing.close-day",
      "contractVersion": "1",
      "kind": "cron",
      "cronExpression": "0 0 2 * * *",
      "priority": "normal",
      "maxConcurrency": 2,
      "clusterMaxConcurrency": 4,
      "timeoutSeconds": 300,
      "missedRunPolicy": "coalesce",
      "missedRunGraceSeconds": 60,
      "overlapPolicy": "skip",
      "failurePolicy": {
        "immediateRetries": 0,
        "delayedRetries": 3,
        "delayedInitialDelaySeconds": 10,
        "delayedMaxDelaySeconds": 300
      },
      "runState": "runs-here"
    }
  ]
}
```

- **One entry per registered job,** ordered by name. `kind` is `cron` for a job with a schedule and `time` for one that runs only when scheduled. `cronExpression`, `missedRunPolicy`, `missedRunGraceSeconds`, and `overlapPolicy` appear only on cron jobs. An undeclared policy shows the scheduler default the seed would apply.
- **Effective tuning.** `priority` is `normal`, `high`, `low`, or `long-running`. `maxConcurrency` and `clusterMaxConcurrency` are the values after every `Tune` call and configuration entry, so `Headless:Jobs:Jobs:billing.close-day:Concurrency = 2` shows as `"maxConcurrency": 2`. `timeoutSeconds` appears when the job resolves to an execution timeout and is omitted when timeouts are off.
- **`failurePolicy`** always carries `immediateRetries` and `delayedRetries`. The delay fields appear only when `delayedRetries` is above zero, `failOn` (exception type names) only when the policy lists types, and `failWhenRules` (a count) only when it has predicates.
- **`runState`** is `runs-here` when this host runs background services and its `RunOnly` filter admits the job, and `registered-not-run-here` otherwise.
- **Request shape.** `requestSchema` and `requestExample` are JSON values that describe a typed job's request ([request schema](declaring.md#request-schema)). Both are omitted for a job that takes no request, was registered by hand, has a request the generator cannot describe, or runs on a host whose [naming policy](declaring.md#request-schema) would drop the declared names.
- **Not described:** the store, connection strings, and runtime state such as paused definitions or queued rows.

## OpenTelemetry instrumentation

Tracing and metrics are built into `Headless.Jobs`. There is no separate instrumentation package and no options. The spans and the meter share one name, `JobsDiagnostics.SourceName` (`"Headless.Jobs"`). Job code needs no changes.

Jobs uses the host's `IMeterFactory` when registered. In a test with a bare `ServiceCollection`, call `services.AddMetrics()` and pass that provider's factory and `JobsDiagnostics.SourceName` to `TelemetryRecorder.ForMeterFactory`. Without a factory, Jobs uses a process-wide meter that a name-based listener can collect.

```csharp
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

builder.Services.AddHeadlessJobs(); // instrumentation is built in; there is no extra call

// Subscribing is the only opt-in: nothing is recorded until a listener attaches.
builder
    .Services.AddOpenTelemetry()
    .WithTracing(tracing =>
    {
        tracing
            .AddJobsInstrumentation() // AddSource(JobsDiagnostics.SourceName)
            .AddOtlpExporter();
    })
    .WithMetrics(metrics =>
    {
        metrics
            .AddJobsInstrumentation() // AddMeter(JobsDiagnostics.SourceName)
            .AddOtlpExporter();
    });
```

- `AddJobsInstrumentation()` exists on `TracerProviderBuilder` (namespace `OpenTelemetry.Trace`) and `MeterProviderBuilder` (namespace `OpenTelemetry.Metrics`). `AddSource` or `AddMeter` with the source name is equivalent.
- A host with no listener pays one listener check per event and logs as before.
- To replace the spans, register your own `IJobsInstrumentation` after `AddHeadlessJobs()`.
- A tenant-scoped job's execution span carries `tenant.id` unless `TenantTelemetryOptions.EnrichTraces` is off. The tenant is never a metric tag.

**Verify:** after one job runs, your trace backend shows a `job.execute.timejob` span linked to the `job.schedule` span of the request that scheduled it, and `headless.jobs.execution.outcomes` has a `succeeded` point.

### Trace linking

Scheduling and running a job are separate traces, joined by a span link:

1. Every write that schedules a run starts a `job.schedule` span (kind `Producer`) as a child of the caller's current span. The row stores that span's W3C `traceparent` in its `TraceParent` column. When nothing listens to `Headless.Jobs`, the row stores the caller's current span instead, so a host that traces only ASP.NET Core still links its runs. With no current span, the row stores nothing.
2. The run starts its execution span as the root of a new trace, linked to the stored context. It never inherits the poll loop's span, the dispatching request, or a chain parent's span. A stored value that cannot be parsed starts an unlinked root instead of failing the run.

Jobs start with execution-context flow suppressed, so a job never inherits `Activity.Current`, a log scope, culture, or any other `AsyncLocal` from the request that scheduled it. The span link carries the trace lineage, correlation and causation carry the business lineage, and the tenant comes from the job's stored tenant.

| Write | `TraceParent` stored |
| --- | --- |
| Scheduling a time job, a batch, or a chain | The `job.schedule` span of that call, on every row of the tree (one span for a batch) |
| Keyed scheduling, including a supersede | The superseding call's span |
| Requeue of a time job or cron occurrence | Replaced with the requeue's span |
| Dashboard run-now of a cron job | The run-now request's span, on the on-demand occurrence |
| Ordinary update of a time job | Kept |
| Occurrence the scheduler generates from a cron definition | None: its run starts an unlinked root |
| Cron definition | Not stored |

The column holds one version-00 W3C `traceparent` (55 characters), whatever propagator the host configures. `tracestate` is not kept.

Every log entry written during a run's attempt (job middleware and the handler) carries `CausationTraceId`: the trace id of the stored `TraceParent`, which for a job scheduled from a request is the request's trace id. A requeue replaces `TraceParent` (see the table above), so after a requeue `CausationTraceId` holds the requeue request's trace id, not the original scheduler's. The run's own `TraceId` is its new root trace, so query `TraceId = <request trace id> OR CausationTraceId = <request trace id>` to find the request and the job lines together. A run with no stored context, such as a generated cron occurrence, gets no field. `AddHeadlessLogging()` adds the field; the value is on `CausalScope.CausationTraceId` for a host that builds its own logging. The attempt's entries also carry the job's tenant as `TenantId`, from the same profile's tenant enrichment ([multi-tenancy observability](../multi-tenancy/observability.md#observability)).

**Verify:** schedule a job from inside a request, run it, and find its entry by the request's trace id in `CausationTraceId`.

### Spans

| Span | Kind | When | Tags |
| --- | --- | --- | --- |
| `job.schedule` | Producer | Each scheduling write listed above | `headless.job.type`; `headless.job.function` when one function is scheduled; `headless.job.id` for a single time job, a requeue, or a run-now |
| `job.execute.timejob`, `job.execute.cronjoboccurrence` | Internal | One per run, a new trace root linked to the stored `TraceParent` | See the execution tags below |
| `job.complete` | Internal | A run finished, child of the execution span | `headless.job.id`, `headless.job.function`, `headless.job.duration_ms`, `headless.job.success`; status `Ok` or `Error` |
| `job.fail` | Internal | A run failed | `headless.job.id`, `headless.job.function`, `headless.job.retry_count`, `exception.type`, `exception.message`, `exception.stacktrace`; status `Error` |
| `job.cancel` | Internal | A run was cancelled | `headless.job.id`, `headless.job.function`, `headless.job.cancellation_reason`; status `Error` |
| `job.skip` | Internal | A run was skipped | `headless.job.id`, `headless.job.function`, `headless.job.skip_reason` |
| `job.deserialize.fail` | Internal | The stored request could not be deserialized | `headless.job.id`, `headless.job.function`, `exception.type`, `exception.message` |
| `seeding.start`, `seeding.complete` | Internal | Cron definition seeding | `headless.seeding.type`, `headless.seeding.environment` (the instance identifier) |

Execution span tags:

| Tag | Value |
| --- | --- |
| `headless.job.id` | Row id |
| `headless.job.type` | `TimeJob` or `CronJobOccurrence` |
| `headless.job.function` | Job identity, such as `orders.process` |
| `headless.job.contract_version` | Contract version of the stored request |
| `headless.job.correlation_id`, `headless.job.causation_id` | Business lineage, when set |
| `headless.job.priority` | `Normal`, `High`, `Low`, or `LongRunning` |
| `headless.job.machine` | Instance identifier of the node that runs it |
| `headless.job.retry_count` | Maximum retry attempts configured for the row (on `job.fail`, the attempts consumed) |
| `headless.job.parent_id` | Parent row id, for a chain child |
| `headless.job.run_condition` | Run condition, for a chain child |
| `headless.job.is_due`, `headless.job.is_child` | Whether the run was due, and whether it runs as a chain child |
| `headless.job.current_attempt` | The attempt in progress, from 1 |
| `headless.job.final_status` | The status the run ended with |
| `headless.job.final_retry.count` | Retry attempts consumed when the run ended |
| `headless.job.cancellation.reason` | Set when a durable cancellation stopped the run |
| `headless.job.skip.reason` | Why the run was skipped |
| `headless.job.contract_version_error` | Set when this node does not register the stored contract version; the row is released for another node |
| `exception.type` | Short type name of the last exception, on a failed run |

Exception messages, stacks, and reasons on spans hold at most 1,024 characters. `exception.stacktrace` leaves out the dispatch frames, as [stored exception text](#failure-fingerprint) does.

### Metrics

| Instrument | Type | Unit | Tags | Measures |
| --- | --- | --- | --- | --- |
| `headless.jobs.execution.duration` | Histogram | `s` | `headless.jobs.function`, `headless.jobs.outcome`, `error.type` | Runs whose handler was invoked, from the first attempt to the outcome |
| `headless.jobs.execution.outcomes` | Counter | `{run}` | `headless.jobs.function`, `headless.jobs.outcome`, `error.type`, `headless.jobs.lease_loss.reason` | Runs whose terminal write the store accepted, including runs whose handler never ran, such as a skipped chain child, and runs that ended on lease loss (`lease_lost`) |
| `headless.jobs.completion.rejected` | Counter | `{run}` | `headless.jobs.function`, `headless.jobs.outcome` | Terminal writes that matched no row because a reclaim took the row first; the outcome is the one the write tried to store |
| `headless.jobs.reclaims` | Counter | `{row}` | `headless.jobs.reclaim.reason`, `headless.jobs.reclaim.action` | Rows a reclaim sweep moved out of a lease its owner no longer held |
| `headless.jobs.execution.retries` | Counter | `{attempt}` | `headless.jobs.retry.kind` | Attempts beyond the first |
| `headless.jobs.queue.lag` | Histogram | `s` | `headless.jobs.trigger` | How late a run started after the instant it was due, clamped at zero |
| `headless.jobs.claim.conflicts` | Counter | `{row}` | `headless.jobs.claim.strategy` | Rows a claim selected and lost to another node |
| `headless.jobs.cron.occurrences.skipped` | Counter | `{occurrence}` | `headless.jobs.skip_reason`, `headless.jobs.function` | Due cron occurrences recorded as skipped instead of running |
| `headless.jobs.post_commit_signals.dropped` | Counter | `{signal}` | `headless.jobs.drop_reason` | Post-commit signals dropped before the worker ran them; the next poll picks up the row |
| `headless.jobs.cron.fingerprint_sweep.deferred` | Counter | `{pass}` | `headless.jobs.deferral_reason` | Cron rule sweeps deferred for [fleet agreement](recurring.md#fleet-agreement) |
| `headless.jobs.workflow.completions` | Counter | `{workflow}` | `headless.jobs.function`, `headless.jobs.workflow.outcome` | Observed final workflow transitions (`Succeeded`, `Failed`, `Cancelled`, `Compensated`, `Resolved`, or `Skipped`); a retried workflow increments once per final transition (use `GetWorkflowEventsAsync` for audit history and `GetWorkflowAsync` for current state) |
| `headless.jobs.workflow.retries` | Counter | `{retry}` | `headless.jobs.function` | Failed workflow instances reopened for forward retry via `RetryWorkflowAsync` |
| `headless.jobs.signals.early_replies.expired` | Counter | `{reply}` | *(none)* | Unmatched early signal replies that expired before any workflow claimed them (emits warning log event `3245`; a version-mismatched early reply discarded at wait arming logs warning event `3246`) |

Tag values:

| Tag | Values |
| --- | --- |
| `headless.jobs.function` | A job identity this host registers, or `_other` for any other name read from a stored row, so a stray row cannot grow the series without limit |
| `headless.jobs.outcome` | `succeeded` (including a success the fallback sweep recorded), `failed`, `cancelled`, `skipped`, or `lease_lost`. The first four count once the store holds that status. `lease_lost` is not a status: the run stopped without owning its row, counted once per run, and its `OnNodeDeath` policy settles it on reclaim. A run a graceful stop hands back records nothing |
| `headless.jobs.reclaim.reason` | `lease_expired` (a lease lapsed), `dead_node` (membership declared the owner dead), or `orphaned_owner` (the owner is absent from membership) |
| `headless.jobs.reclaim.action` | `released` (back to `Idle`), `marked_failed` (`MarkFailed`), `skipped` (`Skip`), or `cancelled` (a cancelled workflow or fan-out member) |
| `headless.jobs.workflow.outcome` | `succeeded`, `failed`, `cancelled`, `compensated`, `resolved`, or `skipped`; paired with `headless.jobs.function` (the workflow's root function, bounded by the host's registry or `_other`) |
| `error.type` | Fully qualified type name of the exception behind a `failed` outcome; absent on other outcomes |
| `headless.jobs.lease_loss.reason` | On `lease_lost` only, the first reason the run lost its row: `renewal_unmatched`, `renewal_timed_out`, `renewal_failed`, `membership_lost`, `row_not_owned`, `retry_write_unmatched`, `completion_rejected`, `release_unmatched`, `release_failed`, or `start_rejected` (the write that starts a chain child matched no row) |
| `headless.jobs.retry.kind` | `in_process` (the failure policy retried inside the run) or `recovery` (a run claimed with attempts already spent) |
| `headless.jobs.trigger` | `scheduled`, `recovery` (a missed-run recovery, whose lag spans the outage), or `run_now` |
| `headless.jobs.claim.strategy` | `postgresql`, `sqlserver`, or `sqlite` |
| `headless.jobs.skip_reason` | `overlap` or `missed_run` |
| `headless.jobs.drop_reason` | `full` (the queue is at capacity) or `stopping` (the host is shutting down) |

Both histograms use buckets from 5 ms to 1 hour (`0.005` to `3600` seconds). Every tag value except `error.type` comes from a fixed set or from the host's registered jobs, so the series count stays bounded.

### Reading lease loss

- **The run's side.** The node that lost the lease records `execution.outcomes` with `lease_lost` once, tagged with the first reason. An alert can tell a slow store (`renewal_timed_out`, `renewal_failed`) from a partition (`membership_lost`) or a peer that reclaimed first (`renewal_unmatched`, `completion_rejected`). A refused terminal write also records `completion.rejected`, never the terminal outcome itself, so a sum of `execution.outcomes` counts each run once.
- **The sweep's side.** The node that reclaims the row records `headless.jobs.reclaims` with the reason and the action its `OnNodeDeath` policy took.
- **The durable record.** The dashboard's run timeline reads [attempt history](#attempt-history): `marked_failed` and `skipped` match `Failed` and `Skipped` attempts whose reason is `Lease lapsed while running!` or `Node is not alive!`, and a `released` running row matches a `Lost` attempt. A row released before it started has no attempt, so `released` can exceed the `Lost` attempts.
- **The log.** Lease loss logs event `3130` at `Warning` with the job, function, and reason. Each function logs at most one such warning per minute, stating how many more it held back; the held-back ones log event `3131` at `Debug`. A loss before the handler starts logs its own warning (`3105`).
- **A renewal that failed but lost nothing.** A renewal that fails with an error while the last confirmed lease is still safe logs event `3141` at `Warning`, with the lease time left, and the job keeps running. It has the same limit of one warning per function per minute; the held-back ones log event `3142` at `Debug`. Such an error records `renewal_failed` only when too little of the lease is left to renew again, which with the default interval takes two failures in a row.

## Finished-run retention

Finished time jobs, cron occurrences, and workflows stay in the store forever by default. Two independent settings control automatic cleanup — do not write a job that deletes from the Jobs tables, because it can break a chain, a workflow, or the cron schedule:

- **`ConfigureRetention`** deletes finished standalone time jobs, plain chains, and cron occurrences (together with their attempts and checkpoints). It skips keyed jobs and workflow members.
- **`SetWorkflowRetention`** deletes expired finished workflows (together with their members, undo jobs, completion row, attempts, stored values, compensation descriptors, and events, while detaching signal keys into tombstones).

```csharp
options.ConfigureRetention(retention =>
{
    retention.Succeeded = TimeSpan.FromHours(24);
    retention.Failed = TimeSpan.FromDays(15);
    retention.CronOccurrenceSucceeded = TimeSpan.FromDays(15); // optional: longer history for recurring jobs
});
options.SetWorkflowRetention(TimeSpan.FromDays(7));
```

`ConfigureRetention(configuration.GetSection("Headless:Jobs:Retention"))` binds the finished-run windows from configuration. Both forms compose, last call wins. Changing a window needs a restart.

| Setting | Default | What it deletes |
| --- | --- | --- |
| `ConfigureRetention`: `Succeeded` | `null` (kept forever) | Standalone time jobs, plain chains, and cron occurrences in `Succeeded`, `DueDone`, `Cancelled`, or `Skipped` |
| `ConfigureRetention`: `Failed` | `null` (kept forever) | Standalone time jobs, plain chains, and cron occurrences in `Failed` |
| `ConfigureRetention`: `CronOccurrenceSucceeded` | `null` (follows `Succeeded`) | Cron occurrences in the `Succeeded` window's statuses |
| `ConfigureRetention`: `CronOccurrenceFailed` | `null` (follows `Failed`) | `Failed` cron occurrences |
| `ConfigureRetention`: `BatchSize` | `500` (`1..4_000`) | Maximum finished chains or cron occurrences deleted per database batch |
| `ConfigureRetention`: `MaxBatchesPerRun` | `20` (`1..1_000`) | Maximum batches executed per fallback retention pass |
| `ConfigureRetention`: `ScheduleCron` | `"0 0 * * * *"` | Cron expression for the built-in `headless.retention` job that runs `IRetentionRunner.RunAllAsync` |
| `ConfigureRetention`: `EnableRetentionJob` | `true` | Registers `headless.retention` (`CronOverlapPolicy.Skip`) whenever any `IRetentionTarget` is present in DI; set `false` when running `retention run` externally |
| `SetWorkflowRetention(TimeSpan)` | off (`null`, kept forever) | Workflows in a final status (`Succeeded`, `Failed`, `Cancelled`, `Compensated`, `Resolved`, or `Skipped`) once `PurgeAfter` passes |

### Standalone jobs and cron occurrences

When a cron occurrence window is set, it replaces the general window for occurrences of those statuses, and time jobs keep following the general one. To delete time jobs but keep cron occurrences indefinitely, set the cron windows to the longest allowed value, because `null` follows the general window.

- **Validation.** A window that is zero, negative, or longer than 36,500 days fails startup.
- **When a run expires.** The window counts from `ExecutedAt`, on the store's clock. A run without an `ExecutedAt` is kept.
- **What goes with a run.** Its attempt history and its stored checkpoint.
- **Chains.** A chain is deleted whole, once every member is finished and past the window of its own status. Until then every member stays.
- **Kept whatever their age.** `Idle`, `Queued`, and `InProgress` runs, [keyed jobs](scheduling.md), and workflow members, which follow `SetWorkflowRetention`.
- **Cron occurrences.** Whatever the windows, each definition keeps its most recent started or finished occurrence, so the dashboard still shows its last run. An occurrence later than the definition's reconciled schedule position stays until the schedule passes it.
- **Pace.** The fallback sweep runs the purge once per `FallbackIntervalChecker`, on one node of the cluster, in transactions of up to `BatchSize` (default 500) chains or occurrences, and executes at most `MaxBatchesPerRun` (default 20) batches per pass. A large backlog therefore drains over several passes. A finished-chain pass scans at most `4 × BatchSize × MaxBatchesPerRun` expired roots and stops after a 5-second pass time budget so chains held by retained descendants cannot stall the fallback sweep.
- **Built-in `headless.retention` cron job.** Whenever the host registers any `IRetentionTarget` (such as `tabular.imports`, `notifications.sends`, `authentication.sessions`, `authentication.challenges`, `idempotency.records`, `fencing.leases`, `audit_log`, or a custom target) and `EnableRetentionJob` is `true`, `AddHeadlessJobs` registers the recurring job `headless.retention` on `ScheduleCron` (default hourly `0 0 * * * *`, `CronOverlapPolicy.Skip`) to execute `IRetentionRunner.RunAllAsync`. When no `IRetentionTarget` is registered, no job is added.
- **Metrics.** Finished-run and workflow retention emit `headless.jobs.retention.deleted` (`{row}`) with `headless.jobs.retention.kind` set to `time_job`, `cron_occurrence`, or `workflow` on the `Headless.Jobs` meter. Target passes run by `headless.retention` emit metrics on the `Headless.Retention` meter ([Operational retention](../utilities.md#operational-retention)).
- **Idempotent enqueues.** A duplicate enqueue returns the first run's id. When the idempotency window outlives the retention window, that id may name a run that was already deleted.

### Workflows

- **Validation.** `SetWorkflowRetention` requires a positive whole-second `TimeSpan` up to `int.MaxValue` seconds.
- **When a workflow expires.** Enqueuing on a host with `SetWorkflowRetention` stamps `RetentionSeconds` on the workflow instance. When the workflow reaches a final status (`Succeeded`, `Failed`, `Cancelled`, `Compensated`, `Resolved`, or `Skipped`), the store stamps `PurgeAfter = CompletedAt + RetentionSeconds` on the store's clock. Without `SetWorkflowRetention`, nothing is stamped and nothing is deleted.
- **Kept whatever their age.** Workflows in `Running`, `Compensating`, or `CompensationFailed` are never deleted, regardless of age.
- **What goes with a workflow.** Every member step, undo job, hidden completion row, attempt history, stored step result and checkpoint, compensation descriptor, and workflow event. Signal keys are detached and kept as tombstones for `SetSignalTombstoneRetention` (default 30 days) so redeliveries keep returning `AlreadyDelivered` or `Conflict`.
- **Pace and multi-host behavior.** Because `PurgeAfter` lives on each workflow row, any worker host running background services competes for the `jobs.workflow-retention` duty and deletes expired stamped workflows (up to 5 batches of 100 workflows — 500 max — per pass, capped by a 5-second pass time budget checked both between candidates and between batches, one elected node per `FallbackIntervalChecker`), including rows stamped by a scheduling-only host (`DisableBackgroundServices()`). Each batch scans at most 4× its batch size so unpurgeable rows cannot spin a pass indefinitely, and a store outage or command timeout aborts the pass immediately until the next `FallbackIntervalChecker`. When no workflow carries `PurgeAfter`, the probe is one empty filtered-index read per period.
- **Failure isolation and hosts.** Finished-run retention and workflow retention run under separate cluster duties in the fallback sweep. A failure in either purge is logged and retried on the next pass without stopping the other purge or the timed-out work behind them. A host with `DisableBackgroundServices()` purges nothing.

**Verify:** wait one `FallbackIntervalChecker` after a finished run or workflow passes its window. The node that ran the purge logs `Deleted finished runs past their retention window` or `Deleted expired workflows past their retention window` at Information level, and the deleted rows are gone from the dashboard.

## Attempt history

Every execution of a time job or cron occurrence is stored as an attempt, so a run's timeline shows each retry with its node, times, outcome, exception, and failure fingerprint. The run row keeps only the latest exception and a retry count.

- **Tables.** `time_job_attempts` and `cron_job_occurrence_attempts` (`TimeJobAttempts` and `CronJobOccurrenceAttempts` on SQL Server), keyed by run id and `Number`. Deleting a run deletes its attempts.
- **One attempt per handler invocation.** An in-process retry is a new attempt. `Number` counts from 1 and keeps counting after a requeue. Opening an attempt is best effort: a failed open is logged and the run continues.
- **Outcomes** (`JobAttemptOutcome`):
  - `Succeeded`, including `DueDone`.
  - `Failed`, with the exception text and fingerprint: a handler failure, a run refused because recovery spent its retry budget, or a `MarkFailed` run the store failed after node death, a lapsed lease, or a graceful stop.
  - `Cancelled` for a durable cancellation.
  - `Lost` when a dead-node or lapsed-lease sweep hands a `Retry` run back while an attempt was running.
  - `Skipped` for a handler skip or a `Skip` reclaim.
  - `Released` when a stopping node hands the run back.
- **Times.** `StartedAt` and `EndedAt` are UTC. A close the store writes for a sweep has no known start, so `StartedAt` stays `null`, and the reason (`Node is not alive!`, `Lease lapsed while running!`, or the stop reason) is in `ExceptionMessage`.
- **Reads.** `IJobPersistenceProvider.GetTimeJobAttemptsAsync(id)` and `GetCronJobOccurrenceAttemptsAsync(id)` return a run's attempts in number order, the open one last.

## Failure fingerprint

A failed time job or cron occurrence stores `FailureFingerprint`, a versioned key that groups failures by cause. Grouping by the first exception line would split one cause into many groups whenever the message carries an id; the fingerprint ignores the message.

- **From the live exception.** The fingerprint uses the innermost exception (after unwrapping `AggregateException` and `TargetInvocationException`) and its top three stack frames outside `System.*` and `Microsoft.*`, without line numbers. It is `v1:` followed by 16 hex characters. A thrown [`Error`](../extensions.md#thrown-errors) also counts its code, so two business failures from one method form two groups. An exception the handler wraps itself is fingerprinted as the wrapper. It is computed by `FailureFingerprint.Compute` from `Headless.Extensions` ([extensions.md](../extensions.md)), so fingerprints compare across features.
- **Stored with the failure.** The row keeps the fingerprint of its most recent failed attempt, even after a later attempt succeeds. A requeue clears it.
- **Fixed causes.** A failure the store writes without an exception stores a constant from `JobFailureFingerprints`: `v1:node-not-alive` (dead-node sweep, `MarkFailed`), `v1:lease-lapsed` (lapsed-lease sweep, `MarkFailed`), `v1:interrupted-by-shutdown` (a graceful stop settled a `MarkFailed` run), `v1:retry-budget-exhausted-by-recovery`, `v1:wait-timed-out` (`JobFailureFingerprints.WaitTimedOut`, workflow wait timeout), `v1:compensation-attempt-timed-out` (`JobFailureFingerprints.CompensationAttemptTimedOut`, undo attempt exceeded `AttemptTimeout`), `v1:dispatch-grace-expired` (`JobFailureFingerprints.DispatchGraceExpired`, workflow member unclaimed past `WorkflowDispatchGrace`), or `v1:execution-timed-out` (`JobFailureFingerprints.ExecutionTimedOut`, per-job execution timeout elapsed).
- **Versioned.** A change to the algorithm is a new prefix. Rows under an older version keep their groups until they age out.
- **Bounds.** The column holds at most `JobFailureFingerprints.MaxLength` (64) characters. The stored exception text is JSON with the outer exception's type and message, its frames, and up to five inner exceptions, at most 4,096 characters, with the message capped at 1,024. The frames leave out the calls that only carry a run to the handler: the generated job invoker and the Jobs executor, retry, and middleware pipeline. Handler frames, your own middleware, and `Headless.Jobs` methods the handler calls stay. The fingerprint does not change. Cut text ends with `… [truncated]`. When `AddHeadlessRedaction()` registers a text redactor, the message and frames are masked before they are stored and truncated, and so are a terminated run's reason and the node's host exception that the dashboard shows.

## Inspect runs from code

`IJobInspector` reads job state and never writes it. Use it instead of querying the Jobs tables yourself.

- **Inject `IJobInspector` to read committed state.** Each call opens its own connection.
- **Read through `unit.JobInspector` to see the unit's own uncommitted writes.** It runs on the unit's connection and transaction and keeps the unit's isolation level. It needs an active unit with a live relational resource on the Jobs database, checks that on every read, and otherwise throws `InvalidOperationException`. It never falls back to a committed read.

| Member | Returns |
| --- | --- |
| `GetRunAsync(id)` | The `JobRunSummary` of a time job or cron occurrence, or `null` |
| `ListRunsAsync(query, after, pageSize)` | A keyset page of both kinds |
| `CountRunsAsync(query, cap)` | A count that stops at the cap |
| `GetLiveJobIdsAsync(jobIds)` | The ids whose run is `Idle`, `Queued`, or `InProgress` |
| `GetLiveCorrelationIdsAsync(correlationIds)` | The correlation ids, compared ordinally, that a live run carries |
| `FindByBusinessKeyAsync(scope, key)` | The `KeyedJobSnapshot` of the current keyed generation, terminal ones included |

| Store | Committed reads and erasure | `unit.JobInspector` |
| --- | --- | --- |
| PostgreSQL, SQL Server, SQLite | Yes. SQLite stores no keyed jobs, so `FindByBusinessKeyAsync` returns `null` | Yes |
| In-memory | Yes | No. It throws `InvalidOperationException` |

`JobTenantFilter.Of(id)` throws `ArgumentException` for an id that no job can be stored under: blank, longer than `JobsTenancyOptions.TenantIdMaxLength`, with surrounding whitespace, or with a control character or unpaired surrogate. An ambient tenant of that kind makes every read throw the same exception.

With an ambient tenant, every read is scoped to it. A `JobTenantFilter` or `JobKeyScope` naming another tenant, `Any`, or `System` throws `InvalidOperationException`, and `GetRunAsync` returns `null` for a run of another tenant or of the system. Without an ambient tenant, `null` reads every run, `JobTenantFilter.System` the runs without a tenant, and `JobTenantFilter.Of(id)` one tenant. Cron occurrences are system scoped. This rule applies whether or not `RejectCrossTenantEnqueue()` is set.

### Consistency and locking

`ListRunsAsync` reads time jobs and cron occurrences in separate statements. When both must reflect one view, read inside a unit at `IsolationLevel.RepeatableRead`:

```csharp
using System.Data;
using Microsoft.EntityFrameworkCore;

var page = await factory.RunAsync(
    db,
    async (unit, ct) => await unit.JobInspector.ListRunsAsync(new JobRunQuery(), cancellationToken: ct),
    IsolationLevel.RepeatableRead,
    cancellationToken
);
```

On PostgreSQL, the two statements then share one snapshot. On SQL Server, repeatable read locks the rows it has read, but a row inserted between the two statements can still appear.

On SQL Server, the injected `ListRunsAsync` and `CountRunsAsync` never wait for a lock, with `READ_COMMITTED_SNAPSHOT` on or off. They skip a row that another transaction has locked, so the page or the count can leave it out. The other reads, and every read inside a unit, do not skip rows. With the setting off, they wait for the writer. See [`READ_COMMITTED_SNAPSHOT`](storage.md#turn-on-read_committed_snapshot). PostgreSQL returns the last committed row and waits for no writer.

### Recover after a lost commit reply

`UnitOfWorkInDoubtException` means the commit may or may not have landed. To settle it, keep the job id that the block returned, and read the run through the injected `IJobInspector`, which opens a new connection:

```csharp
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;

var inspector = provider.GetRequiredService<IJobInspector>();
var jobId = Guid.Empty;

try
{
    await factory.RunAsync(
        db,
        async (unit, ct) => jobId = await unit.Jobs.EnqueueAsync(new ProcessOrder(orderId), cancellationToken: ct),
        cancellationToken
    );
}
catch (UnitOfWorkInDoubtException)
{
    var committed = await inspector.GetRunAsync(jobId, cancellationToken) is not null;
}
```

A run means the unit committed, and your business writes committed with it. `null` means it did not, unless retention already deleted the run.

## Erase stored payloads

`IJobScheduler.ErasePayloadsAsync(query)` removes request data that finished work no longer needs and keeps the run rows, so counts and history stay. It covers four payload surfaces:

| Surface | Result count |
| --- | --- |
| Time job requests | `TimeJobRequestsErased` |
| Step results and checkpoints | `JobValuesDeleted` |
| Compensation requests | `CompensationRequestsErased` |
| Signal reply payloads | `SignalPayloadsErased` |

It erases only finished work:

- A standalone time job must be in a terminal status with no active lease.
- A workflow must have ended `Succeeded`, `Failed`, `Cancelled`, `Compensated`, `Resolved`, or `Skipped` with no leased member. Only its terminal member rows are erased.
- A held signal reply must belong to a finished workflow. A reply that no wait owns yet is removed whole: a workflow enqueued later never receives it, and sending it again stores it again. Set `CompletedBefore` to keep recent early replies.

Live and leased runs, running, compensating, and compensation-failed workflows, and cron definitions and occurrences with their stored values are left alone. Erasure keeps `UpdatedAt`, so it does not extend retention or move a row past your cutoff. A requeued run whose request was erased runs without one.

```csharp
JobPayloadErasureResult result;

do
{
    result = await scheduler.ErasePayloadsAsync(
        new JobPayloadErasureQuery { CompletedBefore = timeProvider.GetUtcNow().AddDays(-30) },
        cancellationToken
    );
} while (result.HasMore);
```

One call handles at most `BatchSize` jobs (1,000 by default, 4,000 at most). One job counts once, and signal replies share the batch. Call again while `HasMore` is `true`. Narrow a pass with these members:

| Member | Effect |
| --- | --- |
| `CompletedBefore` | Exclusive |
| `CorrelationId` | Ordinal |
| `JobIds` | Time job or workflow ids. A workflow id covers all its jobs, and a member id only that member. `null` is no restriction, and an empty set matches nothing |
| `Tenant` | The ambient tenant rule above applies |

A reply that no wait owns has neither a correlation id nor a job id, so either filter skips it. The call commits on its own, even inside a unit: it has no `unit.Jobs` form.

---

## Headless.Jobs.Dashboard

The Jobs module of the unified dashboard: runs, cron jobs, functions, and live nodes of the host's Jobs store, with Needs-you items, Overview figures, live changes from every node, commands, and Operations.

Read [dashboards.md](../dashboards.md) for the shell, its authentication modes, and the production security boundary. [dashboards/jobs-module.md](../dashboards/jobs-module.md) lists the module's commands, Needs-you items, Overview figures, stream topics, API, and views.

### Setup

```bash
dotnet add package Headless.Jobs.Dashboard
```

```csharp
using Headless.Dashboard;
using Headless.Hosting;
using Headless.Jobs;

builder.Services.AddModule<MyApp.AppModule>();
builder.Services.AddHeadlessJobs();
builder.Services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication(host => { host.ViewPolicy = "JobsViewers"; host.OperatePolicy = "JobsOperators"; })
    .AddJobs());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapHeadlessDashboard();
app.Run();
```

`AddJobs()` adds a module with the id `jobs`. It takes no entity type arguments, and the call order of `AddHeadlessJobs` and `AddHeadlessDashboard` does not matter. The rail shows Jobs with the Runs, Cron jobs, Functions, and Nodes views at `{shell base}/jobs`. The package embeds the module's front end, so it needs no separate deployment.

**Verify:** `{shell base}/jobs` renders the Runs view. A host that adds `AddJobs()` without `AddHeadlessJobs` fails to start with a message naming `AddHeadlessJobs`.

### Configuration

| `JobsDashboardOptions` member | Default | Description |
| --- | --- | --- |
| `ViewPolicy`, `OperatePolicy` | the shell's | Host policies a user must pass to read the module and to run its commands, in host authentication mode |
| `PayloadPolicy` | the module's view policy | Host policy a user must also pass to read a run's stored arguments. See [Payload permission](../dashboards/jobs-module.md#payload-permission) |
| `ChangeOverlapWindow` | 5 s | How far back each change read reads again, so a write that committed after a later one is still seen. Make it longer than the store's slowest single write |
| `ChangePageSize` | 200 | The most changed rows one change read returns, 1 to 1000; a larger burst is read over several polls |

`AddJobs(Action<JobsDashboardOptions>)`, `AddJobs(Action<JobsDashboardOptions, IServiceProvider>)`, and `AddJobs(IConfiguration)` set them, and `JobsDashboardOptionsValidator` validates them.

### Runtime behavior

- **Authentication** comes from the shell's mode (`WithHostAuthentication`, `WithBasicAuth`, `WithApiKey`, or `WithNoAuth`). The module has none of its own. Empty module policies inherit the shell's. The module exposes operational commands, so configure authentication before exposing it outside an isolated development environment.
- **Live changes on every node.** A write a job manager makes on this node is published after it returns. Writes from other nodes reach open views within one `ChangePollInterval`, through the store's change reads. Progress writes move the bar without reloading.
- **Command rules.** Requeue is allowed on a `Failed`, `Cancelled`, or `Skipped` run that `JobRequeueRules` accepts. Cancel is allowed on a queued or running time job with no cancel requested yet; a second cancel is refused with `Cancel requested — waiting for the job to stop`. Delete is allowed on a run that is not running and not keyed; workflow members cannot be requeued, edited, duplicated, force-deleted, or deleted individually, and a workflow root can be deleted only after its workflow finishes (and in bulk delete only when both the root and its workflow instance changed at or before the confirmation's high-water mark). Run now is allowed on a cron job that is not paused, and not running when its overlap policy forbids overlap. Pause is allowed on an active cron job, and Resume on a paused one not removed from code. Edit schedule is allowed on a cron job not defined in code (`Defined in code`). The same rules drive the allowed actions, the Needs-you counts, and Operation scopes.
- **Operations.** Requeue, Cancel, and Delete over a filter run in chunks. Requeue and Delete write a row only while it is unchanged since you confirmed, so no row is written twice.
- **Nodes.** The Nodes view lists each live node from `Headless.Coordination` membership and the functions its run filter claims; without membership it shows this host. A function no live node claims becomes a Needs-you item.
- **Cron "Run now"** stamps the on-demand occurrence with the store's clock and links the run to the request's trace.
- **Recurring workflows.** "Run now" starts a new workflow, and is refused while the overlap policy forbids overlap and an earlier one is unfinished. Delete is refused while a workflow the definition started is unfinished. No occurrence of a recurring workflow definition can be requeued: retry the workflow itself. The cron job list, the run lists, and the run panel show the started workflow with its live status and link to it.
- **Schedule policies.** The Schedule policies view lists each policy with its calendar and what references it, and deletes one that is not declared in code and not referenced. The new-job forms take a policy, cron previews show the instants it excludes, and a run shows its policy and its requested due time when that differs.
- **Traces.** A run with a correlation id offers `Open trace`, the dashboard's page of every job and message that carries it. A run with a stored W3C trace parent also offers `Open in tracing tool` when the host set `SetTraceLinkTemplate`. Use the dashboard for triage and OpenTelemetry for trace-level diagnostics.
- **AOT.** The dashboard is not AOT-compatible.
