// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;

namespace Headless.Notifications;

/// <summary>
/// Application-supplied lookup that turns a stored recipient identifier into an address at send time. The send
/// ledger and the delivery queue hold identifiers only, so an address the application changes or erases between
/// dispatch and send is never used.
/// </summary>
/// <remarks>
/// Optional: without a resolver, <see cref="INotificationRenderer"/> supplies the address in the payload it returns.
/// </remarks>
public interface INotificationRecipientResolver
{
    /// <summary>Resolves where to deliver the send described by <paramref name="context"/>.</summary>
    /// <param name="context">The send and its recipient.</param>
    /// <param name="cancellationToken">Token used to cancel the lookup.</param>
    /// <returns>
    /// The recipient's destination, or <see langword="null"/> when the recipient no longer exists, which ends the
    /// send as <see cref="NotificationSendStatus.Denied"/>. An exception is retried, because nothing was sent yet.
    /// </returns>
    ValueTask<NotificationDestination?> ResolveAsync(
        NotificationRecipientContext context,
        CancellationToken cancellationToken
    );
}

/// <summary>Context handed to <see cref="INotificationRecipientResolver"/> at send time.</summary>
public sealed record NotificationRecipientContext
{
    /// <summary>Gets the send-ledger row identifier.</summary>
    public required Guid SendId { get; init; }

    /// <summary>Gets the tenant identifier, or <see langword="null"/> for host scope.</summary>
    public string? TenantId { get; init; }

    /// <summary>Gets the logical event identifier.</summary>
    public required string EventId { get; init; }

    /// <summary>Gets the notification type identifier.</summary>
    public required string NotificationType { get; init; }

    /// <summary>Gets the channel identifier being sent, so a resolver can load only the address it needs.</summary>
    public required string Channel { get; init; }

    /// <summary>Gets the recipient kind (for example <c>user</c> or <c>contact</c>).</summary>
    public required string RecipientKind { get; init; }

    /// <summary>Gets the recipient identifier within <see cref="RecipientKind"/>.</summary>
    public required string RecipientId { get; init; }

    /// <summary>Gets the application record the send is about, when the request named one.</summary>
    public NotificationReference? Reference { get; init; }
}

/// <summary>Where to deliver one notification. Held in memory during the send and never stored.</summary>
public sealed record NotificationDestination
{
    /// <summary>Gets the email address for the <see cref="NotificationChannels.Email"/> channel.</summary>
    public string? Email { get; init; }

    /// <summary>Gets the recipient's display name.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Gets the SMS destination for the <see cref="NotificationChannels.Sms"/> channel.</summary>
    public SmsRequestDestination? Phone { get; init; }

    /// <summary>Gets the push client identifier (device token or Web Push subscription JSON).</summary>
    public string? PushToken { get; init; }
}
