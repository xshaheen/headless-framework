// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Transport;

namespace Headless.Messaging.Internal;

/// <summary>
/// Shared send-and-trace kernel for direct publishers (<see cref="Bus"/> and <see cref="Queue"/>).
/// Handles serialization, transport send, and native <c>message.publish</c> span + metric emission so neither
/// publisher duplicates the pattern.
/// </summary>
internal static class DirectPublisherCore
{
    /// <summary>Serializes <paramref name="message"/> and sends it through the transport, tracing the send.</summary>
    /// <returns>
    /// <see langword="true"/> when the message was handed to the transport; <see langword="false"/> when its delivery
    /// deadline passed before the send, so it was dropped without contacting the broker.
    /// </returns>
    internal static async Task<bool> SendAsync(
        Message message,
        MessageLane lane,
        IMessageSerializer serializer,
        BrokerAddress brokerAddress,
        Func<TransportMessage, CancellationToken, Task<OperateResult>> sendTransport,
        MessagingTelemetry telemetry,
        TimeSpan transportPublishTimeout,
        TimeProvider timeProvider,
        TimeProvider backoffClock,
        Func<TransportMessage, CancellationToken, ValueTask<TransportMessage>>? prepareTransport,
        CancellationToken cancellationToken
    )
    {
        var transportMsg = await serializer
            .SerializeToTransportMessageAsync(message, cancellationToken)
            .ConfigureAwait(false);

        if (prepareTransport is not null)
        {
            transportMsg = await prepareTransport(transportMsg, cancellationToken).ConfigureAwait(false);
        }

        // A Direct send has no relay to catch an expired message later, so the last instant before the broker call is
        // where its delivery deadline is enforced.
        if (DeliverByEnvelope.IsExpired(transportMsg.Headers, timeProvider.GetUtcNow()))
        {
            return false;
        }

        // The deadline above is an app-clock instant; the publish timeout waits out the broker on the back-off clock.
        using var timeoutCts = new CancellationTokenSource(transportPublishTimeout, backoffClock);

        // A caller token that can never be cancelled contributes nothing to the linked source, so skip
        // building one — the timeout source alone carries identical cancellation semantics.
        using var publishCts = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : null;
        var publishToken = publishCts?.Token ?? timeoutCts.Token;

        var traceHandle = _TracingBeforeSend(transportMsg, lane, brokerAddress, timeProvider, telemetry);
        try
        {
            var result = await sendTransport(transportMsg, publishToken).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var ex = new MessageSendFailedException(result.ToString(), result.Exception);
                _TracingErrorSend(traceHandle, transportMsg, lane, brokerAddress, ex, timeProvider, telemetry);
                throw ex;
            }

            _TracingAfterSend(traceHandle, transportMsg, lane, brokerAddress, timeProvider, telemetry);
            return true;
        }
        catch (OperationCanceledException ex)
        {
            // Cancellation can race transport acceptance. Diagnose the outcome as ambiguous while
            // preserving the caller's original cancellation exception.
            telemetry.PublishAmbiguous(
                traceHandle.Activity,
                transportMsg,
                brokerAddress,
                ex,
                telemetry.Masker,
                traceHandle.ElapsedMs(timeProvider),
                lane
            );

            cancellationToken.ThrowIfCancellationRequested();

            if (!timeoutCts.IsCancellationRequested)
            {
                throw new MessageSendFailedException("The transport cancelled the publish on its own.", ex);
            }

            throw;
        }
        catch (Exception e) when (e is not MessageSendFailedException)
        {
            try
            {
                _TracingErrorSend(traceHandle, transportMsg, lane, brokerAddress, e, timeProvider, telemetry);
            }
#pragma warning disable ERP022 // Intentional: tracing failure should not mask the original exception
            catch
            {
                // Tracing failure should not mask the original exception.
            }
#pragma warning restore ERP022

            throw;
        }
    }

    private static MessagingTraceHandle _TracingBeforeSend(
        TransportMessage message,
        MessageLane lane,
        BrokerAddress brokerAddress,
        TimeProvider timeProvider,
        MessagingTelemetry telemetry
    )
    {
        MessageEventCounterSource.Log.WritePublishMetrics();

        if (!telemetry.IsEnabled)
        {
            return default;
        }

        var startedAt = timeProvider.GetTimestamp();
        var activity = telemetry.PublishStart(
            message,
            lane,
            brokerAddress,
            timeProvider.GetUtcNow().ToUnixTimeMilliseconds()
        );

        return new MessagingTraceHandle(activity, startedAt);
    }

    private static void _TracingAfterSend(
        MessagingTraceHandle traceHandle,
        TransportMessage message,
        MessageLane lane,
        BrokerAddress brokerAddress,
        TimeProvider timeProvider,
        MessagingTelemetry telemetry
    )
    {
        if (!traceHandle.IsRecording)
        {
            return;
        }

        telemetry.PublishStop(
            traceHandle.Activity,
            message,
            brokerAddress,
            timeProvider.GetUtcNow(),
            traceHandle.ElapsedMs(timeProvider)!.Value,
            lane
        );
    }

    private static void _TracingErrorSend(
        MessagingTraceHandle traceHandle,
        TransportMessage message,
        MessageLane lane,
        BrokerAddress brokerAddress,
        Exception exception,
        TimeProvider timeProvider,
        MessagingTelemetry telemetry
    )
    {
        if (!traceHandle.IsRecording)
        {
            return;
        }

        telemetry.PublishError(
            traceHandle.Activity,
            message,
            brokerAddress,
            exception,
            telemetry.Masker,
            traceHandle.ElapsedMs(timeProvider),
            lane
        );
    }
}
