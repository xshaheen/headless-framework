---
domain: Jobs (Background Jobs)
packages:
---

# Control how jobs run

> Part of [Jobs](../jobs.md). Limit concurrency per node and across the cluster, report progress, size leases, drain on shutdown, and understand how nodes claim and recover work.

## Concurrency and priority on one node

- **Host limit.** `SchedulerOptionsBuilder.MaxConcurrency` (default `Environment.ProcessorCount`) bounds how many jobs run at once on a node. Jobs run as logical workers on the shared .NET thread pool. An idle host arms no polling timers.
- **Priority.** Workers dequeue `High`, then `Normal`, then `Low`.
- **Per-job limit.** A job's `MaxConcurrency` (or `Tune(...).Concurrency(n)`) caps that job on one node. A job at its cap waits in arrival order without holding a worker, so other jobs keep running. It stays `Queued` while it waits.
- **Long-running jobs.** `JobPriority.LongRunning` work starts on a dedicated thread within a separate budget, `MaxLongRunningConcurrency` (default: the smaller of `MaxConcurrency` and 4). An `async` handler releases that thread at its first `await`, so the dedicated thread protects only the synchronous start of the handler, and the budget bounds how many such jobs run at once. A saturated budget never blocks other dispatch. Two jobs per slot can wait for the budget. A waiting job keeps its place when the node claims it again or schedules other jobs. An admission refused at the cap, or dropped by cancellation or shutdown, never runs: the row goes back for another claim with its retry count unchanged.
- **Immediate dispatch.** On the built-in stores, `EnqueueAsync` of a due job (and a dashboard run-now) tries to run the job on the enqueuing node at once. The row stays `Queued` until the worker admits it. When the pool refuses it, the row is handed back to `Idle`. A job refused because the long-running budget is full is claimed again when the backlog has room, without waiting for the fallback sweep. The node wakes once for a burst of refusals, when at most one job per slot still waits. A budget that stays full is not retried in a loop. Raise `MaxLongRunningConcurrency` to run more long-running jobs at once. Custom stores pick up due enqueues and dashboard run-now through the scheduler. The enqueue succeeds once the row is written: after that, neither a failed start nor your cancelled token fails it. Rows that were claimed but not started when your token is cancelled go back to `Idle`, and the scheduler wakes to pick them up. A large batch is claimed in steps, so when a later step fails, the rows already claimed run and the rest wait for the next poll.
- **Polling.** The scheduler wakes on its own signals for near-zero latency, and a fallback sweep runs every `FallbackIntervalChecker` (default 30 seconds; must be positive and at most `uint.MaxValue - 1` ms, ~49.7 days) to pick up anything missed. When the scheduler wakes too late to claim a due job itself, the sweep runs at once, even if the previous sweep failed. A poll that fails is repeated after a second and gives back only the runs it claimed itself; a job claimed for an immediate start keeps its claim.

## Cluster-wide concurrency

`MaxConcurrency` caps a job on one node, so N nodes run up to N times the limit. `ClusterMaxConcurrency` caps the job across every node that shares the job store, which is what a job guarding a rate-limited API or a shared resource needs. Set it on the attribute, with `Tune`, or in configuration. `0` (the default) means no cluster-wide limit.

```csharp
[Job("payments.sync", ClusterMaxConcurrency = 2, MaxConcurrency = 1)]
public sealed class PaymentsSync : IJob
{
    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}

options.Tune("payments.sync", job => job.ClusterConcurrency(3)); // or Headless:Jobs:Jobs:payments.sync:ClusterConcurrency
```

- **What counts.** Every live leased run of the job on any node: a time job or cron occurrence in `Queued` or `InProgress` with an unexpired lease. A run takes its slot when a node claims it and keeps it until it finishes or its lease lapses. That includes time spent waiting for the node's per-job limit or for a worker, and an in-process retry backing off. A standalone time job's retry delay of more than one second—or any retry after an abandoned execution timeout—waits in the store and gives its slot back until the retry is due.
- **Recovery.** A crashed node's runs stop counting once their leases lapse (`LeaseDuration`, default 5 minutes). A time job scheduled for later holds no slot until it is due.
- **Claims** lock each limited job, count its live leased rows, and lease no more than the free slots. On PostgreSQL and SQL Server the lock is a transaction-scoped advisory lock (`pg_try_advisory_xact_lock`, `sp_getapplock`), so claims on different nodes never overshoot. Jobs without a limit take no lock.
- **Cron.** A due occurrence with no free slot is still created, `Idle`, and runs when a slot frees. The overlap policy counts it as unfinished.
- **Immediate dispatch** never starts a limited job directly. The row stays `Idle`, and the scheduler's claim leases it against the limit.
- **In-memory storage** applies the same rule under a process-wide lock.

