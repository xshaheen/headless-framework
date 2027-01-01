// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Notifications.Internal;
using Headless.Primitives;
using Headless.Reliability;
using Microsoft.Extensions.Logging;

namespace Headless.Notifications;

/// <summary>
/// Sweeps abandoned <see cref="NotificationSendStatus.Pending"/> and <see cref="NotificationSendStatus.Retrying"/>
/// ledger rows through guarded updates.
/// </summary>
internal sealed class NotificationAbandonmentSweeper(
    INotificationLedgerStore store,
    NotificationRequestResolver resolver,
    IEnumerable<INotificationSendObserver> observers,
    NotificationsMetrics metrics,
    ILogger<NotificationAbandonmentSweeper> logger
) : INotificationAbandonmentSweeper
{
    public async ValueTask<NotificationSweepResult> SweepAsync(CancellationToken cancellationToken = default)
    {
        var abandonmentTimeout = resolver.ResolveAbandonmentTimeout();
        var batchSize = resolver.CurrentOptions.SweepBatchSize;

        var result = await store
            .SweepAbandonedAsync(abandonmentTimeout, batchSize, cancellationToken)
            .ConfigureAwait(false);

        if (result.TotalEnded > 0)
        {
            logger.LogSweepEndedRows(result.ExpiredLeasesMarkedUnknown, result.AbandonedPendingMarkedFailed);
        }

        metrics.Swept(result);

        foreach (var observer in observers)
        {
            try
            {
                await observer.OnSweepCompletedAsync(result, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogObserverFailed(
                    ex,
                    observer.GetType().Name,
                    nameof(INotificationSendObserver.OnSweepCompletedAsync)
                );
            }
        }

        return result;
    }
}

/// <summary>
/// Recurring Jobs declaration that runs <see cref="INotificationAbandonmentSweeper"/> on a schedule with overlap
/// skipped. A failed sweep is not retried, because the next minute's occurrence sweeps the same rows.
/// </summary>
[Job(Identity, Cron = "0 * * * * *", OnOverlap = CronOverlapPolicy.Skip, FailurePolicy = typeof(NoRetryFailurePolicy))]
internal sealed class NotificationAbandonmentSweepJob(INotificationAbandonmentSweeper sweeper) : IJob
{
    /// <summary>The durable Jobs identity that <c>Tune</c> and configuration refer to.</summary>
    public const string Identity = "headless.notifications.sweep";

    public async ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        await sweeper.SweepAsync(cancellationToken).ConfigureAwait(false);

        return Result.Success;
    }
}
