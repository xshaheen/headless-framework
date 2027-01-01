---
domain: Jobs (Background Jobs)
packages: Jobs.Testing
---

# Test code that uses jobs

> Part of [Jobs](../jobs.md). Unit-test a job handler, drive workflows deterministically with `JobWorkflowTestHarness`, run a test host that schedules without executing, and know what integration hosts do with Jobs at startup.

## Headless.Jobs.Testing

`JobWorkflowTestHarness` runs the real in-memory scheduler, middleware pipeline, retry pipeline, step results, and checkpoints under a controllable `FakeTimeProvider` with a bounded `RunUntilIdleAsync` and zero wall-clock waits.

```bash
dotnet add package Headless.Jobs.Testing
```

```csharp
using Headless.Jobs;
using Headless.Jobs.Testing;
using Headless.Primitives;

public static class WorkflowHarnessExample
{
    private static readonly JobStepKey<string> _ReserveKey = new("orders.reserve", "v1");

    public static async Task VerifyWorkflowAsync(CancellationToken ct)
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveStock>("orders.reserve", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<ChargeCard>("orders.charge", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        harness.Stub(_ReserveKey, (_, _) => ValueTask.FromResult("hold-42"));
        harness.Stub(
            "charge",
            async (ctx, token) =>
            {
                var hold = await ctx.GetStepResultAsync(_ReserveKey, token);

                return hold.TryGetValue(out _)
                    ? Result.Success
                    : Error.Conflict("orders:no_stock_hold", "The stock hold is missing.");
            }
        );

        var builder = JobWorkflow.Named("checkout").Start(new ReserveStock("ord-1"));
        builder.Root.Named(_ReserveKey).Then(new ChargeCard("ord-1")).Named("charge");

        var workflowId = await harness.Scheduler.EnqueueAsync(builder.Build(), ct);
        await harness.RunUntilIdleAsync(cancellationToken: ct);

        var run = await harness.GetWorkflowAsync(workflowId, ct);
        // Assert run.Status == JobWorkflowStatus.Succeeded and harness.InvocationCount(_ReserveKey) == 1.
    }
}
```

- **Startup checks.** The harness starts no host. `await harness.ValidateStartupAsync(ct)` validates the `ValidateOnStart` options and then runs the startup checks, as a host start does, so a test catches an invalid option or a job argument type with no JSON metadata. It throws what host startup throws.
- **Real attempts, real `JobContext`.** Stubs execute through an innermost execute middleware, so tenancy, culture, serialization, retries, checkpoints, decisions, and step-result commits all follow real scheduler semantics.
- **Failure policies.** An `AddJob` call without a `failurePolicy` takes the `DefaultFailurePolicy` you set in `ConfigureJobs(...)`, and otherwise the job does not retry. A job from a generated module follows the host rule: with no policy from its attribute, `Tune`, or `DefaultFailurePolicy`, `Build()` throws. Set the same default as your real host.
- **Stubbing and counts.** Stub by typed `JobStepKey<T>`, by step label, by `(label, branchId)` for a specific fan-out branch, by row `Guid`, or by function name. Inspect `harness.Invocations` and `harness.InvocationCount(...)`. An invocation carries the `Error` its attempt returned or the `Exception` it threw.
- **Decisions and pruning.** Drive a decider with `harness.StubDecision(label, path)` (or `StubDecisionById` / `StubDecisionForFunction`, including dynamic selectors), then inspect `harness.GetSelectedDecisionAsync(workflowId, label, ct)`, `harness.GetSkippedWorkflowStepsAsync(workflowId, ct)`, and each invocation's `DecisionPath` and `SelectedDecisionPath`.
- **External waits and signals.** Deliver signals through the real `harness.Scheduler.SignalAsync(key, occurrence, payload, ct)` (there is no wrapper on the harness) and drive wait timeouts deterministically with `harness.AdvanceClockAsync(delta)`.
- **Saga compensation and operator repair.** Fail a step with `harness.StubFail(...)`, script crashes around arming and effects with `CrashBeforeArming`, `CrashAfterArming`, and `CrashAfterEffect`, assert reverse rollback sequence with `harness.GetCompensationOrder(workflowId)` / `harness.CompensationInvocations`, drive dispatch-grace expiry with `AdvanceClockAsync` or `SweepExpiredDispatchGraceAsync`, and invoke `ResumeCompensationAsync`, `SkipCompensationAsync`, `ResolveWorkflowAsync`, `RetryWorkflowAsync`, `GetWorkflowCompensationsAsync`, and `GetWorkflowEventsAsync`.
- **Clock and crash recovery.** Use `harness.AdvanceClockAsync(delta)` to wake delayed retries, fire armed wait timeouts, expire workflow deadlines (`JobWorkflowBuilder.Deadline(...)`), expire workflow dispatch grace, or trigger stalled-lease reclamation after `harness.SimulateCrash(context)`.