Limits:

- Each node reads the limit from its own registration, not from the rows. Configure the same value on every node. During a rolling change each node enforces the value it has.
- A chain descendant without its own scheduled time runs under its root's claim, so it is neither counted when claimed nor gated when it starts. Once it runs, its lease counts against new claims.
- SQLite claims cannot enforce the limit. A host that runs background services on the SQLite store and has a job with `ClusterMaxConcurrency` fails at startup with an `InvalidOperationException` that names the limited jobs. Use the PostgreSQL or SQL Server store. A host with `DisableBackgroundServices()` never claims, so it passes.

**Verify:** the `jobs` section of `describe` shows `clusterMaxConcurrency` for the job. Under load, the dashboard's run list never shows more `InProgress` runs of the job than the limit.

## Progress reporting

Report how far a long-running job has got with `JobContext.ReportProgress(percent, message)`. The scheduler stores the latest report on the job's row, and the dashboard shows it on any node:

```csharp
[Job("customers.import")]
public sealed class ImportCustomers : IJob
{
    public async ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        const int batches = 40;
        for (var batch = 1; batch <= batches; batch++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken); // import one batch
            context.ReportProgress(100d * batch / batches, $"batch {batch} of {batches}");
        }

        return Result.Success;
    }
}
```

- **Arguments.** `percent` runs from `0` to `100` and may be fractional. `message` is optional and holds at most `JobProgress.MessageMaxLength` (512) characters. A percent outside the range, `NaN`, an infinity, or a longer message throws `ArgumentOutOfRangeException`. Each report replaces the stored one, so a report without a message clears the stored message.
- **Cheap to call.** The call records the value in memory and returns. It never waits for the store. The first report is written at once. After that, at most one write per `SchedulerOptionsBuilder.ProgressReportInterval` (default 2 seconds; must be positive and at most `uint.MaxValue - 1` ms, ~49.7 days) carries the latest value, and a report still unwritten when the run ends is written with its final status. Budget one row update per interval per reporting job.
- **Advisory.** A failed progress write is logged and retried with the latest value after the interval. It never fails the run. A write from a node that lost the lease is dropped, so it cannot overwrite the new owner's progress.
- **Retries and requeue.** Stored progress stays through retries and crash re-runs until the next report, and stays on the terminal row, so a failed job shows how far it got. A requeue clears it. Each cron occurrence starts with none.
- **Columns.** `TimeJobEntity` and `CronJobOccurrenceEntity` carry `ProgressPercent`, `ProgressMessage`, and `ProgressUpdatedAt`, all nullable. Relational stores stamp `ProgressUpdatedAt` with the database clock.
- **Unit tests.** On a `JobContext` the scheduler did not create, such as one built in a unit test, the call validates its arguments and records nothing.

**Verify:** while the job runs, the dashboard's run view shows the percent and message, and `ProgressUpdatedAt` on the row is set.

## Leases

Every claimed time job and cron occurrence holds a lease: a holder, an expiry, and a generation that increases with each claim. Every later write by that attempt (start, renewal, progress, retry, completion, release) lands only while the row still holds that generation with a live lease. A write from an attempt that lost the row is refused, even when the same node has claimed the row again since.

