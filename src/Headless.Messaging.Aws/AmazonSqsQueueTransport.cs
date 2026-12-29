// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Amazon.SQS;
using Amazon.SQS.Model;
using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Aws;

internal sealed class AmazonSqsQueueTransport(
    ILogger<AmazonSqsQueueTransport> logger,
    IOptions<AmazonSqsMessagingOptions> sqsOptionsAccessor
) : IQueueTransport
{
    private readonly ConcurrentDictionary<string, string> _queueUrlMaps = new(StringComparer.Ordinal);
    private readonly Lock _clientLock = new();
#pragma warning disable CA2213 // Fix makes the code worse: disposing _semaphore while an in-flight init holds it throws ObjectDisposedException from finally; SemaphoreSlim allocates no WaitHandle unless AvailableWaitHandle is read.
    private readonly SemaphoreSlim _semaphore = new(1, 1);
#pragma warning restore CA2213
    private IAmazonSQS? _sqsClient;

    // Set once DisposeAsync runs: a later send fails instead of reaching the broker.
    private int _disposed;

    // The options are a singleton snapshot, so the endpoint never changes; resolve it once instead of on every send.
    // Built on first use so constructing the transport does not read the options.
    private string? _brokerEndpoint;

    public BrokerAddress BrokerAddress => new("aws_sqs", _brokerEndpoint ??= _GetBrokerEndpoint());

    public async Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return OperateResult.Failed(new ObjectDisposedException(nameof(AmazonSqsQueueTransport)));
        }

        string? affinityKey;
        Dictionary<string, MessageAttributeValue> attributes;
        try
        {
            // Only a FIFO destination has a message group to map the key to; a standard one carries the key in the
            // header bag, where the group's length and character limits do not apply.
            affinityKey = message.Name.IsAwsFifoName() ? AwsRoutingAffinity.Mapping.ResolveKey(message) : null;
            attributes = SqsHeaderCodec.Encode(message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            var errors = new OperateError
            {
                Code = ex.HResult.ToString(CultureInfo.InvariantCulture),
                Description = ex.Message,
            };

            return OperateResult.Permanent(new MessageSendFailedException(ex.Message, ex), errors);
        }

        try
        {
            var queueName = AwsPhysicalAddress.QueueDestination(sqsOptionsAccessor.Value.HostPrefix, message.Name);
            var body = message.Body.Length > 0 ? Encoding.UTF8.GetString(message.Body.Span) : string.Empty;

            var (queueUrl, sqsClient) = await _GetQueueUrlAsync(queueName, cancellationToken).ConfigureAwait(false);
            var request = new SendMessageRequest
            {
                QueueUrl = queueUrl,
                MessageBody = body,
                MessageAttributes = attributes,
            };

            if (queueName.IsAwsFifoName())
            {
                request.MessageGroupId = _ResolveMessageGroupId(affinityKey);

                if (
                    message.Headers.TryGetValue(Headers.MessageId, out var messageId)
                    && !string.IsNullOrWhiteSpace(messageId)
                )
                {
                    request.MessageDeduplicationId = AwsRoutingAffinity.ResolveFifoDeduplicationId(messageId);
                }
            }

            await sqsClient.SendMessageAsync(request, cancellationToken).ConfigureAwait(false);

            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogSqsMessageEnqueued(queueName);
            }

            return OperateResult.Success;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException ex)
        {
            return OperateResult.Failed(ex);
        }
        catch (Exception ex)
        {
            var errors = new OperateError
            {
                Code = ex.HResult.ToString(CultureInfo.InvariantCulture),
                Description = ex.Message,
            };

            return AwsBrokerFailures.SendFailed(ex, errors);
        }
    }

    // A FIFO destination requires a message group; without an affinity key every message shares one ordered group.
    private static string _ResolveMessageGroupId(string? messageGroupId)
    {
        if (!string.IsNullOrWhiteSpace(messageGroupId))
        {
            return messageGroupId;
        }

        return "default";
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        IAmazonSQS? sqsClient;
        lock (_clientLock)
        {
            sqsClient = _sqsClient;
            _sqsClient = null;
        }

        sqsClient?.Dispose();
        return ValueTask.CompletedTask;
    }

    private IAmazonSQS _GetOrCreateClient()
    {
        var client = Volatile.Read(ref _sqsClient);
        if (client is not null)
        {
            return client;
        }

        lock (_clientLock)
        {
            Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);
            return _sqsClient ??= AwsClientFactory.CreateSqsClient(sqsOptionsAccessor.Value);
        }
    }

    private async Task<(string QueueUrl, IAmazonSQS Client)> _GetQueueUrlAsync(
        string queueName,
        CancellationToken cancellationToken
    )
    {
        if (_queueUrlMaps.TryGetValue(queueName, out var queueUrl))
        {
            return (queueUrl, _GetOrCreateClient());
        }

        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var sqsClient = _GetOrCreateClient();

            if (_queueUrlMaps.TryGetValue(queueName, out queueUrl))
            {
                return (queueUrl, sqsClient);
            }

            // The queue is the deployment's (resources provision); a missing one fails the send naming that step, and
            // the failure is not cached, so the next retry finds a queue provisioned since.
            queueUrl = await AwsTopology
                .RequireQueueUrlAsync(sqsClient, queueName, cancellationToken)
                .ConfigureAwait(false);

            _queueUrlMaps[queueName] = queueUrl;

            return (queueUrl, sqsClient);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private string _GetBrokerEndpoint()
    {
        var options = sqsOptionsAccessor.Value;
        return AwsBrokerEndpoint.Resolve(options.SqsServiceUrl, "sqs", options);
    }
}

internal static partial class AmazonSqsQueueTransportLog
{
    [LoggerMessage(
        EventId = 4,
        EventName = "SqsMessageEnqueued",
        Level = LogLevel.Debug,
        Message = "SQS message [{QueueName}] has been enqueued."
    )]
    internal static partial void LogSqsMessageEnqueued(this ILogger logger, string queueName);
}
