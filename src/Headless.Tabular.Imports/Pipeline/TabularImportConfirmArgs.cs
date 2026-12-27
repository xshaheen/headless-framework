// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Reliability;

namespace Headless.Tabular;

/// <summary>Durable argument payload shared by the Jobs and Messaging outbox confirm adapters.</summary>
[PublicAPI]
public sealed record TabularImportConfirmArgs(string TenantId, string ImportId)
{
    /// <summary>Queue destination name for outbox-confirmed tabular imports.</summary>
    public const string QueueName = "tabular.import-confirm";
}

/// <summary>Headless background job that executes chunked commits for a confirmed tabular import.</summary>
// No retry: the lease is held per host, so a second attempt on the same host is not fenced from the first.
[Job("tabular.import-confirm", FailurePolicy = typeof(NoRetryFailurePolicy))]
internal sealed class TabularImportConfirmJob(ITabularImportPipeline pipeline, ICurrentTenant currentTenant)
    : IJob<TabularImportConfirmArgs>
{
    public async ValueTask ExecuteAsync(
        JobContext<TabularImportConfirmArgs> context,
        CancellationToken cancellationToken
    )
    {
        var args = context.Request;
        using var _ = string.IsNullOrEmpty(args.TenantId) ? null : currentTenant.Change(args.TenantId);
        await pipeline.ExecuteConfirmAsync(args.ImportId, cancellationToken).ConfigureAwait(false);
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
    public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        await sweeper.SweepExpiredAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Headless Messaging queue consumer that executes chunked commits for an outbox-confirmed tabular import.</summary>
[QueueConsumer("tabular.import-confirm")]
internal sealed class TabularImportConfirmConsumer(ITabularImportPipeline pipeline, ICurrentTenant currentTenant)
    : IConsume<TabularImportConfirmArgs>
{
    public async ValueTask ConsumeAsync(
        ConsumeContext<TabularImportConfirmArgs> context,
        CancellationToken cancellationToken
    )
    {
        var args = context.Message;
        using var _ = string.IsNullOrEmpty(args.TenantId) ? null : currentTenant.Change(args.TenantId);
        await pipeline.ExecuteConfirmAsync(args.ImportId, cancellationToken).ConfigureAwait(false);
    }
}