```csharp
using Headless.Jobs;
using Headless.Jobs.Testing;
using Headless.Primitives;

public static class CompensationHarnessExample
{
    public static async Task VerifyCompensationAsync(CancellationToken ct)
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveStock>("orders.reserve", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CancelOrder>("orders.release-stock", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<ShipOrder>("orders.ship", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        harness.StubFail("ship", "carrier unavailable");

        var builder = JobWorkflow.Named("checkout-saga").Start(new ReserveStock("ord-1"), new JobOptions { Retries = 0 });
        builder
            .Root.Named("reserve")
            .CompensateWith(new CancelOrder("ord-1"), new JobCompensationOptions { Retries = 0 })
            .Then(new ShipOrder("ord-1"), new JobOptions { Retries = 0 })
            .Named("ship");

        var workflowId = await harness.Scheduler.EnqueueAsync(builder.Build(), ct);
        await harness.RunUntilIdleAsync(cancellationToken: ct);

        var run = await harness.GetWorkflowAsync(workflowId, ct);
        var order = harness.GetCompensationOrder(workflowId);
        // Assert run.Status == JobWorkflowStatus.Compensated and order equals ["orders.release-stock"].
    }
}
```

```csharp
using Headless.Jobs;
using Headless.Jobs.Testing;
using Headless.Primitives;

public static class DeadlineHarnessExample
{
    public static async Task VerifyDeadlineAsync(CancellationToken ct)
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveStock>("orders.reserve", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CancelOrder>("orders.release-stock", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<ShipOrder>("orders.ship", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        var builder = JobWorkflow
            .Named("checkout-deadline")
            .Deadline(TimeSpan.FromMinutes(5))
            .Start(new ReserveStock("ord-1"), new JobOptions { Retries = 0 });
        builder
            .Root.Named("reserve")
            .CompensateWith(new CancelOrder("ord-1"), new JobCompensationOptions { Retries = 0 })
            .Then(new ShipOrder("ord-1"), harness.Clock.GetUtcNow().AddMinutes(10), new JobOptions { Retries = 0 })
            .Named("ship");

        var workflowId = await harness.Scheduler.EnqueueAsync(builder.Build(), ct);
        await harness.RunUntilIdleAsync(cancellationToken: ct);
        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(6), cancellationToken: ct);

        var run = await harness.GetWorkflowAsync(workflowId, ct);
        // Assert run.Status == JobWorkflowStatus.Compensated and run.EndReason == JobWorkflowEndReason.Deadline.
    }
}
```

```csharp
using Headless.Jobs;
using Headless.Jobs.Testing;
using Headless.Primitives;

public static class DecisionHarnessExample
{
    private static readonly JobDecisionPath _Approve = new("approve");
    private static readonly JobDecisionPath _Reject = new("reject");

    public static async Task VerifyDecisionAsync(CancellationToken ct)
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ProcessOrder>("orders.decide", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<ShipOrder>("orders.ship", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CancelOrder>("orders.cancel", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        harness.StubDecision("decide", _Approve);

        var builder = JobWorkflow.Named("risk").Start(new ProcessOrder("ord-1"));
        builder
            .Root.Named("decide")
            .Decide(paths =>
            {
                paths
                    .Path(_Approve, p => p.Then(new ShipOrder("ord-1")).Named("ship"))
                    .Path(_Reject, p => p.Then(new CancelOrder("ord-1")).Named("cancel"));
            });

        var workflowId = await harness.Scheduler.EnqueueAsync(builder.Build(), ct);
        await harness.RunUntilIdleAsync(cancellationToken: ct);

        var selected = await harness.GetSelectedDecisionAsync(workflowId, "decide", ct);
        var skipped = await harness.GetSkippedWorkflowStepsAsync(workflowId, ct);
        // Assert selected == _Approve, skipped contains "cancel" with a SkippedReason, and harness.InvocationCount("cancel") == 0.
    }
}
```

## Unit-test a handler

Construct the job and a `JobContext` directly, and call `ExecuteAsync`. A typed job takes a `JobContext<TArgs>` built from a base context and the argument:

```csharp
using Headless.Jobs;
using Headless.Primitives;

[Job("orders.process")]
public sealed class ProcessOrderJob(IOrderService orders) : IJob<OrderRequest>
{
    public async ValueTask<Result> ExecuteAsync(JobContext<OrderRequest> context, CancellationToken ct)
    {
        await orders.ProcessAsync(context.Request, ct);

        return Result.Success;
    }
}

public static class ProcessOrderJobTest
{
    public static async Task RunsTheOrderAsync(IOrderService orders, CancellationToken ct)
    {
        var job = new ProcessOrderJob(orders);
        var context = new JobContext<OrderRequest>(
            new JobContext { FunctionName = "orders.process" },
            new OrderRequest("order-1")
        );

        await job.ExecuteAsync(context, ct);
        // Assert on the IOrderService fake.
    }
}
```

