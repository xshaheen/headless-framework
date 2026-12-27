// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Aws;

internal sealed class AmazonSnsBusTransport(
    ILogger<AmazonSnsBusTransport> logger,
    IOptions<AmazonSqsMessagingOptions> sqsOptionsAccessor
) : IBusTransport
{
    private const long _MissingTopicRetryMilliseconds = 30_000;

    private readonly ILogger _logger = logger;
    private readonly Lock _clientLock = new();
#pragma warning disable CA2213 // Fix makes the code worse: disposing _semaphore while an in-flight init holds it throws ObjectDisposedException from finally; SemaphoreSlim allocates no WaitHandle unless AvailableWaitHandle is read.
    private readonly SemaphoreSlim _semaphore = new(1, 1);
#pragma warning restore CA2213
    private IAmazonSimpleNotificationService? _snsClient;
    private ConcurrentDictionary<string, string>? _topicArnMaps;

    // One lookup per topic: concurrent first sends share it instead of each paging through the account's topics.
    // The in-flight runner clears its slot before completing the shared task so retries never join a finished lookup.
    private readonly ConcurrentDictionary<string, TopicLookup> _topicLookups = new(StringComparer.Ordinal);

    // A topic the lookup did not find, mapped to the tick count before which a send fails without looking again.
    // The lookup pages through every topic in the account, so without this each retry of each message to a
    // not-yet-provisioned topic repeats that full listing and can run into SNS throttling.
    private readonly ConcurrentDictionary<string, long> _missingTopicRetryAt = new(StringComparer.Ordinal);

    // Set once DisposeAsync runs: a later send fails instead of reaching the broker.
    private int _disposed;

    // The options are a singleton snapshot, so the endpoint never changes; resolve it once instead of on every send.
    // Built on first use so constructing the transport does not read the options.
    private string? _brokerEndpoint;

    public BrokerAddress BrokerAddress => new("aws.sns", _brokerEndpoint ??= _GetBrokerEndpoint());

    public async Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return OperateResult.Failed(new ObjectDisposedException(nameof(AmazonSnsBusTransport)));
        }

        string? affinityKey;
        Dictionary<string, MessageAttributeValue> attributes;
        try
        {
            // Only a FIFO destination has a message group to map the key to; a standard one carries the key in the
            // header bag, where the group's length and character limits do not apply.
            affinityKey = message.Name.IsAwsFifoName() ? AwsRoutingAffinity.Mapping.ResolveKey(message) : null;

            // One header bag instead of an attribute per header: raw message delivery hands SNS attributes to SQS
            // as message attributes, and SQS takes at most ten of them.
            attributes = SqsHeaderCodec.EncodeSns(message);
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
            var snsClient = await _FetchExistingTopicArns(cancellationToken).ConfigureAwait(false);

            var normalizeForAws = AwsPhysicalAddress.BusTopic(sqsOptionsAccessor.Value.HostPrefix, message.Name);
            var (success, arn) = await _TryGetTopicArnAsync(snsClient, normalizeForAws, cancellationToken)
                .ConfigureAwait(false);

            if (success)
            {
                // SNS requires a non-null message body; use empty string for empty bodies
                var bodyJson = message.Body.Length > 0 ? Encoding.UTF8.GetString(message.Body.Span) : string.Empty;

                var request = new PublishRequest(arn, bodyJson) { MessageAttributes = attributes };

                if (normalizeForAws.IsAwsFifoName())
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

                await snsClient.PublishAsync(request, cancellationToken).ConfigureAwait(false);

                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogSnsTopicMessagePublished(normalizeForAws);
                }

                return OperateResult.Success;
            }

            _logger.LogSnsTopicNotFound(normalizeForAws);

            var missing = AwsTopology.Missing($"SNS topic '{normalizeForAws}'");

            return OperateResult.Failed(
                new MessageSendFailedException(missing.Message, missing),
                new OperateError { Code = "SNS", Description = missing.Message }
            );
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

    private IAmazonSimpleNotificationService _GetOrCreateClient()
    {
        var client = Volatile.Read(ref _snsClient);
        if (client is not null)
        {
            return client;
        }

        lock (_clientLock)
        {
            Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);
            return _snsClient ??= AwsClientFactory.CreateSnsClient(sqsOptionsAccessor.Value);
        }
    }

    private async Task<IAmazonSimpleNotificationService> _FetchExistingTopicArns(
        CancellationToken cancellationToken = default
    )
    {
        if (_topicArnMaps != null)
        {
            return _GetOrCreateClient();
        }

        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var snsClient = _GetOrCreateClient();

            if (_topicArnMaps == null)
            {
                // Publish the cache only once the listing completes: a sender that sees it skips the lock, so a cache
                // published early sends against a partial listing, and a failed listing would never be retried.
                var topicArnMaps = new ConcurrentDictionary<string, string>(
                    await AwsTopology.ListTopicArnsAsync(snsClient, cancellationToken).ConfigureAwait(false),
                    StringComparer.Ordinal
                );

                _topicArnMaps = topicArnMaps;
            }

            return snsClient;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<(bool success, string? topicArn)> _TryGetTopicArnAsync(
        IAmazonSimpleNotificationService snsClient,
        string topicName,
        CancellationToken cancellationToken = default
    )
    {
        var topicArnMaps = _topicArnMaps;
        if (topicArnMaps is not null && topicArnMaps.TryGetValue(topicName, out var topicArn))
        {
            return (true, topicArn);
        }

        // Elapsed real time, not the app clock: this only spaces out lookups against SNS.
        if (_missingTopicRetryAt.TryGetValue(topicName, out var retryAt) && Environment.TickCount64 < retryAt)
        {
            return (false, null);
        }

        var lookup = _topicLookups.GetOrAdd(topicName, static _ => new TopicLookup());
        lookup.Start(this, snsClient, topicName);

        // The shared lookup outlives one caller's cancellation, so a cancelled send stops waiting without
        // failing the other senders that wait on the same lookup.
        topicArn = await lookup.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

        return topicArn is null ? (false, null) : (true, topicArn);
    }

    internal bool TryGetInFlightLookupTask(string topicName, [NotNullWhen(true)] out Task? task)
    {
        if (_topicLookups.TryGetValue(topicName, out var lookup))
        {
            task = lookup.Task;
            return true;
        }

        task = null;
        return false;
    }

    private async Task _RunTopicLookupAsync(
        IAmazonSimpleNotificationService snsClient,
        string topicName,
        TopicLookup lookup
    )
    {
        try
        {
            var topicArn = await _ResolveTopicAsync(snsClient, topicName).ConfigureAwait(false);

            if (topicArn is null)
            {
                _missingTopicRetryAt[topicName] = Environment.TickCount64 + _MissingTopicRetryMilliseconds;
            }
            else
            {
                _missingTopicRetryAt.TryRemove(topicName, out _);
            }

            _topicLookups.TryRemove(KeyValuePair.Create(topicName, lookup));
            lookup.SetResult(topicArn);
        }
#pragma warning disable CA1031 // False positive: the exception is propagated to all waiters via lookup.SetException.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _topicLookups.TryRemove(KeyValuePair.Create(topicName, lookup));
            lookup.SetException(ex);
            // Observe the fault so cancelling the sole waiter does not raise UnobservedTaskException.
            _ = lookup.Task.Exception;
        }
    }

    // Looks the topic up again, so a topic resources provision created after the listing is found without a restart.
    private async Task<string?> _ResolveTopicAsync(IAmazonSimpleNotificationService snsClient, string topicName)
    {
        var topic = await snsClient.FindTopicAsync(topicName).ConfigureAwait(false);
        var topicArn = topic?.TopicArn;

        if (string.IsNullOrEmpty(topicArn))
        {
            return null;
        }

        _topicArnMaps?.TryAdd(topicName, topicArn);

        return topicArn;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IAmazonSimpleNotificationService? snsClient;
        lock (_clientLock)
        {
            snsClient = _snsClient;
            _snsClient = null;
        }

        if (snsClient is not null)
        {
            await castAndDispose(snsClient).ConfigureAwait(false);
        }

        _topicArnMaps = null;

        return;

        static ValueTask castAndDispose(IDisposable resource)
        {
            if (resource is IAsyncDisposable resourceAsyncDisposable)
            {
                return resourceAsyncDisposable.DisposeAsync();
            }

            resource.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private string _GetBrokerEndpoint()
    {
        var options = sqsOptionsAccessor.Value;
        return AwsBrokerEndpoint.Resolve(options.SnsServiceUrl, "sns", options);
    }

    private sealed class TopicLookup
    {
        private readonly TaskCompletionSource<string?> _completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _started;

        public Task<string?> Task => _completion.Task;

        public void Start(AmazonSnsBusTransport owner, IAmazonSimpleNotificationService snsClient, string topicName)
        {
            if (Interlocked.Exchange(ref _started, 1) == 0)
            {
                _ = owner._RunTopicLookupAsync(snsClient, topicName, this);
            }
        }

        public void SetResult(string? value) => _completion.TrySetResult(value);

        public void SetException(Exception exception) => _completion.TrySetException(exception);
    }
}

internal static partial class AmazonSnsBusTransportLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "SnsTopicMessagePublished",
        Level = LogLevel.Debug,
        Message = "SNS topic message [{NormalizeForAws}] has been published."
    )]
    internal static partial void LogSnsTopicMessagePublished(this ILogger logger, string normalizeForAws);

    [LoggerMessage(
        EventId = 2,
        EventName = "SnsTopicNotFound",
        Level = LogLevel.Warning,
        Message = "SNS topic [{NormalizeForAws}] does not exist; run 'resources provision' to create it"
    )]
    internal static partial void LogSnsTopicNotFound(this ILogger logger, string normalizeForAws);
}
