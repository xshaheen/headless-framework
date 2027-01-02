// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Notifications;

/// <summary>
/// Reacts to a failure that says an address or a device should not be used again, for example by deleting a push token
/// or by no longer emailing a recipient. Register the application's one handler with
/// <c>setup.UseDeliveryFailureHandler&lt;THandler&gt;()</c>.
/// </summary>
/// <remarks>
/// The ledger records the failure first and the handler then runs from the queue or as a job, so a process that stops
/// in between loses nothing. It is called at least once for each <see cref="NotificationDeliveryFailureKind"/> of a
/// send, in the send's tenant, and again after a crash or an exception, so make it safe to repeat. When it keeps
/// throwing, it is tried again over several hours and then ends as a failed message or job.
/// </remarks>
public interface INotificationDeliveryFailureHandler
{
    /// <summary>Handles one failure. An exception makes the delivery try again later.</summary>
    /// <param name="failure">The send that failed, and how.</param>
    /// <param name="cancellationToken">Token that is cancelled when the host stops or the attempt runs out of time.</param>
    ValueTask HandleAsync(NotificationDeliveryFailure failure, CancellationToken cancellationToken);
}

/// <summary>
/// One failure handed to <see cref="INotificationDeliveryFailureHandler"/>. It never holds an address or a push token:
/// look them up by the recipient in <see cref="Key"/>.
/// </summary>
public sealed record NotificationDeliveryFailure
{
    /// <summary>Gets the send-ledger row identifier.</summary>
    public required Guid SendId { get; init; }

    /// <summary>Gets the natural key of the send: its tenant, event, channel, and recipient.</summary>
    public required NotificationLedgerKey Key { get; init; }

    /// <summary>Gets what failed.</summary>
    public required NotificationDeliveryFailureKind Kind { get; init; }

    /// <summary>
    /// Gets when it failed. For a bounce or a complaint it is the provider's time, or when the callback arrived if the
    /// provider gave none. For <see cref="NotificationDeliveryFailureKind.UnregisteredToken"/> it is when the attempt
    /// started, before the token was looked up, so a token stored later than this is a new one and must be kept.
    /// When a bounce and a complaint of one send both waited for the sweep, both carry the earlier time.
    /// </summary>
    public required DateTimeOffset OccurredAt { get; init; }

    /// <summary>
    /// Gets the provider's code for this failure, or <see langword="null"/> when it gave none or a later status
    /// replaced it before the handler was called.
    /// </summary>
    public string? FailureCode { get; init; }

    /// <summary>Gets the application record the send is about, when the request named one.</summary>
    public NotificationReference? Reference { get; init; }
}

/// <summary>A failure that says an address or a device should not be used again.</summary>
/// <remarks>
/// The ledger stores several kinds of one send in one number, so each value is a separate bit and must not be
/// renumbered. Consumers switching on this enum should include a <see langword="default"/> branch.
/// </remarks>
#pragma warning disable CA1008 // Every failure has one of these kinds; zero is intentionally invalid so default(T) cannot pass as one.
public enum NotificationDeliveryFailureKind
#pragma warning restore CA1008
{
    /// <summary>
    /// The address does not accept messages and will not later. A bounce the provider calls temporary, such as a full
    /// mailbox, is not one.
    /// </summary>
    HardBounce = 1,

    /// <summary>The recipient reported the message as spam.</summary>
    Complaint = 2,

    /// <summary>The push service no longer knows the device's token, or calls it invalid.</summary>
    UnregisteredToken = 4,
}
