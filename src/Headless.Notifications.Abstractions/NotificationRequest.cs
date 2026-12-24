// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;

namespace Headless.Notifications;

/// <summary>Describes one logical notification event to fan out across recipients and channels.</summary>
[PublicAPI]
public sealed record NotificationRequest
{
    /// <summary>
    /// Gets the caller-supplied stable event identifier that deduplicates every
    /// <c>(tenant, event, channel, recipient_kind, recipient_id)</c> send in the ledger.
    /// </summary>
    public required string EventId { get; init; }

    /// <summary>Gets the logical notification type (for example <c>orders.shipped</c> or <c>auth.otp</c>).</summary>
    public required string NotificationType { get; init; }

    /// <summary>Gets the template code passed to <see cref="INotificationRenderer"/> at send time.</summary>
    public required string TemplateCode { get; init; }

    /// <summary>Gets the recipients to notify.</summary>
    public required IReadOnlyList<NotificationRecipient> Recipients { get; init; }

    /// <summary>
    /// Gets the optional candidate channels to evaluate. When <see langword="null"/> or empty, the configured
    /// <see cref="INotificationChannelPolicy"/> determines the candidate channels from the recipient.
    /// </summary>
    public IReadOnlyList<string>? Channels { get; init; }

    /// <summary>
    /// Gets optional typed template parameters serialized at dispatch time and passed to
    /// <see cref="INotificationRenderer"/> at send time. Never place secrets (OTPs, reset tokens) here when they
    /// should not be stored in the messaging outbox; pass a reference and resolve them at send time instead.
    /// </summary>
    public object? Parameters { get; init; }

    /// <summary>
    /// Gets an optional BCP-47 culture override (for example <c>ar-EG</c> or <c>en-US</c>) that wins over both
    /// recipient locale resolution and ambient culture.
    /// </summary>
    public string? Locale { get; init; }

    /// <summary>
    /// Gets a value indicating whether this notification is critical and bypasses recipient channel preferences in
    /// the default preference merge.
    /// </summary>
    public bool IsCritical { get; init; }

    /// <summary>
    /// Gets an optional tenant override. When <see langword="null"/>, the current tenant from <c>ICurrentTenant</c>
    /// applies (host scope when absent).
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>Gets an optional correlation identifier propagated onto enqueued delivery messages.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Gets an optional expiration instant after which unsent deliveries are marked failed instead of being sent.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Gets optional application-specific metadata passed to policy evaluation and rendering.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>The natural unique key of a single send-ledger row.</summary>
[PublicAPI]
public sealed record NotificationLedgerKey
{
    /// <summary>Gets the normalized tenant identifier (empty string for host scope).</summary>
    public required string TenantId { get; init; }

    /// <summary>Gets the logical notification event identifier.</summary>
    public required string EventId { get; init; }

    /// <summary>Gets the target channel identifier.</summary>
    public required string Channel { get; init; }

    /// <summary>Gets the recipient kind (for example <c>user</c> or <c>contact</c>).</summary>
    public required string RecipientKind { get; init; }

    /// <summary>Gets the recipient identifier within <see cref="RecipientKind"/>.</summary>
    public required string RecipientId { get; init; }
}

/// <summary>Describes one recipient of a logical notification.</summary>
[PublicAPI]
public sealed record NotificationRecipient
{
    /// <summary>Gets the recipient kind (for example <c>user</c>, <c>customer</c>, or <c>device</c>).</summary>
    public required string Kind { get; init; }

    /// <summary>Gets the unique identifier of the recipient within <see cref="Kind"/>.</summary>
    public required string Id { get; init; }

    /// <summary>Gets the recipient's optional preferred locale tag (for example <c>en-US</c> or <c>ar-EG</c>).</summary>
    public string? Locale { get; init; }

    /// <summary>Gets the recipient's optional email address for the <see cref="NotificationChannels.Email"/> channel.</summary>
    public string? Email { get; init; }

    /// <summary>Gets the recipient's optional display name.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Gets the recipient's optional SMS destination for the <see cref="NotificationChannels.Sms"/> channel.</summary>
    public SmsRequestDestination? Phone { get; init; }

    /// <summary>Gets the recipient's optional push client identifier (device token or Web Push subscription JSON).</summary>
    public string? PushToken { get; init; }

    /// <summary>Gets optional application-specific routing attributes.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>Describes what dispatch did for one <c>(recipient, channel)</c> pair.</summary>
[PublicAPI]
#pragma warning disable CA1008 // Every dispatched pair yields one of these three outcomes; zero is intentionally invalid so default(T) cannot pass as Enqueued.
public enum NotificationDispatchOutcome
#pragma warning restore CA1008
{
    /// <summary>A new <see cref="NotificationSendStatus.Pending"/> ledger row was created and a delivery message enqueued.</summary>
    Enqueued = 1,

    /// <summary>The channel policy denied delivery and recorded a <see cref="NotificationSendStatus.Denied"/> ledger row.</summary>
    Denied = 2,

    /// <summary>A ledger row already existed for this key; no new row was inserted and no message was enqueued.</summary>
    Duplicate = 3,
}

/// <summary>The dispatch outcome of one recipient and channel.</summary>
[PublicAPI]
public sealed record NotificationDispatchEntry
{
    /// <summary>Gets the send-ledger row identifier, or <see langword="null"/> when deduplicated without a lookup.</summary>
    public Guid? SendId { get; init; }

    /// <summary>Gets the channel identifier.</summary>
    public required string Channel { get; init; }

    /// <summary>Gets the recipient kind.</summary>
    public required string RecipientKind { get; init; }

    /// <summary>Gets the recipient identifier.</summary>
    public required string RecipientId { get; init; }

    /// <summary>Gets the dispatch outcome for this entry.</summary>
    public required NotificationDispatchOutcome Outcome { get; init; }

    /// <summary>Gets the denial reason when <see cref="Outcome"/> is <see cref="NotificationDispatchOutcome.Denied"/>.</summary>
    public string? DenialReason { get; init; }

    /// <summary>Gets the generated callback token when <see cref="Outcome"/> is <see cref="NotificationDispatchOutcome.Enqueued"/>.</summary>
    public string? CallbackToken { get; init; }

    /// <summary>Gets the resolved BCP-47 locale tag recorded for this send, when resolved at dispatch time.</summary>
    public string? Locale { get; init; }
}

/// <summary>The aggregate result of dispatching a <see cref="NotificationRequest"/>.</summary>
[PublicAPI]
public sealed record NotificationDispatchResult
{
    /// <summary>Gets the logical event identifier.</summary>
    public required string EventId { get; init; }

    /// <summary>Gets the per-recipient, per-channel dispatch entries.</summary>
    public required IReadOnlyList<NotificationDispatchEntry> Entries { get; init; }
}
