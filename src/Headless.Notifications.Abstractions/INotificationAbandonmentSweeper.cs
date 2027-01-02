// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Notifications;

/// <summary>
/// Sweeps abandoned <see cref="NotificationSendStatus.Pending"/> and <see cref="NotificationSendStatus.Retrying"/>
/// ledger rows through guarded updates. Invoked periodically by the recurring Jobs sweep and callable directly in
/// tests or custom schedulers.
/// </summary>
public interface INotificationAbandonmentSweeper
{
    /// <summary>Runs one bounded sweep pass over expired active leases and abandoned pending or retrying rows.</summary>
    /// <param name="cancellationToken">Token used to cancel the sweep.</param>
    /// <returns>Counts of rows ended by this pass.</returns>
    ValueTask<NotificationSweepResult> SweepAsync(CancellationToken cancellationToken = default);
}

/// <summary>Counts of rows ended by one run of the abandonment sweep.</summary>
public sealed record NotificationSweepResult
{
    /// <summary>
    /// Gets the number of expired active send leases transitioned to <see cref="NotificationSendStatus.Unknown"/>
    /// (a worker died or paused past its lease while a provider call may have been in flight).
    /// </summary>
    public required int ExpiredLeasesMarkedUnknown { get; init; }

    /// <summary>
    /// Gets the number of unclaimed or retrying rows past their abandonment deadline or expiration instant
    /// transitioned to <see cref="NotificationSendStatus.Failed"/>.
    /// </summary>
    public required int AbandonedPendingMarkedFailed { get; init; }

    /// <summary>Gets the total number of rows ended by this sweep run.</summary>
    public int TotalEnded => ExpiredLeasesMarkedUnknown + AbandonedPendingMarkedFailed;
}

/// <summary>One finished send attempt, as handed to <see cref="INotificationSendObserver.OnAttemptCompletedAsync"/>.</summary>
public sealed record NotificationAttemptContext
{
    /// <summary>Gets the send-ledger row identifier.</summary>
    public required Guid SendId { get; init; }

    /// <summary>Gets the natural key of the send-ledger row.</summary>
    public required NotificationLedgerKey Key { get; init; }

    /// <summary>Gets the notification type identifier.</summary>
    public required string NotificationType { get; init; }

    /// <summary>
    /// Gets how many attempts have claimed the send, this one included. A send that expired before it was claimed
    /// reports only the earlier attempts.
    /// </summary>
    public required int AttemptCount { get; init; }

    /// <summary>Gets the outcome of the attempt.</summary>
    /// <remarks>
    /// An attempt that gives back a send whose cancellation was asked for reports
    /// <see cref="NotificationChannelSendOutcome.Retrying"/>, while the ledger records the send as
    /// <see cref="NotificationSendStatus.Cancelled"/> and nothing tries it again.
    /// </remarks>
    public required NotificationChannelSendResult Result { get; init; }

    /// <summary>Gets the application record the send is about, when the request named one.</summary>
    public NotificationReference? Reference { get; init; }
}

/// <summary>
/// Composable observer notified of notification dispatch, attempt completion, delivery-status callback, and sweep
/// milestones. Intended for testing harnesses, metrics, and application-side auditing.
/// </summary>
public interface INotificationSendObserver
{
    /// <summary>Called after a notification request has been dispatched.</summary>
    ValueTask OnDispatchedAsync(
        NotificationRequest request,
        NotificationDispatchResult result,
        CancellationToken cancellationToken
    ) => ValueTask.CompletedTask;

    /// <summary>
    /// Called after a send attempt finishes and its outcome has been recorded in the ledger. An attempt that only
    /// postpones the send is not reported.
    /// </summary>
    ValueTask OnAttemptCompletedAsync(NotificationAttemptContext context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    /// <summary>Called after a verified callback updates (or idempotently matches) a send's delivery status.</summary>
    ValueTask OnDeliveryStatusUpdatedAsync(
        NotificationCallbackItemResult result,
        CancellationToken cancellationToken
    ) => ValueTask.CompletedTask;

    /// <summary>Called after a sweep pass completes.</summary>
    ValueTask OnSweepCompletedAsync(NotificationSweepResult result, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
}
