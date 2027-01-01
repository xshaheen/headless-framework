---
domain: Jobs (Background Jobs)
packages:
---

# Run jobs per tenant

> Part of [Jobs](../jobs.md). Capture the tenant when a job is scheduled, restore it around every attempt, and fan a system-scope cron out to tenant-scoped jobs.

## Tenant propagation

Time jobs carry a persisted `TenantId` of 1 to `JobsTenancyOptions.TenantIdMaxLength` (200) characters with no surrounding white space, control characters (including NUL), or unpaired Unicode surrogates. The tenant resolves once, when the job is scheduled, and is restored around every execution attempt, so a job scheduled from tenant `t1` runs its handler, and each retry, under `t1`. Update payloads, such as dashboard edits and seeder refreshes, cannot change or clear a stored tenant.

Enable it through the tenancy seam, the only place Jobs tenancy is configured:

```csharp
builder.AddHeadlessTenancy(tenancy =>
    tenancy.Jobs(jobs => jobs.PropagateTenant().RequireTenantOnEnqueue())
);
```

- `PropagateTenant()` captures the ambient tenant at schedule time.
- `RequireTenantOnEnqueue()` rejects a tenantless, non-system job.
- `RejectCrossTenantEnqueue()` rejects an explicit tenant that differs from the ambient one.

