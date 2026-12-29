// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using Headless.Messaging.AzureServiceBus.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.AzureServiceBus;

internal sealed class AzureServiceBusTransport(
    ILogger<AzureServiceBusTransport> logger,
    IOptions<AzureServiceBusMessagingOptions> busOptions,
    IAzureServiceBusClientPool clientPool,
    TimeProvider? timeProvider = null
) : IBusTransport, IServiceBusProducerDescriptorFactory
{
    private readonly ILogger _logger = logger;

    // Reads the delivery deadline's remaining time on the app clock; defaults to the system clock for direct construction.
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    // Set once DisposeAsync runs: a later send fails instead of reaching the broker.
    private int _disposed;

    // The options are a singleton snapshot, so the broker endpoint and the custom-producer map never change; build each
    // once instead of on every send. Both are built on first use, not in the constructor, so constructing the transport
    // neither reads the options nor throws for an unparsable connection string.
    private string? _brokerEndpoint;
    private FrozenDictionary<string, IServiceBusProducerDescriptor>? _customProducers;

    /// <summary>
    /// Creates a producer descriptor for the given message. If there's no custom producer configuration for the
    /// message type, one will be created using defaults configured in the AzureServiceBusMessagingOptions (e.g. TopicPath).
    /// </summary>
    /// <param name="transportMessage"></param>
    /// <returns></returns>
    public IServiceBusProducerDescriptor CreateProducerForMessage(TransportMessage transportMessage)
    {
        // The options validator rejects two producers for one message type, so the map holds one entry per name.
        var customProducers = _customProducers ??= busOptions.Value.CustomProducers.ToFrozenDictionary(
            static producer => producer.MessageTypeName,
            StringComparer.Ordinal
        );

        return customProducers.TryGetValue(transportMessage.Name, out var producer)
            ? producer
            : new ServiceBusProducerDescriptor(transportMessage.Name, busOptions.Value.TopicPath);
    }

    public BrokerAddress BrokerAddress =>
        new(
            ServiceBusHelpers.BrokerName,
            _brokerEndpoint ??= ServiceBusHelpers.GetBrokerEndpoint(
                busOptions.Value.ConnectionString,
                busOptions.Value.Namespace
            )
        );

    public async Task<OperateResult> SendAsync(
        TransportMessage transportMessage,
        CancellationToken cancellationToken = default
    )
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return OperateResult.Failed(new ObjectDisposedException(nameof(AzureServiceBusTransport)));
        }

        IServiceBusProducerDescriptor producer;
        Azure.Messaging.ServiceBus.ServiceBusMessage message;
        try
        {
            producer = CreateProducerForMessage(transportMessage);
            message = AzureServiceBusMessageBuilder.Build(
                transportMessage,
                MessageLane.Bus,
                AzureServiceBusTopologyProvisioner.RequiresSessions(busOptions.Value, producer.TopicPath),
                _timeProvider.GetUtcNow()
            );
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return OperateResult.Permanent(new MessageSendFailedException(ex.Message, ex));
        }

        try
        {
            var sender = clientPool.GetSender(producer.TopicPath);
            await sender.SendMessageAsync(message, cancellationToken).ConfigureAwait(false);

            var messageName = transportMessage.Name;
            _logger.MessagePublished(messageName);

            return OperateResult.Success;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return AzureServiceBusFailures.SendFailed(ex);
        }
    }

    // The shared client/sender pool owns connection lifetime and is disposed by the container.
    public ValueTask DisposeAsync()
    {
        Volatile.Write(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }
}

internal static partial class AzureServiceBusTransportLog
{
    [LoggerMessage(
        EventId = 3006,
        Level = LogLevel.Debug,
        Message = "Azure Service Bus message [{GetName}] has been published."
    )]
    internal static partial void MessagePublished(this ILogger logger, string getName);
}
