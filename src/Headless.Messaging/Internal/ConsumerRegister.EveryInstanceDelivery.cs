// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Headless.Messaging.Retry;
using Headless.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Internal;

/// <summary>
/// Delivery for every-instance subscriptions, which is at most once and keeps no state, plus the queue that runs their
/// <see cref="IOnSubscriptionEstablished"/> hooks in establishment order.
/// </summary>
internal sealed partial class ConsumerRegister
{
    // The establishment hooks of each every-instance subscription in this process, keyed by handle name. Kept across
    // rebuilds on purpose: the generation count is what tells a consumer that an earlier subscription existed, so
    // messages published between the two may never have arrived.
    private readonly ConcurrentDictionary<string, EstablishmentChain> _establishments = new(StringComparer.Ordinal);

    /// <summary>
    /// Raises one establishment of an every-instance subscription: at startup, after each rebuild, and when the client
    /// reports that it recovered on its own. The hooks run off the caller, after the previous establishment's hooks of
    /// the same subscription, so they keep establishment order without anyone holding the restart gate for them. The
    /// returned task completes when this establishment's hooks finish or time out, and never faults.
    /// </summary>
    private Task _RaiseSubscriptionEstablished(
        string handleName,
        IReadOnlyList<ConsumerExecutorDescriptor> descriptors,
        CancellationToken cancellationToken
    )
    {
        return _establishments
            .GetOrAdd(handleName, static _ => new EstablishmentChain())
            .Append((previous, generation) => _NotifyAfterAsync(previous, descriptors, generation, cancellationToken));
    }

