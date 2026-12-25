// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Transport;

/// <summary>Message queue consumer client interface that defines operations for consuming messages from various message brokers</summary>
/// <remarks>
/// <b>Evolution policy:</b> this is a transport-provider extension point, so it evolves additively.
/// New members ship as default interface methods with a behavior-preserving fallback (see
/// <see cref="ShutdownAsync"/>, <see cref="WaitUntilReadyAsync"/>, and <see cref="DeadLetterAsync"/>); existing member signatures
/// do not change within a major version, so custom transport implementations keep compiling
/// across minor releases and may override new defaults when they can do better.
/// </remarks>
[PublicAPI]
public interface IConsumerClient : IAsyncDisposable
{
    /// <summary>
    /// Shuts down the consumer client while bounding provider-specific in-flight work.
    /// </summary>
    /// <remarks>
    /// Implementations with their own drain stage should honor <paramref name="timeout"/>. The default
    /// delegates to <see cref="IAsyncDisposable.DisposeAsync"/> for providers without an in-flight drain.
    /// The messaging core also bounds how long it waits for this operation.
    /// </remarks>
    /// <param name="timeout">The remaining end-to-end messaging shutdown budget.</param>
    /// <param name="cancellationToken">
    /// Reserved for API consistency. Implementations must complete or safely detach cleanup even when cancellation is requested.
    /// </param>
    ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        return DisposeAsync();
    }

    /// <summary>
    /// Gets the broker address information that this consumer is connected to
    /// </summary>
    BrokerAddress BrokerAddress { get; }

    /// <summary>
    /// Creates (if necessary) and retrieves message-name identifiers from the message broker
    /// </summary>
    /// <param name="messageNames">Names of the requested messages to fetch</param>
    /// <param name="cancellationToken">Token to cancel broker topology provisioning.</param>
    /// <returns>A collection of message-name identifiers returned by the broker</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    ValueTask<ICollection<string>> FetchMessageNamesAsync(
        IEnumerable<string> messageNames,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<ICollection<string>>([.. messageNames]);
    }

    /// <summary>
    /// Subscribes to a set of message names in the message broker
    /// </summary>
    /// <param name="messageNames">Collection of message-name identifiers to subscribe to</param>
    /// <param name="cancellationToken">Token to cancel broker subscription setup.</param>
    /// <returns>A task that represents the asynchronous subscribe operation</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default);

    /// <summary>
    /// Listens for messages from the subscribed message names until <paramref name="cancellationToken"/> is canceled.
    /// </summary>
    /// <remarks>
    /// The returned task is the client's listening loop, so it completes only when <paramref name="cancellationToken"/>
    /// is canceled or the client can no longer receive. A push-based client that starts the broker's own receivers
    /// still waits for cancellation before it returns. Returning normally, or throwing
    /// <see cref="OperationCanceledException"/> from a token of the client's own, while
    /// <paramref name="cancellationToken"/> is not canceled is a failure: the messaging core reports the subscription
    /// unhealthy and rebuilds its clients. On cancellation, stop receiving new deliveries, but leave the in-flight
    /// ones settleable: <see cref="ShutdownAsync"/> drains and closes them.
    /// </remarks>
    /// <param name="timeout">Maximum time to wait when polling for messages</param>
    /// <param name="cancellationToken">Token that stops listening</param>
    /// <returns>A task that completes when listening stops.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// Waits until the consumer is actually ready to receive messages from the transport.
    /// </summary>
    /// <remarks>
    /// Implementations should complete this only after broker-side subscriptions, push consumers,
    /// or poll loops are active enough that a message published after bootstrap will not be missed.
    /// </remarks>
    /// <param name="cancellationToken">Token to cancel the readiness wait.</param>
    ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default)
    {
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Manually commits message offset when the message consumption is complete
    /// </summary>
    /// <param name="sender">
    /// The transport-specific settlement token for the message being committed. This is the exact
    /// opaque value the client passed as the second argument to <see cref="OnMessageCallback"/>
    /// (e.g., a Kafka consume result, a RabbitMQ delivery tag, an SQS receipt handle); callers must
    /// round-trip it unchanged and must not interpret it. <see langword="null"/> when the transport
    /// needs no per-message token, in which case implementations settle their current delivery.
    /// </param>
    /// <param name="cancellationToken">Token to cancel the commit operation. Implementations may treat commit as must-complete.</param>
    /// <returns>A task that represents the asynchronous commit operation</returns>
    ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rejects the message and optionally returns it to the queue for reprocessing
    /// </summary>
    /// <param name="sender">
    /// The transport-specific settlement token for the message being rejected. This is the exact
    /// opaque value the client passed as the second argument to <see cref="OnMessageCallback"/>;
    /// callers must round-trip it unchanged and must not interpret it. <see langword="null"/> when
    /// the transport needs no per-message token, in which case implementations reject their
    /// current delivery.
    /// </param>
    /// <param name="cancellationToken">Token to cancel the reject operation. Implementations may treat reject as must-complete.</param>
    /// <returns>A task that represents the asynchronous reject operation</returns>
    ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rejects the message so the broker hands it out again no sooner than <paramref name="redeliveryDelay"/>. The core
    /// calls it for a delivery it could not take in, because its store failed or its consumer's circuit refused it, so
    /// that delivery does not come straight back and spend the broker's delivery limit while the cause lasts.
    /// </summary>
    /// <remarks>
    /// The default holds the delivery for <paramref name="redeliveryDelay"/> in real time, then calls
    /// <see cref="RejectAsync(object?, CancellationToken)"/>. Override it when the broker can delay the redelivery itself,
    /// such as with a NAK delay, a visibility timeout, a negative-acknowledge delay, or a pending-entry idle time, so the
    /// delivery is released at once.
    /// </remarks>
    /// <param name="sender">
    /// The transport-specific settlement token, exactly as passed to <see cref="OnMessageCallback"/>; see
    /// <see cref="RejectAsync(object?, CancellationToken)"/>.
    /// </param>
    /// <param name="redeliveryDelay">The shortest time before the broker should deliver the message again.</param>
    /// <param name="cancellationToken">
    /// Ends the wait early, so a stopping host does not wait out the delay. The reject itself always runs, because
    /// settlement is must-complete.
    /// </param>
    /// <returns>A task that represents the asynchronous reject operation.</returns>
    ValueTask RejectAsync(object? sender, TimeSpan redeliveryDelay, CancellationToken cancellationToken)
    {
        // A default member cannot resolve the messaging back-off clock, so the hold waits real time; a test transport
        // that steps through the delay overrides this member, as the in-memory transport does.
        return RedeliveryBackoff.DelayThenRejectAsync(
            this,
            sender,
            redeliveryDelay,
            TimeProvider.System,
            cancellationToken
        );
    }

    /// <summary>
    /// Settles a message the core will never deliver to a consumer, such as one no consumer handles or one that cannot
    /// be read, by moving it to the broker's dead-letter destination with a reason. The core calls it after it recorded
    /// the message as poisoned on arrival.
    /// </summary>
    /// <remarks>
    /// The core can call it more than once for one message: it calls it again for each redelivery that arrives after the
    /// message was recorded, because an earlier call may have failed or its process may have stopped before the call. A
    /// broker that keeps every copy can then hold more than one. When the broker did not take the message, leave the
    /// delivery unsettled, whether or not the call throws, so that its redelivery is dead-lettered.
    ///
    /// The default commits the message, as the core did before transports could dead-letter, so a transport without a
    /// dead-letter destination keeps working unchanged. Override it when the broker can keep the message aside: the copy
    /// there lets broker-native tooling inspect or move the message, while the core's own poison record stays the source
    /// for dashboards and replay. A transport that cannot attach <paramref name="reason"/> or
    /// <paramref name="description"/> to the dead-lettered message may drop them.
    /// </remarks>
    /// <param name="sender">
    /// The transport-specific settlement token, exactly as passed to <see cref="OnMessageCallback"/>; see
    /// <see cref="CommitAsync"/>.
    /// </param>
    /// <param name="reason">A short, stable reason code, such as <c>SubscriberNotFound</c>.</param>
    /// <param name="description">A human-readable explanation, or <see langword="null"/> when there is none.</param>
    /// <param name="cancellationToken">
    /// Token to cancel the operation. Implementations may treat dead-lettering as must-complete.
    /// </param>
    /// <returns>A task that represents the asynchronous dead-letter operation.</returns>
    ValueTask DeadLetterAsync(
        object? sender,
        string reason,
        string? description,
        CancellationToken cancellationToken = default
    )
    {
        return CommitAsync(sender, cancellationToken);
    }

    /// <summary>
    /// Pauses message consumption. Idempotent — calling on an already-paused client is a no-op.
    /// In-flight messages being processed are allowed to complete naturally.
    /// No new messages are pulled from the broker after this call returns.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the pause operation.</param>
    ValueTask PauseAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Resumes message consumption. Idempotent — calling on an already-running client is a no-op.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the resume operation.</param>
    ValueTask ResumeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the callback invoked when a message is received from the broker. The second argument is
    /// the transport-specific settlement token to round-trip into <see cref="CommitAsync"/> or
    /// <see cref="RejectAsync(object?, CancellationToken)"/>. Attached via <see cref="AttachCallbacks"/>.
    /// </summary>
    Func<TransportMessage, object?, Task>? OnMessageCallback { get; }

    /// <summary>
    /// Gets the callback invoked when logging events occur in the consumer client.
    /// Attached via <see cref="AttachCallbacks"/>.
    /// </summary>
    Action<LogMessageEventArgs>? OnLogCallback { get; }

    /// <summary>
    /// Attaches the message and log callbacks in one operation, replacing any previously attached
    /// callbacks (<see langword="null"/> detaches). Attach before <see cref="ListeningAsync"/>;
    /// swapping callbacks while the client is listening is not supported.
    /// </summary>
    /// <param name="onMessage">The callback invoked for each received message, or <see langword="null"/> for a client that does not consume (e.g., topology-only usage).</param>
    /// <param name="onLog">The callback invoked for transport log events, or <see langword="null"/> to drop them.</param>
    void AttachCallbacks(Func<TransportMessage, object?, Task>? onMessage, Action<LogMessageEventArgs>? onLog);

    /// <summary>
    /// Attaches the callback a client invokes after it re-established its broker subscription on its own, without the
    /// messaging core rebuilding it, replacing any previously attached callback (<see langword="null"/> detaches).
    /// </summary>
    /// <remarks>
    /// The core attaches it to every-instance clients (<see cref="ConsumerSubscriptionKind.EveryInstance"/>), whose
    /// subscriptions have no backlog: a consumer that mirrors state must learn that messages published while the
    /// subscription was down never reached it. A client that recovers its connection internally, such as through a
    /// client library's automatic topology recovery, invokes the callback once the recovered subscription receives
    /// again. A client that never recovers internally, and instead fails so that the core rebuilds it, can keep this
    /// default no-op: the core raises the same signal after every rebuild.
    /// </remarks>
    /// <param name="onReestablished">
    /// The callback to invoke after an internal re-establishment, or <see langword="null"/> to detach it.
    /// </param>
    void AttachReestablishedCallback(Func<CancellationToken, Task>? onReestablished) { }
}
