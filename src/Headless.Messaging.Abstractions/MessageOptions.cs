// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// Shared base for outbound message option records. Carries the intent-agnostic metadata fields
/// (identifiers, tenancy, headers, delay, scheduling, callback) that every send path accepts.
/// </summary>
/// <remarks>
/// <para>
/// Bus and queue publisher interfaces accept records derived from this base. Each derived record adds the
/// options its own surface can honor while the invoked publisher verb remains the only lane authority: the
/// autonomous records carry a delivery mode, and the outbox records carry none because reaching the outbox
/// already selects durable capture.
/// </para>
/// <para>
/// This type is a record so middleware can mutate a single property via a <c>with</c> expression
/// (for example, <c>options with { TenantId = "acme" }</c>) without manually copying every other property.
/// Equality is value-based across every scalar property; <see cref="Headers"/> uses structural comparison
/// (key/value sequence with <see cref="StringComparer.Ordinal"/> on keys).
/// </para>
/// </remarks>
public abstract record MessageOptions
{
    /// <summary>
    /// Maximum supported length for <see cref="MessageId"/> when publishing messages that may be stored durably.
    /// </summary>
    public const int MessageIdMaxLength = 200;

    /// <summary>The initial schema version used when a message contract does not specify one.</summary>
    public const string InitialContractVersion = "1";

    /// <summary>Maximum supported message contract version length for durable inbox storage.</summary>
    public const int ContractVersionMaxLength = 100;

    /// <summary>
    /// Maximum supported length for <see cref="TenantId"/> when publishing messages that may be stored durably.
    /// </summary>
    public const int TenantIdMaxLength = 200;

    /// <summary>
    /// Maximum supported length for <see cref="Culture"/> and <see cref="UICulture"/> tags.
    /// </summary>
    public const int CultureMaxLength = 128;

    /// <summary>Gets the relative delay applied before the durably captured message is dispatched.</summary>
    /// <remarks>
    /// A delay requires durable capture: it is honored with <see cref="DeliveryMode.Durable"/>, and rejected
    /// before any side effect when an autonomous send selects <see cref="DeliveryMode.Direct"/>.
    /// </remarks>
    public TimeSpan? Delay { get; init; }

    /// <summary>Gets the absolute UTC instant before which the durably captured message is not dispatched.</summary>
    /// <remarks>
    /// <para>
    /// This is the absolute spelling of <see cref="Delay"/> and carries the same contract: it requires durable
    /// capture, so it is honored with <see cref="DeliveryMode.Durable"/> and rejected when an autonomous send
    /// selects <see cref="DeliveryMode.Direct"/>. Setting both this and <see cref="Delay"/> on the same call is
    /// rejected before any side effect.
    /// </para>
    /// <para>
    /// Eligibility is normalized to UTC with sub-microsecond ticks truncated to match all storage providers.
    /// Timing is <b>not-before</b>: dispatch happens at or after that normalized instant with no upper latency bound.
    /// An instant already in the past is accepted and becomes immediately eligible.
    /// </para>
    /// <para>
    /// This is delivery-eligibility state, not an immutable audit field. Scheduling here carries no key, no
    /// replace, and no tenant scoping — for a keyed, replaceable, or tenant-scoped deadline, schedule a job that
    /// publishes on execution instead.
    /// </para>
    /// </remarks>
    public DateTimeOffset? ScheduledAt { get; init; }