- `ReportProgress` on a context the scheduler did not create validates its arguments and records nothing, so a handler that reports progress runs unchanged.
- `RequestCancellationAsync` needs a context the scheduler created. Test cancellation through a test host instead.

## Run a test host that schedules but does not execute

Call `options.DisableBackgroundServices()` so the host registers the scheduler facade and managers but never claims or runs a job. Assert on the stored rows instead.

```csharp
using Headless.Hosting;

builder.Services.AddModule<MyApp.AppModule>();
builder.Services.AddHeadlessJobs(options =>
{
    options.DisableBackgroundServices();
    options.DisableStartupInitialization(); // also skip store access at startup
});
```

- **`DisableStartupInitialization()`** skips the startup catalog checks, the cron fingerprint drain, and, on the durable store, node registration before start. It requires `DisableBackgroundServices()`. `AddHeadlessJobs` throws otherwise. A startup validator still builds the job catalog and validates scheduling policies, so a bad `Tune` or a job with no failure policy still fails the host.
- **Durable store.** A durable-store test host also disables the membership heartbeat on `AddHeadlessCoordination`, so the node neither registers nor beats. Do not remove hosted services from the collection instead.

  ```csharp
  using Headless.Coordination;
  using Headless.Hosting;
  using Headless.Jobs;

  builder.Services.AddHeadlessCoordination(coordination =>
  {
      coordination.UsePostgreSql(connectionString);
      coordination.DisableMembershipHeartbeat();
  });
  builder.Services.AddModule<MyApp.AppModule>();
  builder.Services.AddHeadlessJobs(options =>
  {
      options.UsePostgreSql(connectionString);
      options.DisableBackgroundServices();
      options.DisableStartupInitialization();
  });
  ```

- `DisableMembershipHeartbeat()` with background services on fails `AddHeadlessJobs`, because peers would declare a node that claims rows without beating dead and release its running rows.
- The host still runs dead-owner recovery, so rows left by dead nodes are still released.
- The post-commit worker still runs, so `unit.Jobs` writes still notify the dashboard.

**Verify:** schedule through `IJobScheduler`, then assert the row exists through `IJobInspector`, with status `Idle`.

## Integration hosts

- **`HeadlessTestServer`** runs seeders on start by default (`seed: true`), so `[Job(Cron = ...)]` and `SeedRecurringJob` definitions exist before the tests. It returns only once the warm-ups finish, including the Jobs fingerprint drain ([testing.md](../testing.md#headlesstestingaspnetcore)).
- **Database reset** preserves `CronJobs` (the Jobs contribution's host-state table) by default while clearing runtime job rows ([testing.md](../testing.md#tables-a-reset-preserves)).
- **Time.** In-memory and SQLite leases follow the registered `TimeProvider`. PostgreSQL and SQL Server leases follow the database clock, so a fake application clock does not control lease deadlines in a PostgreSQL or SQL Server test. Callback timeouts (`OnExhaustedTimeout`) and post-commit signal timeouts wait real time, so a `FakeTimeProvider` that never advances still releases a hung callback.
- **The in-memory store** loses cron rows on every restart. A host on it needs `AddDeployStepsOnStartup(o => o.Resources = ResourceStartupAction.None)` to reseed.
- **Running jobs in a test.** With background services on, a due job runs on the host's scheduler. Register `services.AddJobStateObserver()` (or a custom `IJobStateObserver`) to observe committed status transitions (`JobStateTransition`) after persistence commits, and await them without SQL polling or delays:

  ```csharp
  using Headless.Jobs;
  using Microsoft.Extensions.DependencyInjection;

  public static class JobStateObserverExample
  {
      public static void Register(IServiceCollection services) => services.AddJobStateObserver();

      public static async Task WaitAsync(IServiceProvider services, Guid jobId, Guid cronJobId, CancellationToken ct)
      {
          var observer = services.GetRequiredService<JobStateObserver>();
          var terminal = await observer.WaitForTerminalAsync(jobId, cancellationToken: ct);
          var done = await observer.WaitForStatusAsync(jobId, JobStatus.Succeeded, cancellationToken: ct);
          var cronDone = await observer.WaitForAsync(
              t => t.Type == JobType.CronJobOccurrence && t.ParentId == cronJobId && t.IsTerminal,
              cancellationToken: ct
          );
      }
  }
  ```

  `JobStateObserver` retains transitions in memory until `Clear()` is called, so register it only on test hosts. Its `WaitFor*` timeouts run on wall time (`TimeProvider.System`) so a frozen `FakeTimeProvider` cannot hang a failing wait.
