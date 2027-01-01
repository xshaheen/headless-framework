---
domain: Jobs (Background Jobs)
packages: Jobs.Abstractions
---

# Schedule, cancel, and chain jobs

> Part of [Jobs](../jobs.md). Schedule one-off and delayed jobs through `IJobScheduler`, set per-call options, deduplicate enqueues, schedule keyed deadlines, cancel jobs, compose job chains, and use the low-level managers.

## Headless.Jobs.Abstractions

The contracts application code calls: `IJob`, `IJob<TArgs>`, `JobAttribute`, `JobContext`, `IJobScheduler`, `JobOptions`, `JobWorkflow`, the managers, the entity types, and the exceptions. `Headless.Jobs` references it, so install it directly only for a library that targets the Jobs interfaces without the scheduler implementation:

```bash
dotnet add package Headless.Jobs.Abstractions
```

### Schedule with IJobScheduler

Use `IJobScheduler` for routine immediate, delayed, and recurring scheduling. Address a job with arguments by its argument value, and a job without arguments by its class:

```csharp
using Headless.Jobs;
using Headless.Primitives;

public sealed record OrderReminderRequest(string OrderId);

[Job("orders.send-reminder")]
public sealed class SendOrderReminderJob : IJob<OrderReminderRequest>
{
    public ValueTask<Result> ExecuteAsync(JobContext<OrderReminderRequest> context, CancellationToken ct)
    {
        // context.Request.OrderId, context.RetryCount, and context.ScheduledFor are available.
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class OrderService(IJobScheduler jobs)
{
    public async Task<Guid> ScheduleReminderAsync(string orderId, CancellationToken ct) =>
        await jobs.EnqueueAsync(
            new OrderReminderRequest(orderId),
            new JobOptions { Description = $"order-reminder-{orderId}" },
            ct
        );
}
```

```csharp
var jobId = await scheduler.EnqueueAsync<CleanupJob>(ct);

var delayedId = await scheduler.ScheduleAfterAsync(new OrderReminderRequest(orderId), TimeSpan.FromHours(1), ct);

var absoluteId = await scheduler.ScheduleAsync(
    new OrderReminderRequest(orderId),
    DateTimeOffset.UtcNow.AddHours(24),
    cancellationToken: ct
);
```

