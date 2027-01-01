---
domain: Jobs (Background Jobs)
packages:
---

# Handle failures, retries, and requeue

> Part of [Jobs](../jobs.md). Give a job a failure policy, react to failed and exhausted runs, stop a run on purpose, choose what a node crash does, and requeue a failed run.

## Failure policy

A job's failure policy decides how many times a failed run retries, how long each retry waits, and which exceptions fail the run at once. Every job needs one: a host that registers a job with no policy does not start. The policy model, its delay math, and how it compares with Messaging are in [reliability.md](../reliability.md).

Name the policy type on the attribute:

```csharp
using Headless.Reliability;

public sealed record SyncInvoiceArgs(string InvoiceId);

public sealed class LedgerFailurePolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) =>
        policy
            .Immediate(retries: 1)
            .Delayed(retries: 4, initialDelay: TimeSpan.FromMinutes(1), maxDelay: TimeSpan.FromMinutes(10))
            .FailOn<InvalidOperationException>();
}

[Job("billing.sync-invoice", FailurePolicy = typeof(LedgerFailurePolicy))]
public sealed class SyncInvoiceJob : IJob<SyncInvoiceArgs>
{
    public ValueTask<Result> HandleAsync(JobContext<SyncInvoiceArgs> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

The policy type is a concrete, closed, `public` or `internal` class derived from `Headless.Reliability.FailurePolicy` with a public parameterless constructor, else `HF023`.

The host sets the default for jobs that declare nothing, and replaces one job's policy by identity:

```csharp
builder.Services.AddHeadlessJobs(options =>
{
    options.DefaultFailurePolicy(policy => policy.Delayed(3, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10)));
    options.Tune("reports.daily", job => job.FailurePolicy(policy => policy.Immediate(2)));
});
```

Configuration adjusts the numbers without a redeploy and keeps the fail rules:

```json
{
  "Headless": {
    "Jobs": {
      "Jobs": {
        "billing.sync-invoice": {
          "FailurePolicy": { "DelayedRetries": 6, "DelayedMaxDelay": "00:30:00" }
        }
      }
    }
  }
}
```

**Resolution.**

1. `Tune(...).FailurePolicy(...)` replaces the declared policy.
2. A job with neither gets `DefaultFailurePolicy`. A later `DefaultFailurePolicy` call replaces an earlier one.
3. `Headless:Jobs:Jobs:{identity}:FailurePolicy` then overrides `ImmediateRetries`, `DelayedRetries`, `DelayedInitialDelay`, or `DelayedMaxDelay` of the winner.

**A job with no policy stops the start.** When a job has no policy from its attribute, `Tune`, or `DefaultFailurePolicy`, the host throws `InvalidOperationException` at startup. One message names every such job and the ways to give it a policy. The rule covers each job of the modules the host adds, so a host that only schedules (`DisableBackgroundServices()`) or leaves the job out of `RunOnly` is checked too. A configured `FailurePolicy` section does not count, because it only adjusts a policy.

**State "never retry" with `NoRetryFailurePolicy`.** It ends a run at its first failure. Use it when the next occurrence repeats the work, or when a second attempt is unsafe. It does not cover a node crash: an unsafe job also sets [`OnNodeDeath`](#node-death-policy-onnodedeath):

```csharp
using Headless.Reliability;

[Job("maintenance.purge-drafts", Cron = "0 0 * * * *", FailurePolicy = typeof(NoRetryFailurePolicy))]
public sealed class PurgeDraftsJob : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

To keep a whole host's undeclared jobs from retrying, call `options.DefaultFailurePolicy<NoRetryFailurePolicy>()`.

An unknown key, an invalid value, or a declared policy whose `Configure` throws fails startup. `ConfigureDefaults`, `ConfigureJob<TRequest>`, and `Tune(...).Options(...)` reject `Retries` and `RetryDelays` with an `ArgumentException`, because the policy owns them. Only a scheduling call's `Retries`, `RetryDelays`, `WithRetries`, or `WithRetryDelays` overrides the stored count for one run.

