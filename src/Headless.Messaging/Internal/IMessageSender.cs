// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Checks;
using Headless.Fencing;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Internal;

internal interface IMessageSender
{
    /// <summary>
    /// Publishes a single outbox message using the sender's root service provider for
    /// scoped service resolution. Prefer <see cref="SendAsync(MediumMessage, IServiceProvider, CancellationToken)"/>
    /// to surface the live per-message dispatch scope to the terminal callback.
    /// </summary>
    Task<OperateResult> SendAsync(MediumMessage message);

    /// <summary>
    /// Publishes a single outbox message and threads the caller's per-message DI scope through
    /// to the retry pipeline so that <c>OnTerminal</c>'s <c>TerminalMessageInfo.ServiceProvider</c>
    /// reflects the SAME scope used while sending. The caller (Dispatcher) owns this scope's
    /// lifetime.
    /// </summary>
    /// <param name="message">The outbox message to publish.</param>
    /// <param name="dispatchServices">The caller's per-message scope.</param>
    /// <param name="stoppingToken">
    /// Cancelled when the caller stops, with or without the host's own stop signal. It ends the wait for the next
    /// in-process retry and every step before the hand-over to the transport, and writes no state, so the row stays due
    /// for persisted retry.
    /// </param>
    Task<OperateResult> SendAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        CancellationToken stoppingToken
    );

    Task<OperateResult> SendRetryAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        RetryExecutionState executionState,
        CancellationToken stoppingToken
    );
}

