// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Globalization;
using System.Text;
using Headless.Checks;
using Headless.Primitives;
using Headless.UnitOfWork;

namespace Headless.Messaging;

/// <summary>
/// Provides object-typed context information for message consumption.
/// </summary>
/// <remarks>
/// This base type is used by object-typed consume middleware that should apply to every message type.
/// Use <see cref="ConsumeContext{TMessage}"/> when the middleware or consumer needs strongly-typed payload access.
/// </remarks>
public record ConsumeContext
{
    private volatile bool _isCompleted;

    /// <summary>
    /// Gets the deserialized message object. May be <see langword="null"/> only for invalid custom construction.
    /// </summary>
    public object? Message { get; init; }

    /// <summary>
    /// Gets the runtime type of <see cref="Message"/>.
    /// </summary>
    public Type MessageType
    {
        get;
        init { field = Argument.IsNotNull(value); }
    } = typeof(object);

    /// <summary>
    /// Gets the cancellation token currently active for this consume operation.
    /// </summary>
    public CancellationToken CancellationToken { get; internal set; }

    /// <summary>
    /// Gets the unit of work the inbox transaction runner enlisted this attempt in, or <see langword="null" />
    /// under a weaker inbox guarantee than Transactional, where the handler runs outside any transaction.
    /// </summary>
    /// <remarks>
    /// On the transactional tier this is the unit the consumer's own enlisted writes join —
    /// <c>context.UnitOfWork.Outbox.PublishAsync(…)</c> — and the unit a callback response is published
    /// through, so a rolled-back attempt discards both. A consumer that also holds the inbox's
    /// <c>DbContext</c> reaches the same unit through <c>db.UnitOfWork()</c>.
    /// <c>IBus</c> and <c>IQueue</c> never join this unit: a message published through them from the handler is sent
    /// immediately, survives a rolled-back attempt, and is published again on retry.
    /// A consumer that depends on the unit calls <see cref="GetRequiredUnitOfWork"/> instead of checking for
    /// <see langword="null" /> itself.
    /// </remarks>
    public IUnitOfWork? UnitOfWork { get; internal set; }

    /// <summary>
    /// Gets the unit of work the inbox transaction runner enlisted this attempt in, and throws when the attempt has
    /// none.
    /// </summary>
    /// <remarks>
    /// Use it in a consumer whose follow-up messages must commit with the inbox row:
    /// <c>context.GetRequiredUnitOfWork().Outbox.PublishAsync(…)</c>. A rolled-back attempt then discards them, so a
    /// retried attempt does not send duplicates the way an <c>IBus</c> or <c>IQueue</c> publish would. The unit is
    /// present on every attempt of a durable consumer under the default <c>Transactional</c> inbox guarantee; the
    /// exception names the configuration that removed it.
    /// </remarks>
    /// <returns>The attempt's unit of work.</returns>
    /// <exception cref="InvalidOperationException">
    /// The attempt runs outside an inbox transaction: the host's minimum inbox guarantee or its storage provider is
    /// weaker than <c>Transactional</c> (the relational storage's <c>EnableTransactionalInbox</c> is off), or the
    /// consumer is an every-instance consumer, which has no durable inbox row.
    /// </exception>
#pragma warning disable CA1024 // False positive: it throws when the unit is absent, and a throwing getter would also throw whenever a debugger shows the context.
    public IUnitOfWork GetRequiredUnitOfWork()
#pragma warning restore CA1024
    {
        return UnitOfWork
            ?? throw new InvalidOperationException(
                $"The consume attempt for message '{MessageName}' has no unit of work: it runs outside an inbox "
                    + "transaction. A unit exists only for a durable consumer under the Transactional inbox guarantee; "
                    + "check that MessagingOptions.MinimumInboxGuarantee is Transactional and that the storage provider "
                    + "enforces it (for a relational storage, keep EnableTransactionalInbox on). An every-instance consumer "
                    + "never has one; open a unit of work in the handler when it must publish atomically."
            );
    }

    internal object? Response { get; private set; }

    internal Type? ResponseType => ResponseMessageType?.Type;

