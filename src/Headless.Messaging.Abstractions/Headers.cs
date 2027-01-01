// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// Defines the standard header names used in messaging.
/// These headers carry metadata and system information that controls message routing, tracking, and processing.
/// </summary>
public static class Headers
{
    /// <summary>
    /// Unique identifier for the message.
    /// Can be set explicitly when publishing a message, or automatically assigned by the framework.
    /// This ID is used to track and correlate messages throughout their lifecycle.
    /// Value: "headless-msg-id"
    /// </summary>
    public const string MessageId = "headless-msg-id";

    /// <summary>
    /// The message name that identifies what kind of message this is.
    /// Used for routing to the correct subscribers.
    /// Value: "headless-msg-name"
    /// </summary>
    public const string MessageName = "headless-msg-name";

    /// <summary>
    /// Schema version of the logical message contract. This is independent from consumer identity and inbox generation.
    /// Value: "headless-contract-version"
    /// </summary>
    public const string ContractVersion = "headless-contract-version";

    /// <summary>Reserved provider-neutral routing key; use MessageOptions.RoutingAffinityKey when publishing.</summary>
    public const string RoutingAffinityKey = "headless-routing-affinity-key";

    /// <summary>
    /// The identity of the consumer that received this message. Stamped on receipt from the consumer the delivery
    /// was routed to, so a value set by the publisher is always replaced.
    /// Value: "headless-msg-consumer-identity"
    /// </summary>
    public const string ConsumerIdentity = "headless-msg-consumer-identity";

    /// <summary>
    /// The .NET type name of the message value/payload.
    /// Used during deserialization to reconstruct the original object type.
    /// Value: "headless-msg-type"
    /// </summary>
    public const string Type = "headless-msg-type";

    /// <summary>
    /// Correlation ID for linking related messages in a message flow or saga pattern.
    /// Allows tracing a chain of messages across different message names and services.
    /// Value: "headless-corr-id"
    /// </summary>
    public const string CorrelationId = "headless-corr-id";

    /// <summary>
    /// Identifier of the message that directly caused this message to be published.
    /// Value: "headless-causation-id"
    /// </summary>
    public const string CausationId = "headless-causation-id";

    /// <summary>
    /// Sequence number for ordering correlated messages.
    /// Indicates the position of this message in a correlated sequence.
    /// Value: "headless-corr-seq"
    /// </summary>
    public const string CorrelationSequence = "headless-corr-seq";

    /// <summary>
    /// Name of the subscriber callback handler that should process the response to this message.
    /// Used in request-response patterns where a subscriber needs to send a reply.
    /// Value: "headless-callback-name"
    /// </summary>
    public const string CallbackName = "headless-callback-name";

    /// <summary>
    /// Multi-tenancy identifier for the message, populated from <see cref="MessageOptions.TenantId"/> at publish time
    /// and exposed on <c>ConsumeContext&lt;TMessage&gt;.TenantId</c> at consume time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The publish pipeline enforces a strict 4-case integrity policy: a raw write to this key
    /// without a typed property is rejected with <see cref="InvalidOperationException"/>; a raw write
    /// that disagrees with the typed property is also rejected; a raw write that matches the typed
    /// property is accepted. Use <see cref="MessageOptions.TenantId"/> as the source of truth.
    /// </para>
    /// <para>
    /// Consume-side values are untrusted wire data. The framework does not sanitize the value's
    /// charset; consuming applications must validate it before use in URLs, SQL columns, log lines,
    /// OpenTelemetry tags, or any other sensitive sink.
    /// </para>
    /// <para>Value: "headless-tenant-id".</para>
    /// </remarks>
    public const string TenantId = "headless-tenant-id";

    /// <summary>
    /// Formatting culture tag (<see cref="System.Globalization.CultureInfo.CurrentCulture"/>) carried with the message,
    /// populated from <see cref="MessageOptions.Culture"/> or captured from the ambient culture at publish time, and
    /// restored around consumers and exposed on <c>ConsumeContext.Culture</c>.
    /// </summary>
    /// <remarks>
    /// This header is framework-owned and cannot be set through raw custom headers; use
    /// <see cref="MessageOptions.Culture"/> or <c>WithCulture(...)</c>.
    /// <para>Value: "headless-culture".</para>
    /// </remarks>
    public const string Culture = "headless-culture";

    /// <summary>
    /// UI culture tag (<see cref="System.Globalization.CultureInfo.CurrentUICulture"/>) carried with the message,
    /// populated from <see cref="MessageOptions.UICulture"/> or captured from the ambient UI culture at publish time,
    /// and restored around consumers and exposed on <c>ConsumeContext.UICulture</c>.
    /// </summary>
    /// <remarks>
    /// This header is framework-owned and cannot be set through raw custom headers; use
    /// <see cref="MessageOptions.UICulture"/> or <c>WithCulture(...)</c>.
    /// <para>Value: "headless-ui-culture".</para>
    /// </remarks>
    public const string UICulture = "headless-ui-culture";