    /// <summary>
    /// Gets the period, measured from the publish call, within which the message must be delivered to its consumer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The publisher's registered <see cref="TimeProvider"/> turns this into an absolute UTC deadline at publish time
    /// and stamps it as the <see cref="Headers.DeliverBy"/> header. Past that instant the message is dropped instead of
    /// delivered, and every drop the framework makes is logged and counted: the outbox relay marks a stored row terminally <c>Failed</c>
    /// with the reason and does not send it, a <see cref="DeliveryMode.Direct"/> send is not handed to the transport,
    /// a consumer commits an arriving delivery without storing or handling it, and a stored inbox row that waited past
    /// the deadline ends <c>Failed</c> without running the consumer. None of these retries or fires the exhausted
    /// callback. The receiver compares against its own clock, so clock skew between hosts shifts the window.
    /// </para>
    /// <para>
    /// Must be positive. A <see cref="Delay"/> or <see cref="ScheduledAt"/> whose due time lands at or after the
    /// deadline is rejected at publish time with <see cref="ArgumentException"/>, because such a message could never be
    /// delivered. RabbitMQ and Azure Service Bus also receive the remaining time as the native per-message TTL, so an
    /// undelivered message expires inside the broker instead of waiting in a queue. The broker discards that message
    /// without the framework seeing it, so a broker expiry is neither logged nor counted, and where the queue
    /// dead-letters expired messages (a RabbitMQ dead-letter exchange, or Service Bus dead-lettering on expiration) it
    /// lands in the dead-letter queue rather than disappearing.
    /// </para>
    /// <para>
    /// A request ignores this value, including one publish middleware sets: its own timeout is its deadline.
    /// </para>
    /// </remarks>
    public TimeSpan? DeliverWithin { get; init; }

    /// <summary>Gets the explicit message contract schema version override.</summary>
    public string? ContractVersion { get; init; }

    /// <summary>
    /// Optional logical key that groups related messages, such as an order id. A destination with a native mapping
    /// hands it to the broker, which partitions by it; any other carries it as the
    /// <see cref="Headers.RoutingAffinityKey"/> header.
    /// </summary>
    /// <remarks>
    /// The destination must be registered. The key must not be blank or hold a control character, and where the
    /// destination has a native mapping it must also fit the broker's limits. On its own the key promises neither
    /// FIFO nor exclusive handling: a consumer tuned <c>Sequential()</c> handles the messages that share a key one at
    /// a time, in the order one host admitted them.
    /// </remarks>
    public string? RoutingAffinityKey { get; init; }

    /// <summary>
    /// Gets custom application headers. Reserved messaging headers are rejected, and header names/values
    /// cannot contain control characters.
    /// </summary>
    public IDictionary<string, string?>? Headers { get; init; }

    /// <summary>
    /// Gets the explicit logical message identifier override.
    /// </summary>
    /// <remarks>
    /// Durable outbox providers store this value in 200-character columns, so values longer than
    /// <see cref="MessageIdMaxLength"/> are rejected before persistence.
    /// </remarks>
    public string? MessageId { get; init; }

    /// <summary>
    /// Gets the explicit correlation identifier override.
    /// </summary>
    public string? CorrelationId { get; init; }

    /// <summary>Gets the identifier of the message that directly caused this message.</summary>
    public string? CausationId { get; init; }

    /// <summary>Suppresses ambient correlation, causation, tenant, and culture defaults when forwarding a captured business snapshot.</summary>
    /// <remarks>
    /// Defaults to false. Contract resolution and diagnostic trace propagation are unchanged.
    /// Required tenancy still rejects a missing explicit tenant; suppression never bypasses tenant enforcement.
    /// </remarks>
    public bool SuppressAmbientBusinessContext { get; init; }

    /// <summary>
    /// Marks a system message, such as a cache invalidation or a change announcement, that may publish without a tenant
    /// when required tenancy is enabled.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults to <see langword="false"/>. With required tenancy (<c>RequireTenantOnPublish()</c>), a publish that resolves
    /// no explicit or ambient tenant is rejected with <c>MissingTenantContextException</c>; a system message publishes
    /// with no tenant header instead. The framework sets this on its own host-level messages so they keep working from
    /// host scope: hybrid cache invalidations, distributed lock release signals, notification sends with no tenant, and
    /// the feature, setting, permission, and permission-definition change announcements.
    /// </para>
    /// <para>
    /// The flag only waives the missing-tenant rejection. It never removes a tenant: an explicit <see cref="TenantId"/>
    /// or a propagated ambient tenant is still stamped and validated, and a publish that sets
    /// <see cref="SuppressAmbientBusinessContext"/> while an ambient tenant exists is still rejected, so code running for
    /// a tenant cannot publish into host scope by setting it. Leave it unset on application messages; required tenancy
    /// exists to catch a publish that forgot its tenant.
    /// </para>
    /// </remarks>
    public bool IsSystemMessage { get; init; }

