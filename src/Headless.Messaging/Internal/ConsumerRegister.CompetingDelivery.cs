// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.ExceptionServices;
using Headless.Messaging.Persistence;
using Headless.Messaging.RequestReply;
using Headless.Messaging.Retry;
using Headless.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Internal;

/// <summary>
/// Delivery for competing subscriptions: circuit admission, the receive stage, poison rows, and inbox admission and
/// dispatch.
/// </summary>
internal sealed partial class ConsumerRegister
{
    /// <summary>
    /// Delivers one message of a competing subscription: resolves its consumer and circuit, runs the receive stage,
    /// then stores and dispatches it through the inbox, or stores a poison row and dead-letters it.
    /// </summary>
    private async Task _OnCompetingMessageAsync(
        IConsumerClient client,
        ConsumerSubscriptionKey subscriptionKey,
        SubscriptionHandle clientHandle,
        TransportMessage transportMessage,
        object? sender,
        CancellationToken hostShutdownToken
    )
    {
        var subscription = subscriptionKey.SubscriptionName;
        var lane = subscriptionKey.Lane;

        long? probeEpoch = null;
        var admissionEpoch = 0L;
        var probeOutcomeTransferred = false;
        var transportSettled = false;
        // One inbox write that fails for a whole group is one failure, so one of its deliveries reports it.
        var reportsFailure = true;
        long? failuresInARow = null;
        MessagingTraceHandle traceHandle = default;

        // Exactly one consume outcome (success or error) may be recorded per message: the trace handle is an
        // immutable struct, so this flag is what keeps the subscriber-not-found path (error emitted inline,
        // then routed to the poison store) from also emitting the success outcome on the same handle.
        var consumeOutcomeRecorded = false;

        // Receive-stage state: the context exists only when receive middleware ran for this
        // delivery; the two flags below let the poison and cancellation handlers distinguish an
        // explicit policy decision (Reject/Skip) from a middleware fault, and a cancellation
        // bound to the receive token from a foreign one.
        ReceiveContext? receiveContext = null;
        var receiveRejectIsPolicy = false;
        var receiveOutcomeCancelled = false;

        // Resolved once up front: the consumer identity keys the circuit, the stored row, the metrics, and the
        // header every later stage reads. A delivery no consumer claims has no identity and no circuit, so its
        // poison row is labelled with the subscription it arrived on.
        string? circuitKey = null;

        try
        {
            var name = transportMessage.Name;
            var canFindSubscriber = _selector.TryGetMessageNameExecutor(name, subscriptionKey, out var executor);
            var consumerIdentity = executor?.ResolvedConsumerIdentity ?? subscription;

            // Replaces whatever the publisher sent, so the header always names the consumer that received it.
            transportMessage.Headers[Headers.ConsumerIdentity] = consumerIdentity;

            if (!canFindSubscriber && clientHandle.WasStartedFor(name))
            {
                // The handle was started for this message name, so its runtime handler detached while the client was
                // still stopping. Send the delivery back to the broker instead of poisoning it, so another host with
                // the subscription can handle it.
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.DetachedSubscriptionDeliveryRejected(
                        LogSanitizer.Sanitize(transportMessage.Id),
                        LogSanitizer.Sanitize(name),
                        LogSanitizer.Sanitize(subscription)
                    );
                }

                await client
                    .RejectAsync(
                        sender,
                        RedeliveryBackoff.RedeliveryDelay(failures: 1, Random.Shared),
                        hostShutdownToken
                    )
                    .ConfigureAwait(false);

                return;
            }

            if (executor is not null)
            {
                circuitKey = CircuitBreakerKeys.For(executor);
            }

            if (_circuitBreakerStateManager is not null && circuitKey is not null)
            {
                probeEpoch = _circuitBreakerStateManager.TryAcquireHalfOpenProbe(circuitKey);

                if (probeEpoch is null)
                {
                    // The circuit is half-open and its one probe is already out. A plain reject comes straight back on
                    // most brokers and spends the delivery limit until the probe settles, so the redelivery waits. The
                    // reject itself is must-complete on host shutdown.
                    await client
                        .RejectAsync(
                            sender,
                            RedeliveryBackoff.RedeliveryDelay(failures: 1, Random.Shared),
                            hostShutdownToken
                        )
                        .ConfigureAwait(false);

                    return;
                }

                admissionEpoch = probeEpoch.Value;
                if (_circuitBreakerStateManager.TryGetOpenEpoch(circuitKey, out var openEpoch))
                {
                    var safeCircuitKey = LogSanitizer.Sanitize(circuitKey);
                    if (clientHandle.IsPauseAppliedForEpoch(openEpoch))
                    {
                        if (_logger.IsEnabled(LogLevel.Warning))
                        {
                            _logger.DeliveryAdmittedWhileOpenAfterPause(safeCircuitKey);
                        }
                    }
                    else
                    {
                        if (_logger.IsEnabled(LogLevel.Debug))
                        {
                            _logger.DeliveryAdmittedDuringPauseLatency(safeCircuitKey);
                        }
                    }
                }
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                var safeMessageId = LogSanitizer.Sanitize(transportMessage.Id);
                var safeMessageName = LogSanitizer.Sanitize(transportMessage.Name);
                _logger.MessageReceived(safeMessageId, safeMessageName);
            }

            traceHandle = _TracingBefore(transportMessage, lane, client.BrokerAddress);

            Message message;

            // The body the accepted message was deserialized from; the stored envelope embeds it as it is.
            ReadOnlyMemory<byte> messageBody = default;
            Exception? dispatchBypassException = null;
            string? exceptionInfo = null;

            try
            {
                // A request is settled here, before the receive stage and inbox admission, when no work may run for
                // it: its caller already stopped waiting, or no responder can answer it. Like a receive skip, it leaves
                // no storage row, fires no terminal callback, and its probe is released by the finally below.
                if (
                    RequestEnvelope.IsRequest(lane, transportMessage.Headers)
                    && _ResolveUnservableRequestOutcome(lane, transportMessage, executor, consumerIdentity)
                        is { } requestOutcome
                )
                {
                    var receiveOutcomeTag =
                        requestOutcome is UnservableRequest.Expired
                            ? MessagingMetrics.ReceiveOutcomeExpired
                            : MessagingMetrics.ReceiveOutcomeNoResponder;
                    _telemetry.Metrics.RecordReceiveOutcome(receiveOutcomeTag);
                    traceHandle.Activity?.SetTag(MessagingMetrics.TagReceiveOutcome, receiveOutcomeTag);

                    _TracingAfter(traceHandle, transportMessage, client.BrokerAddress);
                    consumeOutcomeRecorded = true;

                    // Settlement is must-complete: never abandon a commit on host shutdown.
                    await client.CommitAsync(sender, CancellationToken.None).ConfigureAwait(false);
                    transportSettled = true;

                    // The caller of an expired request is gone; the caller of an unanswerable one learns that no work
                    // ran instead of timing out.
                    if (
                        requestOutcome is UnservableRequest.NoResponder
                        && _GetResponderReplies() is { } noResponderReplies
                    )
                    {
                        await noResponderReplies
                            .SendFaultAsync(
                                new Message(transportMessage.Headers, value: null),
                                RequestFaultCodes.NoResponder,
                                exception: null
                            )
                            .ConfigureAwait(false);
                    }

                    return;
                }

                // A plain message past its delivery deadline settles the same way, for the same reason: the publisher
                // said nobody can use it after that instant, so no inbox row, no handler, and no callback — only a
                // visible drop. A consumer that parks its keys takes the message in instead: dropping it here would let
                // the later messages of its key run past the gap, so it waits its turn and its attempt ends it as failed.
                if (
                    DeliverByEnvelope.IsExpired(transportMessage.Headers, _timeProvider.GetUtcNow())
                    && !MessageSequenceKey.Parks(executor, transportMessage.Headers)
                )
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
                    traceHandle.Activity?.SetTag(
                        MessagingMetrics.TagReceiveOutcome,
                        MessagingMetrics.ReceiveOutcomeExpired
                    );

                    _TracingAfter(traceHandle, transportMessage, client.BrokerAddress);
                    consumeOutcomeRecorded = true;

                    // Settlement is must-complete: never abandon a commit on host shutdown.
                    await client.CommitAsync(sender, CancellationToken.None).ConfigureAwait(false);
                    transportSettled = true;

                    return;
                }

                if (!canFindSubscriber)
                {
                    var safeName = LogSanitizer.Sanitize(name);
                    var safeSubscription = LogSanitizer.Sanitize(subscription);
                    var error =
                        $"Message can not be found subscriber. Name:{safeName}, Subscription:{safeSubscription}. {Environment.NewLine} Ensure a consumer is registered for the message on this subscription.";
                    var ex = new SubscriberNotFoundException(error);

                    _TracingError(traceHandle, transportMessage, client.BrokerAddress, ex);
                    consumeOutcomeRecorded = true;

                    throw ex;
                }

                // The receive ring: receive middleware wraps the inner steps (contract-version
                // validation, deserialization, null-payload check) when any descriptor matches;
                // otherwise the inner steps run directly and the delivery path is byte-for-byte
                // today's zero-middleware behavior.
                var receiveOutcome = await _RunReceiveRingAsync(
                        transportMessage,
                        executor!,
                        lane,
                        RunInnerReceive,
                        hostShutdownToken
                    )
                    .ConfigureAwait(false);

                if (receiveOutcome.Context is { } ringContext)
                {
                    receiveContext = ringContext;
                }

                if (receiveOutcome.Result == ReceiveRingResult.Skipped)
                {
                    // Skip commits and drops: no storage row, no terminal callback, and the
                    // half-open probe is released by the callback's finally (neither success nor
                    // failure — a header-based filter decision must not advance the breaker).
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        _logger.ReceiveMessageSkipped(
                            receiveOutcome.MiddlewareType!,
                            LogSanitizer.Sanitize(transportMessage.Id),
                            LogSanitizer.Sanitize(name),
                            LogSanitizer.Sanitize(consumerIdentity),
                            lane.ToString(),
                            LogSanitizer.Sanitize(receiveOutcome.OutcomeReason)
                        );
                    }

                    _telemetry.Metrics.RecordReceiveOutcome(MessagingMetrics.ReceiveOutcomeSkipped);
                    traceHandle.Activity?.SetTag(
                        MessagingMetrics.TagReceiveOutcome,
                        MessagingMetrics.ReceiveOutcomeSkipped
                    );

                    _TracingAfter(traceHandle, transportMessage, client.BrokerAddress);
                    consumeOutcomeRecorded = true;

                    // Settlement is must-complete: never abandon a commit on host shutdown.
                    await client.CommitAsync(sender, CancellationToken.None).ConfigureAwait(false);
                    transportSettled = true;
                    return;
                }

