// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Transport;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;

namespace Headless.Messaging.Nats;

internal sealed class NatsTransport(
    ILogger<NatsTransport> logger,
    INatsConnectionPool connectionPool,
    NatsStreamProvisioner streamProvisioner,
    MessageLane lane = MessageLane.Bus,
    NatsExternalSubjects? externalSubjects = null
) : IBusTransport, IQueueTransport
{
    private readonly NatsExternalSubjects _externalSubjects = externalSubjects ?? NatsExternalSubjects.Empty;

    // Set once DisposeAsync runs: a later send fails instead of reaching the broker.
    private int _disposed;

    public BrokerAddress BrokerAddress => new("nats", connectionPool.ServersAddress);

    public async Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return OperateResult.Failed(new ObjectDisposedException(nameof(NatsTransport)));
        }

        string? subject = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var connection = connectionPool.GetConnection();
            // NatsJSContext is a stateless wrapper around the connection, so it's safe to create per call.
            var js = new NatsJSContext(connection);

            var external = _externalSubjects.Find(lane, message.Name);
            subject = external is null
                ? ResolveSubject(message, lane, logger, streamProvisioner.HostPrefix)
                : ResolveExternalSubject(message, external);

            // The stream is the deployment's, made by resources provision: a publish never creates or checks it.
            var ack = await js.PublishAsync(
                    subject: subject,
                    data: message.Body,
                    serializer: NatsRawSerializer<ReadOnlyMemory<byte>>.Default,
                    opts: CreatePublishOpts(message),
                    headers: CreatePublishHeaders(message),
                    cancellationToken: cancellationToken
                )
                .ConfigureAwait(false);

            if (ack.Error is not null)
            {
                var reason = string.Create(
                    CultureInfo.InvariantCulture,
                    $"NATS publish error {ack.Error.Code} ({ack.Error.ErrCode}): {ack.Error.Description}"
                );

                return ack.Error.ErrCode == JetStreamMessageTooLargeErrCode
                    ? BrokerFailures.MessageTooLarge(reason)
                    : OperateResult.Failed(new PublisherSentFailedException(reason));
            }

            if (ack.Seq == 0)
            {
                return _FailNoStream(
                    message.Name,
                    subject,
                    "was not acknowledged by any stream (seq=0)",
                    inner: null,
                    streamMissingConfirmed: true
                );
            }

            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogNatsStreamMessagePublished(message.Name, ack.Seq);
            }

            return OperateResult.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Don't wrap the caller's cancellation as a publish failure. Any other cancellation is a failed send the
            // outbox retries.
            throw;
        }
        catch (NatsJSPublishNoResponseException ex)
        {
            // NATS.Net retries a publish no stream answers, then throws this rather than returning a seq=0 ack. A lost
            // or late acknowledgement ends the same way, so the message cannot claim the stream is gone.
            return _FailNoStream(
                message.Name,
                subject ?? NatsPhysicalAddress.Subject(streamProvisioner.HostPrefix, lane, message.Name),
                "got no acknowledgement: no stream captures the subject, or the acknowledgement was lost or late",
                ex,
                streamMissingConfirmed: false
            );
        }
        catch (Exception ex)
        {
            var failure = new PublisherSentFailedException(ex.Message, ex);

            if (IsBrokerUnreachable(ex))
            {
                return OperateResult.BrokerUnreachable(failure);
            }

            return IsMessageTooLarge(ex)
                ? BrokerFailures.MessageTooLarge(ex.Message, ex)
                : OperateResult.Failed(failure);
        }
    }

    // JetStream's JSStreamMessageExceedsMaximumErr: the body is over the stream's max_msg_size.
    internal const int JetStreamMessageTooLargeErrCode = 10054;

    // The client refuses a body over the server's max_payload before sending it; the same body fails every time. A
    // permissions violation is not here: the server reports it apart from the publish, which only goes unanswered.
    internal static bool IsMessageTooLarge(Exception exception) => exception is NatsPayloadTooLargeException;

    // A lost connection or a server that does not answer counts; an oversized payload or no responder does not.
    internal static bool IsBrokerUnreachable(Exception exception) =>
        exception is NatsConnectionFailedException or NatsTimeoutException or NatsNoReplyException
        || BrokerFailures.IsConnectivity(exception);

    public ValueTask DisposeAsync()
    {
        Volatile.Write(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    internal static NatsHeaders? CreatePublishHeaders(TransportMessage message)
    {
        NatsHeaders? headers = null;
        foreach (var header in message.Headers)
        {
            if (
                header.Value is not null
                && !string.Equals(header.Key, NatsMessagingHeaders.ExternalSubject, StringComparison.Ordinal)
            )
            {
                headers ??= [];
                headers[header.Key] = header.Value;
            }
        }

        return headers;
    }

    /// <summary>
    /// Reads received NATS headers into transport headers, keeping the first value of a repeated header.
    /// </summary>
    internal static Dictionary<string, string?> ReadHeaders(NatsHeaders? natsHeaders)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal);

        if (natsHeaders is { Count: > 0 })
        {
            foreach (var (key, values) in natsHeaders)
            {
                headers[key] = values.Count > 0 ? values[0] : null;
            }
        }

        return headers;
    }

    internal static NatsJSPubOpts CreatePublishOpts(TransportMessage message)
    {
        return new NatsJSPubOpts { MsgId = message.Id };
    }

    // No stream captures the subject: the deploy step did not provision it, or it was deleted or changed since.
    private OperateResult _FailNoStream(
        string messageName,
        string subject,
        string outcome,
        Exception? inner,
        bool streamMissingConfirmed
    )
    {
        var streamName = streamProvisioner.StreamName(lane, messageName);
        var message =
            $"NATS JetStream publish to subject '{subject}' {outcome}; "
            + (
                streamMissingConfirmed
                    ? $"stream '{streamName}' does not capture the subject. "
                    : $"check that stream '{streamName}' exists and captures the subject. "
            )
            + NatsTopologyErrors.Remedy;

        return OperateResult.Failed(new PublisherSentFailedException(message, inner));
    }

    /// <summary>
    /// Returns the subject a message of an external binding goes to: the subject stored with it when its publish request
    /// was created, or the binding's literal filter. Unlike a shard, an invalid subject never falls back to another one.
    /// </summary>
    /// <exception cref="InvalidOperationException">The message has no valid subject.</exception>
    internal static string ResolveExternalSubject(TransportMessage message, NatsExternalBinding binding) =>
        binding.PublishSubject(
            message.Headers.TryGetValue(NatsMessagingHeaders.ExternalSubject, out var computed) ? computed : null
        );

    internal static string ResolveSubject(
        TransportMessage message,
        MessageLane lane = MessageLane.Bus,
        ILogger? logger = null,
        string hostPrefix = ""
    )
    {
        if (
            !message.Headers.TryGetValue(NatsMessagingHeaders.SubjectShard, out var shard)
            || string.IsNullOrWhiteSpace(shard)
        )
        {
            return NatsPhysicalAddress.Subject(hostPrefix, lane, message.Name);
        }

        try
        {
            return NatsPhysicalAddress.Subject(hostPrefix, lane, $"{message.Name}.{NatsSubjectShard.Validate(shard)}");
        }
        catch (InvalidOperationException ex)
        {
            logger?.LogInvalidSubjectShard(shard, ex.Message);
            return NatsPhysicalAddress.Subject(hostPrefix, lane, message.Name);
        }
    }
}

internal static partial class NatsTransportLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "NatsStreamMessagePublished",
        Level = LogLevel.Debug,
        Message = "NATS stream message [{Name}] published, seq={Seq}."
    )]
    internal static partial void LogNatsStreamMessagePublished(this ILogger logger, string name, ulong seq);

    [LoggerMessage(
        EventId = 2,
        EventName = "NatsInvalidSubjectShard",
        Level = LogLevel.Warning,
        Message = "NATS SubjectShard '{Shard}' is invalid and will be ignored: {Reason}. Falling back to base subject."
    )]
    internal static partial void LogInvalidSubjectShard(this ILogger logger, string shard, string reason);
}
