// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Azure.Messaging.ServiceBus;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;

namespace Headless.Messaging.AzureServiceBus;

internal static class AzureServiceBusMessageBuilder
{
    private const int _MaxBrokerIdentifierLength = 128;

    /// <summary>Maps a framework transport message onto a Service Bus message.</summary>
    /// <param name="transportMessage">The message to map.</param>
    /// <param name="lane">The lane the message is sent on, which decides whether its request headers make it a request.</param>
    /// <param name="enableSessions">Whether the destination entity requires a session id.</param>
    /// <param name="now">
    /// The sender's current time on the app clock, used to turn a delivery deadline into the remaining
    /// <see cref="ServiceBusMessage.TimeToLive"/>. Defaults to the system clock.
    /// </param>
    public static ServiceBusMessage Build(
        TransportMessage transportMessage,
        MessageLane lane,
        bool enableSessions,
        DateTimeOffset? now = null
    )
    {
        // Only a session-enabled entity has a session to map the key to; without sessions the key travels as the
        // envelope header alone.
        var affinityKey = enableSessions ? AzureServiceBusRoutingAffinity.Mapping.ResolveKey(transportMessage) : null;
        var brokerMessageId = _ToBrokerIdentifier(transportMessage.Id);
        // BinaryData.FromBytes wraps the ReadOnlyMemory without copying; ServiceBusMessage(byte[]) would force a
        // full payload copy via Body.ToArray() on every publish.
        var message = new ServiceBusMessage(BinaryData.FromBytes(transportMessage.Body))
        {
            MessageId = brokerMessageId,
            Subject = transportMessage.Name,
            CorrelationId = transportMessage.GetCorrelationId(),
        };

        if (enableSessions)
        {
            var sessionId = affinityKey;
            if (string.IsNullOrEmpty(sessionId))
            {
                transportMessage.Headers.TryGetValue(
                    AzureServiceBusMessagingHeaders.PartitionKey,
                    out var fallbackPartitionKey
                );
                message.SessionId = string.IsNullOrWhiteSpace(fallbackPartitionKey)
                    ? brokerMessageId
                    : fallbackPartitionKey;
            }
            else
            {
                message.SessionId = sessionId;
            }
        }

        if (
            transportMessage.Headers.TryGetValue(AzureServiceBusMessagingHeaders.PartitionKey, out var partitionKey)
            && !string.IsNullOrWhiteSpace(partitionKey)
        )
        {
            if (
                enableSessions
                && !string.IsNullOrWhiteSpace(message.SessionId)
                && !string.Equals(message.SessionId, partitionKey, StringComparison.Ordinal)
            )
            {
                throw new InvalidOperationException(
                    "Azure Service Bus requires PartitionKey to match SessionId when sessions are enabled."
                );
            }

            message.PartitionKey = partitionKey;
        }

        if (
            transportMessage.Headers.TryGetValue(
                AzureServiceBusMessagingHeaders.ScheduledEnqueueTimeUtc,
                out var scheduledEnqueueTimeUtcString
            )
            && DateTimeOffset.TryParse(
                scheduledEnqueueTimeUtcString,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var scheduledEnqueueTimeUtc
            )
        )
        {
            message.ScheduledEnqueueTime = scheduledEnqueueTimeUtc;
        }

        // A delivery deadline the broker can enforce itself: with a per-message TTL an undelivered message expires
        // inside the entity instead of lingering past the instant nobody may consume it at.
        if (
            DeliverByEnvelope.GetTimeToLive(lane, transportMessage.Headers, now ?? TimeProvider.System.GetUtcNow()) is
            { } remaining
        )
        {
            message.TimeToLive = remaining;
        }

        foreach (var header in transportMessage.Headers)
        {
            message.ApplicationProperties.Add(header.Key, header.Value);
        }

        return message;
    }

    // Service Bus caps MessageId and SessionId at 128 characters while Headless accepts up to 200; hash overlong
    // values deterministically while preserving the full Headers.MessageId in ApplicationProperties.
    private static string _ToBrokerIdentifier(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= _MaxBrokerIdentifierLength)
        {
            return value;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return $"sha256:{Convert.ToHexStringLower(hash)}";
    }
}
