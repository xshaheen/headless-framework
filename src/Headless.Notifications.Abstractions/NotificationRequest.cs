// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Notifications;

/// <summary>Describes one logical notification event to fan out across recipients and channels.</summary>
/// <remarks>
/// Carries identifiers only. Dispatch stores no address and no template data: the application loads both at send
/// time, from <see cref="EventId"/> and the recipient identifier, in its <see cref="INotificationRecipientResolver"/>
/// and <see cref="INotificationRenderer"/>.
/// </remarks>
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
    /// Gets the candidate channels to evaluate. When <see langword="null"/> or empty, a custom
    /// <see cref="INotificationChannelPolicy"/> chooses them; the default policy requires at least one.
    /// </summary>
    public IReadOnlyList<string>? Channels { get; init; }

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

    /// <summary>
    /// Gets the application record this notification is about, such as an order or a receipt. It is stored on every send
    /// and is a <see cref="NotificationLedgerQuery"/> filter, so all sends for one record, resends included, can be
    /// listed together.
    /// </summary>
    public NotificationReference? Reference { get; init; }

    /// <summary>Gets an optional correlation identifier propagated onto the enqueued deliveries.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Gets the earliest time the sends may go out. <see langword="null"/>, or a time that has passed, means as soon as
    /// possible. It must be before <see cref="ExpiresAt"/>. The channel policy can move a send later, never earlier.
    /// </summary>
    public DateTimeOffset? SendAt { get; init; }

    /// <summary>
    /// Gets an optional expiration instant after which unsent deliveries are marked failed instead of being sent. A send
    /// that the channel policy postpones to this instant or past it is <see cref="NotificationSendStatus.Denied"/> with
    /// the reason <c>postponed_past_expiry</c>.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>
    /// Gets optional application-specific metadata passed to the dispatch-time policy and to
    /// <see cref="INotificationSendObserver"/>. It is not stored and is absent at send time.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>The natural unique key of a single send-ledger row.</summary>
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

/// <summary>Identifies one recipient of a logical notification. The address is resolved at send time.</summary>
public sealed record NotificationRecipient
{
    /// <summary>Gets the recipient kind (for example <c>user</c>, <c>customer</c>, or <c>device</c>).</summary>
    public required string Kind { get; init; }

    /// <summary>Gets the unique identifier of the recipient within <see cref="Kind"/>.</summary>
    public required string Id { get; init; }

    /// <summary>Gets the recipient's optional preferred locale tag (for example <c>en-US</c> or <c>ar-EG</c>).</summary>
    public string? Locale { get; init; }

    /// <summary>
    /// Gets optional application-specific attributes for the dispatch-time policy and locale resolver. They are not
    /// stored and are absent at send time.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>Describes what dispatch did for one <c>(recipient, channel)</c> pair.</summary>
// Zero stays invalid, so default(T) cannot pass as Enqueued.
public enum NotificationDispatchOutcome
{
    /// <summary>A new <see cref="NotificationSendStatus.Pending"/> ledger row was created and its delivery enqueued.</summary>
    Enqueued = 1,

    /// <summary>The channel policy denied delivery and recorded a <see cref="NotificationSendStatus.Denied"/> ledger row.</summary>
    Denied = 2,

    /// <summary>A ledger row already existed for this key; no new row was inserted and nothing was enqueued.</summary>
    Duplicate = 3,
}

/// <summary>The dispatch outcome of one recipient and channel.</summary>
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
public sealed record NotificationDispatchResult
{
    /// <summary>Gets the logical event identifier.</summary>
    public required string EventId { get; init; }

    /// <summary>Gets the per-recipient, per-channel dispatch entries.</summary>
    public required IReadOnlyList<NotificationDispatchEntry> Entries { get; init; }
}