    /// <summary>
    /// The native address the delivery arrived on, such as the NATS subject or the Kafka topic. The consumer client
    /// sets it on receipt and overwrites any value that came over the wire, so a producer cannot choose it.
    /// </summary>
    /// <remarks>
    /// Read it through <c>ConsumeContext.TransportAddress</c>. It is stored with the received message, so a retry from
    /// storage sees the address of the original delivery. Publishing rejects it as a reserved header.
    /// <para>Value: "headless-transport-address".</para>
    /// </remarks>
    public const string TransportAddress = "headless-transport-address";

    /// <summary>
    /// Identifier of the application instance that executed or is executing the message.
    /// Useful in distributed systems to track which instance processed a message.
    /// Value: "headless-exec-instance-id"
    /// </summary>
    public const string ExecutionInstanceId = "headless-exec-instance-id";

    /// <summary>
    /// Timestamp indicating when the message was sent/published, in UTC ISO 8601 format.
    /// Value: "headless-sent-time"
    /// </summary>
    public const string SentTime = "headless-sent-time";

    /// <summary>
    /// Timestamp indicating when a delayed message should be published, in UTC ISO 8601 format.
    /// This header is only present for messages scheduled for delayed delivery.
    /// Value: "headless-delay-time"
    /// </summary>
    public const string DelayTime = "headless-delay-time";

    /// <summary>
    /// Absolute UTC instant, in ISO 8601 format, after which the message is dropped instead of delivered: the
    /// publisher derives it from <see cref="MessageOptions.DeliverWithin"/> at publish time, the outbox relay marks a
    /// row past it terminally failed without sending, and a consumer commits a delivery past it without running its
    /// handler. The receiver checks it against its own clock. This header is framework-owned and cannot be overridden.
    /// Value: "headless-deliver-by"
    /// </summary>
    public const string DeliverBy = "headless-deliver-by";

    /// <summary>
    /// Delivery mode requested by the caller before coordination resolution.
    /// Values are stable <see cref="DeliveryMode"/> names. This header is framework-owned and cannot be overridden.
    /// Value: "headless-delivery-requested"
    /// </summary>
    public const string RequestedDeliveryMode = "headless-delivery-requested";

    /// <summary>
    /// Delivery mode selected by the framework after coordination resolution.
    /// Values are stable <see cref="DeliveryMode"/> names. This header is framework-owned and cannot be overridden.
    /// Value: "headless-delivery-resolved"
    /// </summary>
    public const string ResolvedDeliveryMode = "headless-delivery-resolved";

    /// <summary>
    /// Whether the framework wrote this message inside the caller's unit-of-work transaction, so that it is
    /// discarded when that transaction rolls back. Values are the lowercase literals <c>"true"</c> and
    /// <c>"false"</c>. An absent header means the question was never recorded, not <c>"false"</c>.
    /// This header is framework-owned and cannot be overridden.
    /// Value: "headless-delivery-enlisted"
    /// </summary>
    public const string DeliveryEnlisted = "headless-delivery-enlisted";

    /// <summary>
    /// Exception information if the message processing failed.
    /// Contains the exception type name and message formatted as "ExceptionTypeName-->ExceptionMessage".
    /// Value: "headless-exception"
    /// </summary>
    public const string Exception = "headless-exception";

    /// <summary>
    /// W3C Trace Context parent trace ID for distributed tracing and OpenTelemetry integration.
    /// Enables correlation of messages with the broader application trace.
    /// Value: "traceparent"
    /// </summary>
    public const string TraceParent = "traceparent";

    /// <summary>
    /// The publish intent of the message, stamped by the framework at publish time.
    /// Value is the stable legacy wire representation of <see cref="MessageLane"/> (<c>"Bus"</c> or <c>"Queue"</c>).
    /// On the consume side the framework rejects unknown values before dispatch and warns when a recognized
    /// value disagrees with the registered consumer lane. The registration-owned lane remains authoritative.
    /// Value: "headless-intent"
    /// </summary>
    public const string Intent = "headless-intent";

    /// <summary>
    /// Framework-generated identifier that correlates a request with its reply. Each request gets a new value, so it is
    /// not the message identifier or the correlation identifier, which callers and middleware can set. This header is
    /// framework-owned and cannot be overridden.
    /// Value: "headless-request-id"
    /// </summary>
    public const string RequestId = "headless-request-id";