    private async Task _NotifyAfterAsync(
        Task previous,
        IReadOnlyList<ConsumerExecutorDescriptor> descriptors,
        long generation,
        CancellationToken cancellationToken
    )
    {
        await previous.ConfigureAwait(false);

        try
        {
            await _NotifySubscriptionEstablishedAsync(descriptors, generation, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client generation stopped; a later establishment raises its own hooks.
        }
    }

    /// <summary>
    /// Calls <see cref="IOnSubscriptionEstablished"/> on every consumer class of one every-instance subscription for
    /// one establishment, each bounded by <see cref="MessagingOptions.SubscriptionEstablishedTimeout"/>.
    /// </summary>
    private async Task _NotifySubscriptionEstablishedAsync(
        IReadOnlyList<ConsumerExecutorDescriptor> descriptors,
        long generation,
        CancellationToken cancellationToken
    )
    {
        // Only a generated consumer class that implements the hook carries one; a runtime subscription never does.
        foreach (
            var consumer in descriptors
                .Where(static x => x.OnSubscriptionEstablished is not null)
                .GroupBy(static x => x.ConsumerType)
        )
        {
            var onSubscriptionEstablished = consumer.First().OnSubscriptionEstablished!;
            var identity = consumer.First().ConsumerIdentity!;
            var context = new SubscriptionEstablishedContext(
                identity,
                [.. consumer.Select(static x => x.MessageName).Distinct(StringComparer.Ordinal)],
                IsReconnect: generation > 1,
                generation
            );

            cancellationToken.ThrowIfCancellationRequested();
            var timeout = _options.SubscriptionEstablishedTimeout;
            // The bound rides out a hook that hangs, like RetryPolicy.OnTerminalTimeout, so it runs on the back-off
            // clock: a host whose app clock a test holds still must still finish startup past a stuck hook.
            using var timeoutCts = new CancellationTokenSource(timeout, _backoffClock);
            using var hookCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            var hook = _InvokeSubscriptionEstablishedAsync(onSubscriptionEstablished, context, hookCts.Token);

            try
            {
                // Waits on the token too, so a hook that ignores it still releases the establishments queued behind it.
                await hook.WaitAsync(hookCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                hook.Forget();
                throw;
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                hook.Forget();
                _logger.SubscriptionEstablishedHookTimedOut(LogSanitizer.Sanitize(identity), timeout, generation);
            }
            catch (Exception ex)
            {
                _logger.SubscriptionEstablishedHookFailed(ex, LogSanitizer.Sanitize(identity), generation);
            }
        }
    }

    private async Task _InvokeSubscriptionEstablishedAsync(
        SubscriptionEstablishedDispatch onSubscriptionEstablished,
        SubscriptionEstablishedContext context,
        CancellationToken cancellationToken
    )
    {
        // The generated call builds the consumer the way its delivery dispatch does, preferring the scope's own
        // registration, and releases only an instance it created.
        await using var scope = serviceScopeFactory.CreateAsyncScope();
        await onSubscriptionEstablished(scope.ServiceProvider, context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Delivers one message of an every-instance subscription: receive middleware, the contract-version check, and
    /// deserialization run as on the durable path, then the consumer runs in a fresh scope and the message is committed.
    /// </summary>
    /// <remarks>
    /// Delivery is at most once by design, so nothing durable is involved: no inbox row or admission, no reservation or
    /// lease, no retry pipeline, no circuit breaker, and no dashboard row. A consumer failure, a receive-stage reject,
    /// and a message no consumer on the subscription handles are logged, counted, and committed; none is requeued,
    /// because a per-process subscription has no one else to redeliver to and a poison message would loop forever.
    /// </remarks>
    private async Task _OnEveryInstanceMessageAsync(
        IConsumerClient client,
        ConsumerSubscriptionKey subscriptionKey,
        TransportMessage transportMessage,
        object? sender,
        CancellationToken hostShutdownToken
    )
    {
        var commitAttempted = false;
        var consumeOutcomeRecorded = false;
        var receiveOutcomeCancelled = new StrongBox<bool>(value: false);
        MessagingTraceHandle traceHandle = default;
        var lane = subscriptionKey.Lane;
        var consumerIdentity = subscriptionKey.SubscriptionName;

        try
        {
            var name = transportMessage.Name;
            _selector.TryGetMessageNameExecutor(name, subscriptionKey, out var executor);
            IRuntimeMessageHandlerInvoker? runtimeHandler = null;
            if (
                executor is { Dispatch: null, HandlerId: { Length: > 0 } handlerId }
                && _runtimeConsumers is not null
                && !_runtimeConsumers.TryGetInvoker(
                    executor.MessageName,
                    executor.SubscriptionName,
                    handlerId,
                    executor.Lane,
                    out runtimeHandler
                )
            )
            {
                executor = null;
            }

            consumerIdentity = executor?.ResolvedConsumerIdentity ?? consumerIdentity;

            // Replaces whatever the publisher sent, so the header always names the consumer that received it.
            transportMessage.Headers[Headers.ConsumerIdentity] = consumerIdentity;

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.MessageReceived(
                    LogSanitizer.Sanitize(transportMessage.Id),
                    LogSanitizer.Sanitize(transportMessage.Name)
                );
            }

            traceHandle = _TracingBefore(transportMessage, lane, client.BrokerAddress);

            // Past its delivery deadline the message is dropped before any middleware or consumer runs: the publisher
            // said nobody can use it after that instant, and an every-instance delivery has no storage row to carry
            // the reason, so the drop is visible only here.
            if (DeliverByEnvelope.IsExpired(transportMessage.Headers, _timeProvider.GetUtcNow()))
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.MessageDeliverByExceededOnReceive(
                        LogSanitizer.Sanitize(transportMessage.Id),
                        LogSanitizer.Sanitize(transportMessage.Name),
                        LogSanitizer.Sanitize(consumerIdentity)
                    );
                }

                _telemetry.Metrics.RecordReceiveOutcome(MessagingMetrics.ReceiveOutcomeExpired);
                _telemetry.Metrics.RecordEveryInstanceDelivery(
                    consumerIdentity,
                    "dropped",
                    typeof(MessageDeliverByExceededException).FullName
                );
                traceHandle.Activity?.SetTag(
                    MessagingMetrics.TagReceiveOutcome,
                    MessagingMetrics.ReceiveOutcomeExpired
                );

                _TracingAfter(traceHandle, transportMessage, client.BrokerAddress);
                consumeOutcomeRecorded = true;

                // Settlement is must-complete: never abandon a commit on host shutdown.
                commitAttempted = true;
                await client.CommitAsync(sender, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (executor is null)
            {
                var notFound = new SubscriberNotFoundException(
                    $"Message can not be found subscriber. Name:{LogSanitizer.Sanitize(name)}, "
                        + $"Subscription:{LogSanitizer.Sanitize(subscriptionKey.SubscriptionName)}."
                );
                _DropEveryInstanceMessage(transportMessage, consumerIdentity, notFound, notFound.Message);
                _TracingError(traceHandle, transportMessage, client.BrokerAddress, notFound);
                consumeOutcomeRecorded = true;
            }
            else
            {
                consumeOutcomeRecorded = await _ReceiveAndConsumeEveryInstanceAsync(
                        client,
                        subscriptionKey,
                        executor,
                        runtimeHandler,
                        transportMessage,
                        traceHandle,
                        receiveOutcomeCancelled,
                        hostShutdownToken
                    )
                    .ConfigureAwait(false);
            }

            // Settlement is must-complete: never abandon a commit on host shutdown.
            commitAttempted = true;
            await client.CommitAsync(sender, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException e)
            when ((receiveOutcomeCancelled.Value || hostShutdownToken.IsCancellationRequested) && !commitAttempted)
        {
            // Reject when the host is stopping or receive middleware handed the delivery back: the message did not
            // fail, so this process may still take it if its subscription survives.
            _logger.LogProcessReceivedMessageFailed(e, transportMessage);
            await client.RejectAsync(sender, CancellationToken.None).ConfigureAwait(false);
            traceHandle.Activity?.Dispose();
        }
        catch (Exception e)
        {
            // A fault outside the consumer is the core's or the transport's, so a redelivery would fault the same way:
            // a requeue on a per-process subscription only loops. Commit instead, like a consumer failure.
            _logger.EveryInstanceDeliveryFaulted(
                e,
                LogSanitizer.Sanitize(consumerIdentity),
                LogSanitizer.Sanitize(transportMessage.Headers.TryGetValue(Headers.MessageId, out var id) ? id : null),
                LogSanitizer.Sanitize(
                    transportMessage.Headers.TryGetValue(Headers.MessageName, out var messageName) ? messageName : null
                )
            );

            if (!consumeOutcomeRecorded)
            {
                _telemetry.Metrics.RecordEveryInstanceDelivery(consumerIdentity, "dropped", e.GetType().FullName);
                _TracingError(traceHandle, transportMessage, client.BrokerAddress, e);
            }

            if (!commitAttempted)
            {
                await _CommitFaultedEveryInstanceMessageAsync(client, transportMessage, sender).ConfigureAwait(false);
            }
        }
    }

    private async Task _CommitFaultedEveryInstanceMessageAsync(
        IConsumerClient client,
        TransportMessage transportMessage,
        object? sender
    )
    {
        try
        {
            await client.CommitAsync(sender, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogProcessReceivedMessageFailed(ex, transportMessage);
        }
    }

    /// <summary>
    /// Runs the receive stage and the consumer of one every-instance delivery. Returns whether the consume outcome was
    /// recorded on the trace; an exception it lets escape is a cancellation or a fault outside the consumer.
    /// </summary>
    private async Task<bool> _ReceiveAndConsumeEveryInstanceAsync(
        IConsumerClient client,
        ConsumerSubscriptionKey subscriptionKey,
        ConsumerExecutorDescriptor executor,
        IRuntimeMessageHandlerInvoker? runtimeHandler,
        TransportMessage transportMessage,
        MessagingTraceHandle traceHandle,
        StrongBox<bool> receiveOutcomeCancelled,
        CancellationToken hostShutdownToken
    )
    {
        var consumerIdentity = executor.ResolvedConsumerIdentity;
        ReceiveRingOutcome receiveOutcome;

        try
        {
            receiveOutcome = await _RunReceiveRingAsync(
                    transportMessage,
                    executor,
                    subscriptionKey.Lane,
                    RunInnerReceive,
                    hostShutdownToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!RetryHelper.IsCancellation(ex, hostShutdownToken))
        {
            // A contract-version mismatch or a deserialization failure with no receive middleware to convert it.
            receiveOutcome = new ReceiveRingOutcome(ReceiveRingResult.Rejected, Exception: ex);
        }

        switch (receiveOutcome.Result)
        {
            case ReceiveRingResult.Skipped:
                _telemetry.Metrics.RecordReceiveOutcome(MessagingMetrics.ReceiveOutcomeSkipped);
                _telemetry.Metrics.RecordEveryInstanceDelivery(consumerIdentity, "skipped");
                traceHandle.Activity?.SetTag(
                    MessagingMetrics.TagReceiveOutcome,
                    MessagingMetrics.ReceiveOutcomeSkipped
                );
                _TracingAfter(traceHandle, transportMessage, client.BrokerAddress);
                return true;
            case ReceiveRingResult.Cancelled:
                receiveOutcomeCancelled.Value = true;
                _telemetry.Metrics.RecordReceiveOutcome(MessagingMetrics.ReceiveOutcomeCancelled);
                traceHandle.Activity?.SetTag(
                    MessagingMetrics.TagReceiveOutcome,
                    MessagingMetrics.ReceiveOutcomeCancelled
                );
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.ReceiveOutcomeCancelled(
                        LogSanitizer.Sanitize(transportMessage.Id),
                        LogSanitizer.Sanitize(transportMessage.Name),
                        LogSanitizer.Sanitize(consumerIdentity)
                    );
                }

                throw receiveOutcome.Exception!;
            case ReceiveRingResult.Rejected:
            {
                var reason = receiveOutcome.OutcomeReason ?? receiveOutcome.Exception!.ExpandMessage();
                _telemetry.Metrics.RecordReceiveOutcome(MessagingMetrics.ReceiveOutcomeRejected);
                traceHandle.Activity?.SetTag(
                    MessagingMetrics.TagReceiveOutcome,
                    MessagingMetrics.ReceiveOutcomeRejected
                );
                _DropEveryInstanceMessage(transportMessage, consumerIdentity, receiveOutcome.Exception, reason);
                _TracingError(traceHandle, transportMessage, client.BrokerAddress, receiveOutcome.Exception!);
                return true;
            }
        }

        _telemetry.Metrics.RecordReceiveOutcome(MessagingMetrics.ReceiveOutcomeAccepted);
        traceHandle.Activity?.SetTag(MessagingMetrics.TagReceiveOutcome, MessagingMetrics.ReceiveOutcomeAccepted);

        var delivery = new MediumMessage
        {
            StorageId = Guid.Empty,
            Origin = receiveOutcome.Message!,
            Content = string.Empty,
            Lane = subscriptionKey.Lane,
            Added = _timeProvider.GetUtcNow(),
        };

        try
        {
            // Throttled after the receive stage accepted the message and before any consume middleware runs, as a
            // competing delivery is.
            if (_rateLimiters is not null)
            {
                await _rateLimiters.WaitAsync(executor, hostShutdownToken).ConfigureAwait(false);

                // The receive check ran before the wait, and a throttled delivery can wait past its deadline.
                if (DeliverByEnvelope.IsExpired(delivery.Origin.Headers, _timeProvider.GetUtcNow()))
                {
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        _logger.MessageDeliverByExceededWhileThrottled(
                            LogSanitizer.Sanitize(transportMessage.Id),
                            LogSanitizer.Sanitize(transportMessage.Name),
                            LogSanitizer.Sanitize(consumerIdentity)
                        );
                    }

                    _telemetry.Metrics.RecordEveryInstanceDelivery(
                        consumerIdentity,
                        "dropped",
                        typeof(MessageDeliverByExceededException).FullName
                    );
                    _TracingAfter(traceHandle, transportMessage, client.BrokerAddress);
                    return true;
                }
            }

            // The invoker opens a fresh scope and runs the consume middleware, then the generated dispatch or the
            // runtime handler, exactly as a durable delivery's final attempt would.
            var executed = await _subscribeInvoker
                .InvokeAsync(new ConsumerContext(executor, delivery, runtimeHandler: runtimeHandler), hostShutdownToken)
                .ConfigureAwait(false);

            if (executed.Error is { } error)
            {
                throw SubscriberExecutionFailedException.Returned(error);
            }
        }
        catch (OperationCanceledException) when (hostShutdownToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable ERP022 // False positive: the failure is logged and counted; every-instance delivery commits a failed message by design.
        catch (Exception ex)
        {
            var failure = RetryExceptionClassifier.Unwrap(ex);
            _logger.EveryInstanceConsumerFailed(
                failure,
                LogSanitizer.Sanitize(consumerIdentity),
                LogSanitizer.Sanitize(transportMessage.Id),
                LogSanitizer.Sanitize(transportMessage.Name)
            );
            _telemetry.Metrics.RecordEveryInstanceDelivery(consumerIdentity, "failed", failure.GetType().FullName);
            _TracingError(traceHandle, transportMessage, client.BrokerAddress, failure);
            return true;
        }
#pragma warning restore ERP022

        _telemetry.Metrics.RecordEveryInstanceDelivery(consumerIdentity, "succeeded");
        _TracingAfter(traceHandle, transportMessage, client.BrokerAddress);
        return true;
    }

    private void _DropEveryInstanceMessage(
        TransportMessage transportMessage,
        string consumerIdentity,
        Exception? exception,
        string reason
    )
    {
        if (_logger.IsEnabled(LogLevel.Warning))
        {
            _logger.EveryInstanceMessageDropped(
                exception is ReceiveMessageRejectedException ? null : exception,
                LogSanitizer.Sanitize(consumerIdentity),
                LogSanitizer.Sanitize(transportMessage.Id),
                LogSanitizer.Sanitize(transportMessage.Name),
                LogSanitizer.Sanitize(reason)
            );
        }

        _telemetry.Metrics.RecordEveryInstanceDelivery(consumerIdentity, "dropped", exception?.GetType().FullName);
    }

    /// <summary>The establishments of one every-instance subscription: their count and the tail of their hooks.</summary>
    private sealed class EstablishmentChain
    {
        private readonly Lock _sync = new();
        private long _generation;
        private Task _tail = Task.CompletedTask;

        /// <summary>
        /// Appends one establishment and returns its link; <paramref name="notify"/> receives the previous link and the
        /// new generation, and runs on the thread pool so no hook runs on the raising thread under the lock.
        /// </summary>
        public Task Append(Func<Task, long, Task> notify)
        {
            lock (_sync)
            {
                var previous = _tail;
                var generation = ++_generation;
                var link = Task.Run(() => notify(previous, generation), CancellationToken.None);
                _tail = link;
                return link;
            }
        }
    }
}