**Verify:** the `failurePolicy` of the job in the `jobs` section of `describe` shows the resolved numbers ([host manifest](operations.md#host-manifest)).

### What a row stores

Scheduling flattens the resolved policy into the row's durable `Retries` and `RetryDelays`:

- `Retries` is `ImmediateRetries + DelayedRetries`, and excludes the first execution.
- Each immediate retry stores `TimeSpan.Zero`. Each delayed retry stores its base delay, cut to whole microseconds. Jitter is not stored.
- A call that sets `WithRetries(n)` stores `n` and only the call's own delays. A call that sets only `WithRetryDelays(...)` keeps the policy's count with the call's delays.
- Rows added through `ITimeJobManager`, `ICronJobManager`, or the dashboard keep the `Retries` and `RetryDelays` they carry. The policy is not applied.
- A row with no stored delays waits the policy's delays: none for its immediate retries, then the policy's jittered delay, held at the cap once doubling reaches it. A retry past the immediate retries of a policy with no delayed retries waits 30 seconds.
- When `RetryDelays` is shorter than `Retries`, the last delay repeats. Each delay is clamped between zero and 24 hours.
- A failure that carries [a wait](../reliability.md#a-wait-the-dependency-asks-for) lengthens the next retry to it, an immediate retry included, up to the policy's `maxDelay`. The stored delays do not change. This holds for delays set by a scheduling call too, and a policy with no delayed retries ignores the wait.

**Policy changes and stored rows.** Fail rules are looked up by function name when the run executes, so a changed fail rule applies to rows already stored. A changed count or delay applies only to rows scheduled afterwards.

**Cron definitions** store their flattened retries when they are created, and each occurrence runs with the definition's stored retries. A later policy change does not reach an existing definition, even on the next seed. Edit it through `ICronJobManager`.

### How a retry runs

- **Short waits stay in process.** A retry whose delay is at most one second runs on the same node under the job's lease, with the row `InProgress`, except after an abandoned execution timeout on a standalone time job (which always defers through the store so the next attempt advances `ClaimGeneration`). Every retry of a cron occurrence or a chain node stays in process, whatever its delay.
- **Long waits go back to the store.** A standalone time job whose retry delay is longer—or whose previous attempt was abandoned after an execution timeout—returns to `Idle` with `ScheduledAt` set to the store's clock plus the delay, and frees its worker and cluster slot while it waits. If the node that wrote it stops, another node claims the retry at its next poll or fallback sweep, up to `FallbackIntervalChecker` late. `OnNodeDeath` does not apply to that wait.
- **The budget survives crashes.** `RetryCount` is persisted before each wait, so a run resumed after a crash continues from the spent budget. `JobContext.RetryCount` reports it.
- **Each attempt has its own DI scope.** An attempt ends only when its scope disposes. A scoped service whose `DisposeAsync` throws, such as a unit of work that flushes on dispose, fails the attempt, and the policy retries it, so the handler can run again after it returned.
- **Fail rules end the run.** A failure a fail rule matches ends the run `Failed` without its remaining retries. A `FailWhen` predicate that throws counts as a match and is logged.
- **An unreadable stored argument ends the run.** When the stored argument cannot be deserialized (malformed or incompatible JSON, a missing or corrupt GZip payload, or a compressed payload that exceeds the configured decompression limit), the run ends `Failed` without its remaining retries, because every attempt would read the same bytes. Fix the contract or the stored argument, then requeue the run. An exception that carries the deserialization failure as a cause counts too. A `JsonException` your handler throws on its own data, and a failure to read the row, are ordinary failures and keep their retries.
- **A failed retry write is lease loss.** If the write that charges a failed attempt matches no row, the run stops as lease loss and the row is left for reclaim.

## Cancellation and exceptions

Cancellation of the run's own token, `TerminateExecutionException`, and a [returned error](#return-an-error) that no retry can change never reach the failure policy.

- **The run's token** is cancelled by a durable cancel, host shutdown, or lease loss. Once it is cancelled, any `OperationCanceledException` that ends the run belongs to that cause, even one that carries a token the handler linked to the job token.
  - A durable cancel writes `Cancelled`.
  - Lease loss leaves the row non-terminal for reclaim and does not call `OnExhausted`.
  - Host shutdown settles the run by its node-death policy without charging the budget ([graceful stop](#graceful-stop)).
- **An `OperationCanceledException` while the token is live**, such as an `HttpClient` timeout or the handler's own `CancelAfter`, is an ordinary failure. Fail rules see it, and the budget retries it. Declare `FailOn<OperationCanceledException>()` to end it at once. The rule also matches `TaskCanceledException`.
- **An execution timeout** cancels the handler's token and raises `JobTimeoutException` (which derives from `TimeoutException`, fingerprint `JobFailureFingerprints.ExecutionTimedOut`). Unlike run-level cancellation, fail rules see it and the retry budget applies; declare `FailOn<JobTimeoutException>()` to end a timed-out job `Failed` without retrying ([execution.md](execution.md#execution-timeouts)).
- Never serialize fail-rule predicates or callback delegates into job arguments.

Catch an exception inside the job when it should end the run at once or count as done:

```csharp
[Job("orders.process")]
public sealed class ProcessOrderJob(ILogger<ProcessOrderJob> logger) : IJob<OrderRequest>
{
    public async ValueTask<Result> HandleAsync(JobContext<OrderRequest> context, CancellationToken ct)
    {
        try
        {
            await ProcessAsync(context.Request, ct);
        }
        catch (HttpRequestException ex) when (context.RetryCount < 3)
        {
            logger.LogWarning(ex, "Transient failure on attempt {Attempt}", context.RetryCount + 1);
            throw; // the failure policy retries it
        }
        catch (InvalidOperationException ex)
        {
            logger.LogError(ex, "The order cannot be processed");
            return Error.Conflict("orders:not_processable", "The order cannot be processed."); // ends Failed, no retry
        }

        return Result.Success;
    }

    private static Task ProcessAsync(OrderRequest request, CancellationToken ct) => Task.CompletedTask;
}
```

## Return an error

A job reports an expected failure by returning its `Error`. It can forward the result of a request as it is:

```csharp
using Headless.Jobs;
using Headless.Mediator;
using Headless.Primitives;

public sealed record CloseOrder(Guid OrderId) : IRequest;

public sealed record CloseOrderArgs(Guid OrderId);

[Job("orders.close")]
public sealed class CloseOrderJob(ISender sender) : IJob<CloseOrderArgs>
{
    public async ValueTask<Result> HandleAsync(JobContext<CloseOrderArgs> context, CancellationToken ct) =>
        await sender.Send(new CloseOrder(context.Request.OrderId), ct);
}
```

| The attempt | The run |
| --- | --- |
| Returns `Result.Success` | Ends `Succeeded` |
| Returns an `UnavailableError` or a `RateLimitedError` | Retries by the failure policy, because the cause passes with time. `FailOn<UnavailableException>()` still ends it at once |
| Returns any other error | Ends `Failed` without its remaining retries, because every attempt would get the same answer |
| Throws, a thrown `Error` included | Follows the failure policy |

- **The stored failure.** The row stores the error as the exception that a throw of it raises, such as `ConflictException`, with the message `{code}: {message}`. The [fingerprint](operations.md#failure-fingerprint) groups by the code. `IJobExceptionHandler` and `OnExhausted` receive the same exception, and a workflow's `Catch` step runs.
- **Nothing the attempt buffered is kept.** A returned error discards the step result and the decision of the attempt, as a throw does. Checkpoints stay.
- **A later fault does not add a retry.** When a scoped service throws on dispose after the job returned such an error, the run still ends `Failed`.
- **Cancellation and lease loss win.** A cancelled run ends `Cancelled`, and a run that lost its lease writes nothing, whatever the job returned.
- **`context.Fail(reason)`** ends the run the same way from code that cannot return a result, such as a helper several calls deep. It throws `JobFailedException`, and every such failure shares one fingerprint, `JobFailureFingerprints.IntentionalFailure`. Return an error wherever the signature allows it. A middleware that catches the exception cannot turn the run into a success, while it can replace a returned error.

**Verify:** in a [workflow harness test](testing.md), the invocation's `Error` is the returned error and `InvocationCount` is 1.

## Stop a run with TerminateExecutionException

Throw `TerminateExecutionException` to stop a run at once without spending retry budget:

```csharp
using Headless.Jobs;

// Called from a job's HandleAsync.
private static void StopIfUnrecoverable(bool configurationValid, bool permanentFailure)
{
    if (!configurationValid)
    {
        // Defaults to JobStatus.Skipped
        throw new TerminateExecutionException("Configuration invalid");
    }

    if (permanentFailure)
    {
        // Explicit final status
        throw new TerminateExecutionException(JobStatus.Failed, "Permanent data error");
    }
}
```

- `TerminateExecutionException("message")` ends the run `Skipped`.
- `TerminateExecutionException(JobStatus status, "message")` ends it with `Succeeded`, `DueDone`, `Failed`, `Cancelled`, or `Skipped`. Any other status throws `ArgumentOutOfRangeException`.
- On a workflow decider step, ending `Succeeded` or `DueDone` (whether by returning normally or by throwing `TerminateExecutionException` with `Succeeded`/`DueDone`) without calling `context.Decide(...)` records a non-retryable fatal verdict (`JobFailureFingerprints.InvalidDecision`) instead of succeeding. Calling `context.Decide(...)` with an undeclared path or calling it with a second conflicting path also records `JobFailureFingerprints.InvalidDecision`.
- Both have an overload that takes an `innerException`.
- It does not call `OnExhausted`.

## React to failures

### OnExhausted

`ConfigureRetries` configures only the terminal-failure notification. The row's `Retries` and the job's policy decide retries; no host setting caps them.

```csharp
builder.Services.AddHeadlessJobs(options =>
{
    options.ConfigureRetries(retry =>
    {
        retry.OnExhaustedTimeout = TimeSpan.FromSeconds(30);
        retry.OnExhausted = (context, ct) =>
        {
            context.ServiceProvider.GetRequiredService<ILogger<Program>>()
                .LogError(context.Exception, "Job {JobId} exhausted", context.JobId);
            return Task.CompletedTask;
        };
    });
});
```

- `OnExhausted` runs at most once, in a fresh DI scope, after the run's owned transition to `Failed`: when the budget ran out, a fail rule matched, the stored argument could not be deserialized, or crash recovery found the budget spent.
- It does not run for `TerminateExecutionException`, for lease loss, or when another node already wrote the terminal status.
- **Best effort across crashes.** The `Failed` write commits first. A process that dies before the callback never fires it, and nothing replays it. A run that recovery itself fails under `NodeDeathPolicy.MarkFailed` fires no callback either. Treat the callback as a notification. The stored `Failed` run is the record.
- `OnExhaustedTimeout` bounds it on the system clock, so a test host whose `TimeProvider` never advances still cuts off a hung callback. A timeout or a callback exception is logged and contained.

### Exception handler

`IJobExceptionHandler` receives every failed attempt, not only the last one. Use it for per-attempt side effects such as alerting, metrics, and log sinks. Use `OnExhausted` for the terminal notification, which runs at most once per run. A crash can lose a call to either one, because both follow the write that records the failure.

```csharp
public sealed class MyJobExceptionHandler(ILogger<MyJobExceptionHandler> logger)
    : IJobExceptionHandler
{
    public Task HandleExceptionAsync(Exception ex, Guid jobId, JobType jobType, CancellationToken cancellationToken = default)
    {
        logger.LogError(ex, "Job {JobId} ({JobType}) failed", jobId, jobType);
        return Task.CompletedTask;
    }

    public Task HandleCanceledExceptionAsync(Exception ex, Guid jobId, JobType jobType, CancellationToken cancellationToken = default)
    {
        logger.LogWarning("Job {JobId} ({JobType}) was cancelled", jobId, jobType);
        return Task.CompletedTask;
    }
}

// Register:
builder.Services.AddHeadlessJobs(options =>
{
    options.SetExceptionHandler<MyJobExceptionHandler>();
});
```

- `SetExceptionHandler<THandler>()` registers the handler as a singleton.
- `HandleExceptionAsync` runs after each attempt's retry state is persisted, and once more at final failure.
- `HandleCanceledExceptionAsync` runs after a running attempt's `Cancelled` status is persisted: when the handler exits with `OperationCanceledException` on durable cancellation or an in-attempt workflow deadline, or when a fatal failure, timeout, or deferred retry write settles as `Cancelled` because cancellation was already requested. It runs after lease renewal stops and the execution registration is removed, and does not run for lease loss, a workflow deadline settled before the step starts, or an attempt that finishes or fails without throwing `OperationCanceledException` after a workflow deadline already settled it.
- Each call is bounded by `OnExhaustedTimeout` on the system clock. A hanging handler is logged and abandoned, so it cannot stall retries.
- An exception the handler throws is caught and logged. It cannot replace the job's failure or change its stored status.
- Handlers run only after the attempt's write applied. A run whose terminal write lost to a reclaim calls none.
- For a retry that waits in the store, the handler runs after the reschedule write, so a slow handler can still run when the retry starts, on this node or another.
- The job's tenant is restored around both callbacks ([tenancy.md](tenancy.md)).

## Job status reference

| Status | Meaning |
| --- | --- |
| `Idle` | Waiting to be claimed |
| `Queued` | Claimed, waiting for a worker or a concurrency slot |
| `InProgress` | Running, with its lease renewing |
| `Succeeded` | Completed |
| `DueDone` | Completed by a fallback sweep run, counted as success |
| `Failed` | The job [returned an error](#return-an-error) that no retry can change, or the failure policy gave up: retries exhausted or a fail rule matched. Requeue it with `RequeueAsync` or `RequeueOccurrenceAsync` |
| `Cancelled` | A cancel of an `Idle` job, or a running time job that exited after seeing `CancelRequested`. Host shutdown and lease loss never write this status |
| `Skipped` | `TerminateExecutionException`, or the scheduler retired the occurrence before it ran: pause, definition update, missed-run recovery, overlap policy, a `Skip` node-death policy, a chain branch not taken, or a first attempt past its [maximum lateness](scheduling.md#maximum-lateness) |

A terminal run stays `Failed`. There is no dead-letter status.

## Node-death policy (OnNodeDeath)

`NodeDeathPolicy` decides what happens to a run whose node dies, or whose lease lapses, while it is `InProgress`. The default is `Retry`.

| Policy | On node death | Use when |
| --- | --- | --- |
| `Retry` (default) | The row goes back for another claim. A crash or lease lapse counts toward the retry budget | The job is idempotent and safe to run again |
| `MarkFailed` | Terminal `Failed`, never run again | A second run is wrong and the failure must show |
| `Skip` | Terminal `Skipped`, never run again | The job must run at most once |

Set it per job with `ConfigureJob<TRequest>` or `Tune(...).Options(...)` ([scheduling.md](scheduling.md#set-startup-defaults)), per call or per chain step with `JobOptions`, or on an entity:

```csharp
// Per call through IJobScheduler
await scheduler.EnqueueAsync(
    new ChargeCard(orderId),
    new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed },
    ct
);

// Per node in a typed JobWorkflow
var chain = JobWorkflow.Start(
    new ChargeCard(orderId),
    new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed }
);
await scheduler.EnqueueAsync(chain.Build(), ct);

// On a cron job (every occurrence inherits it)
await cronJobManager.AddAsync(
    new CronJobEntity
    {
        Function = "reports.nightly",
        Expression = "0 0 2 * * *",
        OnNodeDeath = NodeDeathPolicy.Skip,
    },
    ct
);
```

- **Only started runs.** The policy applies only to a run that reached `InProgress`. A claimed row that never started (`Idle` or `Queued`) is reclaimed immediately when its owner node is declared dead, or when its lease lapses, whatever its policy, and runs once without charging `RetryCount`.
- **Crash budget.** A crash, dead-node, or lease-lapse reclaim under `Retry` charges one attempt, unless the run was waiting between in-process retries, whose failed attempt was already charged. A row whose persisted count already exceeds its budget is failed, with `OnExhausted`, instead of running again. So a handler that reliably kills its host cannot re-run forever, and a `Retries = 0` job that a crash reclaims fails without running again.
- **At-least-once.** Under `Retry`, a run interrupted by a crash or lease lapse runs again from the start on another node while retry budget remains (`Retries >= 1`). A run interrupted by a graceful host stop runs again from the start even when `Retries = 0`, because graceful shutdown does not charge `RetryCount`. Write handlers for at-least-once execution, or choose `MarkFailed` or `Skip` where a second run is wrong.

### Graceful stop

A host stop is not a node death and does not charge the budget. A run interrupted by the stop settles by its policy:

- `Retry` returns the row to `Idle`. A time job stopped during a retry wait resumes after the part of the wait it still owed, measured on the store's clock.
- `MarkFailed` records `Failed` and `Skip` records `Skipped`, with the reason "interrupted by host shutdown".
- A claimed run that had not started is released to `Idle` uncharged.

[execution.md](execution.md#shutdown-and-drain) describes the stop budget.

## Requeue a failed job

A run the policy gave up on stays `Failed`. Put it back with `IJobScheduler`:

```csharp
public static async Task<bool> TryRequeueAsync(IJobScheduler scheduler, Guid jobId, CancellationToken ct)
{
    var outcome = await scheduler.RequeueAsync(jobId, ct);

    // Every other outcome is a refusal that left the row unchanged; its name says why.
    return outcome == JobRequeueOutcome.Requeued;
}

public static async Task<bool> TryRequeueOccurrenceAsync(IJobScheduler scheduler, Guid occurrenceId, CancellationToken ct) =>
    await scheduler.RequeueOccurrenceAsync(occurrenceId, ct) == JobRequeueOutcome.Requeued;
```

- **`RequeueAsync(timeJobId)`** moves a `Failed`, `Cancelled`, or `Skipped` standalone time job to `Idle`. `RetryCount` returns to 0. The stored exception, skip reason, cancel request, failure fingerprint, progress, owner, and lease are cleared. `ScheduledAt` moves to the store's current instant, so the next claim runs it. The stored `Retries` and `RetryDelays` stay, so the row gets its full budget again.
- **`RequeueOccurrenceAsync(occurrenceId)`** does the same for a cron occurrence but keeps its `ScheduledAt`, which identifies the instant it stands for, so the fallback sweep (`FallbackIntervalChecker`) claims it. An occurrence of a paused definition can be requeued and waits until the definition resumes.
- **Refusals** return the reason and change nothing:

| `JobRequeueOutcome` | Why |
| --- | --- |
| `NotFound` | No such row |
| `NotFailed` | The row is not failed, cancelled, or skipped. A repeated or concurrent requeue lands here, so requeue is safe to repeat |
| `ChainMember` | The time job has a parent or a child |
| `RecurringWorkflow` | The occurrence belongs to a [recurring workflow](recurring.md#recurring-workflows). Retry the workflow or run the definition again |
| `SupersededGeneration` | A keyed time job that is no longer its key's current generation |
| `Overlap` | The occurrence's definition forbids overlap and another occurrence is unfinished |
| `Conflict` | The row changed during the request, or another live occurrence holds the instant |

- A requeue replaces the run's stored trace parent with the requeue's span, so the next run links to the operator's request.
- The dashboard offers Requeue on one run and as an Operation over every run a filter matches. A refusal on one run answers `409` with the reason.
- `JobRequeueRules` is the public eligibility rule. Only a `Failed` run is an actionable failure: a cancelled or skipped run can be requeued but was stopped on purpose, so it never counts as one. A failed time job stays actionable until it is requeued or deleted. A failed cron occurrence stops being actionable once a later occurrence of the same definition succeeds.

**Verify:** `RequeueAsync` returns `JobRequeueOutcome.Requeued`, and the row's status is `Idle` with `RetryCount` 0.
