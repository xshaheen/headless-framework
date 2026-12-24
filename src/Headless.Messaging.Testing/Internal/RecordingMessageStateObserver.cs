// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text.Json;
using Headless.Messaging.Internal;
using Microsoft.Extensions.Logging;
using MsgHeaders = Headless.Messaging.Headers;

namespace Headless.Messaging.Testing.Internal;

internal static partial class RecordingMessageStateObserverLog
{
    [LoggerMessage(
        EventId = 2,
        EventName = "DeserializeStorageTransitionPayloadFailed",
        Level = LogLevel.Warning,
        Message = "RecordingMessageStateObserver failed to deserialize observed payload as {MessageType}; falling back to MediumMessage."
    )]
    internal static partial void LogDeserializeStorageTransitionPayloadFailed(
        this ILogger logger,
        Exception exception,
        string? messageType
    );
}

/// <summary>
/// Records post-commit outbox and inbox storage status transitions into <see cref="MessageObservationStore"/>.
/// Runs on the delivery path after the storage write or transactional inbox commit has landed, so it returns
/// immediately and never throws.
/// </summary>
internal sealed class RecordingMessageStateObserver(
    MessageObservationStore store,
    IMessageSerializer serializer,
    MethodMatcherCache? methodMatcherCache = null,
    ILogger<RecordingMessageStateObserver>? logger = null
) : IMessageStateObserver
{
    public void OnStateWritten(
        MessageType messageType,
        MediumMessage message,
        StatusName? status = null,
        bool isTerminal = false
    )
    {
        if (status is not { } writtenStatus)
        {
            return;
        }

        if (_IsFromClearedRound(message.Origin.Headers, store.Generation))
        {
            return;
        }

        var (payload, payloadType) = _ResolvePayload(messageType, message);

        var transition = RecordedStorageTransition.FromMediumMessage(
            messageType,
            message,
            writtenStatus,
            isTerminal,
            payload,
            payloadType,
            store.GetUtcNow()
        );

        store.RecordStorageTransition(transition);
    }

    private (object Payload, Type PayloadType) _ResolvePayload(MessageType direction, MediumMessage message)
    {
        var originValue = message.Origin.Value;

        if (originValue is not null && !serializer.IsJsonType(originValue) && originValue is not string)
        {
            return (originValue, originValue.GetType());
        }

        var resolvedType = _ResolveMessageType(direction, message);
        if (resolvedType is null)
        {
            return (message, typeof(MediumMessage));
        }

        if (originValue is not null)
        {
            try
            {
                object? deserialized = null;
                if (serializer.IsJsonType(originValue))
                {
                    deserialized = serializer.Deserialize(originValue, resolvedType);
                }
                else if (originValue is string jsonString)
                {
                    deserialized = JsonSerializer.Deserialize(jsonString, resolvedType);
                }

                if (deserialized is not null)
                {
                    return (deserialized, resolvedType);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                logger?.LogDeserializeStorageTransitionPayloadFailed(ex, resolvedType.FullName);
            }
        }

        return (message, typeof(MediumMessage));
    }

    private Type? _ResolveMessageType(MessageType direction, MediumMessage message)
    {
        if (
            direction == MessageType.Subscribe
            && methodMatcherCache is not null
            && methodMatcherCache.TryGetStoredMessageExecutor(message, out var descriptor)
            && descriptor.MessageType is { } consumerMessageType
        )
        {
            return consumerMessageType;
        }

        if (
            message.Origin.Headers.TryGetValue(MsgHeaders.Type, out var typeName)
            && !string.IsNullOrWhiteSpace(typeName)
        )
        {
            return RecordingTransportRecorder.ResolveType(typeName);
        }

        return null;
    }

    private static bool _IsFromClearedRound(IDictionary<string, string?> headers, long currentGeneration)
    {
        return headers.TryGetValue(RecordingHeaders.ResetGeneration, out var stamped)
            && long.TryParse(stamped, NumberStyles.None, CultureInfo.InvariantCulture, out var sentGeneration)
            && sentGeneration != currentGeneration;
    }
}