    // A host-level message that still does work for a person, such as a notification send, needs the publisher's culture.
    // The publish pipeline decides the capture, so MessagingOptions.PropagateCulture still turns it off.
    internal bool KeepsAmbientCulture { get; init; }

    /// <summary>
    /// Gets the explicit correlation sequence override.
    /// </summary>
    public int? CorrelationSequence { get; init; }

    /// <summary>
    /// Gets the callback message name override used for response messages.
    /// </summary>
    public string? CallbackName { get; init; }

    // The declared contract when it differs from the publish call's type argument, as for a callback response; a handle
    // rather than a Type so the publish pipeline can build the declared type's typed context without reflection.
    internal MessageTypeHandle? MessageType { get; init; }

    // Only the EF outbox bridge can promise that the save pipeline retains this occurrence for transaction replay.
    internal bool IsRetainedForTransactionReplay { get; init; }

    /// <summary>
    /// Gets the explicit multi-tenancy identifier for this message.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When set, the publish pipeline stamps the value into the <c>Headers.TenantId</c> wire header.
    /// When <see langword="null"/>, configured tenant propagation or required-tenancy resolution may use the
    /// ambient tenant unless <see cref="SuppressAmbientBusinessContext"/> is enabled. Without a resolved tenant,
    /// no header is written; required tenancy rejects the publish instead unless <see cref="IsSystemMessage"/> is set.
    /// </para>
    /// <para>
    /// The publish pipeline enforces a strict 4-case integrity policy. A raw write to
    /// <c>Headers.TenantId</c> through <see cref="Headers"/> without setting this typed property
    /// is rejected with <see cref="InvalidOperationException"/>. If the typed property and a matching
    /// raw header are both set, the publish is accepted as a no-op reconciliation; if they disagree,
    /// the publish is rejected.
    /// </para>
    /// <para>
    /// Values longer than <see cref="TenantIdMaxLength"/> or whitespace-only values are rejected at publish time.
    /// Charset sanitization (URL/SQL/log safety) is the consumer application's responsibility.
    /// </para>
    /// </remarks>
    public string? TenantId { get; init; }

    /// <summary>
    /// Gets the explicit formatting culture tag (<c>CultureInfo.CurrentCulture</c>) for this message, such as
    /// <c>"en-US"</c> or <c>"ar-EG"</c>.
    /// </summary>
    /// <remarks>
    /// When set with <see cref="UICulture"/> omitted, both <c>Headers.Culture</c> and <c>Headers.UICulture</c> are
    /// stamped with this value (matching <c>CultureHelper.Use(culture, uiCulture: null)</c>). When both are
    /// <see langword="null"/>, ambient culture propagation captures the current thread's cultures unless disabled
    /// via <c>MessagingOptions.PropagateCulture</c>, <see cref="SuppressAmbientBusinessContext"/>, or
    /// <see cref="IsSystemMessage"/>.
    /// </remarks>
    public string? Culture { get; init; }

    /// <summary>
    /// Gets the explicit UI culture tag (<c>CultureInfo.CurrentUICulture</c>) for this message, such as
    /// <c>"ar-EG"</c>.
    /// </summary>
    /// <remarks>
    /// Set alongside <see cref="Culture"/> when formatting and UI localization differ (for example, <c>"en-US"</c>
    /// numbers with <c>"ar-EG"</c> text). When set alone with <see cref="Culture"/> omitted, the formatting culture
    /// still follows ambient capture when enabled.
    /// </remarks>
    public string? UICulture { get; init; }

    /// <summary>
    /// Determines whether the specified <see cref="MessageOptions"/> equals this instance
    /// using value semantics across every scalar field plus structural comparison on <see cref="Headers"/>.
    /// </summary>
    public virtual bool Equals(MessageOptions? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other.GetType() != GetType())
        {
            return false;
        }

