// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.Options;

namespace Headless.Notifications;

#pragma warning disable MA0048 // Retention target adapter lives beside its retention service.

/// <summary>
/// Drains terminal notification send-ledger rows past <see cref="NotificationsOptions.Retention"/> in bounded batches.
/// </summary>
internal sealed class NotificationLedgerRetention(
    INotificationLedgerStore store,
    IOptionsMonitor<NotificationsOptions> options,
    TimeProvider timeProvider
) : INotificationLedgerRetention
{
    public async ValueTask<NotificationRetentionResult> PurgeAsync(CancellationToken cancellationToken = default)
    {
        var current = options.CurrentValue;
        if (current.Retention.Window is not { } window)
        {
            return NotificationRetentionResult.Empty;
        }

        var drain = await RetentionDrainRunner
            .RunAsync(
                current.Retention,
                (batchSize, ct) => store.PurgeTerminalAsync(window, batchSize, ct),
                timeProvider,
                cancellationToken
            )
            .ConfigureAwait(false);

        return new NotificationRetentionResult
        {
            DeletedCount = drain.DeletedCount,
            BatchesExecuted = drain.BatchesExecuted,
            HasMore = drain.HasMore,
        };
    }
}

/// <summary>Registers <see cref="INotificationLedgerRetention"/> with <see cref="IRetentionRunner"/>.</summary>
internal sealed class NotificationLedgerRetentionTarget(
    INotificationLedgerRetention retention,
    IOptionsMonitor<NotificationsOptions> options
) : IRetentionTarget
{
    public const string TargetName = "notifications.sends";

    public string Name => TargetName;

    public bool IsEnabled => options.CurrentValue.Retention.Window is not null;

    public async ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
    {
        var result = await retention.PurgeAsync(cancellationToken).ConfigureAwait(false);
        return new RetentionTargetResult
        {
            DeletedCount = result.DeletedCount,
            BatchesExecuted = result.BatchesExecuted,
            HasMore = result.HasMore,
        };
    }
}
