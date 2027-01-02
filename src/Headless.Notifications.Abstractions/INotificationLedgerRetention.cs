// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Notifications;

#pragma warning disable MA0048 // Companion result record lives beside INotificationLedgerRetention.

/// <summary>
/// Purges expired terminal notification send-ledger rows (<see cref="NotificationSendStatus.Sent"/>,
/// <see cref="NotificationSendStatus.Failed"/>, <see cref="NotificationSendStatus.Unknown"/>,
/// <see cref="NotificationSendStatus.Denied"/>, and <see cref="NotificationSendStatus.Cancelled"/>) in bounded batches
/// while leaving pending, retrying, and actively leased rows untouched.
/// </summary>
/// <remarks>
/// Purging terminal rows removes their natural-key deduplication entries and callback correlation tokens, so
/// re-dispatching the same natural key creates a new send and late provider delivery webhooks for purged rows return
/// <see cref="NotificationCallbackOutcome.NotFound"/>.
/// </remarks>
public interface INotificationLedgerRetention
{
    /// <summary>
    /// Executes one bounded retention pass according to <c>NotificationsOptions.Retention</c>. Returns
    /// <see cref="NotificationRetentionResult.Empty"/> without querying the store when <c>Retention.Window</c> is
    /// <see langword="null"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancels the retention pass.</param>
    /// <returns>Counts of deleted ledger rows, batches executed, and whether more eligible rows remain.</returns>
    ValueTask<NotificationRetentionResult> PurgeAsync(CancellationToken cancellationToken = default);
}

/// <summary>Summary returned by one <see cref="INotificationLedgerRetention.PurgeAsync"/> pass.</summary>
public sealed record NotificationRetentionResult
{
    /// <summary>An empty pass result representing zero deletions and no remaining work.</summary>
    public static NotificationRetentionResult Empty { get; } =
        new()
        {
            DeletedCount = 0,
            BatchesExecuted = 0,
            HasMore = false,
        };

    /// <summary>Gets the number of terminal send-ledger rows deleted by this pass.</summary>
    public required int DeletedCount { get; init; }

    /// <summary>Gets the number of bounded delete batches executed during this pass.</summary>
    public required int BatchesExecuted { get; init; }

    /// <summary>Gets whether more eligible terminal rows may remain for a subsequent pass.</summary>
    public required bool HasMore { get; init; }
}