| Call | Due time |
| --- | --- |
| `EnqueueAsync(args, ct)`, `EnqueueAsync<TJob>(ct)` | Now, on the store's clock |
| `ScheduleAfterAsync(args, delay, ct)`, `ScheduleAfterAsync<TJob>(delay, ct)` | The store's now plus `delay` |
| `ScheduleAsync(args, dueAt, ct)`, `ScheduleAsync<TJob>(dueAt, ct)` | The `DateTimeOffset` you pass, stored in UTC |
| `ScheduleRecurringAsync(args, cron, ct)`, `ScheduleRecurringAsync<TJob>(cron, ct)` | Each cron occurrence; see [recurring.md](recurring.md) |
| `ScheduleRecurringAsync(workflow, cron, ct)` | A new workflow on each fire; see [recurring workflows](recurring.md#recurring-workflows) |

- **Return value.** Immediate, delayed, and absolute calls return the persisted time job's `Guid`. `ScheduleRecurringAsync` returns the cron definition's id. Once the row is stored, the call returns it even when immediate start fails or the cancellation token is cancelled, and the scheduler starts the job.
- **Unknown job.** An argument type or job class that no added module declares throws `JobFunctionNotFoundException` before anything is persisted.
- **Job-class overloads** (`EnqueueAsync<TJob>`, `ScheduleAsync<TJob>`, `ScheduleAfterAsync<TJob>`, `ScheduleRecurringAsync<TJob>`, `ScheduleKeyedAsync<TJob>`, `ReplaceKeyedAsync<TJob>`) are constrained to `IJob`, so a job that takes arguments cannot be scheduled without them. There is no descriptor-based or function-name overload.
- **Absolute instants are `DateTimeOffset`.** `ScheduleAsync`, `ScheduleKeyedAsync`, `ReplaceKeyedAsync`, and timed chain steps take a `DateTimeOffset`. Passing a `DateTime` is a compile error. Convert a wall-clock value with an explicit zone or offset first. A known UTC value can use `new DateTimeOffset(utcDateTime, TimeSpan.Zero)`.
- **Delays.** `ScheduleAfterAsync` accepts zero. A negative delay throws `ArgumentOutOfRangeException` at once, and a delay that overflows from the store's instant throws `ArgumentOutOfRangeException` before any row is written.
- **Priority is not a scheduling option.** It comes from `[Job(Priority = ...)]`, and a host changes it with `Tune`.
- **Arguments** serialize through the host's request JSON options (`ConfigureRequestJsonOptions`) and optional GZip (`UseGZipCompression()`). Decompression is capped at 64 MiB by default (`UseGZipCompression(maxDecompressedBytes)`) for both typed (`ReadJobRequest<T>`, job execution) and raw string (`ReadJobRequestAsString`) reads, throwing `InvalidDataException` when exceeded. An enum in them is stored as a number, or by name when the host sets an [enum naming](../serialization.md#enum-naming), which still reads the numbers stored before it. A job's stored argument is read just before its `ExecuteAsync` runs. A failure to read the row fails that attempt like any exception, and the budget retries it. A stored argument that cannot be deserialized ends the run `Failed` on that attempt ([failures.md](failures.md#how-a-retry-runs)). The handler never runs with a default argument.

**Verify:** the returned id resolves to a row through `ITimeJobManager` or the dashboard's run list, and the job's `ExecuteAsync` runs once the row is due. In a test with background services disabled, assert the row exists instead.

### Due times follow the store clock

Claims decide whether a row is due on the store's clock, so the store also sets every due time you state relative to now. A node minutes ahead of or behind the database does not move when a run-now or delayed job runs.

| Due time | Who sets `ScheduledAt` |
| --- | --- |
| Run now (`EnqueueAsync`, a `JobWorkflow`, `ITimeJobManager.AddAsync` with `ScheduledAt` null) | The store, at its instant when it writes the row |
| Delay (`ScheduleAfterAsync`, `ITimeJobManager.AddAsync(entity, delay)`, `AddIdempotentAsync(entity, key, ttl, delay)`) | The store, at its instant when it writes the row, plus the delay |
| Retry parked by a graceful stop | The store, at its instant when it settles the row, plus the part of the retry wait still owed |
| Dashboard cron "Run now" occurrence | The store, at its instant when it writes the occurrence |
| Absolute (`ScheduleAsync`, an explicit `ScheduledAt`, a keyed schedule, or one a schedule middleware sets) | The caller; stored unchanged |

- **Store instant by provider.** PostgreSQL reads `clock_timestamp()` and SQL Server `SYSUTCDATETIME()`, inside the write. The in-memory store uses its `TimeProvider`. Other EF backends (SQLite, MySQL, and the rest) have no statement clock, so their run-now and delayed stamps come from the host's `TimeProvider` and carry the node's skew.
- **One instant per write.** Every run-now and delayed root in one batch shares the same store instant.
- **Enlisted writes anchor at the write, not the commit.** A unit that commits one minute after `ScheduleAfterAsync(request, TimeSpan.FromMinutes(5))` leaves the job due four minutes after the commit.
- **Middleware wins.** Schedule middleware sees `ScheduledAt` null for both a run-now and a delayed job. A middleware that sets an absolute `ScheduledAt` overrides the delay.
- **Delayed manager calls.** `ITimeJobManager.AddAsync(entity, delay, ct)` and `AddIdempotentAsync(entity, idempotencyKey, idempotencyTtl, delay, ct)` require `ScheduledAt` null on entry, else `ArgumentException`. `ScheduleAfterAsync` calls them through the registered `ITimeJobManager`, so a decorator of that interface sees delayed schedules too.
- **Audit stamps stay on the node clock.** `CreatedAt` and the first `UpdatedAt` come from the enqueuing node's `TimeProvider`, so a run-now job's `ScheduledAt` can differ from its `CreatedAt` by that node's skew.
- **Lateness shows skew.** `JobContext.Lateness` and the `headless.jobs.queue.lag` metric compare the store-stamped due time with the executing node's clock. A node ahead of the database reports its skew as lateness, even on a run-now job.

### Set per-call options

`JobOptions` carries per-call values: `Description`, `Retries`, `RetryDelays`, `OnNodeDeath`, `CorrelationId`, `CausationId`, `TenantId`, `Culture`, `UICulture`, `IsSystemJob`, `IdempotencyKey`, `IdempotencyTtl`, `MaxLateness`, and `DisableMaxLateness`. `RecurringJobOptions`, for recurring calls, carries `Description`, `Retries`, `RetryDelays`, `OnNodeDeath`, `CorrelationId`, `CausationId`, `Culture`, `UICulture`, `OnOverlap`, `OnMissedRun`, `MissedRunGraceSeconds`, and a nullable IANA `TimeZoneId`. The scheduled time and the cron expression are method arguments, not options.

- **Nullable fields inherit.** A null `Retries`, `RetryDelays`, or `OnNodeDeath` inherits the configured default. `Retries = 0` disables retries for that call.
- **Retries override the policy for one call.** A call's `Retries` or `RetryDelays` overrides what the job's [failure policy](failures.md#failure-policy) would store for that run.
- **Cancellation token overloads.** Omit an unused token, or pass `default` or `cancellationToken: default`, to select the token overload. Supplying `default` followed by a token selects the options overload. Bare `null` and `default` are ambiguous between the options-record and callback overloads: write `options:` or `configure:`.

Fluent callbacks are available on `EnqueueAsync`, `ScheduleAsync`, and `ScheduleAfterAsync`, for both argument and job-class forms. Import `Headless.Jobs` for `JobOptionsBuilder` (singular; one call's options) and `JobSchedulerExtensions`. Do not confuse it with `JobsOptionsBuilder` (plural), which configures the whole subsystem inside `AddHeadlessJobs`.

```csharp
using Headless.Jobs;

public sealed class JobCaller(IJobScheduler scheduler)
{
    public Task<Guid> EnqueueAsync<TRequest>(TRequest request, CancellationToken ct) =>
        scheduler.EnqueueAsync(request, options => options.WithRetries(0).WithCorrelationId("checkout"), ct);

    public Task<Guid> ScheduleCleanupAsync(CancellationToken ct) =>
        scheduler.ScheduleAfterAsync<CleanupJob>(TimeSpan.FromMinutes(5), options => options.WithRetryDelays(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)), ct);
}
```

- Each callback runs once, synchronously, on a fresh builder, before the call submits. Async callbacks are unsupported. A throwing callback submits nothing. `configure: null!` throws before submission.
- `WithRetries(0)` disables retries. `WithRetryDelays()` stores an empty array so retries defer to the job's failure policy delays at execution time (pass `TimeSpan.Zero` for immediate retries), and `WithRetryDelays(null)` inherits the flattened delays at schedule time. Other nullable setters accept `null` to restore inheritance.
- `AsSystemJob()` stays set when you reuse a builder. Use a fresh builder to reset it.
- `Build()` returns a plain `JobOptions` without validation or resolved defaults. Builders copy retry arrays, so mutating an input array or a reused builder never changes an earlier snapshot. Concurrent mutation of one builder is unsupported.
- `WithIdempotencyKey` and `WithIdempotencyTtl` set the enqueue idempotency window for one call.
- Keyed, recurring, and chain conveniences are outside this fluent surface. Use `JobOptions` records, or `builder.Build() with { ... }`.

### Culture propagation

By default (`SchedulerOptionsBuilder.PropagateCulture = true`), scheduling a non-system time job captures `CultureInfo.CurrentCulture` and `CultureInfo.CurrentUICulture` on the persisted row and restores both via `CultureHelper.Use(...)` around every handler attempt, retry, `IJobExceptionHandler`, and `OnExhausted` callback. Handlers also see the persisted tags on `JobContext.Culture` and `JobContext.UICulture`.

- **Explicit overrides.** Set `Culture` and `UICulture` on `JobOptions` or call `options.WithCulture(culture, uiCulture)` on `JobOptionsBuilder`. Setting `Culture` alone (`UICulture` omitted) applies that tag to both formatting and UI culture. Explicit values still apply when `PropagateCulture` is `false` or `IsSystemJob` is `true`.
- **When ambient capture is skipped.** System jobs (`IsSystemJob = true`), `PropagateCulture = false`, `CultureInfo.InvariantCulture`, and all cron definitions skip ambient capture. So does an ambient culture that `CultureHelper.IsValidCultureCode` refuses, such as `ar-SA-u-ca-gregory`: the job is scheduled without that tag.
- **Chains and updates.** Chain and workflow descendants inherit their root's resolved `Culture` and `UICulture` unless a descendant sets its own explicit culture. Ordinary updates on existing time jobs cannot overwrite the scheduling culture.
- **Validation.** Explicit tags are validated strictly at schedule time (`CultureHelper.TryGetCultureInfo`, max `JobContract.CultureMaxLength` = 128); invalid tags throw `JobValidationException`. Startup scheduling policies (`ConfigureDefaults`, `ConfigureJob<TRequest>`, `Tune(...).Options(...)`) reject `Culture` and `UICulture`. At execute time, an unreadable stored tag logs a warning (EventId 3410) and leaves the host default culture untouched.

### Set startup defaults

Startup policies set only the node-death and [maximum lateness](#maximum-lateness) defaults. Set the application default with `ConfigureDefaults`, and override it per job with `ConfigureJob<TRequest>` (a job with arguments) or `Tune(identity, job => job.Options(...))`:

```csharp
builder.Services.AddHeadlessJobs(options =>
{
    options.ConfigureDefaults(job => job.WithNodeDeathPolicy(NodeDeathPolicy.MarkFailed));
    options.ConfigureJob<OrderReminderRequest>(new JobOptions { OnNodeDeath = NodeDeathPolicy.Skip });
    options.Tune("maintenance.cleanup", job => job.Options(policy => policy.WithNodeDeathPolicy(NodeDeathPolicy.Retry)));
});
```

- Precedence is call, then function, then application default. Null fields inherit.
- Configure each job through either `ConfigureJob<TRequest>` or `Tune(...).Options(...)`, not both.
- `Retries` or `RetryDelays` in a startup policy throws `ArgumentException` that names `DefaultFailurePolicy`, `[Job(FailurePolicy = ...)]`, and `Tune(...).FailurePolicy(...)` as the replacements.
- Tenant, system scope, description, correlation, causation, and idempotency values are per-call. A startup policy that sets them throws.
- Each policy callback runs once, synchronously. A failing callback or an invalid setting leaves the earlier policy in place. Unknown identities and invalid settings fail before startup completes.

### Maximum lateness

`MaxLateness` drops a time job whose first attempt cannot start soon enough after its due time. A run past `ScheduledAt + MaxLateness` ends `Skipped` without calling the handler, with `SkippedReason` `Maximum lateness elapsed before the first attempt.`.

```csharp
public sealed class ReminderScheduler(IJobScheduler scheduler)
{
    public Task<Guid> RemindAsync(OrderReminderRequest reminder, DateTimeOffset at, CancellationToken ct) =>
        scheduler.ScheduleAsync(reminder, at, options => options.WithMaxLateness(TimeSpan.FromMinutes(10)), ct);
}
```

- **Where to set it.** Per call (`JobOptions.MaxLateness`, `WithMaxLateness`), per job or for the whole application ([startup defaults](#set-startup-defaults)). The call wins over the job's policy, which wins over the application default. `DisableMaxLateness` or `WithoutMaxLateness()` opts one call out of an inherited default; setting it together with `MaxLateness` throws `ArgumentException`, and a startup policy cannot set it. The value must be positive.
- **Fixed at enqueue.** The row stores the resolved value. Editing a job or changing a default later does not change it.
- **The store clock decides.** The check runs inside the pre-execution lease renewal, against the stored `ScheduledAt`, so a skewed worker clock neither expires a run early nor starts a late one. The run stays claimable until a worker picks it up and settles it: a late job that no worker claims stays `Idle`.
- **First attempt only.** A run with attempt history or a charged retry is never expired: retries and runs returned by a graceful stop keep running regardless of age. A requeue re-stamps the due time, so the run gets a fresh window.
- **Lost claims.** A `Queued` row that was never admitted, because its owner died or its lease lapsed first, is returned uncharged and is still judged. A run lost while `InProgress`, which a worker sets when it admits the run, is charged a retry and no longer judged, even if the handler never started.
- **Framework jobs are exempt.** The [notification delivery](../notifications.md) job and the [tabular import](../tabular.md) confirm job set `DisableMaxLateness`, so neither an application-wide default nor a policy for those jobs expires them: the call's opt-out wins.
- **What outranks it.** A requested cancellation and an elapsed [workflow deadline](#workflow-deadlines) settle the run first.
- **Workflows.** Set it on the workflow with `JobWorkflow.Named(...).Start(...).MaxLateness(...)`, or on the root's `JobOptions`, not both. It applies to the root: a late root ends the workflow `Skipped` with `EndReason = JobWorkflowEndReason.MaxLateness`, skips every step, closes its signal keys, and arms no compensation. `Build()` rejects `MaxLateness` on any other step. A late workflow cannot be retried.
- **Children.** Skipping a standalone parent or a chain root applies its children's run conditions as any skipped parent does: no terminal condition matches, `OnAnyCompletedStatus` included.
- **Not supported** for recurring jobs: the [cron overlap and recovery policies](recurring.md) govern a late occurrence.

### Schedule policies

A schedule policy is a named business calendar (weekdays, daily time windows, excluded dates) that decides which instants a job may be scheduled at. Nothing uses one until a job names it.

```csharp
services.AddHeadlessJobs(jobs =>
    jobs.SeedSchedulePolicy(
        "office-hours",
        policy => policy
            .InTimeZone("Africa/Cairo")
            .AllowWeekdays(DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday)
            .AllowBetween(new TimeOnly(9, 0), new TimeOnly(17, 0))
            .ExcludeAnnualDate(1, 1)
    )
);
```

```csharp
await scheduler.ScheduleAsync(
    new OrderReminderRequest(orderId),
    DateTimeOffset.UtcNow.AddDays(1),
    options => options.WithSchedulePolicy("office-hours", SchedulePolicyViolationAction.MoveForward),
    ct
);
```

- **Admission.** Read in the policy's time zone, an instant needs an allowed weekday (none listed allows all), a time inside a window (start included, end excluded; an end earlier than the start wraps past midnight), and a date that is not excluded. `Require("other")` also needs `other` to admit it; `ExceptWhen("other")` excludes every instant `other` admits. Each referenced policy reads its own zone.
- **Declare or write.** `SeedSchedulePolicy` policies are written by the `seed` step, which also deletes a policy this seed owner no longer declares (it fails if something still references it). A policy that a cron definition removed from code still names is kept, along with the policies it references. At run time use `IJobScheduler.UpsertSchedulePolicyAsync` and `DeleteSchedulePolicyAsync`, and read with `IJobInspector.GetSchedulePolicyAsync` and `ListSchedulePoliciesAsync`. Policy writes do not enlist in a unit of work and are not tenant-scoped.
- **Date providers.** Implement `IScheduleDateProvider` (public holidays, for example), register it with `AddScheduleDateProvider<T>()`, and name it with `ExcludeDatesFrom(name)`. Its dates are read when the policy is written (the next 1,461 days) and stored with it, so scheduling never calls it. Write the policy again, or run `seed`, to refresh them. A rewrite keeps the provider dates that have already passed, so recovering missed runs still skips them.
- **What is judged.** The due time of a one-time job or a workflow root, on the store clock. Later workflow steps and children start when their predecessors end and are not judged. A relative delay is fixed to an instant when you schedule.
- **Violation action.** `Reject` (default) throws `JobSchedulePolicyRejectedException` and writes nothing. `MoveForward` stores the next admitted instant and keeps the requested one in `RequestedScheduledAt`. `Skip` stores the run as `Skipped`, so it never runs; keyed scheduling does not accept it. Repeating an idempotent enqueue returns the first job's id even when the policy would now refuse the instant; repeating a keyed schedule is judged again. A workflow skipped this way ends with `EndReason = JobWorkflowEndReason.SchedulePolicy`. Declare the policy on the workflow (`SchedulePolicy(name, action)`) or in the root's options, not both.
- **Edits, requeue, and Run now.** Editing a time job's due time is judged and always rejected when excluded; an edit that keeps both the instant and the policy name is not. `RequeueAsync` and the dashboard's Run now are operator actions and bypass the policy. The dashboard's Duplicate keeps the policy, so the copy is judged like a new job.
- **Changing a policy.** Writing a tighter calendar moves each referencing cron job's next due time, and marks its not-yet-started future runs that the calendar now excludes `Skipped`. If a later write admits such an instant again before it passes, it can run. Time jobs already scheduled keep their instant.
- **Errors.** A policy that does not exist throws `JobSchedulePolicyNotFoundException`; deleting one that a cron job or another policy references throws `JobSchedulePolicyInUseException`. A policy that would admit no instant within 1,461 days, forms a reference cycle, or names an unknown time zone is refused when written. If a node cannot read or compile a cron definition's policy (it is missing, or its time zone is unknown on that host), the node does not fire that definition, tries it again after 30 seconds, and keeps running the others.
- **Startup defaults** cannot set a policy. For cron jobs see [recurring.md](recurring.md#schedule-policies).

### Lineage

`JobOptions` and `RecurringJobOptions` accept `CorrelationId` and `CausationId`, and `JobContext` exposes both.

- A root time job uses its own row id as its correlation id unless you supply one.
- A job scheduled from inside an executing job inherits that job's correlation id and uses the parent run's row id as its causation id. A chain step uses its direct parent's row id.
- A job scheduled from inside a message consumer inherits the message's correlation id and uses that subscriber's received-message storage id as its causation id.
- While a job runs, a message it publishes, a domain event it raises, and an audit row it writes take the run's correlation id, and the run id as their cause. A run with no correlation id uses its own run id.
- A root cron occurrence takes its occurrence id as its correlation id unless the definition carries one.
- Retries keep lineage, independent of `Activity` traces. Ordinary edits of a time job or cron definition keep the stored correlation and causation.
- A correlation or causation id holds at most `CausalScope.IdMaxLength` (200) characters. A longer explicit id throws `ArgumentOutOfRangeException` at schedule time. The dashboard lists every run of one correlation id.

### Deduplicate an enqueue

Supply `JobOptions.IdempotencyKey` and `JobOptions.IdempotencyTtl` together (or neither) on `EnqueueAsync`, `ScheduleAsync`, or `ScheduleAfterAsync`. The TTL runs from 1 second to 30 days, and the host sets no default.

```csharp
var jobId = await scheduler.EnqueueAsync(
    new OrderReminderRequest(orderId),
    new JobOptions { IdempotencyKey = $"reminder:{orderId}", IdempotencyTtl = TimeSpan.FromHours(1) },
    ct
);
```

- **Identity.** The reservation is (tenant or system scope, function, contract version, key). The payload is not part of it. A repeat with different arguments inside the window returns the first call's job id.
- **Window, not exactly-once.** This deduplicates enqueues. It does not make execution exactly-once.
- **Lifetime.** The key survives the job's completion, failure, cancellation, and retention deletion. Only expiry releases it. A background sweep deletes expired reservations once per `FallbackIntervalChecker`, in up to 100 batches of 1,000 judged by the store's clock.
- **Contention.** Same-key callers serialize on a transaction-owned key lock with a bounded wait. A creator that holds a long-open transaction makes same-key callers time out rather than see its result.
- **Rejected on** keyed, recurring, and chain scheduling, and in startup policies. The window is never inherited from host or function policy.

**Verify:** two calls with one key inside the TTL return the same job id, and the store holds one row.

### Keyed deadlines

Use keyed scheduling for a standalone one-shot deadline that a business key identifies, such as "expire invoice 42". Capture the due instant once and reuse it on every retry of the same intent.

```csharp
var dueAt = timeProvider.GetUtcNow().AddDays(7);
var result = await scheduler.ScheduleKeyedAsync(new JobKey("invoice-42"), new InvoiceRequest("42"), dueAt, ct);
```

- **Scope.** A key is unique per tenant or system scope, plus function, plus business key. The contract version is part of the intent, not the identity. Keys compare ordinally, hold at most 200 characters, and reject padding, controls, and invalid Unicode.
- **Outcomes.** Keyed calls return `JobScheduleResult`, which separates the disposition from the observed run id, generation, and execution state. `Created` writes generation 1. `Existing` reports the current run with the same intent, even when it already finished. A different intent returns `Conflict`.
- **Intent.** The `v1` intent fingerprint hashes the contract version, the exact stored argument bytes after schedule middleware, and the due time in UTC truncated to microseconds. Null and empty arguments differ. Retry policy, node-death policy, description, lineage, and tracing are not part of it. Resubmit with the same absolute instant and arguments that serialize to the same bytes.
- **Policy of a duplicate.** `Retries`, `RetryDelays`, and `OnNodeDeath` come from the first successful create. A later matching call returns `Existing` and changes nothing, even when it passes different overrides.
- **Replace.** `ReplaceKeyedAsync(key, observedGeneration, request, dueInstant, options, ct)` reschedules or changes the arguments or policy. It advances to generation N+1 only while the current run is pending and unclaimed. A lost-response replay reports `StaleGeneration`. A replacement takes the call's policy even when the intent is unchanged.
- **Cancel.** `CancelKeyedAsync(new JobKeyScope(functionName, tenantId), key, observedGeneration, ct)` targets that generation only. A pending run becomes `Cancelled`. A claimed run reports `CancellationRequested`, which is cooperative and does not prove the handler or its side effects stopped. A missing key returns `NotFound`.
- **Retention.** Current and earlier keyed rows stay indefinitely. Ordinary edits, resets, retries, requeues, and deletes reject them, and a mixed delete rejects before removing anything. [Finished-run retention](operations.md#finished-run-retention) skips them, and there is no forget-key API, so size storage and backups for them.
- **Providers.** The in-memory store, PostgreSQL, and SQL Server support keyed scheduling. SQLite rejects it before any effect ([storage.md](storage.md#keyed-scheduling-storage)).
- **Transactions.** Schedule, replace, or cancel a keyed job through `unit.Jobs` to bind it to a business transaction ([atomic-enqueue.md](atomic-enqueue.md)). Results inside a unit carry `IsProvisional = true` until the outer commit.

**Verify:** a second `ScheduleKeyedAsync` with the same key and intent returns `Existing` with the first run's id.

### Cancel a job

Cancel a time job by id with `IJobScheduler.CancelAsync(jobId, ct)`, or from inside the job with `context.RequestCancellationAsync()`. Both return `true` only when they recorded a new cancel request. Cron occurrences have no durable cancellation: `RequestCancellationAsync` on a cron occurrence throws `InvalidOperationException`.

- An `Idle` job becomes `Cancelled` atomically.
- A `Queued` or `InProgress` job keeps its status and sets `CancelRequested`. The running node checks the flag before user code starts and then on a bounded cadence, and cancels the job's `CancellationToken` when it sees it.
- When the handler then exits with any `OperationCanceledException`, the run ends `Cancelled`, even when the exception carries a token the handler linked to the job token.
- A handler that ignores the token keeps its natural result, and `CancelRequested` stays as audit data.
- Host shutdown and lease loss also cancel the token, but they never write `Cancelled`. See [failures.md](failures.md#cancellation-and-exceptions).

**Verify:** after `CancelAsync` on an `Idle` job, the row's status is `Cancelled`.

### Typed job workflows

A job workflow composes one root time job with conditional continuation steps into one tree that the scheduler persists atomically alongside a `JobWorkflowInstanceEntity` row. Author it with `JobWorkflow`. Each step names its job by argument type, or by job class for a step without arguments (`Start<TJob>()`, `Then<TJob>()`, `Catch<TJob>()`).

```csharp
using Headless.Jobs;

// processOrder → chargeCard; on success send a receipt, on failure refund.
var workflow = JobWorkflow.Named("order-checkout").Start(new ProcessOrder(orderId));
var chargeCard = workflow.Root.Then(new ChargeCard(orderId)); // runs when ProcessOrder succeeds
chargeCard.Then(new SendReceipt(orderId)); // runs when ChargeCard succeeds
chargeCard.Catch(new RefundPayment(orderId)); // runs when ChargeCard fails

var workflowId = await scheduler.EnqueueAsync(workflow.Build(), ct);
```

- **Start and naming.** `JobWorkflow.Start(payload, options?)` or `JobWorkflow.Start<TJob>(options?)` starts an immediate root and returns a `JobWorkflowBuilder`. `builder.Root` is the root's handle. Prefix with `JobWorkflow.Named("order-checkout").Start(...)` to give the instance an explicit display name (validated by `JobContract.ValidateName`); without it, the name defaults to the root step's function. A timed root uses `Start(payload, scheduledAt, options?)` or `Start<TJob>(scheduledAt, options?)` with a `DateTimeOffset`. Timed `Then` and `Catch` take the same arguments.
- **Edges.** `Then(...)` attaches the one on-success child and `Catch(...)` the one on-failure child. Each returns the child's handle. A second `Then` or `Catch` on one node throws `InvalidOperationException`. `FanOut(...)` takes the success edge instead of `Then`, so a node has one or the other. A root-only workflow is valid.
- **Workflow instance and outcome.** Every `EnqueueAsync(JobWorkflow, ct)` creates a workflow instance whose `Id` equals the root step's `Guid`, together with every step row (stamped with `WorkflowId`) and a hidden completion row, in one transaction. Plain single-job enqueues and trees written directly through `ITimeJobManager` create no instance. Once every step ends, the instance settles to a final `JobWorkflowStatus`:
  1. `Cancelled` (or `Compensated` when armed undos run) when `CancelWorkflowAsync` recorded `JobWorkflowEndReason.Cancellation` on the instance.
  2. `Failed` (or `Compensated` when armed undos run) when a workflow deadline recorded `JobWorkflowEndReason.Deadline`, or when all work finished before adjudication with any forward step terminal stamp (`ExecutedAt`) at or after `DeadlineAt` (unless cancellation was recorded first).
  3. `Failed` (or `Compensated` when armed undos run) when any step ended `Failed` and went unhandled. A failed step is handled when its `Catch` child ended `Succeeded` or `DueDone` (or failed and was itself handled by a downstream `Catch`).
  4. `Cancelled` when any step ended `Cancelled` and went unhandled.
  5. `Succeeded` otherwise. `Skipped` steps do not fail or cancel a workflow. Work that finished strictly before `DeadlineAt` stands as `Succeeded` even if completion runs late.
  For a fan-out group, the join's outcome speaks for its branches: an `AllCompleted` join that ran covers failed or cancelled branches, an `AllSucceeded` join that failed counts as a failure its `Catch` may handle, and a cancelled join makes the group cancelled. Only when the join itself ended `Skipped` (for example after reclaim under `NodeDeathPolicy.Skip`) do its branches' own failures and cancellations count directly.
- **Read and cancel a workflow.** `IJobScheduler.GetWorkflowAsync(workflowId, ct)` returns a `JobWorkflowRun?` with the instance's metadata, status, timestamps, and step counts per `JobStatus`. `IJobScheduler.CancelWorkflowAsync(workflowId, ct)` locks the running instance and every unfinished step in `Id` order, ends `Idle` steps as `Cancelled`, flags `Queued` and `InProgress` steps with `CancelRequested` (so any release, reclaim, retry reschedule, or exhaustion path settles them `Cancelled` instead of retrying or failing), and returns `true` only when at least one unfinished step was cancelled; `OnCancelled` continuations do not start. `CancelAsync(rootId)` keeps its single-row meaning. Both `GetWorkflowAsync` and `CancelWorkflowAsync` validate tenant access against the instance's `TenantId` (`null` or `false` on refusal).
- **Retention.** Configure `options.SetWorkflowRetention(TimeSpan)` in `AddHeadlessJobs` to stamp `RetentionSeconds` on each enqueued workflow instance and compute `PurgeAfter = CompletedAt + RetentionSeconds` on the store clock when it reaches a final status (`Succeeded`, `Failed`, `Cancelled`, `Compensated`, `Resolved`, or `Skipped`). The fallback retention sweep deletes expired final workflows automatically in bounded batches (up to 500 per pass; `Running`, `Compensating`, and `CompensationFailed` workflows are never deleted). Retention defaults to off (`null`), so without it nothing is stamped and nothing is deleted. Standalone time jobs and cron occurrences use `ConfigureRetention` instead ([Finished-run retention](operations.md#finished-run-retention)).
- **Frozen membership and delete rules.** Every step of a workflow is immutable after enqueue: ordinary edits, attaching children, requeues, and force deletes refuse workflow members (including one-step roots). Single-member deletes are refused; deleting through the root removes the whole workflow and its instance only after the workflow is no longer `Running`.
- **Single-tenant scope.** Every step of a `JobWorkflow` must resolve to the same `TenantId` (or all run in system scope); mixed tenants reject before writing.
- **Per-step options.** Each step carries `JobOptions` (description, retries, retry delays, node-death policy) and an optional scheduled time. Priority comes from the job's declaration.
- **Build.** `Build()` returns an immutable `JobWorkflow`. Each `EnqueueAsync` writes a fresh instance and tree, so enqueueing one built workflow twice gives two independent instances. A builder builds once, and a second `Build()` throws, so create the builder inside a `RunAsync` block that calls `Build()`: a retry runs the block again.
- **Atomic write.** `EnqueueAsync(JobWorkflow, ct)` writes the instance, the root, every descendant, and the hidden completion row in one transaction and returns the workflow/root id. Through `unit.Jobs` all of them commit with the unit. Through the injected scheduler they commit in the store's own transaction, so a failure leaves no partial workflow.
- **Depth and node count.** `SchedulerOptionsBuilder.MaxChainDepth` (default 10) bounds the longest root-to-leaf path, and `SchedulerOptionsBuilder.MaxWorkflowNodes` (default 512) bounds total nodes per workflow. `EnqueueAsync` rejects a deeper or larger workflow before writing, naming the limit. `JobWorkflow.MaxStructuralDepth` (64) is the hard depth bound, and `MaxChainDepth` cannot exceed it.
- **No keyed control.** A workflow has no keyed identity.

#### Step results and checkpoints

Declare typed output contracts with `JobStepKey<T>(name, version)` and per-job checkpoint contracts with `JobCheckpointKey<T>(name, version)`. Bind a step to an output key with `.Named(key)` (or assign an independent display label with `.Named("label")`; `.Named(key)` defaults the label to `key.Name` when unset). Each output name is unique across scalar producers and fan-out groups in one workflow.

```csharp
using Headless.Jobs;
using Headless.Primitives;

public sealed record ReserveStockArgs(string OrderId);
public sealed record ChargeCardArgs(string OrderId);
public sealed record StockHold(string HoldId);
public sealed record BatchCursor(int LastProcessedIndex);

public static class OrderWorkflowKeys
{
    public static readonly JobStepKey<StockHold> StockHold = new("orders.stock-hold", "v1");
    public static readonly JobCheckpointKey<BatchCursor> Cursor = new("orders.cursor", "v1");
}

[Job("orders.reserve-stock")]
public sealed class ReserveStockJob : IJob<ReserveStockArgs>
{
    public ValueTask<Result> ExecuteAsync(JobContext<ReserveStockArgs> context, CancellationToken ct)
    {
        context.SetResult(OrderWorkflowKeys.StockHold, new StockHold($"hold-{context.Request.OrderId}"));
        return ValueTask.FromResult(Result.Success);
    }
}

[Job("orders.charge-card")]
public sealed class ChargeCardJob : IJob<ChargeCardArgs>
{
    public async ValueTask<Result> ExecuteAsync(JobContext<ChargeCardArgs> context, CancellationToken ct)
    {
        var hold = await context.GetStepResultAsync(OrderWorkflowKeys.StockHold, ct);
        if (!hold.TryGetValue(out var reservation))
        {
            return Error.Conflict("orders:no_stock_hold", "The card cannot be charged without a stock hold.");
        }

        // Persist resumable progress across retries or crash reclaims; cleared automatically on success.
        var cursor = await context.GetCheckpointAsync(OrderWorkflowKeys.Cursor, ct);
        var nextIndex = cursor.TryGetValue(out var saved) ? saved.LastProcessedIndex + 1 : 0;
        await context.SaveCheckpointAsync(OrderWorkflowKeys.Cursor, new BatchCursor(nextIndex), ct);

        return Result.Success;
    }
}
```

- **Buffer and atomic commit.** `context.SetResult(key, value)` serializes once into the current attempt buffer (shared with `JobContext<TArgs>` via the base copy constructor) and persists atomically only on a fresh fenced `Succeeded` or `DueDone` transition. A replayed settlement writes nothing. Calling `SetResult` on an unbound step, with a mismatched key, twice in one attempt, or with a payload over `SetMaxJobValueBytes` (default 64 KiB before compression) records a non-retryable fatal verdict (`JobFailureFingerprints.InvalidStepOutput`).
- **Strict-predecessor reads.** `context.GetStepResultAsync(key, ct)` returns `JobStepResult<T>` (`Availability`: `Missing`, `Incompatible`, or `Available`; `Value`; `Status`; `TryGetValue`). Unknown names, cross-tenant lookups, self reads, and non-predecessor reads return `Missing` with `Status == null`. A stored JSON `null` returns `Available` with `Value == null`. Version mismatches return `Incompatible` without deserializing.
- **Checkpoints on any job.** `GetCheckpointAsync(key, ct)` returns `JobValue<T>` (`Availability`, `Value`, `SavedAt`, `TryGetValue`), and `SaveCheckpointAsync(key, value, ct)` writes in its own generation-fenced transaction (serialized per attempt; stale captured contexts throw). Checkpoints work on standalone time jobs, workflow steps, and cron occurrences, survive retry, reclaim, and requeue, and clear atomically on success, owner deletion, keyed supersede, or an in-place update that changes `Function`, `ContractVersion`, or `Request`. Up to 32 checkpoint keys are stored per row.

#### Decider steps

Use `Decide(...)` on a workflow node to choose one exclusive continuation path at run time. Declare each path once as a `JobDecisionPath` (validated by `JobContract.ValidateName`, ordinal equality, no implicit string conversion) and share those constants between the workflow builder and the decider handler.

```csharp
using Headless.Jobs;
using Headless.Primitives;

public sealed record ScoreRiskArgs(string OrderId);
public sealed record HoldForReviewArgs(string OrderId);

public static class OrderDecisionPaths
{
    public static readonly JobDecisionPath Approve = new("approve");
    public static readonly JobDecisionPath Review = new("review");
    public static readonly JobDecisionPath SkipFulfilment = new("skip-fulfilment");
}

[Job("orders.score-risk")]
public sealed class ScoreRiskJob : IJob<ScoreRiskArgs>
{
    public ValueTask<Result> ExecuteAsync(JobContext<ScoreRiskArgs> context, CancellationToken ct)
    {
        context.Decide(OrderDecisionPaths.Approve);
        return ValueTask.FromResult(Result.Success);
    }
}

public static class RiskWorkflowFactory
{
    public static JobWorkflow Build(string orderId)
    {
        var workflow = JobWorkflow.Named("order-risk").Start(new ScoreRiskArgs(orderId));
        workflow
            .Root.Decide(paths =>
            {
                paths
                    .Path(
                        OrderDecisionPaths.Approve,
                        path => path.Then(new ChargeCard(orderId)).Then(new ShipOrder(orderId))
                    )
                    .Path(OrderDecisionPaths.Review, path => path.Then(new HoldForReviewArgs(orderId)))
                    .Path(OrderDecisionPaths.SkipFulfilment); // empty path: valid terminal choice
            })
            .Catch(new CancelOrder(orderId)); // Decide returns the decider node, so Catch can still follow

        return workflow.Build();
    }
}
```

- **Exclusive paths, no merge, no implicit default.** `Decide(...)` occupies the node's success edge (mutually exclusive with `Then` and `FanOut`) and returns the decider node so `Catch(...)` can still follow. Each `Path(path, configure)` takes a `JobDecisionPathBuilder` whose `Then` overloads mirror `JobWorkflowNodeBuilder` (timed `DateTimeOffset` overloads included); the first `Then` is the path root. `Path(path)` with no callback declares an empty path.
- **Build-time and runtime validation.** `Decide(...)` and `Path(...)` immediately reject empty `Decide(...)` blocks, duplicate path names (empty paths included), invalid path names, and callbacks that add no step; `Build()` validates the completed workflow graph. `EnqueueAsync` enforces `SchedulerOptionsBuilder.MaxDecisionPaths` (default 64) per decider. At run time, `context.Decide(path)` requires a forward workflow step on a decider node; choosing an undeclared path, choosing a second conflicting path, or finishing `Succeeded`/`DueDone` without calling `Decide(...)` (including via `TerminateExecutionException`) records a non-retryable fatal verdict (`JobFailureFingerprints.InvalidDecision`). Repeating the same choice in one attempt is idempotent.
- **Durable pruning.** When a decider succeeds, `SelectedDecisionPath` is persisted atomically with its `Succeeded`/`DueDone` status. Every unselected path root and all of its descendants (joins included) are durably marked `Skipped` with persisted skip reasons without invoking any handler. A bounded sweep finishes any skip cascade interrupted by a worker crash.

#### External waits and signals

Use `WaitFor(key, occurrence, timeout)` on a workflow node or decision path builder to pause a workflow for one external reply without occupying a worker thread. Declare each signal contract once with `JobSignalKey<T>(name, version)` (where `T : notnull`) and share it between the workflow builder, the sender (`IJobScheduler.SignalAsync` / `unit.Jobs.SignalAsync`), and downstream readers (`context.GetSignalAsync`).

```csharp
using Headless.Jobs;
using Headless.Primitives;

public sealed record PaymentCaptured(string ProviderRef, decimal Amount);
public sealed record RequestPaymentArgs(string OrderId, string OperationId);
public sealed record FulfilOrderArgs(string OrderId);
public sealed record HandlePaymentTimeoutArgs(string OrderId);

public static class PaymentSignalKeys
{
    public static readonly JobSignalKey<PaymentCaptured> Captured = new("payments.captured", "v1");
}

[Job("orders.fulfil-after-payment")]
public sealed class FulfilAfterPaymentJob : IJob<FulfilOrderArgs>
{
    public async ValueTask<Result> ExecuteAsync(JobContext<FulfilOrderArgs> context, CancellationToken ct)
    {
        var signal = await context.GetSignalAsync(PaymentSignalKeys.Captured, ct);
        if (!signal.TryGetValue(out var captured))
        {
            return Error.Conflict("orders:payment_missing", "The payment signal is missing.");
        }

        _ = captured.ProviderRef;

        return Result.Success;
    }
}

public static class PaymentWaitWorkflowFactory
{
    public static JobWorkflow Build(string orderId, string operationId)
    {
        var workflow = JobWorkflow.Named("order-payment").Start(new RequestPaymentArgs(orderId, operationId));
        var wait = workflow
            .Root.WaitFor(PaymentSignalKeys.Captured, operationId, TimeSpan.FromMinutes(30))
            .Named("await-payment");

        wait.Then(new FulfilOrderArgs(orderId));
        wait.Catch(new HandlePaymentTimeoutArgs(orderId));

        return workflow.Build();
    }

    public static Task<JobSignalOutcome> DeliverAsync(
        IJobScheduler scheduler,
        string operationId,
        PaymentCaptured payload,
        string? tenantId,
        CancellationToken ct
    )
    {
        return scheduler.SignalAsync(
            PaymentSignalKeys.Captured,
            operationId,
            payload,
            tenantId is null ? null : new JobSignalOptions { TenantId = tenantId },
            ct
        );
    }
}
```

- **Occurrence and uniqueness.** `occurrence` is the caller's unique business identity for this reply (validated like `JobContract.ValidateName`, compared ordinally, never reused). Enqueue reserves each `(scope, signalName, occurrence)` key atomically and rejects collisions.
- **Build-time rules.** Each signal name may appear at most once on any ancestor chain (parallel decision branches may reuse the same signal key name with distinct occurrences). A wait cannot be a fan-out branch or join, cannot carry `Named(JobStepKey<T>)` (use `Named(string)` for a display label), and cannot call `Decide(...)`. `WaitFor` may be followed by `Then`, `FanOut`, another `WaitFor`, or `Catch`.
- **Outcomes of `SignalAsync`.**
  - `Delivered`: an armed wait consumed the payload, settled `Succeeded`, and released its successors in one transaction.
  - `Stored`: no armed wait could consume the payload yet; held on a `Reserved` wait (never expires while owned) or stored as an unmatched early reply for up to `SetSignalEarlyReplyLifetime` (default 24 hours). An identical redelivery returns `Stored`.
  - `AlreadyDelivered`: the wait already consumed an identical `(version, SHA-256 uncompressed JSON digest)` payload (holds even after workflow deletion while the tombstone is retained).
  - `Closed`: the wait timed out (`JobFailureFingerprints.WaitTimedOut`), was cancelled or pruned, or its workflow ended without it.
  - `Conflict`: the key holds a different payload digest or the wait expects a different contract version.
- **Deterministic payloads.** Derive signal payloads strictly from the incoming event; adding non-deterministic timestamps or fresh GUIDs turns redeliveries into `Conflict`.
- **Retention and bounds.** `options.SetSignalEarlyReplyLifetime(TimeSpan)` (default 24 hours), `options.SetSignalTombstoneRetention(TimeSpan)` (default 30 days from the later of closing and workflow deletion), and `scheduler.MaxUnmatchedSignalReplies` (default 1,000 active unmatched early replies per scope and signal name). A wait skipped because its parent failed keeps its key `Reserved` (with any held reply) until the workflow is deleted or ends in a non-retryable status (`Succeeded` or `Cancelled`).
- **Reading signals.** `context.GetSignalAsync(key, ct)` reads the one ancestor wait with that key on the caller's chain and returns `JobValue<T>` (`Missing` on a `Catch` path after timeout or for non-descendants).

#### Saga compensation and operator repair

Attach undo actions to workflow steps so an unhandled failure or explicit cancellation drains forward work and runs armed undos in reverse graph order (`Compensating` -> `Compensated`). Declare a static undo at build time with `CompensateWith`, or register one or more dynamic undos inside a forward step with `context.RegisterCompensationAsync`.

```csharp
using Headless.Jobs;
using Headless.Primitives;

public sealed record ReleaseStockArgs(string OrderId, string ReservationOperationId);
public sealed record CapturePaymentStepArgs(string OrderId, string ChargeOperationId);
public sealed record RefundPaymentOperationArgs(string OrderId, string ChargeOperationId);

[Job("orders.capture-payment")]
public sealed class CapturePaymentStepJob : IJob<CapturePaymentStepArgs>
{
    public async ValueTask<Result> ExecuteAsync(JobContext<CapturePaymentStepArgs> context, CancellationToken ct)
    {
        // Register and await the undo BEFORE dispatching the idempotent external effect under the same OperationKey.
        await context.RegisterCompensationAsync(
            new RefundPaymentOperationArgs(context.Request.OrderId, context.Request.ChargeOperationId),
            new JobCompensationOptions
            {
                OperationKey = context.Request.ChargeOperationId,
                Retries = 3,
                AttemptTimeout = TimeSpan.FromMinutes(2),
            },
            ct
        );

        return Result.Success;
    }
}

public static class SagaWorkflowExample
{
    public static async Task<Guid> StartAndRepairAsync(IJobScheduler scheduler, string orderId, CancellationToken ct)
    {
        var workflow = JobWorkflow
            .Named("order-checkout")
            .Start(new ReserveStock(orderId));

        workflow
            .Root.Named("reserve-stock")
            .CompensateWith(
                new ReleaseStockArgs(orderId, $"reserve-{orderId}"),
                new JobCompensationOptions { Retries = 2 }
            )
            .Then(new CapturePaymentStepArgs(orderId, $"charge-{orderId}"))
            .Named("capture-payment")
            .Then(new ShipOrder(orderId))
            .Named("ship-order");

        var workflowId = await scheduler.EnqueueAsync(workflow.Build(), ct);

        // When an undo exhausts its retries, the workflow halts in CompensationFailed for operator repair:
        var run = await scheduler.GetWorkflowAsync(workflowId, ct);
        if (run is { Status: JobWorkflowStatus.CompensationFailed })
        {
            await scheduler.ResumeCompensationAsync(
                workflowId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = run.Revision,
                    Actor = "ops@example.com",
                    Reason = "Payment gateway recovered",
                },
                ct
            );
        }

        return workflowId;
    }
}
```

- **Effect-owner contract (required).** The framework enforces durable arming, lease fencing, and reverse-order scheduling inside the Jobs store, but it cannot enforce atomicity at another service. Every compensated external effect must follow three rules:
  1. **One stable operation ID per effect.** Key both the forward side effect and its undo with one deterministic business operation identity passed in both payloads (never `JobContext.Id`, because the materialized undo job has its own distinct job ID), and await `RegisterCompensationAsync` before invoking the external service so a crash never leaves an uncompensated effect.
  2. **Undos that are harmless when the effect never happened.** A static undo is durably armed immediately before the forward handler runs, and a dynamic undo is registered before the remote call. If the worker crashes before the remote service sees the request, the undo still runs during rollback and must treat "not found / already released" as success.
  3. **A cancellation record that rejects a late effect.** If a step is cancelled or times out past `WorkflowCancellationGrace` while an outbound call is still in flight, the undo may run before that remote request arrives. The downstream service must record the cancellation/void against the operation ID and reject any late forward request with the same ID; if a downstream system cannot reject late effects, the effect owner must reconcile asynchronously.
- **Static vs. dynamic registration.**
  - `CompensateWith(payload, options?)` or `CompensateWith<TJob>(options?)` attaches at most one static undo per non-wait node (rejected on wait nodes at build time). It starts unarmed and is armed durably immediately before handler invocation on every execution path; if the store refuses arming (lease lost or cancellation requested), the handler does not run.
  - `context.RegisterCompensationAsync(...)` requires a forward workflow step (refused on standalone jobs, cron jobs, and undo jobs). Repeating the same `(StepId, Function, OperationKey)` with identical contract version, payload digest, and frozen policy is idempotent (`Replayed`); repeating it with a different payload or policy throws `InvalidOperationException`.
  - `JobCompensationOptions` freezes `OperationKey`, `Retries`, `RetryDelays`, `Description`, `Culture`, `UICulture`, and `AttemptTimeout` (defaults to `SetDefaultCompensationAttemptTimeout`, 5 minutes). Limits default to 32 per step (`MaxCompensationsPerStep`), 512 per workflow (`MaxCompensationsPerWorkflow`), 64 KiB per undo payload (`MaxCompensationPayloadBytes`), and 8 MiB cumulative per workflow (`MaxWorkflowCompensationBytes`).
- **Rollback rounds and read visibility.** When forward work drains with an unhandled failure or cancellation (a failure handled by `Catch` runs no undo), the completion transaction closes open signal keys and publishes undo rounds in reverse graph order (within a step, descending registration ordinal). Undos may read step results and signals on their forward step's ancestor chain, a branch undo may read its own branch value, and a join undo may read branch results; undos cannot call `SetResult`, `Decide`, or `RegisterCompensationAsync`.
- **Attempt timeout, cancellation drain/grace, and dispatch grace.**
  - Undo attempts are bounded on the store clock by `AttemptTimeout` (enforced on lease renewal and reclaim).
  - `CancelWorkflowAsync` stamps `EndReason = JobWorkflowEndReason.Cancellation`, cancels idle members, closes waits and signal keys, and marks active members `CancelRequested` with store-clock `CancelRequestedAt`. Any active member that ignores cancellation past `SetWorkflowCancellationGrace` (default 2 minutes) loses its lease on renewal and is force-terminated on reclaim so rollback can begin.
  - Workflow members (forward and undo, never waits or standalone jobs) carry `EligibleAt`. Hosts that cannot run a member's function or contract version record a short incompatibility backoff (5 s), and an indexed sweep fails members unclaimed past `SetWorkflowDispatchGrace` (default 10 minutes) with `JobFailureFingerprints.DispatchGraceExpired`.
- **Operator repair and audit trail.** If an undo fails permanently, the workflow halts in `CompensationFailed` and exposes `JobWorkflowRun.AvailableActions`, `FailedCompensationJobIds` (bounded to 50 with `TotalFailedCompensationCount` and `HasMoreFailedCompensations`), and `WaivedCompensations`. Operators act with optimistic concurrency (`ExpectedRevision`), `Actor`, and `Reason`:
  - `ResumeCompensationAsync`: resets failed undo jobs in place and returns to `Compensating`.
  - `SkipCompensationAsync`: waives one failed undo job; when the last failed undo in the round is waived, rollback continues to prior rounds.
  - `ResolveWorkflowAsync`: accepts outstanding rollback risk (requiring no active rollback leases) and ends the workflow in `Resolved`.
  - `RetryWorkflowAsync`: reopens an eligible `Failed` workflow (`EndReason == Failure`, no rollback jobs, absent or unexpired deadline) from its unhandled failure frontier.
  - `GetWorkflowEventsAsync`: reads the append-only transition log (`JobWorkflowEvent`) committed in the same transaction as each workflow revision.
- **Immutability, deletion, and retention.** Undo jobs cannot be cancelled, edited, requeued, duplicated, or deleted individually. Workflows can be deleted only in a final status (`Succeeded`, `Failed`, `Cancelled`, `Compensated`, `Resolved`, `Skipped`); deletion cascades to members, undo jobs, attempts, values, descriptors, and events, and detaches signal keys into tombstones. When `SetWorkflowRetention` is configured, `CompletedAt` and `PurgeAfter` are stamped on final statuses and the fallback retention sweep deletes expired final workflows automatically in bounded batches (up to 500 per pass; see [Finished-run retention](operations.md#finished-run-retention)). `Compensating` and `CompensationFailed` workflows are never deleted regardless of age. `IJobPersistenceProvider.PurgeExpiredWorkflowsAsync(maxBatchSize, ct)` also remains available for direct calls.

#### Workflow deadlines

Attach an end-to-end deadline to a workflow with `Deadline(TimeSpan)` (counted from the enqueue store write on the store clock) or `Deadline(DateTimeOffset)` (an absolute UTC instant). Call `Deadline(...)` on `JobWorkflow.Named(...).Deadline(...).Start(...)` or on the returned `JobWorkflowBuilder` before `Build()`. Non-positive durations, duplicate deadline calls, `DateTime` overloads, and overflowing timestamps are rejected at build or enqueue time.

```csharp
using Headless.Jobs;

public static class WorkflowDeadlineExample
{
    public static async Task<Guid> EnqueueWithDeadlineAsync(
        IJobScheduler scheduler,
        string orderId,
        CancellationToken ct
    )
    {
        var workflow = JobWorkflow
            .Named("order-fulfillment")
            .Deadline(TimeSpan.FromMinutes(15))
            .Start(new ReserveStock(orderId));

        workflow
            .Root.Named("reserve-stock")
            .CompensateWith(new CancelOrder(orderId), new JobCompensationOptions { Retries = 2 })
            .Then(new ShipOrder(orderId))
            .Named("ship-order");

        var workflowId = await scheduler.EnqueueAsync(workflow.Build(), ct);
        var run = await scheduler.GetWorkflowAsync(workflowId, ct);
        // run?.DeadlineAt holds the store-computed UTC deadline; run?.EndReason becomes JobWorkflowEndReason.Deadline on expiry.
        return workflowId;
    }
}
```

- **What a deadline does not do.** A deadline stops forward work in the Jobs store, refuses new claims and pre-execution starts, closes pending waits and signals, and signals cooperative cancellation to running steps, but it cannot recall an outbound call a running step already sent to another service. A step that already called another service may still take effect there, so follow the same idempotent effect-owner and cancellation-record rules as saga compensation.
- **Store clock authority.** `DeadlineAt` is stored once on `JobWorkflowInstanceEntity` (for both direct and coordinated `unit.Jobs` enqueues) and judged strictly on the store clock across peeks, claims, pre-execution lease renewals, wait arming/timeouts/signal sends, arming/registration writes, and completion adjudication. A worker whose local clock is ahead of or behind the store clock cannot expire a workflow early or start a step past its deadline.
- **What happens when the deadline passes.**
  - **Idle steps (including delayed roots and deferred retries):** never claimed once `storeNow >= DeadlineAt`, cancelled when the workflow drains, and never trigger `Catch` or `OnCancelled` continuations.
  - **Claimed steps before handler entry (and between in-process retries):** the existing pre-execution lease renewal checks `DeadlineAt` in the same database statement (zero extra round trip for workflows without a deadline), skips handler execution, settles the step and any pre-leased untimed descendants `Cancelled`, and wakes completion.
  - **Running steps:** signalled cooperatively through `CancellationToken` on renewal and drain; a step that ignores cancellation past `WorkflowCancellationGrace` loses its lease and is force-terminated on reclaim so rollback can start.
  - **Waits and external signals:** `SignalAsync` past `DeadlineAt` cancels the wait, closes its signal key, and returns `JobSignalOutcome.Closed`. A wait timeout firing past `DeadlineAt` settles `Cancelled` without triggering `Catch`.
  - **Compensation and final outcome:** adjudication records `JobWorkflowEndReason.Deadline` (and appends `JobWorkflowEventKind.DeadlineExceeded` when active work is still draining). If any undo is armed, rollback runs (`Compensating` -> `Compensated`); otherwise the workflow ends `Failed` with `EndReason = JobWorkflowEndReason.Deadline` (and emits `headless.jobs.workflow.completions`). A failure handled by `Catch` before the deadline stays handled; once the deadline passes, `Catch` does not suppress the deadline.
  - **Race with completion or cancel:** if all forward steps finished with `ExecutedAt < DeadlineAt`, that outcome stands even if completion runs after `DeadlineAt`. If any forward step finished at or after `DeadlineAt` and no cancellation was recorded first, completion stamps `JobWorkflowEndReason.Deadline`. `CancelWorkflowAsync` past `DeadlineAt` returns `false` and changes nothing.

#### Retrying a failed workflow

Reopen an eligible `Failed` workflow from its unhandled failure frontier with `IJobScheduler.RetryWorkflowAsync(workflowId, repair, ct)`. Like the other workflow repair commands, `RetryWorkflowAsync` checks `JobWorkflowRepair.ExpectedRevision`, non-blank bounded `Actor` and `Reason`, and the caller's tenant scope under the workflow locks before changing any row.

```csharp
using Headless.Jobs;

public static class WorkflowRetryExample
{
    public static async Task<bool> RetryFailedWorkflowAsync(
        IJobScheduler scheduler,
        Guid workflowId,
        string operatorId,
        CancellationToken ct
    )
    {
        var run = await scheduler.GetWorkflowAsync(workflowId, ct);
        if (run is null || !run.AvailableActions.HasFlag(JobWorkflowActions.Retry))
        {
            return false;
        }

        var repair = new JobWorkflowRepair
        {
            ExpectedRevision = run.Revision,
            Actor = operatorId,
            Reason = "Downstream payment gateway recovered.",
        };

        // Never retry automatically with a newer revision; re-read the workflow and decide again when false.
        return await scheduler.RetryWorkflowAsync(workflowId, repair, ct);
    }
}
```

- **What a retry does not do.** Retrying a workflow reruns the selected forward steps in the Jobs store, but it cannot tell whether an earlier failed attempt already committed a side effect at another service. A step that already called another service may call it again on retry, so every external effect in a retryable workflow must be idempotent (keyed by a stable business operation ID).
- **Eligibility.** `RetryWorkflowAsync` accepts only a workflow in `JobWorkflowStatus.Failed` with `EndReason == JobWorkflowEndReason.Failure`, no materialized rollback jobs, and a `DeadlineAt` that is absent or still strictly ahead on the store clock (checked inside the locked transition). It never extends the original deadline and always refuses `Compensated`, `Cancelled`, `Resolved`, `CompensationFailed`, `Compensating`, `Running`, `Succeeded`, `Skipped`, and `EndReason == Deadline` workflows.
- **Selection through the outcome evaluator.** Retry reuses `JobWorkflowOutcomeEvaluator` (`PlanRetry`) so it selects the exact unhandled failures that caused the workflow to fail:
  - A failure handled by a successful `Catch` chain is excluded.
  - A join that failed by policy (`JobFailureFingerprints.JoinBranchesNotSucceeded` under `JoinPolicy.AllSucceeded`) expands into its unsuccessful branches, leaving succeeded branches untouched; a join whose own handler failed reruns only the join (keeping all branches as they are, including under `JoinPolicy.AllCompleted`).
  - Overlapping roots (such as a failed parent with a failed `Catch`) reduce to their earliest causal frontier, and the reset includes all causal descendants across both parent-to-child and branch-to-join edges.
- **Refusals.** Retry returns `false` without modifying any row, revision, or event when the reset set is empty or would include a step that ended `Succeeded` or `DueDone`, a `Cancelled` step, a `Skipped` step not caused by a run condition (such as `NodeDeathPolicy.Skip` or `TerminateExecutionException`), or a wait whose signal occurrence was already armed, consumed, or closed. Delivered signals are never reopened; only untouched `Reserved` waits (and any held early replies) are reinitialized. A workflow of a [recurring definition](recurring.md) that forbids overlap is also refused while another occurrence or workflow of that definition is unfinished.
- **What resets and what stays.** Selected rows and the completion row return to `Idle` in one atomic transaction, clearing cancellation flags, terminal timestamps, elapsed time, progress, exception, fingerprint, skip reason, selected decision path, wait armed time, lease holder/expiry, incompatibility backoff, and `RetryCount`, while keeping lease generations (so late writes from old attempts are refused), attempt history, and checkpoints. Untouched steps keep their results, decisions, attempts, and checkpoints, and rerun steps can still read upstream results and signals. Frontier roots become due now with a fresh `EligibleAt`; other timed boundaries keep their future authored `AuthoredScheduledAt` (or become due now); untimed descendants and untouched waits clear `ScheduledAt` to wait for their parent. The instance clears `EndReason`, `CompletedAt`, and `PurgeAfter`, returns to `Running`, advances `Revision` and the root change token, appends `JobWorkflowEventKind.WorkflowRetried`, and wakes the scheduler after commit. When a retried workflow ends again, it stamps a fresh `PurgeAfter` and records another `headless.jobs.workflow.completions` transition. An undo declared or registered on a rerun step arms normally so a later failure rolls back.
- **`AvailableActions`.** `GetWorkflowAsync` offers `JobWorkflowActions.Retry` only when a retry would currently be accepted. The paged list read (`GetWorkflowsAsync`) omits `AvailableActions` to avoid loading per-workflow graphs across list pages.

#### Fan out and join

Run steps in parallel after one node succeeds, then continue once they all end. `FanOut(...)` adds the parallel branches, and `Join(...)` adds the step that runs after them. Pass a `JobStepKey<T>` to `FanOut(key, branches => ...)` to bind one output contract to every branch; branch labels (`b => b.Named("...")`) stay independent of the group key. A fan-out without a join throws `InvalidOperationException` at `Build()`.

```csharp
using Headless.Jobs;

public sealed record PriceLineArgs(string Sku);
public sealed record LineTotal(string Sku, decimal Amount);
public sealed record SummarizeOrderArgs(string OrderId);

public static class PricingKeys
{
    public static readonly JobStepKey<LineTotal> LineTotals = new("orders.line-total", "v1");
}

// After ProcessOrder succeeds, price every line in parallel, then summarize once all succeed.
var workflow = JobWorkflow.Start(new ProcessOrder(orderId));
var summarize = workflow
    .Root.FanOut(
        PricingKeys.LineTotals,
        branches => branches
            .Add(new PriceLineArgs("SKU-1"), b => b.Named("line-1"))
            .Add(new PriceLineArgs("SKU-2"), b => b.Named("line-2"))
    )
    .Join(new SummarizeOrderArgs(orderId), JoinPolicy.AllSucceeded);
summarize.Catch(new CancelOrder(orderId)); // runs when a branch did not succeed

await scheduler.EnqueueAsync(workflow.Build(), ct);
```

- **Branches.** `Add(payload, options?)`, `Add(payload, configure)`, `Add(payload, options, configure)`, and their `<TJob>` counterparts add one branch. Each branch is a single step: it takes no `Then`, `Catch`, or nested fan-out. Branches run on any node, each under its own claim, and each keeps its own retries.
- **Width.** `SchedulerOptionsBuilder.MaxFanOutWidth` (default 100) bounds the branches of one fan-out. `EnqueueAsync` rejects a wider fan-out before writing, naming the limit. Depth counts the branches as one level.
- **Join policy.** `Join(payload, policy, options?)` takes a `JoinPolicy`. `JoinPolicy.AllSucceeded` (the default) runs the join only when every branch succeeded. When a branch ends `Failed`, `Cancelled`, or `Skipped`, the join ends `Failed` without running its handler, so its `Catch` runs. `JoinPolicy.AllCompleted` runs the join whatever the branches' outcomes.
- **Read the outcomes and branch results.** Inside the join's handler, `context.GetJoinBranchesAsync(ct)` returns one `JobJoinBranch` (`Id`, `Function`, `Status`) per branch. For a typed `FanOut(key, ...)`, the join and any strict descendant of the join call `context.GetJoinBranchResultsAsync(key, ct)` to read `IReadOnlyList<JobJoinBranchResult<T>>` (`Id`, `Function`, `Label`, `Status`, `Availability`, `Value`, `TryGetValue`) ordered by branch id in one bounded read. Inside a branch of a typed `FanOut(key, ...)`, a scalar `GetStepResultAsync(key, ct)` resolves to that branch's own row; everywhere else, scalar reads of a group key return `Missing` with `Status == null`.
- **When the join runs.** The join waits until no branch is still pending or running. A branch's terminal write makes the join due at once, and the scheduler's fallback claim covers a missed wake. If the join is claimed while a branch still runs, it goes back to `Idle` without spending a retry. A cancel requested on the join ends it `Cancelled` before its handler runs.
- **Timing.** Branches and the join take the fan-out node's scheduled time when they have none of their own, so each is claimed on its own once its parent succeeded. A branch with its own time waits for it.
- **Cancellation.** Cancelling the fan-out node before it runs skips the branches and the join. Cancelling it after it succeeded, while its join has not ended, cancels the whole group: `CancelAsync(fanOutId)` returns `true`, each branch or join still waiting ends `Cancelled`, each one already running gets a cooperative cancel, and the join never runs its handler. The join's continuations follow its `Cancelled` status, so an `OnSuccess` step after the join is skipped. Once the join ended, the cancel returns `false`. Cancelling one branch ends that branch only: the join then sees it `Cancelled`.
- **Node death after a cancel.** A branch or join with a recorded cancel request whose node dies, or whose lease lapses, ends `Cancelled` whatever its `OnNodeDeath` policy, so a cancelled group never runs again or fails its `Catch`.
- **Stored shape.** After enqueue, a branch or join keeps its parent, run condition, and scheduled time, and the join keeps its policy: an `UpdateAsync` that changes them fails. A job cannot be added under a branch or join. Deleting a branch or join alone fails; delete the fan-out node to remove the whole group.
- **Tenancy.** A fan-out's branches and join share one tenant, or all run in system scope.

Timed and run-condition behavior:

- A descendant with its own scheduled time becomes eligible at the later of its parent reaching the matching terminal state and its own time. It never starts before its parent finishes. When the parent reaches the other terminal state, the descendant and its subtree are `Skipped`.
- The lower-level entity APIs expose other `RunCondition` values. A `RunCondition.InProgress` child runs alongside its parent once the parent starts its handler. If the root ends without running, such as when crash recovery spent its retry budget, that child is `Skipped` with its subtree.

Operational limits:

- The whole chain runs on the node that claimed the root, under the root's claim. If that node dies or stops renewing mid-chain, reclaim returns each descendant without its own scheduled time to `Idle` and gives it the store's current time as its scheduled time, so any live node claims it. A `Then`, `Catch`, or other parent-terminal run condition still holds it until its parent reaches the matching state, and a mismatch skips it with its subtree. Each node's `OnNodeDeath` policy still applies.
- A descendant added through the entity API with `RunCondition.InProgress` or no run condition keeps no scheduled time after a reclaim, because no claim gate holds it behind its parent. Give it a scheduled time if it must survive a node death.
- A running node that its `OnNodeDeath` policy ends as `Failed` or `Skipped` (node death, a lapsed lease, or a graceful stop) settles its children as a handler failure or skip would. A child whose run condition matches the end, such as a `Catch` under a `Failed` node, gets the store's current time as its scheduled time and runs on any live node. Every other child, including one with `RunCondition.InProgress` or no run condition, is skipped with its subtree.
- A descendant without its own scheduled time stays `Idle` under the root's claim until it runs, and its start moves it from `Idle` to `InProgress` on every store, so the row and the dashboard show it running. A start the store refuses (the row was cancelled, released, reclaimed, or is already running) ends that child as lease loss (`start_rejected`) without running it. If an untimed child stays `Idle` under a terminal parent after its claim lapsed or was released, stalled-lease reclaim settles it through the same run-condition rules without touching any live child claim.
- Lowering `MaxChainDepth` after deeper chains were stored stops the scheduler from claiming nodes below the new limit. Nothing rejects those chains.
- Deleting a time job deletes its whole descendant subtree. Deleting a non-root node removes only its subtree.

**Verify:** after `EnqueueAsync(chain.Build(), ct)`, the dashboard's run detail for the root lists each child, and a failing parent leaves its `Then` child `Skipped` and runs its `Catch` child.

### Use the managers

`ITimeJobManager` and `ICronJobManager` remain supported for CRUD, batching, and advanced persistence work. They do not resolve job metadata: you set `Function`, `Request`, `Retries`, and the other entity fields yourself, and the job's failure policy is not applied. Their add and keyed members are also on `unit.TimeJobs` and `unit.CronJobs`; update and delete commit at once and are not.

- **Members.** `AddAsync`, `AddBatchAsync`, `UpdateAsync`, `UpdateBatchAsync`, `DeleteAsync`, and `DeleteBatchAsync`. `ITimeJobManager` adds `AddIdempotentAsync`, the keyed `ScheduleKeyedAsync` and `CancelKeyedAsync`, and the delayed `AddAsync(entity, delay)` and `AddIdempotentAsync(entity, key, ttl, delay)`. A decorator or fake of the interface implements them all.
- **Errors.** `AddAsync` and `AddBatchAsync` throw on failure. `UpdateAsync`, `UpdateBatchAsync`, `DeleteAsync`, and `DeleteBatchAsync` return a failed `JobResult` instead, also for caller cancellation.
- **What an update may change.** `ITimeJobManager.UpdateAsync` edits only a job no node has started: one that is `Idle` and unowned, or `Queued`. Editing a `Queued` row releases its claim in the same write. A running, finished, owned `Idle`, or missing row returns a failed `JobResult` and changes nothing. A batch update is all-or-nothing. Status, owner, lease, retry count, and outcome are never taken from your entity. `IJobScheduler.RequeueAsync` is the way back from `Failed` ([failures.md](failures.md#requeue-a-failed-job)).
- **Stamps.** New entities keep `Id`, `CreatedAt`, and `UpdatedAt` unset until the manager stamps them on add. Managers assign ids through the registered `IGuidGenerator` and times through the registered `TimeProvider`.
- **Entity times are `DateTimeOffset`, and the store keeps the instant in UTC.** An entity property also accepts a `DateTime`, because C# converts one without a cast: a `DateTime` with no `Kind`, such as `new DateTime(2027, 1, 10, 9, 0, 0)`, is then read in the zone of the machine that runs the code. Write `new DateTimeOffset(2027, 1, 10, 9, 0, 0, TimeSpan.FromHours(2))`, or take the offset from the zone you mean. `SchedulerTimeZone` never applies to an entity time.
- **Entity types.** `TimeJobEntity` (including parent-child chains), `CronJobEntity`, `CronJobOccurrenceEntity`, and their base `BaseJobEntity` (`Id`, `Function`, `Description`, `CreatedAt`, `UpdatedAt`, `TenantId`). Time jobs and cron jobs carry `Retries`, `RetryDelays`, and `OnNodeDeath`.

A manager-built request uses the host's serialization settings:

```csharp
await timeJobManager.AddAsync(
    new TimeJobEntity
    {
        Function = "orders.process",
        ScheduledAt = timeProvider.GetUtcNow(),
        // requestSerialization is the host's JobsRequestSerializationOptions singleton (resolve from DI)
        Request = JobsHelper.CreateJobRequest(new OrderRequest("pay_123"), requestSerialization),
        Retries = 3,
        RetryDelays = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)],
    },
    ct
);
```

The generated invoker uses the delegate shape `JobFunctionDelegate(IServiceProvider, JobContext, CancellationToken)`, cancellation token last. A handwritten registration uses the same order:

```csharp
using Headless.Jobs;
using Headless.Primitives;

JobFunctionDelegate handler = static (serviceProvider, context, cancellationToken) =>
{
    cancellationToken.ThrowIfCancellationRequested();
    return Task.FromResult(Result.Success);
};
```

### Exceptions

| Exception | Thrown when |
| --- | --- |
| `JobFunctionNotFoundException` | A scheduling call names an argument type or job class no added module declares |
| `JobValidationException` | Scheduling validation fails, such as a tenant rule; `Errors` lists each failure of a batch |
| `TerminateExecutionException` | A handler throws it to stop without retry ([failures.md](failures.md#stop-a-run-with-terminateexecutionexception)) |
| `ArgumentOutOfRangeException` | A negative or overflowing delay, or an invalid `ReportProgress` argument |
| `NotSupportedException` | A capability the store lacks, such as runtime cron creation on an EF backend without a statement clock |