internal sealed class MessageSender : IMessageSender
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IDataStorage _dataStorage;
    private readonly ILogger _logger;
    private readonly MessagingOptions _options;
    private readonly IMessageSerializer _serializer;
    private readonly Lazy<IBusTransport?> _busTransport;
    private readonly Lazy<IQueueTransport?> _queueTransport;

    // The named transports a published row can name; absent in a host built without messaging's setup.
    private readonly Lazy<MessagingTransports?> _transports;
    private readonly TimeProvider _timeProvider;

    // The publish timeout and the lease-renewal timeout wait out a broker or store that stopped answering.
    private readonly TimeProvider _backoffClock;
    private readonly MessagingTelemetry _telemetry;
    private readonly RetryPolicyOptions _retryPolicy;
    private readonly MessagingPublishRetryPipeline _retryPipeline;
    private readonly CancellationToken _shutdownToken;
    private readonly TransportConnectivity _connectivity;
    private readonly MessageStateObservers _stateObservers;

    public MessageSender(ILogger<MessageSender> logger, IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _dataStorage = serviceProvider.GetRequiredService<IDataStorage>();
        _serializer = serviceProvider.GetRequiredService<IMessageSerializer>();
        _busTransport = new Lazy<IBusTransport?>(serviceProvider.GetService<IBusTransport>);
        _queueTransport = new Lazy<IQueueTransport?>(serviceProvider.GetService<IQueueTransport>);
        _transports = new Lazy<MessagingTransports?>(serviceProvider.GetService<MessagingTransports>);
        _timeProvider = serviceProvider.GetRequiredService<TimeProvider>();
        _backoffClock = BackoffClock.Resolve(serviceProvider);
        _telemetry = serviceProvider.GetService<MessagingTelemetry>() ?? MessagingTelemetry.Default;
        var opts = serviceProvider.GetRequiredService<IOptions<MessagingOptions>>().Value;
        _options = opts;
        _retryPolicy = opts.RetryPolicy;
        _retryPipeline = new MessagingPublishRetryPipeline(_retryPolicy, _timeProvider, logger);
        _connectivity = serviceProvider.GetRequiredService<TransportConnectivity>();
        _stateObservers = serviceProvider.GetService<MessageStateObservers>()
            ?? new MessageStateObservers(serviceProvider);

        // IHostApplicationLifetime is optional so MessageSender remains usable in test contexts
        // (and non-hosted scenarios). When absent, shutdown cancellation cannot be observed and
        // exceptions are treated as failures rather than cancellations — the pre-existing behavior.
        _shutdownToken = serviceProvider.GetService<IHostApplicationLifetime>()?.ApplicationStopping
            ?? CancellationToken.None;
    }

    public Task<OperateResult> SendAsync(MediumMessage message)
    {
        return SendAsync(message, _serviceProvider, CancellationToken.None);
    }

    public Task<OperateResult> SendAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        CancellationToken stoppingToken
    )
    {
        return _SendAsync(message, dispatchServices, executionState: null, stoppingToken);
    }

    public Task<OperateResult> SendRetryAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        RetryExecutionState executionState,
        CancellationToken stoppingToken
    )
    {
        return _SendAsync(message, dispatchServices, executionState, stoppingToken);
    }

    private async Task<OperateResult> _SendAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken stoppingToken
    )
    {
        Argument.IsNotNull(dispatchServices);

        if (message.RoutingAffinityKey is { } key)
        {
            // Persisted envelopes may outlive their original topology configuration. Revalidate before reserving
            // an attempt or resolving a native client so a deployment cannot silently degrade keyed backlog.
            // A row bound to a named transport is checked against that broker's mapping, not the default one's;
            // a row naming a transport this host does not register skips this check so _ResolveNamedTransportAsync
            // ends it as Failed with MessageTerminalReason.NoTransport.
            if (message.TransportName is { } transportName)
            {
                if (_transports.Value?.TryGet(transportName, out var named) == true)
                {
                    named.Capabilities.ValidateRoutingAffinityKey(
                        message.Origin.Name,
                        message.Lane,
                        key,
                        message.Origin.Headers
                    );
                }
            }
            else
            {
                var capabilities = _serviceProvider.GetService<IMessageCapabilityGate>()
                    ?? throw new MessagingConfigurationException(
                        "Stored routing affinity requires a frozen capability mapping."
                    );
                capabilities.ValidateRoutingAffinityKey(message.Origin.Name, message.Lane, key, message.Origin.Headers);
            }
        }

        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken, stoppingToken);

        // Outbox sender doesn't propagate user cancellation; messages should be delivered.
        // We DO honor shutdown, from the host (ApplicationStopping) and from the dispatcher (stoppingToken), because a
        // host disposed without being stopped raises only the second. Either one ends a long inline delay cleanly:
        // RetryHelper.IsCancellation detects the resulting OCE in _SetFailedState, which returns without writing
        // terminal state. The row keeps its prior NextRetryAt/Status and the persisted retry processor picks it up on
        // restart.
        return await _retryPipeline
            .ExecuteAsync(
                (_, ct) => _SendWithoutRetryAsync(message, dispatchServices, executionState, ct),
                (inlineRetries, exception, delay, strategyFailed, ct) =>
                    _HandleRetryAsync(
                        message,
                        exception,
                        dispatchServices,
                        inlineRetries,
                        delay,
                        strategyFailed,
                        executionState,
                        ct
                    ),
                (inlineRetries, exception, ct) =>
                    _HandleNonRetryableAsync(message, exception, dispatchServices, inlineRetries, executionState, ct),
                message.StorageId,
                stopCts.Token
            )
            .ConfigureAwait(false);
    }

    private async Task<MessagingRetryAttempt> _SendWithoutRetryAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        // A storage-returned lease is already acquired under the provider's authoritative clock.
        // Core must not reinterpret its expiry through the application clock; reservation and
        // state-write predicates validate the stored lease identity and activity.
        var needsLease = message.Lease.State is not RowLeaseState.Active;

        // A crashed dispatch that already reserved its final attempt must not run another; a row already past
        // MaxPersistedRetries (the cap was lowered since it was scheduled) must not be sent at all. Both end through
        // the retry decision without a transport send, so a lowered cap ends the row instead of stranding it.
        if (
            (
                RetryHelper.DetectCrashRecoveredReservation(message.InlineAttempts, _retryPolicy)
                ?? RetryHelper.DetectBudgetOverrun(message.Retries, _retryPolicy.MaxPersistedRetries)
            ) is
            { } recoveryAttempt
        )
        {
            // The recovery transition still writes CAS-guarded state, which requires an active
            // lease — take a plain lease (no fresh reservation; the crashed reservation is spent).
            if (needsLease && !await _LeaseAsync(message, cancellationToken).ConfigureAwait(false))
            {
                return MessagingRetryAttempt.Completed(OperateResult.Success);
            }

            // The recovery transition would report a spent budget for a message nobody may deliver anymore; past its
            // deadline it ends as expired instead, as at any other dispatch.
            if (DeliverByEnvelope.IsExpired(message.Origin.Headers, _timeProvider.GetUtcNow()))
            {
                return await _EndDeliverByExceededAsync(message, dispatchServices, executionState, cancellationToken)
                    .ConfigureAwait(false);
            }

            return recoveryAttempt;
        }

        if (!needsLease && message.FirstAttemptLease is { HasStarted: false })
        {
            // The row's insert already took the lease and reserved this attempt, so it starts with no write at all
            // unless the row waited long enough to need a longer lease.
            if (
                !FirstAttemptLease.TryStart(message, _timeProvider)
                && !await _ExtendFirstAttemptLeaseAsync(message, cancellationToken).ConfigureAwait(false)
            )
            {
                return MessagingRetryAttempt.Completed(OperateResult.Success);
            }
        }
        else if (needsLease)
        {
            // Fresh-dispatch fast path: acquire the lease AND durably reserve the first attempt in
            // one statement instead of two sequential writes (lease + reserve) on the same row.
            if (!await _LeaseAndReserveAttemptAsync(message, cancellationToken).ConfigureAwait(false))
            {
                return MessagingRetryAttempt.Completed(OperateResult.Success);
            }
        }
        else if (!await _ReserveAttemptAsync(message, cancellationToken).ConfigureAwait(false))
        {
            return MessagingRetryAttempt.Completed(OperateResult.Success);
        }

        // Checked at every dispatch, persisted pickups and delayed rows included: a message whose delivery deadline
        // passed can never be delivered, so it ends here instead of spending a transport attempt.
        if (DeliverByEnvelope.IsExpired(message.Origin.Headers, _timeProvider.GetUtcNow()))
        {
            return await _EndDeliverByExceededAsync(message, dispatchServices, executionState, cancellationToken)
                .ConfigureAwait(false);
        }

        var transportMsg = _WithoutInternalHeaders(
            _TryReusePreparedTransport(message)
                ?? ClaimCheckEnvelope.WithPlaceholder(
                    await _serializer
                        .SerializeToTransportMessageAsync(message.Origin, cancellationToken)
                        .ConfigureAwait(false)
                )
        );
        var selected = await _ResolveTransportAsync(message, dispatchServices, executionState, cancellationToken)
            .ConfigureAwait(false);
        if (selected.Result is { } failure)
        {
            return MessagingRetryAttempt.Completed(failure);
        }

        var transport = selected.Transport!;
        var connectivity = selected.Connectivity ?? _connectivity;
        var brokerAddress = transport.BrokerAddress;
        // Shutdown cancels every step up to the hand-off, so a stopping host hands nothing new to the broker.
        cancellationToken.ThrowIfCancellationRequested();
        var traceHandle = _TracingBefore(transportMsg, message.Lane, brokerAddress);

        // Once handed over, the send waits out the broker's confirm even while the host stops, bounded only by the
        // publish timeout: cancelling a publish the broker may already hold would record a sent row as unsent.
        using var publishCts = _CreatePublishTimeoutSource();
        OperateResult result;

        // Slides the lease forward while the send runs, so a send that outlasts DispatchTimeout keeps its row. It
        // shares the send's token, so during shutdown it keeps renewing until the confirm arrives or the timeout fires.
        var renewal = _StartLeaseRenewal(message, publishCts.Token);
        try
        {
            try
            {
                result = await transport.SendAsync(transportMsg, renewal.AttemptToken).ConfigureAwait(false);
            }
            finally
            {
                // The state write below fences on the lease identity, which a renewal in flight could still move.
                await renewal.StopAsync().ConfigureAwait(false);
            }

            renewal.ThrowIfLost();
        }
        catch (Exception ex) when (renewal.IsLost)
        {
            // Another node may own the row now, so the attempt writes nothing: any write would carry a lease identity
            // the row no longer has. The broker may still have taken the send, so the row's next dispatch can duplicate
            // it, as after a crash at this point.
            _telemetry.PublishAmbiguous(
                traceHandle.Activity,
                transportMsg,
                brokerAddress,
                ex,
                _telemetry.Masker,
                traceHandle.ElapsedMs(_timeProvider),
                message.Lane
            );

            return MessagingRetryAttempt.Completed(OperateResult.Failed(ex));
        }
        catch (OperationCanceledException ex)
        {
            // A send the publish timeout cut off is a broker that does not answer; a stopping host no longer reports
            // readiness, so the failure says nothing there.
            if (!cancellationToken.IsCancellationRequested)
            {
                connectivity.ReportBrokerFailure();
            }

            // Timeout or shutdown can race broker acceptance; record the at-least-once duplicate window either way.
            _telemetry.PublishAmbiguous(
                traceHandle.Activity,
                transportMsg,
                brokerAddress,
                ex,
                _telemetry.Masker,
                traceHandle.ElapsedMs(_timeProvider),
                message.Lane
            );

            // A publish timeout or a transport-initiated cancellation while the host keeps running is a failed attempt,
            // not a stop: rethrown, the retry engine would not classify it, so the attempt would record no failure and
            // the row would wait out its lease (or be re-claimed every poll) with no back-off. As a failed attempt it
            // takes the normal retry path. During shutdown the cancellation is rethrown instead: the attempt writes
            // nothing, and the row is due for its next pickup once its lease runs out.
            if (!cancellationToken.IsCancellationRequested)
            {
                Exception sendFailure = publishCts.IsCancellationRequested
                    ? new TimeoutException(
                        $"The transport did not confirm the publish within {_options.TransportPublishTimeout}.",
                        ex
                    )
                    : new MessageSendFailedException("The transport cancelled the publish on its own.", ex);

                return MessagingRetryAttempt.Retryable(OperateResult.Failed(sendFailure));
            }

            throw;
        }
        catch (Exception ex)
        {
            _ReportSendFailure(ex, connectivity);

            // A throwing send must stop the span and record the failed send exactly like the failed-OperateResult
            // path below; the exception then propagates unchanged.
            _TracingError(traceHandle, transportMsg, message.Lane, brokerAddress, OperateResult.Failed(ex));
            throw;
        }
        finally
        {
            await renewal.DisposeAsync().ConfigureAwait(false);
        }

        if (result.Succeeded)
        {
            connectivity.ReportBrokerSuccess();
            message.BrokerAccepted?.TrySetResult();

            try
            {
                await _SetSuccessfulState(message, executionState, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Broker acceptance is known, but durable success-state persistence is not. A retry can
                // therefore duplicate delivery, so surface the ambiguity before preserving the storage failure.
                _telemetry.PublishAmbiguous(
                    traceHandle.Activity,
                    transportMsg,
                    brokerAddress,
                    ex,
                    _telemetry.Masker,
                    traceHandle.ElapsedMs(_timeProvider),
                    message.Lane
                );
                throw;
            }

            _TracingAfter(traceHandle, transportMsg, message.Lane, brokerAddress);

            return MessagingRetryAttempt.Completed(OperateResult.Success);
        }

        // Only a failure that could not reach the broker counts: one message the broker refused says nothing about it.
        if (result.IsBrokerUnreachable)
        {
            connectivity.ReportBrokerFailure();
        }

        _TracingError(traceHandle, transportMsg, message.Lane, brokerAddress, result);

        // A refusal the transport marked permanent ends the row now: resending the same message cannot succeed.
        return result.IsPermanent
            ? MessagingRetryAttempt.Permanent(OperateResult.Permanent(result.Exception!))
            : MessagingRetryAttempt.Retryable(OperateResult.Failed(result.Exception!));
    }

    // Serialization and storage failures happen outside the transport call, so only what the transport itself failed
    // reaches here. A transport that throws instead of returning a result is judged by the failures all transports
    // share; a transport disposed under a stopping host refuses the send without asking the broker.
    private static void _ReportSendFailure(Exception exception, TransportConnectivity connectivity)
    {
        if (BrokerFailures.IsConnectivity(exception))
        {
            connectivity.ReportBrokerFailure();
        }
    }

    // The publish already serialized this envelope once to build the stored row. Its result is still exact while the
    // envelope is the same instance and the transport carries that envelope's live header dictionary: the body depends
    // only on the immutable value, and header changes since then show through the shared dictionary.
    private static TransportMessage? _TryReusePreparedTransport(MediumMessage message)
    {
        return
            message.PreparedTransport is { } prepared
            && ReferenceEquals(prepared.Origin, message.Origin)
            && ReferenceEquals(prepared.Transport.Headers, message.Origin.Headers)
            ? prepared.Transport
            : null;
    }

    // A failed attempt stamps Headers.Exception onto the stored Origin for diagnostics. Stripping it into a fresh
    // header dictionary only when present keeps the hot path allocation-free and leaves Origin.Headers untouched.
    private static TransportMessage _WithoutInternalHeaders(TransportMessage transport)
    {
        if (!transport.Headers.ContainsKey(Headers.Exception))
        {
            return transport;
        }

        var headers = new Dictionary<string, string?>(transport.Headers, StringComparer.Ordinal);
        headers.Remove(Headers.Exception);
        return new TransportMessage(headers, transport.Body);
    }

    // Returns the source that bounds a send already handed to the transport. Only the publish timeout cancels it, on the
    // back-off clock so a test steps through a broker that never answers; host shutdown does not.
    private CancellationTokenSource _CreatePublishTimeoutSource()
    {
        return new CancellationTokenSource(_options.TransportPublishTimeout, _backoffClock);
    }

    private MessageLeaseRenewal _StartLeaseRenewal(MediumMessage message, CancellationToken cancellationToken)
    {
        return MessageLeaseRenewal.Start(
            message,
            _StorageOf(message).RenewPublishLeaseAsync,
            _retryPolicy,
            clock: _timeProvider,
            backoffClock: _backoffClock,
            _logger,
            cancellationToken
        );
    }

    private async Task<(
        ITransport? Transport,
        TransportConnectivity? Connectivity,
        OperateResult? Result
    )> _ResolveTransportAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        if (!Enum.IsDefined(message.Lane))
        {
            var ex = new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Stored message {message.StorageId} has unsupported MessageLane value '{(short)message.Lane}'."
                )
            );
            await _MarkMissingLaneTransportFailedAsync(message, ex, dispatchServices, executionState, cancellationToken)
                .ConfigureAwait(false);
            return (null, null, OperateResult.Failed(ex));
        }

        if (message.TransportName is { } transportName)
        {
            return await _ResolveNamedTransportAsync(
                    message,
                    transportName,
                    dispatchServices,
                    executionState,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return message.Lane switch
        {
            MessageLane.Bus when _busTransport.Value is { } busTransport => (busTransport, null, null),
            MessageLane.Queue when _queueTransport.Value is { } queueTransport => (queueTransport, null, null),
            MessageLane.Bus => await _MissingTransportAsync(
                    message,
                    nameof(IBusTransport),
                    dispatchServices,
                    executionState,
                    cancellationToken
                )
                .ConfigureAwait(false),
            MessageLane.Queue => await _MissingTransportAsync(
                    message,
                    nameof(IQueueTransport),
                    dispatchServices,
                    executionState,
                    cancellationToken
                )
                .ConfigureAwait(false),
            _ => throw new UnreachableException(),
        };
    }

    private async Task<(
        ITransport? Transport,
        TransportConnectivity? Connectivity,
        OperateResult? Result
    )> _MissingTransportAsync(
        MediumMessage message,
        string transportType,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        var ex = new InvalidOperationException(
            $"Stored message {message.StorageId} requires {transportType}, but no matching transport is registered."
        );
        await _MarkMissingLaneTransportFailedAsync(message, ex, dispatchServices, executionState, cancellationToken)
            .ConfigureAwait(false);
        return (null, null, OperateResult.Failed(ex));
    }

    // A row names the transport it was published through. Every host that shares the storage must register it, as it
    // must register the lane's transport: a host without it cannot send the row anywhere, so the row ends like one whose
    // lane has no transport instead of reaching the wrong broker.
    private async Task<(
        ITransport? Transport,
        TransportConnectivity? Connectivity,
        OperateResult? Result
    )> _ResolveNamedTransportAsync(
        MediumMessage message,
        string transportName,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        if (_transports.Value is { } transports && transports.TryGet(transportName, out var named))
        {
            if (named.FindTransport(message.Lane) is { } transport)
            {
                return (transport, named.Connectivity, null);
            }

            return await _MissingTransportAsync(
                    message,
                    $"a {message.Lane} transport on transport '{named.DisplayName}'",
                    dispatchServices,
                    executionState,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var ex = new InvalidOperationException(
            $"Stored message {message.StorageId} was published through transport '{transportName}', which this host "
                + "does not register. Every host that shares the messaging storage must register the same named "
                + "transports with setup.AddTransport(name)."
        );
        await _MarkMissingLaneTransportFailedAsync(message, ex, dispatchServices, executionState, cancellationToken)
            .ConfigureAwait(false);
        return (null, null, OperateResult.Failed(ex));
    }

    private async Task _MarkMissingLaneTransportFailedAsync(
        MediumMessage message,
        Exception ex,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        var originalInlineAttempts = message.InlineAttempts;
        message.ExceptionInfo = _telemetry.ExceptionInfoOf(ex);
        message.FailureFingerprint = MessagingFailureFingerprints.Of(ex);
        message.ExpiresAt = _timeProvider.GetUtcNow().Add(_options.FailedMessageRetention);
        message.NextRetryAt = null;
        const bool keepLease = false;

        var affected = await _StorageOf(message)
            .ChangePublishRetryStateAsync(
                message,
                StatusName.Failed,
                // The envelope is untouched on this path: the failure is a configuration fault detected
                // before any transport attempt, so no exception is stamped onto Origin.
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease,
                originalRetries: message.Retries,
                originalInlineAttempts,
                cancellationToken: CancellationToken.None
            )
            .ConfigureAwait(false);
        executionState?.RecordLeaseTransition(affected, keepLease);

        if (affected)
        {
            _stateObservers.Notify(MessageType.Publish, message, StatusName.Failed, isTerminal: true);
        }

        _logger.StoredMessageMissingLaneTransport(ex, message.StorageId, message.Lane.ToString("D"));

        if (affected)
        {
            _telemetry.Metrics.RecordOutboxTerminal(
                message.Origin.Name,
                message.Lane,
                MessagingTelemetry.ErrorTypeOf(ex)
            );
            await _RunOnTerminalAsync(
                    message,
                    ex,
                    dispatchServices,
                    MessageTerminalReason.NoTransport,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends a published row whose delivery deadline passed: terminal <see cref="StatusName.Failed"/> with the expiry
    /// reason on the envelope, no transport attempt, and no retry. <see cref="RetryPolicyOptions.OnTerminal"/> fires
    /// with <see cref="MessageTerminalReason.DeliveryDeadlineExpired"/> when this write lands. Retention follows
    /// <see cref="MessagingOptions.FailedMessageRetention"/> like any terminal publish failure.
    /// </summary>
    private async Task<MessagingRetryAttempt> _EndDeliverByExceededAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        var deadline = DeliverByEnvelope.GetDeadline(message.Origin.Headers);
        var expired = new MessageDeliverByExceededException(deadline);

        // The sole write site for a delivery deadline reached in the relay, so a future dedicated terminal state
        // (instead of Failed-with-reason) is a change to this one method.
        var originalInlineAttempts = message.InlineAttempts;
        message.Origin.AddOrUpdateException(expired);
        message.ExceptionInfo = _telemetry.ExceptionInfoOf(expired);
        message.FailureFingerprint = MessagingFailureFingerprints.Expired;
        message.ExpiresAt = _timeProvider.GetUtcNow().Add(_options.FailedMessageRetention);
        message.NextRetryAt = null;
        const bool keepLease = false;

        var affected = await _StorageOf(message)
            .ChangePublishRetryStateAsync(
                message,
                StatusName.Failed,
                // The expiry reason is stamped onto Origin above, so the stored envelope must be refreshed with it.
                MessageContentWrite.Refresh,
                retryDelay: null,
                keepLease,
                originalRetries: message.Retries,
                originalInlineAttempts,
                cancellationToken: CancellationToken.None
            )
            .ConfigureAwait(false);
        executionState?.RecordLeaseTransition(affected, keepLease);

        if (affected)
        {
            _stateObservers.Notify(MessageType.Publish, message, StatusName.Failed, isTerminal: true);
        }

        // A write the storage guard refused means another worker already settled the row, so this drop is not ours to
        // count; the attempt still ends without sending.
        if (affected)
        {
            _telemetry.Metrics.RecordSendExpired(message.Lane);
            _telemetry.Metrics.RecordOutboxTerminal(
                message.Origin.Name,
                message.Lane,
                MessagingTelemetry.ErrorTypeOf(expired)
            );
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.StoredMessageDeliverByExceeded(
                    message.StorageId,
                    LogSanitizer.Sanitize(message.Origin.Name),
                    deadline
                );
            }

            await _RunOnTerminalAsync(
                    message,
                    expired,
                    dispatchServices,
                    MessageTerminalReason.DeliveryDeadlineExpired,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return MessagingRetryAttempt.Completed(OperateResult.Failed(expired));
    }

    private async Task _SetSuccessfulState(
        MediumMessage message,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        message.ExpiresAt = _timeProvider.GetUtcNow().Add(_options.SucceededMessageRetention);
        const bool keepLease = false;
        var updated = await _StorageOf(message)
            .ChangePublishRetryStateAsync(
                message,
                StatusName.Succeeded,
                // A successful publish never mutates Origin, so the stored envelope is already
                // byte-identical — re-serializing it would be a wasted write on the hottest path.
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease,
                originalRetries: message.Retries,
                originalInlineAttempts: message.InlineAttempts,
                cancellationToken
            )
            .ConfigureAwait(false);
        executionState?.RecordLeaseTransition(updated, keepLease);

        if (updated)
        {
            _stateObservers.Notify(MessageType.Publish, message, StatusName.Succeeded, isTerminal: true);
        }
        else
        {
            // The broker DID accept the publish, so the consumer will observe the message; at-least-once delivery
            // means duplicates are the user's responsibility to dedupe on the receive side. The fenced write cannot
            // say why it missed, so read the row back on this rare path to tell the operator which cause it was.
            await _LogSuccessWriteMissAsync(message, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task _LogSuccessWriteMissAsync(MediumMessage message, CancellationToken cancellationToken)
    {
        MediumMessage? row;
        try
        {
            row = await _StorageOf(message)
                .GetMonitoringApi()
                .GetPublishedMessageAsync(message.StorageId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The diagnostic read must never fail a publish the broker already accepted.
            _logger.PublishSucceededButLeaseLost(ex, message.StorageId);
            return;
        }

        if (row is null)
        {
            _logger.PublishSucceededButStorageRowMissing(message.StorageId);
        }
        else if (MessageTerminalState.IsTerminal(row.StatusName, row.NextRetryAt))
        {
            // The terminal guard's own predicate: the row ended (typically Failed after a prior exhausted attempt).
            _logger.PublishSucceededButStorageTerminal(message.StorageId);
        }
        else
        {
            // A live row the fence rejected: another claimer took the lease or it lapsed. A claimed delayed publish
            // is live with no NextRetryAt, so the status, not NextRetryAt alone, tells it apart from a terminal row.
            _logger.PublishSucceededButLeaseLost(exception: null, message.StorageId);
        }
    }

    private async Task<bool> _HandleRetryAsync(
        MediumMessage message,
        Exception exception,
        IServiceProvider dispatchServices,
        int _,
        TimeSpan delay,
        bool strategyFailed,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        var inlineRetries = Math.Max(0, message.InlineAttempts - 1);
        // A row past the cap is exhausted whatever inline budget remains: its attempt reserved no inline slot, so
        // continuing would re-enter the burst and persist another retry instead of ending the row.
        var decision =
            strategyFailed || RetryHelper.IsOverPersistedBudget(message.Retries, _retryPolicy.MaxPersistedRetries)
                ? MessagingRetryDecision.Exhausted
            : !_retryPolicy.HasMoreInlineAttempts(inlineRetries) && message.Retries >= _retryPolicy.MaxPersistedRetries
                ? MessagingRetryDecision.Exhausted
            : MessagingRetryDecision.Continue(delay);
        var persisted = await _SetFailedState(
                message,
                exception,
                dispatchServices,
                inlineRetries,
                decision,
                executionState,
                cancellationToken
            )
            .ConfigureAwait(false);
        var retriesInline = persisted.Outcome == MessagingRetryDecision.Kind.Continue;

        // The attempt may have failed while still under the short lease its row's insert took. A delay that would outlast
        // that lease renews it first, or the next attempt's reservation would find it lapsed and leave the row to the
        // relay. Not cancellable, like the state write before it.
        if (
            retriesInline
            && message.FirstAttemptLease is { } firstLease
            && !firstLease.IsFresh(_timeProvider, delay)
            && await _StorageOf(message)
                .RenewPublishLeaseAsync(message, _retryPolicy.DispatchTimeout, CancellationToken.None)
                .ConfigureAwait(false)
        )
        {
            message.FirstAttemptLease = null;
        }

        return retriesInline;
    }

    private async Task _HandleNonRetryableAsync(
        MediumMessage message,
        Exception exception,
        IServiceProvider dispatchServices,
        int _,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        var inlineRetries = Math.Max(0, message.InlineAttempts - 1);
        await _SetFailedState(
                message,
                exception,
                dispatchServices,
                inlineRetries,
                MessagingRetryDecision.Stop,
                executionState,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<MessagingRetryDecision> _SetFailedState(
        MediumMessage message,
        Exception ex,
        IServiceProvider dispatchServices,
        int inlineRetries,
        MessagingRetryDecision decision,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        // Shutdown: an OCE bound to the send's stop token means the dispatch was aborted,
        // not that the message failed. Returning without writing state preserves the row's existing
        // NextRetryAt/Status, and the persisted retry processor will pick the row up on restart.
        // cancellationToken on this path carries both stop signals — see the Polly pipeline wiring in
        // _SendAsync above, which links them into the Polly pipeline CT.
        if (RetryHelper.IsCancellation(ex, cancellationToken))
        {
            _logger.StoredMessageNonRetryableFailure(message.StorageId, "HostShutdown");
            return MessagingRetryDecision.Stop;
        }

        _LogRetryDecision(message, ex, decision);
        var originalInlineAttempts = message.InlineAttempts;

        message.Origin.AddOrUpdateException(ex);
        // The fingerprint comes from the live exception: the stored text keeps too little of it to derive one later.
        message.ExceptionInfo = _telemetry.ExceptionInfoOf(ex);
        message.FailureFingerprint = MessagingFailureFingerprints.Of(ex);
        message.ExpiresAt = _timeProvider.GetUtcNow().Add(_options.FailedMessageRetention);

        // Inline-retry budget still available: persist as Scheduled/NULL so a crash mid-delay
        // leaves the row picked up by the polling query on restart (Failed/NULL is filtered out).
        // Only transition to Failed on terminal decisions (Stop, Exhausted) or when persisting
        // for the persisted-retry processor (Continue with inline budget exhausted, NextRetryAt set).
        var state = RetryHelper.ResolveNextState(decision, inlineRetries, _retryPolicy);

        // Persist transition: inline budget consumed AND decision Continue means the call site
        // owns the Retries++ . The helper is pure with respect to MediumMessage; this is the only
        // place persisted-pickup count advances.
        if (decision.Outcome == MessagingRetryDecision.Kind.Continue && !state.IsInlineRetryInFlight)
        {
            var originalRetries = message.Retries;
            message.Retries++;
            message.InlineAttempts = 0;
            await _PersistFailedStateAsync(
                    message,
                    ex,
                    dispatchServices,
                    decision,
                    state,
                    originalRetries,
                    originalInlineAttempts,
                    executionState,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return MessagingRetryDecision.Stop;
        }

        // #7 — enforce the storage CAS predicate on every state-write site (including inline-in-flight
        // and terminal transitions). The Retries counter doesn't advance on those paths, so the
        // witness is just the current value; storage will accept the write only if another writer
        // hasn't bumped Retries (or won the terminal-race) since this dispatch read the row.
        return await _PersistFailedStateAsync(
                message,
                ex,
                dispatchServices,
                decision,
                state,
                originalRetries: message.Retries,
                originalInlineAttempts,
                executionState,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<MessagingRetryDecision> _PersistFailedStateAsync(
        MediumMessage message,
        Exception ex,
        IServiceProvider dispatchServices,
        MessagingRetryDecision decision,
        RetryNextState state,
        int originalRetries,
        int originalInlineAttempts,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        // #14 — Preserve the active pickup lease on inline-in-flight transitions; clear it on
        // persisted-retry and terminal transitions so the retry processor can re-pick the row.
        // Mirrors the consume path's _PersistFailedStateAsync.
        var keepLease = state.IsInlineRetryInFlight && message.Lease.State is RowLeaseState.Active;
        var affected = await _StorageOf(message)
            .ChangePublishRetryStateAsync(
                message,
                state.NextStatus,
                // _SetFailedState stamped the exception onto Origin, so the persisted envelope is stale
                // until this write refreshes it.
                MessageContentWrite.Refresh,
                state.NextRetry,
                keepLease,
                originalRetries,
                originalInlineAttempts,
                CancellationToken.None
            )
            .ConfigureAwait(false);
        executionState?.RecordLeaseTransition(affected, keepLease);

        if (affected)
        {
            _stateObservers.Notify(
                MessageType.Publish,
                message,
                state.NextStatus,
                isTerminal: decision.Outcome != MessagingRetryDecision.Kind.Continue
            );
        }

        // Stop and Exhausted both end the row; counting only a write that landed counts each message once, whichever
        // replica's terminal write won.
        if (affected && decision.Outcome != MessagingRetryDecision.Kind.Continue)
        {
            _telemetry.Metrics.RecordOutboxTerminal(
                message.Origin.Name,
                message.Lane,
                MessagingTelemetry.ErrorTypeOf(ex)
            );
        }

        if (affected && decision.Outcome != MessagingRetryDecision.Kind.Continue)
        {
            // Stop is a failure the retry classification calls non-retryable; Exhausted spent the budget. Both end
            // the row, so both reach the callback, once, from the writer whose terminal write landed.
            await _RunOnTerminalAsync(
                    message,
                    ex,
                    dispatchServices,
                    decision.Outcome == MessagingRetryDecision.Kind.Exhausted
                        ? MessageTerminalReason.RetriesExhausted
                        : MessageTerminalReason.PermanentFailure,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else if (!affected)
        {
            // Storage proves the row is already terminal — only log when the decision would
            // otherwise have fired the callback.
            if (decision.Outcome != MessagingRetryDecision.Kind.Continue)
            {
                _logger.SkippingOnTerminalAlreadyTerminal(message.StorageId);
            }

            return MessagingRetryDecision.Stop;
        }

        return decision;
    }

    // Forward the send's stop token so the callback's token honors shutdown, matching the contract documented on
    // RetryPolicyOptions.OnTerminal and the consume path. Callers invoke this only after their terminal write landed.
    private Task _RunOnTerminalAsync(
        MediumMessage message,
        Exception exception,
        IServiceProvider dispatchServices,
        MessageTerminalReason reason,
        CancellationToken cancellationToken
    )
    {
        return RetryHelper.RunOnTerminalAsync(
            _retryPolicy,
            message,
            exception,
            dispatchServices,
            MessageType.Publish,
            reason,
            _logger,
            _backoffClock,
            cancellationToken
        );
    }

    // A row from an additional outbox lives in that outbox's database; every other published row is the primary's.
    private IDataStorage _StorageOf(MediumMessage message) => message.OutboxStorage ?? _dataStorage;

    private async Task<bool> _LeaseAsync(MediumMessage message, CancellationToken cancellationToken)
    {
        return await _StorageOf(message)
            .LeasePublishAsync(message, _retryPolicy.DispatchTimeout, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<bool> _LeaseAndReserveAttemptAsync(MediumMessage message, CancellationToken cancellationToken)
    {
        var originalInlineAttempts = message.InlineAttempts;
        message.InlineAttempts++;
        var reserved = await _StorageOf(message)
            .LeasePublishAndReserveAttemptAsync(
                message,
                _retryPolicy.DispatchTimeout,
                originalInlineAttempts,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (!reserved)
        {
            message.InlineAttempts = originalInlineAttempts;
        }

        return reserved;
    }

    /// <summary>
    /// Extends the lease the row's insert took to the full dispatch lease, or takes the row again under the same
    /// reserved attempt when that lease already lapsed. Refused when another attempt took the row meanwhile.
    /// </summary>
    private async Task<bool> _ExtendFirstAttemptLeaseAsync(MediumMessage message, CancellationToken cancellationToken)
    {
        var storage = _StorageOf(message);

        return await storage
                .RenewPublishLeaseAsync(message, _retryPolicy.DispatchTimeout, cancellationToken)
                .ConfigureAwait(false)
            || await storage
                .LeasePublishAndReserveAttemptAsync(
                    message,
                    _retryPolicy.DispatchTimeout,
                    message.InlineAttempts,
                    cancellationToken
                )
                .ConfigureAwait(false);
    }

    private async Task<bool> _ReserveAttemptAsync(MediumMessage message, CancellationToken cancellationToken)
    {
        // The reservation renews the lease to its full length.
        message.FirstAttemptLease = null;
        var originalInlineAttempts = message.InlineAttempts;
        message.InlineAttempts++;
        var reserved = await _StorageOf(message)
            .ReservePublishAttemptAsync(message, originalInlineAttempts, cancellationToken)
            .ConfigureAwait(false);
        if (!reserved)
        {
            message.InlineAttempts = originalInlineAttempts;
        }

        return reserved;
    }

    private void _LogRetryDecision(MediumMessage message, Exception ex, MessagingRetryDecision decision)
    {
        switch (decision.Outcome)
        {
            case MessagingRetryDecision.Kind.Stop:
                _logger.StoredMessageNonRetryableFailure(message.StorageId, ex.GetType().Name);
                break;
            case MessagingRetryDecision.Kind.Exhausted:
                _logger.SenderStoredMessageAfterThreshold(message.StorageId, _retryPolicy.MaxPersistedRetries);
                break;
            case MessagingRetryDecision.Kind.Continue:
                _logger.SenderRetrying(message.StorageId, message.Retries);
                break;
        }
    }

    #region tracing

    private MessagingTraceHandle _TracingBefore(TransportMessage message, MessageLane lane, BrokerAddress broker)
    {
        MessageEventCounterSource.Log.WritePublishMetrics();

        if (!_telemetry.IsEnabled)
        {
            return default;
        }

        var startedAt = _timeProvider.GetTimestamp();
        var activity = _telemetry.PublishStart(
            message,
            lane,
            broker,
            _timeProvider.GetUtcNow().ToUnixTimeMilliseconds()
        );

        return new MessagingTraceHandle(activity, startedAt);
    }

    private void _TracingAfter(
        MessagingTraceHandle traceHandle,
        TransportMessage message,
        MessageLane lane,
        BrokerAddress broker
    )
    {
        if (!traceHandle.IsRecording)
        {
            return;
        }

        _telemetry.PublishStop(
            traceHandle.Activity,
            message,
            broker,
            _timeProvider.GetUtcNow(),
            traceHandle.ElapsedMs(_timeProvider)!.Value,
            lane
        );
    }

    private void _TracingError(
        MessagingTraceHandle traceHandle,
        TransportMessage message,
        MessageLane lane,
        BrokerAddress broker,
        OperateResult result
    )
    {
        if (!traceHandle.IsRecording)
        {
            return;
        }

        var ex = new MessageSendFailedException(result.ToString(), result.Exception);
        _telemetry.PublishError(
            traceHandle.Activity,
            message,
            broker,
            ex,
            _telemetry.Masker,
            traceHandle.ElapsedMs(_timeProvider),
            lane
        );
    }

    #endregion
}