    // Captured from SetResponse's type argument so the callback publish can build its typed publish context without
    // reflection.
    internal MessageTypeHandle? ResponseMessageType { get; private set; }

    internal string? ResponseCallbackName { get; private set; }

    internal IDictionary<string, string?>? ResponseHeaders { get; private set; }

    internal string? ResponseDestination { get; private set; }

    internal bool IsResponseSuppressed { get; private set; }

    /// <summary>The value a responder returned for the request's caller; <see langword="null"/> when it returned none.</summary>
    internal object? Reply { get; private set; }

    /// <summary>The responder's declared response type, which names the reply's contract.</summary>
    internal Type? ReplyType { get; private set; }

    /// <summary>
    /// Whether this context belongs to an <see cref="IRespond{TRequest, TResponse}"/> responder, which answers only
    /// through its return value.
    /// </summary>
    internal bool IsResponder { get; set; }

    /// <summary>
    /// Replaces the active cancellation token for downstream middleware and the inner consumer invocation.
    /// </summary>
    public void SetCancellationToken(CancellationToken cancellationToken)
    {
        if (_isCompleted)
        {
            throw new InvalidOperationException("ConsumeContext is read-only after the consumer has completed.");
        }

        CancellationToken = cancellationToken;
    }

    /// <summary>
    /// Captures a typed response payload to publish to the current message callback.
    /// </summary>
    /// <typeparam name="TResponse">
    /// The response contract type to stamp on the callback message. Must be a reference type
    /// (<c>where TResponse : class</c>); wrap value types in a record if needed.
    /// </typeparam>
    /// <param name="value">The response value. May be <see langword="null"/> for typed-null responses.</param>
    /// <remarks>
    /// The callback rides the durable bus path, which is <strong>at-least-once</strong>: if the process crashes
    /// — or the success-mark write transiently fails — after the response is written to the outbox but before the
    /// request is marked succeeded, the request is redelivered and the response is published again. Make response
    /// consumers idempotent (e.g. dedupe on
    /// <c>(CausationId, CorrelationSequence)</c> — <c>CorrelationId</c> identifies the chain root while
    /// <c>CausationId</c> identifies the immediate parent); the framework does not
    /// deduplicate callback deliveries.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the context is completed, or when the consumer is an <see cref="IRespond{TRequest, TResponse}"/>
    /// responder.
    /// </exception>
    public void SetResponse<TResponse>(TResponse value)
        where TResponse : class
    {
        _EnsureCallbackResponseAllowed();

        Response = value;
        ResponseMessageType = MessageTypeHandle.For<TResponse>();
    }

    /// <summary>
    /// Stamps the response callback name that the published response message will carry, routing the captured
    /// response to the next hop in a callback chain.
    /// </summary>
    /// <remarks>
    /// This is the first-class way to chain to a callback that the originating message did not declare.
    /// It targets the reserved <c>Headers.CallbackName</c> through a typed surface so the value is mapped
    /// to <see cref="MessageOptions.CallbackName"/> on the response publish, rather than being
    /// pushed through <see cref="SetResponseHeader"/> (which the publish pipeline rejects for
    /// reserved keys). The framework does not cap callback hops, so callback chains must be kept acyclic and
    /// bounded by the consumer — a self-referential or cyclic chain produces an unbounded callback storm.
    /// </remarks>
    /// <param name="callbackName">The response callback name to attach to the published response.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the context is completed, or when the consumer is an <see cref="IRespond{TRequest, TResponse}"/>
    /// responder.
    /// </exception>
    public void SetResponseCallbackName(string callbackName)
    {
        _EnsureCallbackResponseAllowed();

        ResponseCallbackName = Argument.IsNotNullOrWhiteSpace(callbackName);
    }