                if (receiveOutcome.Result == ReceiveRingResult.Cancelled)
                {
                    receiveOutcomeCancelled = true;
                    _telemetry.Metrics.RecordReceiveOutcome(MessagingMetrics.ReceiveOutcomeCancelled);
                    traceHandle.Activity?.SetTag(
                        MessagingMetrics.TagReceiveOutcome,
                        MessagingMetrics.ReceiveOutcomeCancelled
                    );
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.ReceiveOutcomeCancelled(
                            LogSanitizer.Sanitize(transportMessage.Id),
                            LogSanitizer.Sanitize(name),
                            LogSanitizer.Sanitize(consumerIdentity)
                        );
                    }

                    throw receiveOutcome.Exception!;
                }

                if (receiveOutcome.Result == ReceiveRingResult.Rejected)
                {
                    dispatchBypassException = receiveOutcome.Exception!;
                    receiveRejectIsPolicy = receiveOutcome.IsPolicyReject;
                    exceptionInfo = _telemetry.ExceptionInfoOf(dispatchBypassException);
                    message = _BuildPoisonMessage(transportMessage, receiveContext, dispatchBypassException);

                    _telemetry.Metrics.RecordReceiveOutcome(MessagingMetrics.ReceiveOutcomeRejected);
                    traceHandle.Activity?.SetTag(
                        MessagingMetrics.TagReceiveOutcome,
                        MessagingMetrics.ReceiveOutcomeRejected
                    );
                    if (_logger.IsEnabled(LogLevel.Warning))
                    {
                        _logger.ReceiveMessageRejected(
                            dispatchBypassException is ReceiveMessageRejectedException ? null : dispatchBypassException,
                            receiveOutcome.MiddlewareType!,
                            LogSanitizer.Sanitize(transportMessage.Id),
                            LogSanitizer.Sanitize(name),
                            LogSanitizer.Sanitize(consumerIdentity),
                            lane.ToString(),
                            LogSanitizer.Sanitize(
                                receiveOutcome.OutcomeReason ?? dispatchBypassException.ExpandMessage()
                            )
                        );
                    }

                    // A middleware reject is a policy decision on this delivery, not a subscriber
                    // fault: finalize the span as an error here (mirroring subscriber-not-found)
                    // so the shared poison block below does not emit a success stop for it.
                    if (!consumeOutcomeRecorded)
                    {
                        _TracingError(traceHandle, transportMessage, client.BrokerAddress, dispatchBypassException);
                        consumeOutcomeRecorded = true;
                    }
                }
                else
                {
                    message = receiveOutcome.Message!;
                    messageBody = receiveOutcome.Body;

                    // The delivery continued to admission; the ring's copy-on-write headers/body
                    // (already reflected in the deserialized message) are what storage persists.
                    _telemetry.Metrics.RecordReceiveOutcome(MessagingMetrics.ReceiveOutcomeAccepted);
                    traceHandle.Activity?.SetTag(
                        MessagingMetrics.TagReceiveOutcome,
                        MessagingMetrics.ReceiveOutcomeAccepted
                    );
                }
            }
            catch (Exception e) when (!receiveOutcomeCancelled)
            {
                dispatchBypassException = e;
                receiveRejectIsPolicy = false;
                exceptionInfo = _telemetry.ExceptionInfoOf(e);
                message = _BuildPoisonMessage(transportMessage, receiveContext, e);

                // Every row built here is a poison-on-arrival outcome: subscriber-not-found,
                // contract-version mismatch, a Stage A deserialization failure, or a receive
                // middleware fault the ring converted into a reject.
                _telemetry.Metrics.RecordReceiveOutcome(MessagingMetrics.ReceiveOutcomeRejected);
                traceHandle.Activity?.SetTag(
                    MessagingMetrics.TagReceiveOutcome,
                    MessagingMetrics.ReceiveOutcomeRejected
                );
            }

            if (message.HasException())
            {
                // A message the inbox already admitted for this consumer is a redelivery of work that ran, for example
                // a lost acknowledgement redelivered to a node on another contract version during a rolling deploy.
                // It is committed as a duplicate: no poison row, dead-letter, fault reply, terminal callback, or
                // breaker report, and the finally releases the probe. Without a consumer no inbox row can exist. An
                // explicit receive-middleware Reject is the middleware's verdict on this delivery, so it keeps its
                // poison row and dead-letter even when the id matches admitted work: a forged copy of a known message
                // must leave evidence.
                if (
                    executor is not null
                    && !receiveRejectIsPolicy
                    && await _IsAdmittedRedeliveryAsync(
                            message,
                            executor.MessageName,
                            consumerIdentity,
                            lane,
                            hostShutdownToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        _logger.AdmittedRedeliveryCommitted(
                            LogSanitizer.Sanitize(transportMessage.Id),
                            LogSanitizer.Sanitize(name),
                            LogSanitizer.Sanitize(consumerIdentity),
                            lane.ToString()
                        );
                    }

                    if (!consumeOutcomeRecorded)
                    {
                        _TracingAfter(traceHandle, transportMessage, client.BrokerAddress);
                        consumeOutcomeRecorded = true;
                    }

                    // Settlement is must-complete: never abandon a commit on host shutdown.
                    await client.CommitAsync(sender, CancellationToken.None).ConfigureAwait(false);
                    transportSettled = true;
                    return;
                }

                if (
                    dispatchBypassException is not null
                    && _circuitBreakerStateManager is not null
                    && circuitKey is not null
                )
                {
                    // An explicit Reject() (or its Stage A equivalents routed as policy) is a
                    // policy decision on attacker-controllable input, not a subscriber failure:
                    // neither report nor transfer the probe — the callback's finally releases it,
                    // exactly like Skip. Middleware faults, undeclared outcomes, and version or
                    // deserialization failures keep reporting, and the failure report owns the probe.
                    if (!receiveRejectIsPolicy)
                    {
                        await _circuitBreakerStateManager
                            .ReportFailureAsync(
                                circuitKey,
                                admissionEpoch,
                                dispatchBypassException,
                                CancellationToken.None
                            )
                            .ConfigureAwait(false);

                        probeOutcomeTransferred = true;
                    }
                }

                var content = _serializer.Serialize(message);

                var outcome = await _storage
                    .StoreReceivedExceptionMessageAsync(
                        name,
                        consumerIdentity,
                        new MediumMessage
                        {
                            StorageId = Guid.Empty,
                            Origin = message,
                            Content = content,
                            Lane = lane,
                            FailureFingerprint = MessagingFailureFingerprints.OfArrival(dispatchBypassException),
                        },
                        exceptionInfo,
                        hostShutdownToken
                    )
                    .ConfigureAwait(false);

                // Only the delivery whose write stored the poison row counts it, answers its caller, and runs OnTerminal,
                // so a redelivery repeats none of them.
                var stored = outcome is ReceivedExceptionStoreOutcome.Stored;
                if (stored)
                {
                    _telemetry.Metrics.RecordConsumeTerminal(
                        consumerIdentity,
                        lane,
                        dispatchBypassException is null
                            ? MessagingMetrics.ErrorTypeOther
                            : MessagingTelemetry.ErrorTypeOf(dispatchBypassException)
                    );
                }

                if (stored && _capabilityModel.StorageProvider is { InboxGuarantee: { } poisonGuarantee } poisonStorage)
                {
                    _telemetry.Metrics.RecordInbox(
                        InboxMetricKind.Terminal,
                        consumerIdentity,
                        lane,
                        InboxMetricOutcome.FailedOnArrival,
                        poisonGuarantee,
                        poisonStorage.Provider,
                        message.Headers.TryGetValue(Headers.TenantId, out var poisonTenantId) ? poisonTenantId : null,
                        _inboxMetricPolicy.TenantTagName
                    );
                }

                // Settlement is must-complete: never abandon it on host shutdown.
                if (outcome is ReceivedExceptionStoreOutcome.Refused)
                {
                    // The message succeeded, runs now, or waits for its next attempt, so the broker's dead-letter
                    // destination must not hold it.
                    await client.CommitAsync(sender, CancellationToken.None).ConfigureAwait(false);
                    transportSettled = true;
                }
                else
                {
                    // The broker still delivers a message whose poison row is already stored when the delivery that
                    // stored it stopped before the dead-letter call, or that call failed, so this one repeats it.
                    try
                    {
                        var (reason, description) = _DescribeDeadLetter(dispatchBypassException, receiveRejectIsPolicy);
                        await client
                            .DeadLetterAsync(sender, reason, description, CancellationToken.None)
                            .ConfigureAwait(false);
                        transportSettled = true;
                    }
                    finally
                    {
                        // Reported also when the dead-letter call threw, because the redelivery finds the row stored and
                        // stays silent. It comes after the call: OnTerminal can outlast the broker's hold on the delivery.
                        if (stored)
                        {
                            await _ReportPoisonedAsync(
                                    message,
                                    lane,
                                    dispatchBypassException,
                                    exceptionInfo,
                                    hostShutdownToken
                                )
                                .ConfigureAwait(false);
                        }
                    }
                }

                if (!stored && _logger.IsEnabled(LogLevel.Information))
                {
                    _logger.SkippingPoisonedOnTerminalAlreadyRecorded(message.Id, outcome);
                }

                // A poisoned message never reached its consumer, so no attempt ran; the publish-side retry budget says
                // nothing about it.
                _logger.ConsumerReceivedMessageAfterThreshold(message.Id, retries: 0);

                if (consumeOutcomeRecorded)
                {
                    // The span + consume outcome were already finalized as an error (subscriber-not-found);
                    // only the legacy EventCounter fires here so its counts match the pre-native bridge.
                    MessageEventCounterSource.Log.WriteConsumeMetrics();
                }
                else
                {
                    _TracingAfter(traceHandle, transportMessage, client.BrokerAddress);
                    consumeOutcomeRecorded = true;
                }
            }
            else
            {
                var messageContractVersion = executor!.MessageContractVersion;
                if (
                    string.IsNullOrWhiteSpace(executor.ConsumerIdentity)
                    || string.IsNullOrWhiteSpace(messageContractVersion)
                )
                {
                    // Runtime subscriptions are intentionally process-local and have no durable identity.
                    // Preserve their legacy delivery path; bootstrap validation prevents configured durable
                    // consumers from reaching this branch without a stable identity and contract version.
                    var runtimeMessage = await _storage
                        .StoreReceivedMessageAsync(
                            name,
                            consumerIdentity,
                            new MediumMessage
                            {
                                StorageId = Guid.Empty,
                                Origin = message,
                                Content = _serializer.Serialize(message, messageBody),
                                Lane = lane,
                                SequenceKey = MessageSequenceKey.For(executor, message),
                            },
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);

                    runtimeMessage.Origin = message;
                    // Reported before the delivery counts as taken in, so no reader sees the stored row as nobody's.
                    IMessageWorkObserver.Notify(
                        _workObserver,
                        _logger,
                        MessageType.Subscribe,
                        runtimeMessage.StorageId
                    );
                    clientHandle.RecordDeliveryTakenIn();
                    _TracingAfter(traceHandle, transportMessage, client.BrokerAddress);
                    consumeOutcomeRecorded = true;

                    // Settlement is must-complete: never abandon a commit on host shutdown.
                    await client.CommitAsync(sender, CancellationToken.None).ConfigureAwait(false);
                    transportSettled = true;

                    // The executor releases the HalfOpen probe with this epoch; without it the
                    // release is a no-op and the probe slot stays held on this path.
                    runtimeMessage.ProbeEpoch = admissionEpoch;
                    await _dispatcher
                        .EnqueueToExecute(runtimeMessage, executor, CancellationToken.None)
                        .ConfigureAwait(false);
                    probeOutcomeTransferred = true;
                    return;
                }

                var contractVersion = message.Headers[Headers.ContractVersion]!;
                var admittedContent = _serializer.Serialize(message, messageBody);
                InboxAdmissionResult admission;
                if (executor.IsBatch)
                {
                    var gathered = await clientHandle
                        .Admissions.AdmitAsync(
                            new InboxAdmissionGroupKey(
                                executor.MessageName,
                                consumerIdentity,
                                contractVersion,
                                executor.InboxRetention,
                                admissionEpoch
                            ),
                            new MediumMessage
                            {
                                StorageId = Guid.Empty,
                                Origin = message,
                                Content = admittedContent,
                                Lane = lane,
                            },
                            hostShutdownToken
                        )
                        .ConfigureAwait(false);
                    if (gathered.Failure is { } failure)
                    {
                        reportsFailure = gathered.Reports;
                        failuresInARow = gathered.FailuresInARow;
                        ExceptionDispatchInfo.Throw(failure);
                    }

                    admission = gathered.Result!;
                }
                else
                {
                    admission = await InboxAdmissionRetry
                        .RunAsync(
                            () =>
                                _storage.AdmitReceivedMessageAsync(
                                    executor.MessageName,
                                    consumerIdentity,
                                    contractVersion,
                                    new MediumMessage
                                    {
                                        StorageId = Guid.Empty,
                                        Origin = message,
                                        Content = admittedContent,
                                        Lane = lane,
                                        SequenceKey = MessageSequenceKey.For(executor, message),
                                        ParksKey = MessageSequenceKey.Parks(executor, message.Headers),
                                        FirstAttemptLease = _RequestFirstAttemptLease(executor),
                                    },
                                    inboxRetention: executor.InboxRetention,
                                    cancellationToken: CancellationToken.None
                                ),
                            message.Id,
                            _backoffClock,
                            _logger,
                            hostShutdownToken
                        )
                        .ConfigureAwait(false);
                }

                // Only a winner runs here; a duplicate's row belongs to whichever host admitted it first. Reported before
                // the delivery counts as taken in, so no reader sees the stored row as nobody's.
                if (admission.ShouldDispatch)
                {
                    IMessageWorkObserver.Notify(
                        _workObserver,
                        _logger,
                        MessageType.Subscribe,
                        admission.Message.StorageId
                    );
                }

                clientHandle.RecordDeliveryTakenIn();
                admission.Message.Origin = message;

                var storageCapability = _capabilityModel.StorageProvider;
                if (storageCapability?.InboxGuarantee is { } inboxGuarantee)
                {
                    _telemetry.Metrics.RecordInbox(
                        admission.Disposition is InboxAdmissionDisposition.Winner
                            ? InboxMetricKind.Capability
                            : InboxMetricKind.Duplicate,
                        consumerIdentity,
                        lane,
                        admission.Disposition switch
                        {
                            InboxAdmissionDisposition.Winner => InboxMetricOutcome.Winner,
                            InboxAdmissionDisposition.InFlightDuplicate => InboxMetricOutcome.InFlightDuplicate,
                            InboxAdmissionDisposition.SucceededDuplicate => InboxMetricOutcome.SucceededDuplicate,
                            InboxAdmissionDisposition.TerminalFailedDuplicate =>
                                InboxMetricOutcome.TerminalFailedDuplicate,
                            _ => throw new InvalidOperationException(
                                $"Unsupported inbox admission disposition '{admission.Disposition}'."
                            ),
                        },
                        inboxGuarantee,
                        storageCapability.Provider,
                        message.Headers.TryGetValue(Headers.TenantId, out var tenantId) ? tenantId : null,
                        _inboxMetricPolicy.TenantTagName
                    );
                }

                _TracingAfter(traceHandle, transportMessage, client.BrokerAddress);
                consumeOutcomeRecorded = true;

                // Settlement is must-complete: never abandon a commit on host shutdown.
                await client.CommitAsync(sender, CancellationToken.None).ConfigureAwait(false);
                transportSettled = true;

                if (admission.ShouldDispatch)
                {
                    admission.Message.ProbeEpoch = admissionEpoch;
                    await _dispatcher
                        .EnqueueToExecute(admission.Message, executor, CancellationToken.None)
                        .ConfigureAwait(false);

                    probeOutcomeTransferred = true;
                }
            }
        }
        catch (Exception e)
        {
            _logger.LogProcessReceivedMessageFailed(e, transportMessage);

            // Only a receive middleware's hand-back and the host's stop cancel a delivery on purpose. A store or broker
            // client reports its own timeout with the same exception type, and that is a failure like any other.
            var handedBack =
                e is OperationCanceledException
                && (receiveOutcomeCancelled || hostShutdownToken.IsCancellationRequested);

            if (!transportSettled)
            {
                if (handedBack)
                {
                    // Settlement is must-complete: never abandon a reject on host shutdown.
                    await client.RejectAsync(sender, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    // The delivery was not taken in, almost always because its store write failed. A failure the
                    // consumer's transient predicate accepts counts toward its circuit, so a lasting outage pauses the
                    // client instead of cycling every delivery through the broker. Nothing about the handler's
                    // dependency is known yet, so a non-transient failure only releases a half-open probe rather than
                    // closing the circuit; either way the report owns the probe.
                    if (
                        reportsFailure
                        && !probeOutcomeTransferred
                        && _circuitBreakerStateManager is not null
                        && circuitKey is not null
                    )
                    {
                        await _circuitBreakerStateManager
                            .ReportPreHandlerFailureAsync(circuitKey, e, admissionEpoch, CancellationToken.None)
                            .ConfigureAwait(false);

                        probeOutcomeTransferred = true;
                    }

                    // The broker would hand the delivery straight back and spend its delivery limit within a short
                    // outage, so the redelivery waits longer for each delivery in a row the client could not take in.
                    var redeliveryDelay = RedeliveryBackoff.RedeliveryDelay(
                        failuresInARow ?? clientHandle.RecordDeliveryFailure(),
                        Random.Shared
                    );

                    await client.RejectAsync(sender, redeliveryDelay, hostShutdownToken).ConfigureAwait(false);
                }
            }

            if (handedBack)
            {
                // Benign cancellation (host shutdown) is not a consume failure: stop (export) the span
                // without an error status, matching the publish/subscriber-invoke emission sites.
                traceHandle.Activity?.Dispose();
            }
            else if (!consumeOutcomeRecorded)
            {
                _TracingError(traceHandle, transportMessage, client.BrokerAddress, e);
            }
        }
        finally
        {
            if (probeEpoch is not null && !probeOutcomeTransferred && circuitKey is not null)
            {
                _circuitBreakerStateManager?.ReleaseHalfOpenProbe(circuitKey, admissionEpoch);
            }
        }
    }

    /// <summary>
    /// The lease an admission takes for the attempt that follows it, or <see langword="null"/> for a consumer whose
    /// delivery may wait longer than that lease lasts: behind its key, for its batch, or for a rate permit. The
    /// admission also reserves the first attempt, so a host that dies before the handler runs spends it; a consumer
    /// without immediate retries has none to spare, and its row takes its lease when the attempt starts.
    /// </summary>
    private FirstAttemptLease? _RequestFirstAttemptLease(ConsumerExecutorDescriptor consumer)
    {
        return
            consumer is { Sequential: false, IsBatch: false, RateLimit: null }
            && new ConsumeRetryBudget(consumer.FailurePolicy).HasMoreInlineAttempts(
                retries: 0,
                inlineRetriesCompleted: 0
            )
            ? FirstAttemptLease.Request(_options.RetryPolicy, _timeProvider)
            : null;
    }

    /// <summary>
    /// Whether the inbox already admitted this message, under this name, for the consumer on this lane and tenant,
    /// whatever contract version it was admitted under. A delivery whose message id or tenant could never have been admitted answers
    /// <see langword="false"/> without a lookup, and a lookup that fails is logged and answers <see langword="false"/>,
    /// so the delivery keeps its poison evidence rather than being dropped.
    /// </summary>
    private async ValueTask<bool> _IsAdmittedRedeliveryAsync(
        Message message,
        string messageName,
        string consumerIdentity,
        MessageLane lane,
        CancellationToken cancellationToken
    )
    {
        if (
            !message.Headers.TryGetValue(Headers.MessageId, out var messageId)
            || string.IsNullOrWhiteSpace(messageId)
            || messageId.Length > MessageOptions.MessageIdMaxLength
            || (
                message.Headers.TryGetValue(Headers.TenantId, out var rawTenant)
                && rawTenant?.Length > MessageOptions.TenantIdMaxLength
            )
        )
        {
            return false;
        }

        try
        {
            return await _storage
                .IsInboxMessageAdmittedAsync(
                    TenantContextScope.ResolveTenantId(message.Headers, logger: null),
                    messageId,
                    messageName,
                    consumerIdentity,
                    lane,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.AdmittedInboxLookupFailed(
                e,
                LogSanitizer.Sanitize(messageId),
                LogSanitizer.Sanitize(consumerIdentity)
            );

            return false;
        }
    }

    /// <summary>
    /// Tells the application that a message was poisoned on arrival: answers a request's caller with a fault, then runs
    /// <see cref="RetryPolicyOptions.OnTerminal"/>. Never throws: a failure is logged.
    /// </summary>
    private async Task _ReportPoisonedAsync(
        Message message,
        MessageLane lane,
        Exception? cause,
        string? exceptionInfo,
        CancellationToken hostShutdownToken
    )
    {
        try
        {
            // A request rejected on arrival never reaches a consumer; its caller learns so at once.
            if (RequestEnvelope.IsRequest(lane, message.Headers) && _GetResponderReplies() is { } replies)
            {
                await replies
                    .SendFaultAsync(
                        message,
                        cause is SubscriberNotFoundException
                            ? RequestFaultCodes.NoResponder
                            : RequestFaultCodes.RequestRejected,
                        cause
                    )
                    .ConfigureAwait(false);
            }

            // Poisoned-on-arrival messages bypass the normal Dispatcher scope, so the callback gets a fresh
            // async scope instead of the root provider. RetryHelper applies the configured OnTerminalTimeout
            // and swallows handler exceptions; the subscription/host shutdown token lets a cooperative
            // callback short-circuit when the consumer is stopping. The message never reached a consumer, so
            // it ends as a permanent failure with no retries spent; storageId is the storage's "no row
            // identifier" sentinel because no MediumMessage exists on this path.
            await using var terminalScope = serviceScopeFactory.CreateAsyncScope();

            await RetryHelper
                .RunOnTerminalAsync(
                    _options.RetryPolicy,
                    message,
                    lane,
                    storageId: Guid.Empty,
                    retryCount: 0,
                    cause
                        ?? new InvalidOperationException(
                            exceptionInfo ?? "Received message contains exception information."
                        ),
                    terminalScope.ServiceProvider,
                    MessageType.Subscribe,
                    MessageTerminalReason.PermanentFailure,
                    _logger,
                    _backoffClock,
                    hostShutdownToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The helpers absorb what the receivers throw. This catches the rest, such as a scoped service the callback
            // resolved that fails to dispose, so it never replaces the broker failure the caller is unwinding.
            _logger.PoisonedMessageReportFailed(e, LogSanitizer.Sanitize(message.Id));
        }
    }

    /// <summary>
    /// The reason code and description a poisoned-on-arrival delivery is dead-lettered with. The codes are stable so an
    /// operator can filter a broker's dead-letter destination by them. An explicit middleware reject is
    /// <c>ReceiveRejected</c> whatever cause it carries, because the middleware made that decision.
    /// </summary>
    /// <remarks>
    /// The description leaves the process as a broker message property. A framework exception's message, or the cause a
    /// middleware chose to reject with, is sanitized and kept; any other receive fault contributes only its exception type,
    /// because a middleware's own exception message can echo header values such as a signature or token. The full
    /// exception stays in the poison record.
    /// </remarks>
    private static (string Reason, string? Description) _DescribeDeadLetter(Exception? cause, bool isPolicyReject)
    {
        var reason = cause switch
        {
            _ when isPolicyReject => DeadLetterReasons.ReceiveRejected,
            SubscriberNotFoundException => DeadLetterReasons.SubscriberNotFound,
            MessageDeserializationException => DeadLetterReasons.DeserializationFailed,
            _ => DeadLetterReasons.ReceiveFailed,
        };

        var description = string.Equals(reason, DeadLetterReasons.ReceiveFailed, StringComparison.Ordinal)
            ? cause?.GetType().Name
            : LogSanitizer.Sanitize(cause?.Message, DeadLetterReasons.MaxDescriptionLength);

        return (reason, description);
    }

    /// <summary>
    /// Why no consumer may run for a request, or <see langword="null"/> when it continues to the receive stage:
    /// <see cref="UnservableRequest.Expired"/>, recorded as <c>expired</c>, when its caller already stopped waiting, and
    /// <see cref="UnservableRequest.NoResponder"/>, recorded as <c>no_responder</c>, when it reached a consumer that does not
    /// respond, which is then answered with a <c>no_responder</c> fault.
    /// </summary>
    private UnservableRequest? _ResolveUnservableRequestOutcome(
        MessageLane lane,
        TransportMessage transportMessage,
        ConsumerExecutorDescriptor? executor,
        string consumerIdentity
    )
    {
        if (RequestEnvelope.IsExpired(lane, transportMessage.Headers, _timeProvider.GetUtcNow()))
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.RequestExpiredOnReceive(
                    LogSanitizer.Sanitize(transportMessage.Id),
                    LogSanitizer.Sanitize(transportMessage.Name),
                    LogSanitizer.Sanitize(consumerIdentity)
                );
            }

            return UnservableRequest.Expired;
        }

        if (executor is { IsResponder: false })
        {
            _logger.RequestHasNoResponder(
                LogSanitizer.Sanitize(transportMessage.Id),
                LogSanitizer.Sanitize(transportMessage.Name),
                LogSanitizer.Sanitize(consumerIdentity)
            );

            return UnservableRequest.NoResponder;
        }

        return null;
    }

    // Resolved on first use: a host that never receives a request never builds the reply path.
    private ResponderReplies? _GetResponderReplies()
    {
        return _responderReplies ??= serviceProvider.GetService<ResponderReplies>();
    }

    /// <summary>Why a request is settled on receive without running its consumer.</summary>
    private enum UnservableRequest
    {
        /// <summary>Its caller already stopped waiting.</summary>
        Expired,

        /// <summary>It reached a consumer that is not a responder, so nothing can answer it.</summary>
        NoResponder,
    }
}