`JobsTenancyOptions` exposes the resulting flags read-only. Register a real `ICurrentTenant` source (HTTP claim resolution, `ResolveFromCatalog()`, or a custom `ICurrentTenant` implementation) before `AddHeadlessJobs`. Without one, `AddHeadlessJobs` falls back to the accessor-backed `CurrentTenant` whose `Id` stays `null`, and startup validation rejects `PropagateTenant()` with `HEADLESS_TENANCY_JOBS_PROPAGATION_NULL_CURRENT_TENANT`. [multi-tenancy.md](../multi-tenancy/background-work.md#background-jobs) covers registration and startup diagnostics with the other tenancy seams.

**Verify:** schedule a job while tenant `t1` is current, and assert inside the handler (or on the stored row's `TenantId`) that the tenant is `t1`. With `RequireTenantOnEnqueue()`, a schedule with no tenant throws `MissingTenantContextException`.

### Schedule-time rules

The schedule-time rules apply in this order:

1. **Cron is always system scope.** A cron definition with a non-null `TenantId` is rejected with `JobValidationException`. Never give a cron definition a tenant.
2. **System jobs.** `JobOptions.IsSystemJob = true` (or `AsSystemJob()`) marks a deliberately tenantless job. It is rejected with `JobValidationException` when it also carries an explicit `TenantId`, or when an ambient tenant is present, because tenant code cannot promote itself to system scope. `IsSystemJob` is never persisted.
3. **An explicit tenant wins.** `JobOptions.TenantId` (or the entity's `TenantId`) is used as given, even when it differs from the ambient tenant.
4. **Ambient capture.** With no explicit tenant and `PropagateTenant()` on, the ambient `ICurrentTenant.Id` is written to the row in the same write.
5. **Strict rejection.** A job still without a tenant, not a system job, under `RequireTenantOnEnqueue()` is rejected with `Headless.MultiTenancy.MissingTenantContextException`. Without strict mode it stays system scope.

Rules 1 and 2 and the tenant-format checks always run, even with the seam flags off. A blank, over-length, surrounding-whitespace, control-character, or unpaired-surrogate tenant — explicit, ambient, on a chain descendant, or set by application schedule middleware — rejects the schedule with `JobValidationException` instead of falling back to system scope. The log records only its length, never the value.

Schedule middleware of your own can run after these rules, so every rejection is checked again on the job it leaves behind. A middleware that gives a system job a tenant, sets another tenant under `RejectCrossTenantEnqueue()`, or removes the tenant under `RequireTenantOnEnqueue()` makes the schedule throw that rule's exception.

**Cross-tenant scheduling.** An explicit tenant that differs from the ambient one logs a warning (`JobCrossTenantEnqueue`, or `JobChainDescendantCrossTenant` for a chain step) and is honored by default. Any in-process code can already switch tenants with `ICurrentTenant.Change`, so this guard catches accidents, such as a stale `TenantId` on a reused options object, not attackers. `RejectCrossTenantEnqueue()` turns the mismatch into a `JobValidationException`. An explicit tenant supplied from system scope (no ambient tenant) is always honored, so cron fan-out keeps working.

**Workflows.** A `JobWorkflow` runs in one tenant scope: every step resolves to the same `TenantId`, or all run in system scope. A descendant without an explicit tenant inherits the root's resolved tenant; a descendant whose explicit tenant differs from the root's, or that mixes system scope with a tenant, is rejected before anything is written. `IJobScheduler.GetWorkflowAsync` and `CancelWorkflowAsync` check the caller's tenant against the workflow instance's `TenantId` using the same rule as `CancelKeyedAsync` (a system-scope workflow is refused to a tenanted caller, and another tenant's workflow is refused when `RejectCrossTenantEnqueue()` is enabled), returning `null` or `false` on refusal.

**Workflow signals.** Signal keys are scoped by `(TenantId or system, SignalName, Occurrence)`. `IJobScheduler.SignalAsync` and `unit.Jobs.SignalAsync` resolve the target tenant from `JobSignalOptions.TenantId` when given, otherwise from the ambient `ICurrentTenant.Id` (falling back to system scope when unset). A system-scope webhook or background worker targeting a tenant-scoped workflow must pass `new JobSignalOptions { TenantId = tenantId }`; omitting it stores the reply in system scope while the tenant wait stays armed. Under `RejectCrossTenantEnqueue()`, passing an explicit `JobSignalOptions.TenantId` that differs from a non-null ambient tenant throws `JobValidationException`.

**Raw chains.** Trees inserted directly through `ITimeJobManager` (without a workflow instance) still resolve each node's tenant independently, inheriting the root's resolved tenant when unset.

### Execution-time restore

- Every attempt runs inside `ICurrentTenant.Change(tenantId)`, reverted when the attempt ends, so no tenant leaks between attempts or retries.
- A row with a persisted `TenantId` always runs under it, even with `PropagateTenant()` off. An explicitly tenanted job never runs as system scope by accident.
- With `PropagateTenant()` on, a row without a tenant clears any leaked ambient tenant, so a system job runs as system scope.
- The tenant is also restored around the failure callbacks (`IJobExceptionHandler`, the cancellation handler, and `OnExhausted`), so tenant-aware alerting and compensation run under the right tenant.
- A tenant-scoped job's execution span carries the tenant under `tenant.id` unless `TenantTelemetryOptions.EnrichTraces` is off ([multi-tenancy.md](../multi-tenancy/observability.md#observability)). The tenant is never a metric tag.

### Cron fan-out

Cron is system scope, so tenant-scoped recurring work is application code: a system-scope cron handler lists tenants and schedules one tenant-scoped time job per tenant with an explicit `JobOptions.TenantId`. Key each enqueue by the cron occurrence, because the handler can run again for the same occurrence (a retry, a crash re-run under `NodeDeathPolicy.Retry`, or a requeue), and an unkeyed enqueue schedules every tenant's job a second time.

```csharp
using Headless.Jobs;
using Headless.Primitives;

// A tenant-scoped time job. When it runs, ICurrentTenant is already the job's TenantId,
// so tenant-scoped services (EF global filters, permission cache) see the right tenant.
public sealed record TenantReportRequest(string ReportKind);

[Job("reports.tenant-report")]
public sealed class TenantReportJob(IReportService reports) : IJob<TenantReportRequest>
{
    public async ValueTask<Result> ExecuteAsync(JobContext<TenantReportRequest> context, CancellationToken ct)
    {
        await reports.BuildAsync(context.Request.ReportKind, ct);

        return Result.Success;
    }
}

// A system-scope cron that fans out one tenant-scoped time job per tenant.
[Job("reports.nightly-fan-out", Cron = "0 0 2 * * *")]
public sealed class NightlyReportFanOutJob(
    IJobScheduler scheduler,
    IAppTenantDirectory tenants // application-owned enumeration
) : IJob
{
    public async ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken ct)
    {
        // ScheduledFor is the occurrence's own instant: every run of this occurrence sees the same value,
        // and the next night's occurrence sees a new one.
        var occurrenceKey = $"nightly-report:{context.ScheduledFor:O}";

        foreach (var tenantId in await tenants.ListActiveTenantIdsAsync(ct))
        {
            // An explicit TenantId is required: the cron handler runs as system scope, so there is no
            // ambient tenant for PropagateTenant() to capture. Relying on capture here persists tenantless jobs.
            await scheduler.EnqueueAsync(
                new TenantReportRequest("nightly"),
                new JobOptions
                {
                    TenantId = tenantId,
                    Description = $"nightly-report-{tenantId}",
                    // The reservation is scoped per tenant, so one key per occurrence serves every tenant.
                    IdempotencyKey = occurrenceKey,
                    // Required with a key. Longer than the one-day cron period, so a late re-run still finds it.
                    IdempotencyTtl = TimeSpan.FromDays(2),
                },
                ct
            );
        }

        return Result.Success;
    }
}
```

- **Key.** Build the idempotency key from `JobContext.ScheduledFor`, never from the current time, which differs on every run. A dashboard "run now" creates a new occurrence stamped with the instant it was requested, so it gets its own key and fans out again.
- **Scope.** The reservation is (tenant, function, contract version, key), so the same key under two tenants reserves two separate jobs. You do not need the tenant id in the key.
- **TTL.** `IdempotencyTtl` is required whenever `IdempotencyKey` is set: without it, `EnqueueAsync` throws `ArgumentException`. Make it longer than the cron period so the window covers the occurrence's re-runs. It may run from 1 second to 30 days ([scheduling.md](scheduling.md#deduplicate-an-enqueue)).
- **Re-run.** When the occurrence runs again inside the window, each `EnqueueAsync` returns the job id the first run created and schedules nothing new, so each tenant still has one job for that occurrence.

`IAppTenantDirectory` stands for an application-owned tenant list. When the host configures a tenant catalog with `.Catalog(...)`, use the framework's `Headless.MultiTenancy.ITenantDirectory.GetAllAsync()` instead ([multi-tenancy.md](../multi-tenancy/background-work.md#cron-fan-out)). The framework ships no per-tenant cron rows or per-tenant cron expressions.

**Verify:** after one fan-out run, the store holds one time job per tenant, each with its `TenantId`. Run the same occurrence again: the store still holds one time job per tenant for it.
