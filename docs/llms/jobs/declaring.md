---
domain: Jobs (Background Jobs)
packages:
---

# Declare and register jobs

> Part of [Jobs](../jobs.md). Declare job classes, register them on each host, tune jobs per host, version their arguments, and attach middleware.

## Declaring a job

A job is a class that implements `IJob` or `IJob<TArgs>` and carries `[Job(identity)]`. `ExecuteAsync` receives a `JobContext` (or `JobContext<TArgs>`, whose `Request` holds the deserialized argument) and the cancellation token, and returns `ValueTask<Result>`: `Result.Success`, or the error that ended the work. [Failures](failures.md#return-an-error) says what each error does to the run.

```csharp
using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;

public sealed record ProcessOrderArgs(string OrderId);

// What a failure does. A host does not start while a job has no policy.
public sealed class OrdersFailurePolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) =>
        policy.Delayed(retries: 3, initialDelay: TimeSpan.FromMinutes(1), maxDelay: TimeSpan.FromMinutes(10));
}

// Recurring job without arguments: six cron fields, seconds first.
[Job(
    "reports.daily",
    Cron = "0 0 0 * * *",
    Priority = JobPriority.High,
    FailurePolicy = typeof(NoRetryFailurePolicy)
)]
public sealed class DailyReportJob(IReportService reports) : IJob
{
    public async ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        await reports.BuildDailyAsync(cancellationToken);

        return Result.Success;
    }
}

// Job with a typed argument, scheduled on demand.
[Job("orders.process", FailurePolicy = typeof(OrdersFailurePolicy))]
public sealed class ProcessOrderJob(IOrderService orders) : IJob<ProcessOrderArgs>
{
    public async ValueTask<Result> ExecuteAsync(JobContext<ProcessOrderArgs> context, CancellationToken cancellationToken)
    {
        await orders.ProcessAsync(context.Request.OrderId, cancellationToken);

        return Result.Success;
    }
}
```

- **Class shape.** The class is top-level, non-abstract, non-generic, `public` or `internal`, and implements exactly one of `IJob` or `IJob<TArgs>`. The build rejects any other shape ([diagnostics](../jobs.md#generator-diagnostics)).
- **The work.** Write it in the job. Send a mediator request instead only when [other code sends it too, or it needs its validator or a behavior](../mediator.md#send-outside-http).
- **Identity.** The identity is `owner.name`, at most 200 characters, and is the durable function name stored with every run. Its first segment names the owning module. It compares ordinally and case-sensitively, so `Invoice.Send` and `invoice.send` are two jobs.
- **Attribute properties.** `Cron`, `TimeZone`, `Culture`, `UICulture`, `Priority`, `MaxConcurrency`, `ClusterMaxConcurrency`, `TimeoutSeconds`, `ContractVersion`, `FailurePolicy`, `OnMissedRun`, `MissedRunGraceSeconds`, and `OnOverlap` are named properties of `JobAttribute`. Priority (`JobPriority.Normal`, `High`, `Low`, `LongRunning`), `MaxConcurrency` (per node), `ClusterMaxConcurrency` (across nodes), and `TimeoutSeconds` (per attempt) are the job's defaults. A host overrides them with [`Tune`](#tune-jobs-and-filter-what-a-host-runs).
- **Addressing.** A job with arguments is addressed by its argument type, because each argument type belongs to exactly one job. A job without arguments is addressed by its class.
- **Construction.** Each run builds the class from that run's DI scope with `ActivatorUtilities.CreateInstance`, so constructor parameters resolve like scoped services, including `[FromKeyedServices]`. When a class has several public constructors, mark the one to use with `[ActivatorUtilitiesConstructor]`.

`JobContext` exposes `Id`, `Type`, `RetryCount`, `IsDue`, `ScheduledFor`, `FunctionName`, `Lateness`, recovery metadata (`IsRecoveryRun`, `RecoveredFrom`), lineage (correlation and causation ids), culture (`Culture`, `UICulture`), `ReportProgress`, and `RequestCancellationAsync()` for time jobs. `Id` is the row id and stays the same across retries, crash re-runs, and requeues, so use it as the deduplication key for side effects.

**Verify:** the job's identity appears in the `jobs` section of `describe` output ([host manifest](operations.md#host-manifest)). A job missing there was not declared correctly or its module was not added.

---

## Register jobs

The build writes each `[Job]` class and each Jobs middleware attribute of a project into that project's [generated module](../core.md#generated-module): the one `partial` class it declares that implements `IModule`. Nothing else registers a job: not a call per class, not a separate Jobs generator package. Declare the module in every project that has jobs, add each one in the host, the host's own included, and call `AddHeadlessJobs` once:

```csharp
using Headless.Hosting;
using Headless.Jobs;

// The project declares it once, in namespace MyApp: public sealed partial class AppModule : IModule;
builder.Services.AddModule<MyApp.AppModule>();
builder.Services.AddHeadlessJobs(options =>
{
    options.Tune("orders.process", job => job.Concurrency(4).Priority(JobPriority.High));
    options.RunOnly("billing.*", "orders.process");
});
```

A project that only declares jobs needs `Headless.Jobs.Abstractions`. Only the host needs `Headless.Jobs`.

A library that owns jobs adds its own module in its setup method, so the application never names it. Declare that module `internal`, so the application [cannot bind to it by mistake](../core.md#generated-module). The library may tune its jobs there with `services.ConfigureJobs(...)`. It never calls `AddHeadlessJobs`, which the host owns. Declare a failure policy on each job the library ships, or every host that adds the library must set one before it starts:

```csharp
using Headless.Hosting;
using Headless.Jobs;

// In namespace Billing: internal sealed partial class BillingModule : IModule;
public static class BillingSetup
{
    public static IServiceCollection AddBilling(this IServiceCollection services) =>
        services
            .AddModule<Billing.BillingModule>()
            .ConfigureJobs(jobs => jobs.Tune("billing.close-day", job => job.Concurrency(1)));
}
```

- **Order does not matter.** Modules and `ConfigureJobs` calls apply in the order they were added, before or after `AddHeadlessJobs`. Adding one module twice registers its jobs once.
- **A host with jobs and no `AddHeadlessJobs` does not start.** The error lists the modules and names the call to add. It covers every host that adds such a module or calls `ConfigureJobs`: a worker, a web host, a test host, and a deploy command. A host that must not run jobs still calls `AddHeadlessJobs`, with `options.DisableBackgroundServices()` inside it.
- **Each host builds its own registry** from the modules it adds and freezes it when the registry is first resolved. Hosts in one process may add different modules and bind different configuration.
- **Two modules that declare one identity, one argument type, or one job class** are reported by the build of the host as [HA020](../diagnostics.md#ha020), and stop startup, with an error that names both modules. Within one project the build reports the same conflicts as `HF005` and `HF011`.
- **A project that declares no module** has none of its jobs registered, so none of them run and no `HF` rule checks them.
- **No list of job names is generated.** Scheduling code addresses a job by its argument type or its class.

**Verify:** the project compiles with no [`HF` diagnostic](../jobs.md#generator-diagnostics), and `describe` lists its jobs in the `jobs` section. The build of the host warns about a module that no project adds ([HA021](../diagnostics.md#ha021)). In a host that the [host checks](../core.md#host-checks) leave out, such as a test project, it surfaces as `JobFunctionNotFoundException` on the first `EnqueueAsync` for its argument type, before anything is persisted.

## Tune jobs and filter what a host runs

Tune a declared job's deployment settings by identity with `Tune(identity, job => ...)` on `JobsOptionsBuilder` or `JobsContributionBuilder`. `JobTuningBuilder` sets:

- `Concurrency(int)`: the per-node limit.
- `ClusterConcurrency(int)`: the limit across every node (see [Cluster-wide concurrency](execution.md#cluster-wide-concurrency)).
- `Priority(JobPriority)`.
- `Timeout(TimeSpan)` and `NoTimeout()`: the per-attempt execution timeout, or explicit opt-out from a declared or host default timeout (see [Execution timeouts](execution.md#execution-timeouts)).
- `FailurePolicy<TPolicy>()` or `FailurePolicy(p => ...)` (see [Failure policy](failures.md#failure-policy)).
- `Options(...)`: the node-death override for that job.
- `UseExecuteMiddleware<T>()` and `UseScheduleMiddleware<T>()`: per-job middleware resolved from DI. [Register it yourself](#middleware).

Tuning never declares a job or changes its identity, argument type, or cron schedule.

Configuration tunes the same settings without a redeploy and binds after every `Tune` call, from `Headless:Jobs:Jobs:{identity}`. Only `Concurrency`, `ClusterConcurrency`, `Priority`, `Timeout` (a positive `TimeSpan` up to 30 days, or `"None"` to disable), and the `FailurePolicy` section (`ImmediateRetries`, `DelayedRetries`, `DelayedInitialDelay`, `DelayedMaxDelay`) are accepted:

```json
{
  "Headless": {
    "Jobs": {
      "Jobs": {
        "billing.close-day": {
          "Concurrency": 2,
          "ClusterConcurrency": 4,
          "Priority": "High",
          "Timeout": "00:05:00",
          "FailurePolicy": { "DelayedRetries": 3 }
        }
      }
    }
  }
}
```

An unknown identity, an unknown setting, or an invalid value in a `Tune` call or in configuration fails startup.

**Split execution between hosts** that share modules with `RunOnly(...)` on `JobsOptionsBuilder`. Each entry is an exact identity or an `owner.*` pattern that matches the text before the first `.`. Calls accumulate. An entry that matches no registered job fails startup.

- A job outside the filter stays registered. This host still schedules it, seeds its cron definition, and shows it in the dashboard. It never claims or runs it, so a host without the filter must run it.
- A chain step without its own scheduled time runs with the root that claimed it, whatever the filter says.
- On the durable store each node publishes the functions it claims in its coordination metadata under `headless.jobs.claimed-functions`, and its host `MaxConcurrency` under `headless.jobs.max-concurrency` ([coordination.md](../coordination.md#node-metadata)). The run filter is fixed for the node's lifetime. The dashboard flags a function no live node claims.

**Verify:** the `jobs` section of `describe` shows the effective `maxConcurrency`, `clusterMaxConcurrency`, `priority`, `timeoutSeconds` (when set), and `failurePolicy` after tuning and configuration, and `runState` is `runs-here` or `registered-not-run-here` per the filter.

## Version job arguments

Treat `(Function, ContractVersion, Request bytes)` as a durable executable contract. Every stored run keeps its own copy, and a cron occurrence copies its definition's tuple when it is created, so editing the definition later does not change an existing occurrence.

- Declare the argument schema version with `[Job("invoice.create", ContractVersion = "schema-v2")]`. The default is `JobContract.InitialVersion` (`"1"`). Change it explicitly when the argument schema changes; nothing infers it from CLR names.
- A version holds 1 to 100 characters and an identity 1 to 200. Both compare ordinally. Leading or trailing whitespace, control characters, and invalid Unicode are rejected, never trimmed.
- A node runs a stored row only when the stored version equals its registered version. On a mismatch, or when the node does not register the function at all, it logs a diagnostic and returns the row to `Idle` with its retry budget unchanged, so a compatible node can claim it. The first incompatible node never fails the job. When no node registers the stored version, the row waits until you deploy one that does.
- One identity never has two versions registered at once. Use `ContractVersion` to version a job, not a second identity.

**Verify:** the `jobs` section of `describe` shows each function's `contractVersion`. A row stuck `Idle` with the execution span tag `headless.job.contract_version_error` means no running node registers its version.

## Request schema

The module generator writes a [JSON Schema 2020-12](https://json-schema.org/draft/2020-12/schema) document and one example request for every `IJob<TArgs>` class. `describe` prints both, `JobFunctionDescriptor.RequestJsonSchema` and `RequestExampleJson` expose them, and the Jobs dashboard builds its argument form from them. Nothing validates a request against the schema: the request is accepted when it deserializes into `TArgs`.

```csharp
using System.ComponentModel.DataAnnotations;

public sealed record ExportRequest(string Folder, [property: Range(1, 500)] int BatchSize = 100);
```

- **Names.** A member is named as declared, or as `[JsonPropertyName]` says. A naming policy set with `ConfigureRequestJsonOptions` is not applied. `describe` and the dashboard leave the schema and example out when the policy would change a member's name by more than case, or changes it at all while `PropertyNameCaseInsensitive` is off. A name set with `[JsonPropertyName]` is checked the same way, although the serializer does not rename it, so such a job can lose its form and keep only raw JSON.
- **Required members.** Only a `required` member or one with `[JsonRequired]` is listed as required. A constructor parameter the request omits takes its default.
- **Read from the type:** reference nullability, constructor defaults, `[JsonIgnore]`, `[JsonInclude]`, `[Range]`, `[StringLength]`, `[MinLength]`, `[MaxLength]`, `[RegularExpression]`, and primitive value objects, which appear as their underlying value.
- **Enums** are numbers, with each member's name as the `title` of its value. With `[JsonConverter(typeof(JsonStringEnumConverter<T>))]` they are names. The schema does not reflect `AddHeadlessEnumNaming`: under it the stored request carries names, and a number is still accepted.
- **No schema.** A custom `[JsonConverter]` ([HF026](../diagnostics.md#hf026)) and a shape the generator cannot describe, a `[JsonNamingPolicy]` attribute included, ([HF027](../diagnostics.md#hf027)) warn at build time. The job is registered and runs.

**Verify:** the job's entry in the `jobs` section of `describe` has `requestSchema`.

## Middleware

Jobs middleware attaches to two stages:

- `Schedule` middleware runs once per submitted entity, before validation, persistence, or post-commit work.
- `Execute` middleware runs inside every attempt, so it runs again on each retry.

Both implement `InvokeAsync(context, next, cancellationToken)`. `Schedule` middleware returns `ValueTask`, and `Execute` middleware returns `ValueTask<Result>`. Pass the token to `next(cancellationToken)`, or one linked to it to limit the rest of the pipeline.

Declare it with stage-specific generic attributes. An assembly-level attribute applies to every job. A class-level attribute on a `[Job]` class targets that job. A host can also attach middleware to one job with `Tune(identity, job => job.UseExecuteMiddleware<T>())` or `UseScheduleMiddleware<T>()`.

```csharp
[assembly: JobScheduleMiddleware<AuditScheduleMiddleware>(Priority = JobMiddlewarePriority.Early)]

[Job("invoice.create")]
[JobExecuteMiddleware<InvoiceExecutionMiddleware>]
public sealed class CreateInvoiceJob : IJob<InvoiceRequest>
{
    public ValueTask<Result> ExecuteAsync(JobContext<InvoiceRequest> context, CancellationToken ct) => ValueTask.FromResult(Result.Success);
}
```

To target a job by identity, set `Function` on an assembly-level attribute. The job may be declared in the same project or a referenced one. The generator reports `HF014` unless the module of the project or of a referenced project registers that identity:

```csharp no-compile
[assembly: JobExecuteMiddleware<ExternalInvoiceMiddleware>(Function = "external.invoice.create")]
```

The module of the project registers each middleware class of its own project that its `[JobScheduleMiddleware<T>]` or `[JobExecuteMiddleware<T>]` attributes name, as scoped, and does not walk or auto-register the middleware's constructor dependencies. A middleware resolves from the scheduling or execution scope. Register custom services that a middleware takes in DI yourself, and register the middleware itself in these cases:

- **It needs another lifetime.** Your registration wins, before or after the module.
- **It is declared in another project** than the attribute that names it, or the attribute names an interface or an abstract class. The build reports nothing, and the first job that runs through it throws unless it is registered.
- **Only a `Tune` call names it.** The build does not read `UseExecuteMiddleware<T>()` or `UseScheduleMiddleware<T>()`.

```csharp
builder.Services.AddSingleton<ExternalInvoiceMiddleware>();
```

- Schedule middleware implements `IJobScheduleMiddleware` and execute middleware `IJobExecuteMiddleware`. Each must call `next` to accept the operation.
- For execute middleware, `next` returns the job's `Result`. Return it: what the outermost middleware returns decides the run. A middleware that opens a unit of work must roll it back when `next` returned an error.
- Declarations run in ascending priority, then by middleware type identity.
- The module of the project that declares the middleware adds it to the pipeline, so add that module even for a project with middleware and no jobs.
- Middleware cannot be added after the host's registry freezes. Runtime plugin discovery is unsupported.
- `AddHeadlessJobs` always adds the tenancy schedule and execute middleware at `JobMiddlewarePriority.Tenancy`. They do nothing until tenancy is enabled ([tenancy.md](tenancy.md)).

**Verify:** a test that schedules a job through `IJobScheduler` observes the schedule middleware's effect. A middleware that nobody registers throws when it first resolves.

## Trimming and native AOT

`Headless.Jobs.Abstractions` and `Headless.Jobs` are AOT-compatible. Generated modules call job classes and middleware directly. A trimmed or native AOT host must still:

- Supply JSON metadata for every job argument type. The host does not start without it: startup throws one `InvalidOperationException` that names every argument type with no metadata. The check covers typed jobs, including compensation jobs, and runs with background services or startup initialization disabled. When reflection-based serialization is allowed (the default outside trimmed and AOT publishing), a missing resolver falls back to reflection, also on options that `ConfigureRequestJsonOptions` changes.
- The startup check does not cover step result, checkpoint, or signal payload types. Add them to the same `JsonSerializerContext`.

  ```csharp no-compile
  [JsonSerializable(typeof(CreateInvoice))]
  internal sealed partial class JobArgsJsonContext : JsonSerializerContext;

  options.ConfigureRequestJsonOptions(json => json.TypeInfoResolverChain.Insert(0, JobArgsJsonContext.Default));
  ```

- The in-memory store and the PostgreSQL, SQL Server, and SQLite stores are AOT-compatible. For a database store, pass a connection string or an options callback. The parameterless and `IConfiguration` overloads of `UsePostgreSql`, `UseSqlServer`, and `UseSqlite` carry trimming warnings.
- Leave `Headless.Jobs.Dashboard` out. Its endpoints rely on reflection.

**Verify:** a native AOT publish reports no trim or AOT warning from the Jobs packages, and the published host starts.