    /// <summary>
    /// Adds or overwrites a response header. In a consumer, it is forwarded to the callback subscriber. In an
    /// <see cref="IRespond{TRequest, TResponse}"/> responder, it travels on the reply, where the caller reads it through
    /// <c>IRequestClient.GetReplyAsync</c>.
    /// </summary>
    /// <remarks>
    /// A responder sends its reply after the request's outcome is durable and never fails it afterwards, so a header
    /// the reply could not carry is refused here instead: a framework header (any <c>headless-</c> name), a trace
    /// propagation header (<c>traceparent</c>, <c>tracestate</c>, <c>baggage</c>), a name that is not 1 to 255
    /// printable ASCII characters without <c>':'</c>, a name that differs only in case from one already set, a
    /// <see langword="null"/> value, a value with a control character, or a header that brings the UTF-8 bytes of every
    /// reply header name and value past 16 KiB. A fault reply carries none of these headers.
    /// </remarks>
    /// <param name="key">The response header key.</param>
    /// <param name="value">The response header value. A responder must pass a non-null value.</param>
    /// <exception cref="InvalidOperationException">Thrown when the context is completed.</exception>
    /// <exception cref="ArgumentNullException">Thrown when a responder passes a <see langword="null"/> value.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="key"/> is empty, or when a responder sets a header a reply cannot carry.
    /// </exception>
    public void SetResponseHeader(string key, string? value)
    {
        if (_isCompleted)
        {
            throw new InvalidOperationException("ConsumeContext is read-only after the consumer has completed.");
        }

        Argument.IsNotNullOrWhiteSpace(key);

        if (IsResponder)
        {
            if (Headless.Messaging.Headers.IsReservedOnReply(key))
            {
                throw new ArgumentException(
                    $"Reply header '{key}' is reserved for the framework or trace propagation.",
                    nameof(key)
                );
            }

            if (!Headless.Messaging.Headers.IsValidHeaderName(key))
            {
                throw new ArgumentException(
                    $"Reply header name '{key}' must be 1 to {Headless.Messaging.Headers.MaxHeaderNameLength} printable "
                        + "ASCII characters and must not contain ':' or whitespace.",
                    nameof(key)
                );
            }

            // A null value is dropped by some transports and kept by others, so a reply never carries one.
            Argument.IsNotNull(value);

            if (Headless.Messaging.Headers.HasControlCharacter(value))
            {
                throw new ArgumentException(
                    $"Reply header '{key}' cannot contain control characters in its value.",
                    nameof(value)
                );
            }

            _EnsureReplyHeaderFits(key, value);
        }

        ResponseHeaders ??= new Dictionary<string, string?>(StringComparer.Ordinal);
        ResponseHeaders[key] = value;
    }

    private void _EnsureReplyHeaderFits(string key, string value)
    {
        var total = Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value);

