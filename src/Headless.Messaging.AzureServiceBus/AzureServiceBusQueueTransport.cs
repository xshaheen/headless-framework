// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.AzureServiceBus.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.AzureServiceBus;

internal sealed class AzureServiceBusQueueTransport(
    ILogger<AzureServiceBusQueueTransport> logger,
    IOptions<AzureServiceBusMessagingOptions> busOptions,
    IAzureServiceBusClientPool clientPool,
    TimeProvider? timeProvider = null
) : IQueueTransport
{
    // Reads the delivery deadline's remaining time on the app clock; defaults to the system clock for direct construction.
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    // Set once DisposeAsync runs: a later send fails instead of reaching the broker.
    private int _disposed;

    // The options are a singleton snapshot, so the endpoint never changes; parse the connection string once instead of
    // on every send. Built on first use so constructing the transport neither reads the options nor throws for an
    // unparsable connection string.
    private string? _brokerEndpoint;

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
            return OperateResult.Failed(new ObjectDisposedException(nameof(AzureServiceBusQueueTransport)));
        }

        string queueName;
        Azure.Messaging.ServiceBus.ServiceBusMessage message;
        try
        {
            queueName = AzureServiceBusPhysicalAddress.Queue(busOptions.Value.HostPrefix, transportMessage.Name);
            message = AzureServiceBusMessageBuilder.Build(
                transportMessage,
                MessageLane.Queue,
                busOptions.Value.EnableSessions,
                _timeProvider.GetUtcNow()
            );
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return OperateResult.Permanent(new MessageSendFailedException(ex.Message, ex));
        }

        try
        {
            var sender = clientPool.GetSender(queueName);

            await sender.SendMessageAsync(message, cancellationToken).ConfigureAwait(false);

            logger.QueueMessageEnqueued(queueName);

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

internal static partial class AzureServiceBusQueueTransportLog
{
    [LoggerMessage(
        EventId = 3020,
        Level = LogLevel.Information,
        Message = "Azure Service Bus queue message enqueued to {QueueName}."
    )]
    internal static partial void QueueMessageEnqueued(this ILogger logger, string queueName);
}
