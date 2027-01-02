// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Notifications;

/// <summary>The lifecycle status of a single send attempt row in the notification ledger.</summary>
/// <remarks>
/// Explicit numeric values are persisted in storage and must not be renumbered. Consumers switching on this enum
/// should include a <see langword="default"/> branch.
/// </remarks>
public enum NotificationSendStatus
{
    /// <summary>Committed to the ledger before any provider call; awaiting execution.</summary>
    Pending = 0,

    /// <summary>The provider accepted the notification for delivery.</summary>
    Sent = 1,

    /// <summary>
    /// A pre-send or explicitly retryable rejection occurred and the send has not exhausted its retry budget; safe
    /// to attempt again.
    /// </summary>
    Retrying = 2,

    /// <summary>
    /// Terminal failure: permanent provider rejection, invalid recipient/token, exhausted retry budget, or abandoned
    /// before reaching a provider. Never retried automatically.
    /// </summary>
    Failed = 3,

    /// <summary>
    /// Ambiguous outcome: a timeout, cancellation, or worker crash occurred after the send attempt started, so the
    /// request may have reached the provider. Never retried automatically.
    /// </summary>
    Unknown = 4,

    /// <summary>
    /// The channel policy denied delivery, or the send was stopped before the provider call because the recipient or
    /// its destination was gone; see <c>DenialReason</c>.
    /// </summary>
    Denied = 5,

    /// <summary>
    /// The application cancelled the send before the provider call, through
    /// <see cref="INotificationDispatcher.CancelAsync"/> or <c>unit.Notifications.CancelAsync</c>.
    /// </summary>
    Cancelled = 6,
}

/// <summary>The monotonic delivery status reported by provider callbacks.</summary>
/// <remarks>
/// Numeric values define the forward-only progression order: a callback moves <c>DeliveryStatus</c> only when the
/// incoming value is strictly greater than the stored value. Repeated or out-of-order callbacks are accepted without
/// error and leave the stored status intact.
/// </remarks>
public enum NotificationDeliveryStatus
{
    /// <summary>No delivery-status callback has been recorded yet.</summary>
    None = 0,

    /// <summary>The provider queued the message for downstream transmission.</summary>
    Queued = 10,

    /// <summary>The provider transmitted the message to the carrier, mail server, or push gateway.</summary>
    Sent = 20,

    /// <summary>The provider confirmed delivery to the recipient or device.</summary>
    Delivered = 30,

    /// <summary>The recipient opened or read the message.</summary>
    Opened = 40,

    /// <summary>The recipient clicked a link in the message.</summary>
    Clicked = 50,

    /// <summary>Delivery failed or was reported undelivered by the provider.</summary>
    Failed = 60,

    /// <summary>The message bounced.</summary>
    Bounced = 70,

    /// <summary>The recipient filed a spam or abuse complaint.</summary>
    Complained = 80,
}

/// <summary>Pure transition rules for <see cref="NotificationDeliveryStatus"/>.</summary>
public static class NotificationDeliveryStatusRules
{
    /// <summary>
    /// Returns <see langword="true"/> when transitioning from <paramref name="current"/> to <paramref name="next"/>
    /// moves the delivery status strictly forward.
    /// </summary>
    public static bool CanAdvance(NotificationDeliveryStatus current, NotificationDeliveryStatus next)
    {
        return (short)next > (short)current;
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="status"/> is a terminal send state.</summary>
    public static bool IsTerminalSendStatus(NotificationSendStatus status)
    {
        return status
            is NotificationSendStatus.Sent
                or NotificationSendStatus.Failed
                or NotificationSendStatus.Unknown
                or NotificationSendStatus.Denied
                or NotificationSendStatus.Cancelled;
    }
}