- **Sliding renewal.** A running job renews its lease every `LeaseRenewalInterval` (default `LeaseDuration / 3`; an explicit value must be positive and less than `LeaseDuration`). `LeaseDuration` (default 5 minutes) does not need to exceed the longest job runtime. `IJobPersistenceProvider.RenewTimeJobLeaseAsync` (and `RenewCronJobOccurrenceLeaseAsync`) returns `JobLeaseRenewalResult` (`Renewed`, `CancellationRequested`, `DeadlineExpired`, `HasWorkflowDeadline`). The last two apply only to a forward workflow member whose workflow has a deadline: `HasWorkflowDeadline` says it has one, and `DeadlineExpired` says it passed on the store clock. The database stores read durable cancellation in the renewal statement itself, in the same round trip. A leaf time job skips the descendant lease slide (`slideDescendants: false`). The executor runs a separate cancellation observation loop only when `CancellationObservationInterval` is configured strictly shorter than `LeaseRenewalInterval`.
- **A failed renewal is tried again.** When the store fails a renewal with an error, such as a dropped connection, the job keeps running and renews again one `LeaseRenewalInterval` later, as long as the last confirmed lease outlasts that wait. With the default interval one failure is tolerated, and a second in a row cancels the job before the lease can lapse. An explicit interval of half of `LeaseDuration` or more tolerates none.
- **Cancel on loss.** A renewal that matches no row (the row was reclaimed or the node has no live identity), or that does not complete within the renewal interval (a hung store; right after a failed renewal the limit is at most half of the lease time then left), cancels the job's `CancellationToken`. The executor leaves the row without a terminal outcome for reclaim. The cadence follows the registered `TimeProvider` and the deadline uses the system clock. When the deadline expires, the executor stops waiting, requests cancellation from the store, and treats the lease as lost even if the store's renewal task later returns success. A handler that ignores cancellation can keep running, but the executor discards its outcome.
- **Chain continuations.** Once a parent settles, its non-timed children with terminal run conditions are started or skipped against that result while any alongside branches continue. A waiting child's lease can expire after its parent stops renewing it, so continuation processing begins without waiting for an alongside branch to finish.
- **Membership loss cancels at once.** When the node loses coordination membership outside a host stop, every job running on it has its token cancelled immediately, without waiting for the next renewal.
- **Start check.** Before user code starts, the job checks that the node's live identity is the one that claimed the row. With no live identity the node starts nothing and hands the row back to `Idle` with `RetryCount` unchanged.
- **Stalled runs.** A job stuck `InProgress` whose lease lapses is reclaimed by its `OnNodeDeath` policy within about one `LeaseDuration`, whether or not its node died. On the durable store, add the takeover bound of the [maintenance sweeps](#maintenance-sweeps) when the host that holds the stall sweep hangs.
- **Claimed but waiting.** A claimed row waits `Queued` for a worker. Keep `LeaseDuration` at least `FallbackIntervalChecker` to give a waiting worker time to admit it. A claim with an expired lease cannot start. When this node reclaims a row already parked behind an ordinary function gate, the fresh claim takes the row's place in that queue.
- **Database clock.** On the PostgreSQL and SQL Server stores, leases are judged and stamped with the database clock, so cross-node clock skew cannot reclaim a healthy job. A fake application clock does not control their lease deadlines in a test. Use the [PostgreSQL test clock](../testing.md#postgresql-test-clock). The SQLite and in-memory stores use the registered `TimeProvider`.
- **Store writes bypass EF interceptors.** Claims, renewals, settles, and progress run as raw SQL, so application EF interceptors do not see them.

**Verify:** `headless.jobs.execution.outcomes` with `headless.jobs.outcome` = `lease_lost` counts runs that lost their row ([operations.md](operations.md#reading-lease-loss)).

## Execution timeouts

Lease renewal proves the worker process is alive, not that a handler is making progress. Set a per-job execution timeout to end a hung attempt even while the host keeps renewing leases. Execution timeouts are off by default, so jobs without one run with no attempt limit and incur no extra store round trip.

```csharp
using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;

public sealed class TimeoutFailFastPolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) =>
        policy.Delayed(3, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(2)).FailOn<JobTimeoutException>();
}

[Job("reports.export", TimeoutSeconds = 60, FailurePolicy = typeof(TimeoutFailFastPolicy))]
public sealed class ExportReportJob : IJob
{
    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}

// Opt one job out of a host default on its attribute with TimeoutSeconds = 0.
[Job("reports.annual-backfill", TimeoutSeconds = 0)]
public sealed class AnnualBackfillJob : IJob
{
    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}

// Host default, per-job tuning, and explicit opt-out:
builder.Services.AddHeadlessJobs(options =>
{
    options.DefaultTimeout(TimeSpan.FromMinutes(5));
    options.Tune("reports.export", job => job.Timeout(TimeSpan.FromSeconds(90)));
    options.Tune("reports.annual-backfill", job => job.NoTimeout());
});
```

Configuration overrides tuning without a redeploy under `Headless:Jobs:Jobs:{identity}:Timeout` (a positive invariant `TimeSpan` containing `:` up to 30 days, such as `"00:02:00"` or `"1.00:00:00"` for one day, or `"None"` to disable; bare numbers without `:` are rejected, and `"24:00:00"` parses as 24 days in .NET `TimeSpan`).

- **Resolution order.** `Headless:Jobs:Jobs:{identity}:Timeout` wins over `Tune(...).Timeout(...)` / `NoTimeout()`, which wins over `[Job(TimeoutSeconds = ...)]`, which wins over `options.DefaultTimeout(...)`. Leaving all four unset runs with no timeout. An invalid value (`< 0` or `> 2_592_000` seconds on `[Job]`, non-positive or `> 30` days in code or configuration, or a bare number without `:` in configuration) fails build or startup.
- **Per-attempt scope.** The timer starts on the executing host's monotonic clock once the attempt opens and stops when the attempt settles. Queue wait, retry delays, and earlier attempts do not count. Each retry starts with a full new timeout. Applies to time jobs, cron occurrences, and workflow steps that run a handler.
- **When the timeout passes.** The executor cancels the handler's `CancellationToken`, invalidates its `JobContext`, stops waiting without blocking on an uncooperative handler, stops renewing the attempt's lease on settlement, and records a failure carrying `JobTimeoutException` with fingerprint `JobFailureFingerprints.ExecutionTimedOut` (`v1:execution-timed-out`). The job's failure policy then decides between retrying and ending `Failed`; declare `FailOn<JobTimeoutException>()` to fail immediately without retries.
- **Cooperative handlers and races.** A cooperative handler that throws `OperationCanceledException` after the execution timeout cancelled its token counts as `JobTimeoutException` (preserving the cancellation as `InnerException`), not cancellation. Host shutdown, durable cancellation, lease loss, membership loss, and workflow deadlines settle under their own cause when they arrive first; if a step's execution timeout and its workflow deadline pass together, the store clock decides and the workflow deadline wins if it passed first. When a run-level cancel (host stop, durable cancel, lease loss, membership loss, or workflow deadline) already fired before the timeout instant, passing the timeout instant does not cut off cleanup or final `SaveCheckpointAsync(..., CancellationToken.None)` writes; the executor grants a bounded cleanup grace equal to `ShutdownTimeout` (clamped to 30 days) before abandoning an uncooperative handler and releasing its slots.
- **Compensation undo jobs.** Store-clock `JobCompensationOptions.AttemptTimeout` stays the authoritative ceiling for undo jobs. A job execution timeout strictly shorter than `AttemptTimeout` tightens the undo locally; an equal or longer one has no effect and never lengthens `AttemptTimeout`.
- **Late writes from an abandoned handler.** Once an attempt times out, any late return, exception, `SetResult`, `Decide`, `Fail`, `ReportProgress`, `SaveCheckpointAsync`, or `RegisterCompensationAsync` from the abandoned handler is refused and changes nothing. Standalone time job retries after abandonment defer through the store so the next attempt runs under a new `ClaimGeneration`. Cron occurrences, chain members, and workflow steps retry in-process under the same claim; the executor waits briefly (~50 ms) for cooperative unwind before classifying the attempt as abandoned, so any handler still running after that window can overlap externally with a short in-process retry even though framework-managed writes remain fenced—keep external side effects idempotent or set retry delays longer than cleanup. Late faults are observed and logged so they never raise unobserved task exceptions.
- **What the timeout does not do.** .NET cannot safely kill a running thread. A handler that ignores its `CancellationToken` keeps running on the thread pool (or its thread if synchronous/blocking) and keeps its DI scope and scoped services (such as a `DbContext` or unit of work) alive until the handler finishes or the process exits; the executor never disposes a scope the handler may still use. Any call the handler already made to an external service or database may still take effect.
- **Concurrency slots and overlap.** `MaxConcurrency`, `ClusterMaxConcurrency`, and the scheduler worker are released once the attempt settles, and `OnOverlap = Skip` stops skipping once the timed-out occurrence finishes, so one wedged handler cannot permanently starve retries or later runs. While abandoned handlers remain alive in process, actual in-process work can temporarily exceed those limits.

**Verify:** the `jobs` section of `describe` lists `timeoutSeconds` for jobs with a timeout. When a run times out, the Jobs dashboard shows `JobTimeoutException` and `v1:execution-timed-out` on the run and its attempt history, and `headless.jobs.execution.outcomes` records `headless.jobs.outcome = failed` with `error.type = Headless.Jobs.JobTimeoutException`.

## Shutdown and drain

When the host stop begins, the scheduler stops claiming and drains:

- A queued item that has not started releases its claim uncharged.
- Running jobs get `SchedulerOptionsBuilder.ShutdownTimeout` (default 30 seconds) to finish and write their own outcome. The budget counts from the host's stop start (`ApplicationStopping`), so time other services spend stopping first comes out of it.
- When only a release window remains (5 seconds, or half the budget when that is shorter), the scheduler cancels jobs still running and settles each by its node-death policy without charging the budget ([failures.md](failures.md#graceful-stop)).
- A job that ignores cancellation through the release window stays `InProgress` and is reclaimed like a crash.
- The node stays a coordination member until the drain finishes, so jobs that end during the stop still renew and settle.
- A stop or a membership loss cancels the store statement a poll or sweep is running. The error a driver raises for that, a `DbException` or a cancellation, is not reported as a host error or a failed sweep. The same error while the host is running is reported.

Set `ShutdownTimeout` to the same value as `HostOptions.ShutdownTimeout`, because Jobs cannot read the host's timeout and a shorter host timeout ends the stop before the release window opens. Give the platform's termination grace period at least that long. The value must be greater than zero and has no upper limit.

**Verify:** stop a host while a job runs, and check that the run ends `Succeeded`, or returns to `Idle` under `Retry`, rather than staying `InProgress`. The `jobs` readiness check reports `Unhealthy` from the start of the stop.

## Node identity and recovery

The durable stores use `Headless.Coordination` for node identity and dead-node recovery. Register a coordination provider with `AddHeadlessCoordination(...)` before Jobs. A store does not register it ([storage.md](storage.md)).

- **Row owner.** The owner stamped on rows is the coordination owner tag `cluster/node@incarnation`, qualified with the coordination `ClusterName` and a store-allocated incarnation. The node part is the host name `Headless.Context` resolves (`HostIdentityOptions.HostName`, then `POD_NAMESPACE/POD_NAME`, then the machine name; see [context.md](../context.md)). `SchedulerOptionsBuilder.NodeId` is the owner only on the in-memory store (default `Environment.MachineName`).
- **Dead-node recovery** runs on coordination `NodeLeft` events and on a periodic reconcile every `DeadNodeReconcileInterval`. The default, `null`, is half the coordination `DeadRetentionWindow` (15 seconds with default coordination options). An explicit value must be positive, and one above that ceiling is clamped to it with a warning. If the reconcile's scan cost shows on a very large jobs table, raise `DeadRetentionWindow` instead, which lifts the ceiling. Reclaim matches the dead incarnation exactly, so it never touches rows of a restarted node's new incarnation.
- **Orphaned owners.** On the same cadence, rows stamped by an owner that is neither `Alive` nor `Suspected`, such as a dead identity, a superseded incarnation, or a pruned one, are reclaimed. `Suspected` owners are never swept. Each app sees only nodes of its own `ClusterName`, so apps that share a Jobs store under different cluster names never reclaim each other's rows.
- **Fail-stop on membership loss.** A node that loses coordination membership stops processing instead of stamping a stale owner. Once the node passes the coordination self-fence deadline without an accepted heartbeat, no new row is stamped with its owner ([coordination.md](../coordination.md)).
- **Resume after a store outage.** By default a lost membership stops the host. Set `CoordinationOptions.MembershipLostBehavior` to `Rejoin` to keep the host running: the node registers a new incarnation once the store answers, and the scheduler and the fallback sweep start again on their own. Jobs that came due during the outage then run, and the runs the outage interrupted move by their `OnNodeDeath` policy. Under `StopMembershipOnly` the host runs no more jobs until it restarts. Set it where you register coordination, with `ConfigureOptions`. See [Survive a store outage](../coordination.md#survive-a-store-outage).
- **Settling after loss.** A run that finishes after its node left membership still writes its outcome while its lease is live. It matches no row once the lease expired or another claim took the row.
- **Registration.** The node registers when the host starts, and the coordination heartbeat beats from then on, so a slow start in another hosted service does not expire it.
- **Without coordination,** the durable store throws `InvalidOperationException` at startup naming `AddHeadlessCoordination`.

**Verify:** kill a node mid-run. Within about `DeadRetentionWindow` plus one reconcile interval, its runs move by their `OnNodeDeath` policy. An `InProgress` run whose execution lease is still live waits until that lease lapses, so allow up to `LeaseDuration` more. `headless.jobs.reclaims` records each reclaimed run with `headless.jobs.reclaim.reason` = `dead_node` or `orphaned_owner`.

## Maintenance sweeps

On the durable store, five sweeps of the fallback loop run on one host of the coordination cluster per interval, elected through [cluster duties](../coordination.md#cluster-duties) (`jobs.retention` is declared only on hosts that configure `ConfigureRetention`):

| Duty | Sweep | Interval |
| --- | --- | --- |
| `jobs.stall-reclaim` | Reclaims runs whose lease lapsed, and settles the children of parents that already finished. | `FallbackIntervalChecker` |
| `jobs.orphan-reclaim` | Reclaims rows stamped by an owner that is neither `Alive` nor `Suspected`. | The resolved `DeadNodeReconcileInterval` |
| `jobs.reservations` | Deletes expired idempotency reservations and expired workflow signal keys and tombstones. | `FallbackIntervalChecker` |
| `jobs.retention` | Deletes finished standalone time jobs, plain chains, and cron occurrences past their configured `ConfigureRetention` window (declared only when `ConfigureRetention` sets a window). | `FallbackIntervalChecker` |
| `jobs.workflow-retention` | Deletes expired finished workflows past their stored `PurgeAfter` instant, in bounded batches. | `FallbackIntervalChecker` |

- Every host keeps its own timer for each sweep and asks the duty when the timer fires. Re-dispatching timed-out work is not a duty: every host still does it.
- A sweep that fails logs a warning and runs again after its interval. The host goes on with the other sweeps, and still re-dispatches timed-out work in the same pass.
- A host whose sweep hangs or keeps throwing while it still heartbeats is replaced within `2 × interval + DeadThreshold + HeartbeatInterval + interval`: 125 seconds for the stall sweep at the defaults. A host that stops heartbeating is replaced within `SuspicionThreshold + HeartbeatInterval + interval`: 50 seconds.
- While a hung host keeps heartbeating, the replacement keeps running the sweep at its normal interval until a higher-ranked host makes progress again.
- A host whose scheduler is stopped through `IJobsHostScheduler` withdraws its duties, so another host takes the sweeps at the normal interval. It declares them again when the scheduler resumes.
- The orphan sweep decides whether to run from the cached liveness snapshot, then still reads a fresh snapshot after it scans the stamped owners, so a node that registers in between is never reclaimed.
- The in-memory store keeps its rows in the process, so every host runs every sweep. So does a host with no coordination heartbeat, or whose latest liveness read is older than `DeadThreshold`.
- Hosts that share a coordination `ClusterName` must share the Jobs store. Give each Jobs store its own cluster name.

**Verify:** with three hosts on one store, `INodeMembership.GetLivenessSnapshotAsync()` lists `jobs.stall-reclaim`, `jobs.orphan-reclaim`, `jobs.reservations`, and `jobs.workflow-retention` (plus `jobs.retention` when `ConfigureRetention` is set) in every running host's `DutyAges`. For each duty, the age stays below twice its interval on exactly one host.

## Stop and start the scheduler

- `SchedulerOptionsBuilder.StartMode` is `JobsStartMode.Immediate` (default) or `JobsStartMode.Manual`. Set `scheduler.StartMode = JobsStartMode.Manual` inside `ConfigureScheduler`, then start the loop through `IJobsHostScheduler`.
- `IJobsHostScheduler.StopAsync` ends the loop with the same [drain](#shutdown-and-drain) as a host stop, and `StartAsync` starts it again in the same process. Jobs enqueued while it was stopped, and jobs the stop handed back, run after the start.
- A start that arrives while a stop still drains waits for that stop, which takes up to `ShutdownTimeout`. The token passed to `StartAsync` bounds this wait only: cancelling it later does not end the loop.
- `StartAsync` throws `OperationCanceledException`, and the scheduler stays stopped, when its token is cancelled before the loop starts or when the host is stopping.
- While the loop is not running, the `jobs-scheduler` readiness check reports `Degraded` ([operations.md](operations.md#health-checks)).
- `DisableBackgroundServices()` registers only the managers and the scheduler facade, for enqueue-only nodes and tests. Such a host never claims or runs a job.