    /// <summary>
    /// Opaque reply address of the process that sent a request. Only the sending process listens on it, and a
    /// responder writes only to an address inside the transport's reserved reply namespace. This header is
    /// framework-owned and cannot be overridden.
    /// Value: "headless-reply-to"
    /// </summary>
    public const string ReplyTo = "headless-reply-to";

    /// <summary>
    /// Absolute UTC instant, in ISO 8601 format, after which the responder neither starts nor replies to the request.
    /// The responder checks it against its own clock. This header is framework-owned and cannot be overridden.
    /// Value: "headless-request-deadline"
    /// </summary>
    public const string RequestDeadline = "headless-request-deadline";

    /// <summary>
    /// The <see cref="RequestId"/> of the request a reply answers. A reply carries its response contract in
    /// <see cref="MessageName"/> and <see cref="ContractVersion"/>. This header is framework-owned and cannot be
    /// overridden.
    /// Value: "headless-in-reply-to"
    /// </summary>
    public const string InReplyTo = "headless-in-reply-to";

    /// <summary>
    /// Outcome a reply reports: <c>"ok"</c> when the body is the response, <c>"error"</c> when it is the error the
    /// responder returned, or <c>"fault"</c> when it describes a failure with a <c>RequestFaultCodes</c> code. This
    /// header is framework-owned and cannot be overridden.
    /// Value: "headless-reply-status"
    /// </summary>
    public const string ReplyStatus = "headless-reply-status";

    /// <summary>
    /// The claim-check reference of a message whose body was moved to blob storage because it exceeded its contract's
    /// threshold: the body's location, byte length, and SHA-256. A message carrying it has a placeholder body, and the
    /// consumer reads the real body from the location before deserializing it. This header is framework-owned: a
    /// publisher cannot set it and receive middleware cannot change or remove it.
    /// Value: "headless-claim-check"
    /// </summary>
    public const string ClaimCheck = "headless-claim-check";

    private const string _FrameworkPrefix = "headless-";

    // The W3C trace context and baggage headers the propagator writes beside TraceParent.
    private const string _TraceState = "tracestate";
    private const string _Baggage = "baggage";

    /// <summary>
    /// Returns whether <paramref name="name"/> belongs to the framework or to trace propagation on a reply: any
    /// <c>headless-</c> header, <see cref="TraceParent"/>, <c>tracestate</c>, or <c>baggage</c>.
    /// </summary>
    /// <remarks>
    /// A responder may not set such a header, and a caller never sees one among a reply's headers, so a reply header
    /// can neither forge the reply protocol nor be mistaken for it.
    /// </remarks>
    internal static bool IsReservedOnReply(string name)
    {
        return name.StartsWith(_FrameworkPrefix, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, TraceParent, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, _TraceState, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, _Baggage, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The longest header name accepted, in characters; every accepted name is ASCII, so also in bytes.</summary>
    internal const int MaxHeaderNameLength = 255;

    /// <summary>
    /// The most a responder's reply headers may add up to: the UTF-8 bytes of every name and value it sets.
    /// </summary>
    /// <remarks>
    /// The tightest reply transport is RabbitMQ, which must fit every header into one frame of <c>frame_max</c> bytes
    /// (128 KiB by default, lower when a broker sets it lower), and NATS counts headers against the same
    /// <c>max_payload</c> as the body. A sixteenth of that frame leaves the framework's headers and the body their
    /// room, so a reply within it is never refused for its headers alone.
    /// </remarks>
    internal const int MaxReplyHeadersBytes = 16 * 1024;

    /// <summary>
    /// Returns whether <paramref name="name"/> is a header name every transport can carry: 1 to
    /// <see cref="MaxHeaderNameLength"/> printable ASCII characters (<c>'!'</c> through <c>'~'</c>) other than
    /// <c>':'</c>.
    /// </summary>
    /// <remarks>
    /// The rule is the intersection of what the transports accept: NATS rejects a header key with a space, a
    /// <c>':'</c>, or a non-ASCII character, and AMQP limits a header name to 255 bytes. A name outside it would pass
    /// the call and fail later inside the transport, where a reply is dropped after its outcome is durable and an
    /// outbox publish fails on every retry.
    /// </remarks>
    internal static bool IsValidHeaderName([NotNullWhen(true)] string? name)
    {
        if (name is null || name.Length is 0 or > MaxHeaderNameLength)
        {
            return false;
        }

        foreach (var character in name.AsSpan())
        {
            if (character is < '!' or > '~' or ':')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Returns whether <paramref name="text"/> contains a control character, which no header name or value may carry.
    /// </summary>
    internal static bool HasControlCharacter(string text)
    {
        foreach (var character in text.AsSpan())
        {
            if (char.IsControl(character))
            {
                return true;
            }
        }

        return false;
    }
}
