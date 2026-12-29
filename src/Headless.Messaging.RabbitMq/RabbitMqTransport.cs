// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Headless.Messaging.RabbitMq;

internal sealed class RabbitMqTransport(
    ILogger<RabbitMqTransport> logger,
    IConnectionChannelPool connectionChannelPool,
    MessageLane lane = MessageLane.Bus,
    TimeProvider? timeProvider = null,
    bool deadLettering = false
) : IBusTransport, IQueueTransport
{
    // RabbitMQ rejects per-message expiration above 2^32 - 1 ms (~49.7 days) with 406 PRECONDITION_FAILED; longer
    // deadlines are left to the consumer's DeliverByEnvelope check instead.
    private static readonly TimeSpan _MaxPerMessageTtl = TimeSpan.FromMilliseconds(uint.MaxValue);

    private readonly IConnectionChannelPool _connectionChannelPool = connectionChannelPool;
    private readonly string _exchange = RabbitMqPhysicalAddress.Exchange(connectionChannelPool.Exchange, lane);
    private readonly MessageLane _lane = lane;
    private readonly ILogger _logger = logger;

    // The remaining-time TTL is an application-recorded deadline read at send; the system clock is the default so
    // existing direct constructions keep working.
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    // Set once DisposeAsync runs: a later send fails instead of reaching the broker.
    private int _disposed;

    public BrokerAddress BrokerAddress => new("rabbitmq", _connectionChannelPool.HostAddress);

    public async Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return OperateResult.Failed(new ObjectDisposedException(nameof(RabbitMqTransport)));
        }

        cancellationToken.ThrowIfCancellationRequested();
        RabbitMqValidation.ValidateMessageName(message.Name);
        var routingKey = RabbitMqPhysicalAddress.RoutingKey(_lane, message.Name);

        // The broker would keep a body over the consumers' inbound limit, and the client of every consumer it reaches
        // would close its connection on it, so the message would block its queue for good.
        if ((uint)message.Body.Length > _connectionChannelPool.MaxMessageBodySize)
        {
            var description = string.Create(
                CultureInfo.InvariantCulture,
                $"The {message.Body.Length}-byte body of message '{message.Id}' exceeds the {_connectionChannelPool.MaxMessageBodySize}-byte limit a RabbitMQ consumer can receive (ConnectionFactory.MaxInboundMessageBodySize)."
            );

            return BrokerFailures.MessageTooLarge(description);
        }

        IChannel? channel = null;
        var publishing = false;
        try
        {
            if (_lane == MessageLane.Queue)
            {
                await _connectionChannelPool
                    .EnsureQueueForPublishAsync(message.Name, cancellationToken)
                    .ConfigureAwait(false);
            }

            channel = await _connectionChannelPool.Rent(cancellationToken).ConfigureAwait(false);

            var props = new BasicProperties
            {
                MessageId = message.Id,
                DeliveryMode = DeliveryModes.Persistent,
                Headers = message.Headers.ToDictionary(x => x.Key, object? (x) => x.Value, StringComparer.Ordinal),
            };

            // A deadline the broker can enforce itself: with a per-message TTL an undelivered message, or a request
            // whose caller stopped waiting, expires inside the queue instead of lingering past the instant nobody may
            // consume it at.
            // With dead-lettering on, a message the broker expires moves to a dead-letter queue nothing reads, so the
            // host sets no TTL and the consumer's deadline check drops the message when it reads it instead.
            if (
                !deadLettering
                && DeliverByEnvelope.GetTimeToLive(_lane, message.Headers, _timeProvider.GetUtcNow()) is { } remaining
                && remaining <= _MaxPerMessageTtl
            )
            {
                // RabbitMQ takes the TTL in milliseconds as a string. A sub-millisecond remainder would truncate to
                // "0", which RabbitMQ reads as "expire unless a consumer takes it at once", so it rounds up.
                props.Expiration = Math.Max(1L, (long)remaining.TotalMilliseconds)
                    .ToString(CultureInfo.InvariantCulture);
            }

            // A Queue-lane message must reach its queue, so the broker returns one it cannot route instead of dropping
            // it, and with publisher confirms the client fails the publish. A Bus message with no subscribed identity
            // has nobody to reach, which is not a failure.
            publishing = true;
            await channel
                .BasicPublishAsync(
                    _exchange,
                    routingKey,
                    mandatory: _lane == MessageLane.Queue,
                    props,
                    message.Body,
                    cancellationToken
                )
                .ConfigureAwait(false);

            var messageName = message.Name;
            var messageId = message.Id;
            _logger.MessagePublished(messageName, messageId);

            return OperateResult.Success;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (ex is PublishReturnException)
            {
                // The queue this process declared is gone (an operator deleted it); declare it again on the next try.
                _connectionChannelPool.ForgetQueueForPublish(message.Name);
            }

            if (ex is AlreadyClosedException && channel?.IsOpen == true)
            {
                // There are cases when channel's property IsOpen returns true, but the connection is actually closed, e.g. https://github.com/rabbitmq/rabbitmq-dotnet-client/issues/1871
                // This is a workaround to abort the channel in this case to avoid returning a faulty channel back to the pool.

                _logger.ChannelStateInconsistencyDetected();

                await channel.DisposeAsync().ConfigureAwait(false);
            }

            var wrapperEx = new MessageSendFailedException(ex.Message, ex);

            var errors = new OperateError
            {
                Code = ex.HResult.ToString(CultureInfo.InvariantCulture),
                Description = ex.Message,
            };

            if (IsBrokerUnreachable(ex))
            {
                return OperateResult.BrokerUnreachable(wrapperEx, errors);
            }

            // Without publisher confirms a publish returns before the broker answers, so the channel close it causes
            // can reach a later publish that rented the same channel. Only a close this send awaited belongs to this
            // message: a queue declare is a round trip, and a confirmed publish waits for the broker.
            var refusalIsThisMessages = !publishing || _connectionChannelPool.PublishConfirms;

            if (publishing && refusalIsThisMessages && IsMessageRejected(ex))
            {
                return BrokerFailures.MessageRejected(ex.Message, ex, errors);
            }

            return refusalIsThisMessages && IsAccessDenied(ex)
                ? OperateResult.Permanent(wrapperEx, errors)
                : OperateResult.Failed(wrapperEx, errors);
        }
        finally
        {
            if (channel != null)
            {
                _connectionChannelPool.Return(channel);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        Volatile.Write(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    // A lost or refused connection counts; a channel the broker closed over this message (a missing exchange, a denied
    // access) is a refusal, so it does not.
    internal static bool IsBrokerUnreachable(Exception exception)
    {
        if (
            exception is BrokerUnreachableException or ConnectFailureException
            || BrokerFailures.IsConnectivity(exception)
        )
        {
            return true;
        }

        return exception is OperationInterruptedException { ShutdownReason: { } reason }
            && (reason.Initiator == ShutdownInitiator.Library || reason.ReplyCode == Constants.ConnectionForced);
    }

    // The broker closes the channel with 406 PRECONDITION_FAILED when a published message breaks one of its rules, a
    // body over max_message_size among them, so the same message fails every time. Only a close the publish itself
    // caused counts: a queue declared with other arguments also answers 406, and that is topology a deploy fixes.
    internal static bool IsMessageRejected(Exception exception) =>
        exception
            is OperationInterruptedException
            {
                ShutdownReason: { Initiator: ShutdownInitiator.Peer, ReplyCode: Constants.PreconditionFailed },
            };

    // 403 ACCESS_REFUSED: the user may not write to the exchange or configure the queue, which no resend fixes until an
    // operator grants the permission. A missing exchange (404 NOT_FOUND) is not here: it may still be provisioned.
    internal static bool IsAccessDenied(Exception exception) =>
        exception
            is OperationInterruptedException
            {
                ShutdownReason: { Initiator: ShutdownInitiator.Peer, ReplyCode: Constants.AccessRefused },
            };
}

internal static partial class RabbitMqTransportLog
{
    [LoggerMessage(
        EventId = 3004,
        Level = LogLevel.Debug,
        Message = "Headless message '{Name}' published, internal id '{Id}'"
    )]
    internal static partial void MessagePublished(this ILogger logger, string name, string? id);

    [LoggerMessage(
        EventId = 3007,
        Level = LogLevel.Warning,
        Message = "Channel state inconsistency detected: channel is reported as open, but its underlying connection is closed. Forcing channel closure."
    )]
    internal static partial void ChannelStateInconsistencyDetected(this ILogger logger);
}