        if (ResponseHeaders is not null)
        {
            foreach (var (existingKey, existingValue) in ResponseHeaders)
            {
                if (string.Equals(existingKey, key, StringComparison.Ordinal))
                {
                    // An overwrite replaces this entry, so its old size no longer counts.
                    continue;
                }

                // Some transports and intermediaries fold header case, so two names that differ only in case could
                // arrive as one, and which value survives would depend on the transport.
                if (string.Equals(existingKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException(
                        $"Reply header '{key}' differs only in case from header '{existingKey}' already set.",
                        nameof(key)
                    );
                }

                total += Encoding.UTF8.GetByteCount(existingKey) + Encoding.UTF8.GetByteCount(existingValue!);
            }
        }

        if (total > Headless.Messaging.Headers.MaxReplyHeadersBytes)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Reply header '{key}' would bring the reply headers to {total} bytes, over the "
                        + $"{Headless.Messaging.Headers.MaxReplyHeadersBytes}-byte limit a reply can carry on every transport."
                ),
                nameof(value)
            );
        }
    }

    /// <summary>
    /// Replaces the destination callback message name, redirecting the post-consume callback
    /// invocation to a different subscriber than the one originally specified by the publisher.
    /// </summary>
    /// <param name="messageName">The replacement callback subscriber message name.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the context is completed, or when the consumer is an <see cref="IRespond{TRequest, TResponse}"/>
    /// responder.
    /// </exception>
    public void SetResponseDestination(string messageName)
    {
        _EnsureCallbackResponseAllowed();

        ResponseDestination = Argument.IsNotNullOrWhiteSpace(messageName);
        IsResponseSuppressed = false;
    }

    /// <summary>
    /// Suppresses the response callback, preventing the framework from invoking any callback
    /// subscriber after the current handler completes.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when the context is completed.</exception>
    public void SuppressResponse()
    {
        if (_isCompleted)
        {
            throw new InvalidOperationException("ConsumeContext is read-only after the consumer has completed.");
        }

        IsResponseSuppressed = true;
    }

    /// <summary>
    /// Records what an <see cref="IRespond{TRequest, TResponse}"/> responder returned, so messaging can reply to the
    /// request's caller. Generated dispatch calls this; application code does not.
    /// </summary>
    /// <remarks>
    /// The reply is kept apart from the <see cref="SetResponse{TResponse}(TResponse)"/> callback response: a callback is a
    /// new Bus message nobody awaits, while a reply goes only to the process that sent the request.
    /// </remarks>
    /// <typeparam name="TResponse">The responder's declared response type.</typeparam>
    /// <param name="reply">What the responder returned.</param>
    /// <returns>The outcome of the dispatch: success, or the responder's error.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the context is completed.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Result RecordReply<TResponse>(Result<TResponse> reply)
        where TResponse : class
    {
        if (_isCompleted)
        {
            throw new InvalidOperationException("ConsumeContext is read-only after the consumer has completed.");
        }

        if (!reply.TryGetValue(out var response, out var error))
        {
            return error;
        }

        Reply = response;
        ReplyType = typeof(TResponse);

        return Result.Success;
    }

    internal void MarkCompleted()
    {
        _isCompleted = true;
    }

    private void _EnsureCallbackResponseAllowed()
    {
        if (_isCompleted)
        {
            throw new InvalidOperationException("ConsumeContext is read-only after the consumer has completed.");
        }

        // A responder's caller awaits exactly one answer, its return value; a callback would be a second, unawaited one.
        if (IsResponder)
        {
            throw new InvalidOperationException(
                "A responder answers its caller by returning the response from RespondAsync; it cannot publish a "
                    + "callback response."
            );
        }
    }

    /// <summary>
    /// Gets the unique identifier for this message.
    /// </summary>
    /// <value>
    /// A unique string identifier that identifies this specific message instance across the entire system.
    /// Used for deduplication, tracking, and correlation in logs.
    /// Supports GUID, ULID, snowflake IDs, or custom formats.
    /// </value>
    /// <exception cref="ArgumentException">
    /// Thrown when attempting to set a null or whitespace value.
    /// </exception>
    /// <remarks>
    /// This ID should be unique per message and persist across retries of the same message.
    /// The validation prevents common configuration errors where MessageId is not properly initialized.
    /// </remarks>
    public required string MessageId
    {
        get;
        init
        {
            field = Argument.IsNotNullOrWhiteSpace(
                value,
                "MessageId cannot be null or whitespace. Each message must have a unique identifier."
            );
        }
    }

    /// <summary>
    /// Gets the correlation identifier that links related messages together.
    /// </summary>
    /// <value>
    /// An optional string identifier that correlates this message with other related messages in a workflow or conversation.
    /// Returns <see langword="null"/> if no correlation is established.
    /// Supports GUID, ULID, snowflake IDs, or custom formats.
    /// </value>
    /// <exception cref="ArgumentException">
    /// Thrown when attempting to set an empty string.
    /// Use <see langword="null"/> instead to indicate no correlation.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Correlation IDs are used to trace messages across distributed systems, linking:
    /// <list type="bullet">
    /// <item><description>Request and reply messages</description></item>
    /// <item><description>Saga/workflow steps</description></item>
    /// <item><description>Related business events (e.g., OrderPlaced → OrderPaid → OrderShipped)</description></item>
    /// <item><description>Messages originating from the same HTTP request or user action</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// Messages published from within a handler preserve this root correlation identifier. Their
    /// <see cref="CausationId"/> identifies the immediate parent message.
    /// </para>
    /// </remarks>
    public required string? CorrelationId
    {
        get;
        init
        {
            if (value is not null && string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException(
                    "CorrelationId cannot be an empty string. Use null to indicate no correlation.",
                    nameof(value)
                );
            }

            field = value;
        }
    }

    /// <summary>Gets the identifier of the message that directly caused this message, when available.</summary>
    public string? CausationId { get; init; }

    /// <summary>
    /// Gets the native address the delivery arrived on, or <see langword="null"/> when the transport does not report one, as
    /// on the in-memory transport.
    /// </summary>
    /// <value>
    /// The NATS subject, the Kafka topic, the RabbitMQ routing key, the Azure Service Bus entity path, the
    /// Amazon SQS queue URL, or the Redis stream key. On NATS this includes any shard token, so a handler can read routing
    /// tokens such as a tenant or a run identifier from the subject instead of the payload.
    /// </value>
    /// <remarks>
    /// The consumer client sets the <c>headless-transport-address</c> header on receipt and overwrites any wire value, so
    /// the address is as trustworthy as the broker's publish permissions on it, not as a producer's claim. A retry from
    /// storage keeps the address of the original delivery.
    /// </remarks>
    public string? TransportAddress { get; init; }

    /// <summary>Gets the schema version of the logical message contract.</summary>
    public string ContractVersion { get; init; } = MessageOptions.InitialContractVersion;

    /// <summary>
    /// Gets the multi-tenancy identifier for this message.
    /// </summary>
    /// <value>
    /// The tenant identifier carried on the <c>Headers.TenantId</c> wire header
    /// (<c>"headless-tenant-id"</c>), populated from <see cref="MessageOptions.TenantId"/> at publish time.
    /// Returns <see langword="null"/> when the header is absent, empty, whitespace, or longer than
    /// <see cref="MessageOptions.TenantIdMaxLength"/> (lenient consume-side handling).
    /// </value>
    /// <exception cref="ArgumentException">
    /// Thrown when attempting to set an empty or whitespace string.
    /// Use <see langword="null"/> instead to indicate no tenant.
    /// </exception>
    /// <remarks>
    /// This property is the typed surface for tenancy on the consume side. Reading the wire header
    /// directly via <see cref="Headers"/> is supported but discouraged — the typed property is canonical.
    /// </remarks>
    public string? TenantId
    {
        get;
        init
        {
            if (value is not null && string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException(
                    "TenantId cannot be an empty or whitespace string. Use null to indicate no tenant.",
                    nameof(value)
                );
            }

            field = value;
        }
    }

    /// <summary>
    /// Gets the formatting culture tag carried on the <c>Headers.Culture</c> wire header
    /// (<c>"headless-culture"</c>), or <see langword="null"/> when absent or invalid.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Thrown when attempting to set an empty or whitespace string. Use <see langword="null"/> instead.
    /// </exception>
    public string? Culture
    {
        get;
        init
        {
            if (value is not null && string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException(
                    "Culture cannot be an empty or whitespace string. Use null to indicate no culture.",
                    nameof(value)
                );
            }

            field = value;
        }
    }

    /// <summary>
    /// Gets the UI culture tag carried on the <c>Headers.UICulture</c> wire header
    /// (<c>"headless-ui-culture"</c>), or <see langword="null"/> when absent or invalid.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Thrown when attempting to set an empty or whitespace string. Use <see langword="null"/> instead.
    /// </exception>
    public string? UICulture
    {
        get;
        init
        {
            if (value is not null && string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException(
                    "UICulture cannot be an empty or whitespace string. Use null to indicate no UI culture.",
                    nameof(value)
                );
            }

            field = value;
        }
    }

    /// <summary>
    /// Gets the collection of custom headers attached to this message.
    /// </summary>
    /// <value>
    /// A read-only dictionary containing key-value pairs of message headers.
    /// This collection is never null but may be empty if no headers were set.
    /// </value>
    /// <remarks>
    /// <para>
    /// Headers are used for cross-cutting concerns and metadata that doesn't belong in the message payload:
    /// <list type="bullet">
    /// <item><description>Authentication tokens or user context</description></item>
    /// <item><description>Tracing and telemetry information</description></item>
    /// <item><description>Routing decisions (e.g., region, tenant, feature flags)</description></item>
    /// <item><description>Message versioning or schema information</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// Common header keys (by convention):
    /// <list type="bullet">
    /// <item><description><c>FailureReason</c>: Exception type from previous failure</description></item>
    /// <item><description><c>Region</c>: Geographic region for routing</description></item>
    /// <item><description><c>UserId</c>: Originating user for audit trails</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// Multi-tenancy is first-class: prefer <c>ConsumeContext&lt;TMessage&gt;.TenantId</c> over reading the
    /// <c>Headers.TenantId</c> header directly.
    /// </para>
    /// </remarks>
    public required MessageHeader Headers { get; init; }

    /// <summary>
    /// Gets the timestamp when this message was originally published.
    /// </summary>
    /// <value>
    /// A UTC timestamp indicating when the message was first published to the message bus.
    /// This value does not change across retries.
    /// </value>
    /// <remarks>
    /// Use this timestamp to:
    /// <list type="bullet">
    /// <item><description>Calculate message age for SLA monitoring</description></item>
    /// <item><description>Implement time-based business logic (e.g., expiration)</description></item>
    /// <item><description>Audit and compliance tracking</description></item>
    /// <item><description>Performance analysis (end-to-end latency)</description></item>
    /// </list>
    /// </remarks>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>
    /// Gets the message name or queue name from which this message was consumed.
    /// </summary>
    /// <value>
    /// The message name, queue, or routing key.
    /// Used for filtering and routing decisions.
    /// </value>
    /// <remarks>
    /// The message name is useful for:
    /// <list type="bullet">
    /// <item><description>Message-name-based filtering in multi-type consumers</description></item>
    /// <item><description>Logging and telemetry (which message name this message is from)</description></item>
    /// <item><description>Routing decisions based on message-name patterns</description></item>
    /// <item><description>Dead-letter queue name construction (e.g., <c>{MessageName}.failed</c>)</description></item>
    /// </list>
    /// </remarks>
    public required string MessageName { get; init; }

    /// <summary>
    /// Gets the delivery lane that produced this consume call: <see cref="MessageLane.Bus"/> for
    /// broadcast (publish/subscribe) dispatch, <see cref="MessageLane.Queue"/> for point-to-point
    /// (work-queue) dispatch.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The lane is registration-derived, not envelope-derived: the framework stamps this value
    /// from the consumer registration (<c>Bus.Consumer&lt;TConsumer&gt;()</c> vs
    /// <c>Queue.Consumer&lt;TConsumer&gt;()</c>) that delivered the message. The legacy
    /// <c>headless-intent</c> header is validated for compatibility and diagnostics, but never reroutes
    /// the registration-owned dispatch path.
    /// </para>
    /// <para>
    /// A handler type registered under both lanes (one bus, one queue) is invoked once per
    /// dispatch path, and each call observes the matching <see cref="MessageLane"/> value.
    /// </para>
    /// </remarks>
    public required MessageLane Lane { get; init; }
}

/// <summary>
/// Provides context information for message consumption, including the message payload and metadata.
/// </summary>
/// <typeparam name="TMessage">The type of the message being consumed.</typeparam>
/// <remarks>
/// <para>
/// This context is created for each message consumption and provides access to:
/// <list type="bullet">
/// <item><description>The strongly-typed message payload</description></item>
/// <item><description>Message metadata (ID, correlation ID, timestamps)</description></item>
/// <item><description>Custom headers for cross-cutting concerns</description></item>
/// </list>
/// </para>
/// </remarks>
public record ConsumeContext<TMessage> : ConsumeContext
    where TMessage : class
{
    /// <summary>
    /// Gets the strongly-typed message payload.
    /// </summary>
    /// <value>
    /// The deserialized message object that will be processed by the consumer.
    /// This property is never null.
    /// </value>
    public new required TMessage Message
    {
        get => (TMessage)base.Message!;
        init
        {
            base.Message = value;
            MessageType = typeof(TMessage);
        }
    }
}
