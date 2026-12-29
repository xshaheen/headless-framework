// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Transport;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Testing.Internal;

internal static partial class RecordingTransportLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "DeserializeObservedPayloadFailed",
        Level = LogLevel.Warning,
        Message = "RecordingTransport failed to deserialize observed payload as {MessageType}; falling back to TransportMessage. WaitForPublishedAsync<{MessageType}> will time out."
    )]
    internal static partial void LogDeserializeObservedPayloadFailed(
        this ILogger logger,
        Exception exception,
        string? messageType
    );
}

internal sealed class RecordingBusTransport(
    IBusTransport inner,
    MessageObservationStore store,
    IMessageSerializer serializer,
    ILogger<RecordingBusTransport>? logger = null,
    IMessageMetadataRegistry? metadata = null,
    IConsumerRegistry? consumers = null
) : IBusTransport
{
    public BrokerAddress BrokerAddress => inner.BrokerAddress;

    public async Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
    {
        OperateResult result;
        var generation = RecordingTransportRecorder.StampResetGeneration(message, store);
        using (RecordingTransportRecorder.SuppressNestedRecording())
        {
            result = await inner.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }

        await RecordingTransportRecorder
            .RecordPublishedAsync(
                result,
                message,
                MessageLane.Bus,
                store,
                serializer,
                generation,
                logger,
                metadata,
                consumers
            )
            .ConfigureAwait(false);
        return result;
    }

    public ValueTask DisposeAsync()
    {
        return inner.DisposeAsync();
    }
}

internal sealed class RecordingQueueTransport(
    IQueueTransport inner,
    MessageObservationStore store,
    IMessageSerializer serializer,
    ILogger<RecordingQueueTransport>? logger = null,
    IMessageMetadataRegistry? metadata = null,
    IConsumerRegistry? consumers = null
) : IQueueTransport
{
    public BrokerAddress BrokerAddress => inner.BrokerAddress;

    public async Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
    {
        OperateResult result;
        var generation = RecordingTransportRecorder.StampResetGeneration(message, store);
        using (RecordingTransportRecorder.SuppressNestedRecording())
        {
            result = await inner.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }

        await RecordingTransportRecorder
            .RecordPublishedAsync(
                result,
                message,
                MessageLane.Queue,
                store,
                serializer,
                generation,
                logger,
                metadata,
                consumers
            )
            .ConfigureAwait(false);
        return result;
    }

    public ValueTask DisposeAsync()
    {
        return inner.DisposeAsync();
    }
}

internal static class RecordingTransportRecorder
{
    /// <summary>
    /// Stamps the store's current reset generation on the outgoing message so the recording consume pipeline and
    /// publisher recorder can recognise a message that a reset has since cleared and avoid recording it into the next
    /// round.
    /// </summary>
    public static long StampResetGeneration(TransportMessage message, MessageObservationStore store)
    {
        var generation = store.Generation;
        message.Headers[RecordingHeaders.ResetGeneration] = generation.ToString(
            System.Globalization.CultureInfo.InvariantCulture
        );
        return generation;
    }

    private static readonly AsyncLocal<int> _NestedRecordingSuppression = new();

    public static IDisposable SuppressNestedRecording()
    {
        _NestedRecordingSuppression.Value++;
        return new SuppressionScope();
    }

    public static async Task RecordPublishedAsync(
        OperateResult result,
        TransportMessage message,
        MessageLane lane,
        MessageObservationStore store,
        IMessageSerializer serializer,
        long expectedGeneration,
        ILogger? logger,
        IMessageMetadataRegistry? metadata = null,
        IConsumerRegistry? consumers = null
    )
    {
        if (_NestedRecordingSuppression.Value > 0)
        {
            return;
        }

        if (!result.Succeeded)
        {
            return;
        }

        if (store.Generation != expectedGeneration)
        {
            return;
        }

        var headers = message.Headers;

        object messageObj = message;
        var messageType = typeof(TransportMessage);

        if (message.Body.Length > 0)
        {
            var resolvedType = ObservedPayloadResolver.ResolveType(headers, lane, metadata, consumers);

            if (resolvedType is not null)
            {
                try
                {
                    // Recording is a must-complete side effect of a successful publish; it has no
                    // caller token to observe, so deserialization runs uncancellable.
                    var deserialized = await serializer
                        .DeserializeAsync(message, resolvedType, CancellationToken.None)
                        .ConfigureAwait(false);

                    if (deserialized.Value is not null)
                    {
                        messageObj = deserialized.Value;
                        messageType = resolvedType;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    logger?.LogDeserializeObservedPayloadFailed(ex, resolvedType.FullName);
                }
            }
        }

        var recorded = RecordedMessage.FromHeaders(headers, messageObj, messageType, store.GetUtcNow(), lane);
        store.Record(recorded, MessageObservationType.Published, expectedGeneration);
    }

    internal static Type? ResolveType(string typeName) => ObservedPayloadResolver.ResolveTypeName(typeName);

    private sealed class SuppressionScope : IDisposable
    {
        public void Dispose()
        {
            _NestedRecordingSuppression.Value--;
        }
    }
}