        return Nullable.Equals(Delay, other.Delay)
            && Nullable.Equals(ScheduledAt, other.ScheduledAt)
            && Nullable.Equals(DeliverWithin, other.DeliverWithin)
            && string.Equals(ContractVersion, other.ContractVersion, StringComparison.Ordinal)
            && string.Equals(RoutingAffinityKey, other.RoutingAffinityKey, StringComparison.Ordinal)
            && string.Equals(MessageId, other.MessageId, StringComparison.Ordinal)
            && string.Equals(CorrelationId, other.CorrelationId, StringComparison.Ordinal)
            && string.Equals(CausationId, other.CausationId, StringComparison.Ordinal)
            && SuppressAmbientBusinessContext == other.SuppressAmbientBusinessContext
            && IsSystemMessage == other.IsSystemMessage
            && KeepsAmbientCulture == other.KeepsAmbientCulture
            && IsRetainedForTransactionReplay == other.IsRetainedForTransactionReplay
            && CorrelationSequence == other.CorrelationSequence
            // MessageType is internal-init and participates in equality so internally-produced options carrying a
            // captured response type are not silently treated as equal to otherwise-identical options (prevents
            // type-header loss in equality/cache contexts). External callers always have it null, so it is a no-op.
            && MessageType == other.MessageType
            && string.Equals(CallbackName, other.CallbackName, StringComparison.Ordinal)
            && string.Equals(TenantId, other.TenantId, StringComparison.Ordinal)
            && string.Equals(Culture, other.Culture, StringComparison.Ordinal)
            && string.Equals(UICulture, other.UICulture, StringComparison.Ordinal)
            && HeadersEqual(Headers, other.Headers);
    }

    /// <summary>Returns the hash code for this instance using structural <see cref="Headers"/> hashing.</summary>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Delay);
        hash.Add(ScheduledAt);
        hash.Add(DeliverWithin);
        hash.Add(ContractVersion, StringComparer.Ordinal);
        hash.Add(RoutingAffinityKey, StringComparer.Ordinal);
        hash.Add(MessageId, StringComparer.Ordinal);
        hash.Add(CorrelationId, StringComparer.Ordinal);
        hash.Add(CausationId, StringComparer.Ordinal);
        hash.Add(SuppressAmbientBusinessContext);
        hash.Add(IsSystemMessage);
        hash.Add(KeepsAmbientCulture);
        hash.Add(IsRetainedForTransactionReplay);
        hash.Add(CorrelationSequence);
        // MessageType is internal-init and participates in equality so internally-produced options carrying a
        // captured response type are not silently treated as equal to otherwise-identical options (prevents
        // type-header loss in equality/cache contexts). External callers always have it null, so it is a no-op.
        hash.Add(MessageType);
        hash.Add(CallbackName, StringComparer.Ordinal);
        hash.Add(TenantId, StringComparer.Ordinal);
        hash.Add(Culture, StringComparer.Ordinal);
        hash.Add(UICulture, StringComparer.Ordinal);

        if (Headers is not null)
        {
            foreach (var kvp in Headers.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                hash.Add(kvp.Key, StringComparer.Ordinal);
                hash.Add(kvp.Value, StringComparer.Ordinal);
            }
        }

        return hash.ToHashCode();
    }

    /// <summary>Compares two header sets by exact key and value, whatever comparer or order each one has.</summary>
    internal static bool HeadersEqual(IDictionary<string, string?>? left, IDictionary<string, string?>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        var leftHeaders = left.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray();
        var rightHeaders = right.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray();

        for (var i = 0; i < leftHeaders.Length; i++)
        {
            var leftKvp = leftHeaders[i];
            var rightKvp = rightHeaders[i];

            if (
                !string.Equals(leftKvp.Key, rightKvp.Key, StringComparison.Ordinal)
                || !string.Equals(leftKvp.Value, rightKvp.Value, StringComparison.Ordinal)
            )
            {
                return false;
            }
        }

        return true;
    }
}
