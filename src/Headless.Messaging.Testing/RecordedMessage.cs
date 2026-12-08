// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using MsgHeaders = Headless.Messaging.Headers;

namespace Headless.Messaging.Testing;

/// <summary>A message captured by the test harness.</summary>
[PublicAPI]
public sealed record RecordedMessage
{
    /// <summary>The CLR type of the message payload.</summary>
    public required Type MessageType { get; init; }

    /// <summary>The deserialized message payload.</summary>
    public required object Message { get; init; }

    /// <summary>Unique message identifier.</summary>
    public required string MessageId { get; init; }

    /// <summary>Optional correlation identifier.</summary>
    public required string? CorrelationId { get; init; }

    /// <summary>Message headers.</summary>
    public required IReadOnlyDictionary<string, string?> Headers { get; init; }

    /// <summary>The message name the message was published to or consumed from.</summary>
    public required string MessageName { get; init; }

    /// <summary>The bus/queue lane that produced the observation.</summary>
    public required MessageLane Lane { get; init; }

    /// <summary>
    /// The delivery mode the publish asked for: the per-type <c>WithDeliveryMode</c> policy, otherwise
    /// <c>MessagingOptions.DefaultDeliveryMode</c> (<see cref="DeliveryMode.Durable"/> unless the host changed it).
    /// <see langword="null"/> when the headers carry no delivery metadata.
    /// </summary>
    public DeliveryMode? RequestedDeliveryMode { get; init; }

    /// <summary>
    /// The mode the framework actually executed. Transaction coordination is a separate axis from
    /// <see cref="DeliveryMode"/> — writing inside an active unit of work does not change the recorded
    /// delivery mode. The harness keeps the production default, so a plain publish records
    /// <c>Durable</c> here (store-first, dispatched from storage) and only an explicit
    /// <see cref="DeliveryMode.Direct"/> publish records <c>Direct</c>. <see langword="null"/> when the headers
    /// carry no delivery metadata.
    /// </summary>
    public DeliveryMode? ResolvedDeliveryMode { get; init; }

    /// <summary>
    /// Whether the framework wrote this message inside the caller's unit-of-work transaction, as stamped in the
    /// <c>headless-delivery-enlisted</c> header. <see langword="null"/> when the headers record no answer,
    /// which means unknown rather than "not enlisted".
    /// </summary>
    public bool? IsEnlisted { get; init; }

    /// <summary>
    /// UTC wall-clock time when the observation was recorded — publish acknowledgment
    /// or consume completion, not the original message creation time.
    /// </summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>The exception, if any (set for Faulted messages only).</summary>
    public Exception? Exception { get; init; }

    /// <summary>Creates a <see cref="RecordedMessage"/> by extracting standard header values.</summary>
    internal static RecordedMessage FromHeaders(
        IDictionary<string, string?> headers,
        object message,
        Type messageType,
        DateTimeOffset timestamp,
        MessageLane lane = MessageLane.Bus,
        Exception? exception = null
    )
    {
        var messageId = headers.TryGetValue(MsgHeaders.MessageId, out var id) ? id ?? string.Empty : string.Empty;
        var correlationId =
            headers.TryGetValue(MsgHeaders.CorrelationId, out var corrId) && !string.IsNullOrWhiteSpace(corrId)
                ? corrId
                : null;
        var messageName = headers.TryGetValue(MsgHeaders.MessageName, out var name)
            ? name ?? string.Empty
            : string.Empty;
        var delivery = DeliveryMetadata.Read(headers);

        return new RecordedMessage
        {
            MessageType = messageType,
            Message = message,
            MessageId = messageId,
            CorrelationId = correlationId,
            Headers = new Dictionary<string, string?>(headers, StringComparer.Ordinal),
            MessageName = messageName,
            Lane = lane,
            RequestedDeliveryMode = delivery.RequestedDeliveryMode,
            ResolvedDeliveryMode = delivery.ResolvedDeliveryMode,
            IsEnlisted = delivery.IsEnlisted,
            Timestamp = timestamp,
            Exception = exception,
        };
    }
}

/// <summary>Identifies which observable collection a recorded message belongs to.</summary>
/// <remarks>
/// Additional members may be added in future versions, so consumers that switch on this enum should
/// include a default branch to handle values they do not recognize.
/// </remarks>
[PublicAPI]
public enum MessageObservationType
{
    /// <summary>Message was published.</summary>
    Published = 0,

    /// <summary>Message was consumed successfully.</summary>
    Consumed = 1,

    /// <summary>Message processing faulted.</summary>
    Faulted = 2,

    /// <summary>
    /// The stored message ended and the framework invoked <c>RetryPolicy.OnTerminal</c>: the retry budget was spent,
    /// a permanent failure ended it (a fail rule, the built-in permanent set, an undeserializable payload, an
    /// unregistered consumer, or poison on arrival), its delivery deadline passed, or no transport serves its lane.
    /// Recorded BEFORE the user-supplied callback runs, so a hanging or throwing callback
    /// cannot lose the observation.
    /// </summary>
    Terminal = 3,

    /// <summary>An outbox storage row persisted a status transition.</summary>
    OutboxStatus = 4,

    /// <summary>An inbox storage row persisted or committed a status transition.</summary>
    InboxStatus = 5,
}
