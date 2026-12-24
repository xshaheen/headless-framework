// Copyright (c) Mahmoud Shaheen. All rights reserved.

using MsgHeaders = Headless.Messaging.Headers;

namespace Headless.Messaging.Testing;

/// <summary>
/// A persisted outbox or inbox row status transition captured by the test harness after the storage write
/// or database transaction committed.
/// </summary>
[PublicAPI]
public sealed record RecordedStorageTransition
{
    /// <summary>The storage row identifier (<see cref="MediumMessage.StorageId"/>).</summary>
    public required Guid StorageId { get; init; }

    /// <summary>
    /// Whether this transition belongs to the outbox (<see cref="Headless.Messaging.MessageType.Publish"/>)
    /// or the inbox (<see cref="Headless.Messaging.MessageType.Subscribe"/>).
    /// </summary>
    public required MessageType Direction { get; init; }

    /// <summary>The persisted status written to storage.</summary>
    public required StatusName Status { get; init; }

    /// <summary>
    /// Whether this transition settled the row into a terminal state (<see cref="StatusName.Succeeded"/>
    /// or <see cref="StatusName.Failed"/> with no scheduled retry).
    /// </summary>
    public required bool IsTerminal { get; init; }

    /// <summary>The CLR type of the message payload.</summary>
    public required Type MessageType { get; init; }

    /// <summary>
    /// The deserialized message payload, or the underlying <see cref="MediumMessage"/> when the payload
    /// type could not be resolved or deserialized.
    /// </summary>
    public required object Message { get; init; }

    /// <summary>Unique message identifier.</summary>
    public required string MessageId { get; init; }

    /// <summary>Optional correlation identifier.</summary>
    public required string? CorrelationId { get; init; }

    /// <summary>Message headers captured at the time of the transition.</summary>
    public required IReadOnlyDictionary<string, string?> Headers { get; init; }

    /// <summary>The message name.</summary>
    public required string MessageName { get; init; }

    /// <summary>The bus/queue lane that produced the transition.</summary>
    public required MessageLane Lane { get; init; }

    /// <summary>The persisted retry count at the time of the transition.</summary>
    public required int Retries { get; init; }

    /// <summary>The persisted inline attempt count at the time of the transition.</summary>
    public required int InlineAttempts { get; init; }

    /// <summary>The persisted exception details, if the transition recorded a failure.</summary>
    public string? ExceptionInfo { get; init; }

    /// <summary>UTC wall-clock time when the post-commit transition was observed.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    internal static RecordedStorageTransition FromMediumMessage(
        MessageType direction,
        MediumMessage mediumMessage,
        StatusName status,
        bool isTerminal,
        object payload,
        Type payloadType,
        DateTimeOffset timestamp
    )
    {
        var headers = mediumMessage.Origin.Headers;
        var messageId = headers.TryGetValue(MsgHeaders.MessageId, out var id) ? id ?? string.Empty : string.Empty;
        var correlationId =
            headers.TryGetValue(MsgHeaders.CorrelationId, out var corrId) && !string.IsNullOrWhiteSpace(corrId)
                ? corrId
                : null;
        var messageName = headers.TryGetValue(MsgHeaders.MessageName, out var name)
            ? name ?? string.Empty
            : string.Empty;

        return new RecordedStorageTransition
        {
            StorageId = mediumMessage.StorageId,
            Direction = direction,
            Status = status,
            IsTerminal = isTerminal,
            MessageType = payloadType,
            Message = payload,
            MessageId = messageId,
            CorrelationId = correlationId,
            Headers = new Dictionary<string, string?>(headers, StringComparer.Ordinal),
            MessageName = messageName,
            Lane = mediumMessage.Lane,
            Retries = mediumMessage.Retries,
            InlineAttempts = mediumMessage.InlineAttempts,
            ExceptionInfo = mediumMessage.ExceptionInfo,
            Timestamp = timestamp,
        };
    }
}
