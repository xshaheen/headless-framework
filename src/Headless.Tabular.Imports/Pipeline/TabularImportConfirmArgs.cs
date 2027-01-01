// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Reliability;

namespace Headless.Tabular;

/// <summary>Durable argument payload shared by the Jobs and Messaging outbox confirm adapters.</summary>
public sealed record TabularImportConfirmArgs(string TenantId, string ImportId)
{
    /// <summary>Queue destination name for outbox-confirmed tabular imports.</summary>
    public const string QueueName = "tabular.import-confirm";
}

/// <summary>
/// Failure policy of the confirm job. Every execution holds its own lease and resumes after the last committed row, so
/// any failure that leaves the run confirming is retried. The retries span more than the default
/// <see cref="TabularImportsOptions.ConfirmLeaseDuration"/>, so a run whose worker died without releasing its lease is
/// picked up once that lease ends.
/// </summary>
/// <remarks>
/// One coded <see cref="TabularException" /> leaves the run confirming: a lease another execution holds. A handler
/// this host does not register throws <see cref="InvalidOperationException" />, which also retries so another host
/// during a rolling deploy can resume it. Any other <see cref="TabularException" /> has settled the run as failed or
/// found none to confirm. A retry would find the settled run, return, and record the failed import's job as succeeded.
/// </remarks>
internal sealed class TabularImportConfirmFailurePolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) =>
        policy
            .Delayed(retries: 5, initialDelay: TimeSpan.FromSeconds(30), maxDelay: TimeSpan.FromMinutes(15))
            .FailWhen(static ex =>
                ex is TabularException { Code: not TabularImportsErrors.Codes.TabularImportLeaseConflict }
            );
}

/// <summary>Headless background job that executes chunked commits for a confirmed tabular import.</summary>
[Job("tabular.import-confirm", FailurePolicy = typeof(TabularImportConfirmFailurePolicy))]
internal sealed class TabularImportConfirmJob(ITabularImportPipeline pipeline, ICurrentTenant currentTenant)
    : IJob<TabularImportConfirmArgs>
{
    public async ValueTask<Result> ExecuteAsync(
        JobContext<TabularImportConfirmArgs> context,
        CancellationToken cancellationToken
    )
    {
        var args = context.Request;
        using var _ = currentTenant.Change(string.IsNullOrEmpty(args.TenantId) ? null : args.TenantId);
        await pipeline.ExecuteConfirmAsync(args.ImportId, cancellationToken).ConfigureAwait(false);

        return Result.Success;
    }
}

/// <summary>
/// Recurring Headless background job that expires abandoned tabular import previews and deletes their blobs. A failed
/// sweep is not retried, because the next occurrence sweeps the same rows.
/// </summary>
[Job(
    "tabular.import-sweep",
    Cron = "0 */15 * * * *",
    OnOverlap = CronOverlapPolicy.Skip,
    FailurePolicy = typeof(NoRetryFailurePolicy)
)]
internal sealed class TabularImportSweepJob(ITabularImportSweeper sweeper) : IJob
{
    public async ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        await sweeper.SweepExpiredAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

        return Result.Success;
    }
}

/// <summary>Headless Messaging queue consumer that executes chunked commits for an outbox-confirmed tabular import.</summary>
[QueueConsumer("tabular.import-confirm")]
internal sealed class TabularImportConfirmConsumer(ITabularImportPipeline pipeline, ICurrentTenant currentTenant)
    : IConsume<TabularImportConfirmArgs>
{
    public async ValueTask<Result> ConsumeAsync(
        ConsumeContext<TabularImportConfirmArgs> context,
        CancellationToken cancellationToken
    )
    {
        var args = context.Message;
        using var _ = currentTenant.Change(string.IsNullOrEmpty(args.TenantId) ? null : args.TenantId);
        await pipeline.ExecuteConfirmAsync(args.ImportId, cancellationToken).ConfigureAwait(false);

        return Result.Success;
    }
}
