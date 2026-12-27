// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;

namespace Headless.Messaging.Storage.InMemory;

/// <summary>
/// The in-memory form of a <see cref="MessageListQuery"/>'s filters, shared by the list, the capped count, and an
/// Operation's scope read. Text compares ordinally, as the relational stores compare it byte for byte, except the
/// content search, which ignores case as the relational stores' <c>LIKE</c> does. A correlation id is ordinal too, and
/// a row whose id cannot be stored in the relational stores' column is as unfindable here as there.
/// </summary>
internal static class InMemoryMessageFilter
{
    public static bool IsRecognizedLane(MessageLane lane) => lane is MessageLane.Bus or MessageLane.Queue;

    /// <summary>
    /// Refuses a lane the relational stores refuse. Call it once before the rows, so that an empty store answers the same.
    /// </summary>
    public static void Validate(MessageListQuery query)
    {
        if (query.Lane is { } lane)
        {
            _ = MessageLaneCompatibility.ToPersistedValue(lane);
        }
    }

    public static bool Matches(MemoryMessage message, MessageListQuery query)
    {
        var received = query.MessageType == MessageType.Subscribe;

        return IsRecognizedLane(message.Lane)
            && (query.Status is not { } status || message.StatusName == status)
            && (!query.TerminalOnly || MessageTerminalState.IsTerminal(message.StatusName, message.NextRetryAt))
            && (query.Lane is not { } lane || message.Lane == lane)
            && (query.Name is null || string.Equals(message.Name, query.Name, StringComparison.Ordinal))
            && (query.MessageId is null || string.Equals(message.Origin.Id, query.MessageId, StringComparison.Ordinal))
            && (
                query.FailureFingerprint is null
                || string.Equals(message.FailureFingerprint, query.FailureFingerprint, StringComparison.Ordinal)
            )
            && (
                !received
                || query.ConsumerIdentity is null
                || string.Equals(message.ConsumerIdentity, query.ConsumerIdentity, StringComparison.Ordinal)
            )
            && (
                !received
                || query.TenantId is null
                || string.Equals(message.InboxKey?.TenantId, query.TenantId, StringComparison.Ordinal)
            )
            && (query.IsHeld is not { } held || (received ? message.IsHeld == held : !held))
            && (query.AddedFrom is not { } from || message.Added >= from)
            && (query.AddedBefore is not { } before || message.Added < before)
            && (
                string.IsNullOrEmpty(query.Content)
                || (message.Content?.Contains(query.Content, StringComparison.OrdinalIgnoreCase) ?? false)
            )
            && (
                string.IsNullOrEmpty(query.CorrelationId)
                || string.Equals(
                    StoredCorrelation.CorrelationId(message.Origin.Headers),
                    query.CorrelationId,
                    StringComparison.Ordinal
                )
            );
    }
}
