// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Microsoft.Extensions.Logging;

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
    ILogger<RecordingMessageStateObserver>? logger = null,
    IMessageMetadataRegistry? metadata = null,
    IConsumerRegistry? consumers = null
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

        var generation = store.Generation;
        if (RecordingHeaders.IsFromClearedRound(message.Origin.Headers, generation))
        {
            return;
        }

        var resolvedType = ObservedPayloadResolver.ResolveType(
            message.Origin.Headers,
            message.Lane,
            metadata,
            consumers,
            methodMatcherCache,
            messageType,
            message
        );
        var (payload, payloadType) = ObservedPayloadResolver.ResolvePayload(
            message.Origin.Value,
            resolvedType,
            message,
            serializer,
            logger is null ? null : (ex, type) => logger.LogDeserializeStorageTransitionPayloadFailed(ex, type)
        );

        var transition = RecordedStorageTransition.FromMediumMessage(
            messageType,
            message,
            writtenStatus,
            isTerminal,
            payload,
            payloadType,
            store.GetUtcNow()
        );

        store.RecordStorageTransition(transition, expectedGeneration: generation);
    }
}
