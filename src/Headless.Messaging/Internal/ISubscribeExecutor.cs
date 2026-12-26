// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Headless.Checks;
using Headless.Fencing;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Messaging.RequestReply;
using Headless.Messaging.Retry;
using Headless.Messaging.Transport;
using Headless.Reliability;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Internal;

/// <summary>
/// Consumer executor
/// </summary>
internal interface ISubscribeExecutor
{
    /// <summary>
    /// Executes a single consume attempt with retries.
    /// </summary>
    /// <param name="message">The message to execute.</param>
    /// <param name="dispatchServices">
    /// The live per-message DI scope's <see cref="IServiceProvider"/>. The caller (Dispatcher) creates
    /// this scope and disposes it after the call returns. Surfaces to <c>TerminalMessageInfo.ServiceProvider</c>
    /// when the retry budget exhausts. The consumer and its consume middleware never run in it: every
    /// attempt, transactional or not and immediate retries included, opens its own scope, so a scoped
    /// service a failed attempt left dirty cannot carry into the retry. A transactional attempt's scope
    /// stays alive through commit or rollback. No attempt's services reach the terminal callback.
    /// </param>
    /// <param name="descriptor">Optional consumer descriptor; resolved from the message name when omitted.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task<OperateResult> ExecuteAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        ConsumerExecutorDescriptor? descriptor = null,
        CancellationToken cancellationToken = default
    );

    Task<OperateResult> ExecuteRetryAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        RetryExecutionState executionState,
        ConsumerExecutorDescriptor? descriptor = null,
        CancellationToken cancellationToken = default
    );
}

internal sealed class SubscribeExecutor(
    IServiceProvider provider,
    IDataStorage dataStorage,
    ISubscribeInvoker invoker,
    TimeProvider timeProvider,
    ILogger<SubscribeExecutor> logger,
    IOptions<MessagingOptions> options,
    ICircuitBreakerStateManager? circuitBreakerStateManager = null,
    MessagingTelemetry? telemetry = null
) : ISubscribeExecutor, IAsyncDisposable
{
    private readonly MessagingTelemetry _telemetry = telemetry ?? MessagingTelemetry.Default;
    private readonly string? _hostName = HostIdentity.GetInstanceHostname();

    private readonly Lazy<string?> _busMessagingSystem = new(() =>
        provider.GetService<IBusTransport>()?.BrokerAddress.Name
    );

    private readonly Lazy<string?> _queueMessagingSystem = new(() =>
        provider.GetService<IQueueTransport>()?.BrokerAddress.Name
    );

    private readonly MessagingOptions _options = options.Value;

    private readonly ConsumeOutcomes _outcomes = new(
        provider,
        timeProvider,
        options.Value,
        telemetry ?? MessagingTelemetry.Default,
        logger
    );

    // The lease-renewal timeout waits out a store that stopped answering, so it runs apart from the app clock.
    private readonly TimeProvider _backoffClock = BackoffClock.Resolve(provider);
#pragma warning disable CA2213 // False positive: the container owns the host's limiters and disposes them, not this executor.
    private readonly ConsumerRateLimiters? _rateLimiters = provider.GetService<ConsumerRateLimiters>();
#pragma warning restore CA2213
    private readonly RetryPolicyOptions _retryPolicy = options.Value.RetryPolicy;

    // A delivery waits for its permit holding no lease, so once its dispatch grace ends its row looks abandoned. A retry
    // pickup that leased it then would refuse the delivery's own lease take when the permit arrives, spending the permit
    // without running the handler; the row is kept out of pickup instead, as a sequential consumer's waiting rows are.
    private readonly WaitingRows _permitWaits = new(
        dataStorage.DeferReceivedDispatchAsync,
        dataStorage.RenewReceiveLeaseAsync,
        options.Value.RetryPolicy,
        timeProvider,
        BackoffClock.Resolve(provider),
        logger
    );

    // Singleton cache resolved once instead of per descriptor-less dispatch (the common retry-pickup shape):
    // MethodMatcherCache never changes over the executor's lifetime, so the per-message GetRequiredService was a
    // dictionary lookup repeated on every dispatch.
    private readonly MethodMatcherCache _methodMatcherCache = provider.GetRequiredService<MethodMatcherCache>();

    // Decided once per host, so an attempt that does not rehearse pays one check.
    private readonly bool _rehearses = InboxRehearsal.IsOn(provider);

    private readonly IConsumerHostOwnership? _hostOwnership = provider.GetService<IConsumerHostOwnership>();
    private readonly IRuntimeConsumerRegistry? _runtimeConsumers = provider.GetService<IRuntimeConsumerRegistry>();

    // Consume retries follow each consumer's failure policy, not RetryPolicyOptions.RetryStrategy: one pipeline with no
    // inline delay serves every consumer, and each execution supplies its consumer's classifier.
    private readonly MessagingConsumeRetryPipeline _retryPipeline = new(timeProvider);

    private ResponderReplies? _responderReplies;

    public ValueTask DisposeAsync() => new(_permitWaits.StopAsync());

    public Task<OperateResult> ExecuteAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        ConsumerExecutorDescriptor? descriptor = null,
        CancellationToken cancellationToken = default
    )
    {
        return _ExecuteAsync(message, dispatchServices, executionState: null, descriptor, cancellationToken);
    }

    public Task<OperateResult> ExecuteRetryAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        RetryExecutionState executionState,
        ConsumerExecutorDescriptor? descriptor = null,
        CancellationToken cancellationToken = default
    )
    {
        return _ExecuteAsync(message, dispatchServices, executionState, descriptor, cancellationToken);
    }

    /// <summary>
    /// Waits for <paramref name="descriptor"/>'s permit, keeping <paramref name="message"/>'s row out of retry pickup
    /// while it waits. The row is let go before this returns, so the lease take that follows reads a settled lease.
    /// </summary>
    private async ValueTask _WaitForPermitAsync(
        ConsumerRateLimiters rateLimiters,
        ConsumerExecutorDescriptor descriptor,
        MediumMessage message,
        CancellationToken cancellationToken
    )
    {
        var wait = rateLimiters.WaitAsync(descriptor, message.StorageId, cancellationToken);
        if (wait.IsCompleted)
        {
            await wait.ConfigureAwait(false);
            return;
        }

        var row = new WaitingRow(message);
        _permitWaits.Add(row);
        try
        {
            await wait.ConfigureAwait(false);
        }
        finally
        {
            await _permitWaits.TakeAsync(row).ConfigureAwait(false);
        }
    }

    private async Task<OperateResult> _ExecuteAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        ConsumerExecutorDescriptor? descriptor,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(dispatchServices);

        // An operator replays a request long after its caller stopped waiting, so the replay runs for the operator,
        // not the caller: with no reply address and no deadline it is a plain Queue message that gets the host's whole
        // failure policy and answers nobody. The delivery deadline comes off too: an operator replaying a row works
        // past the deadline the publisher set, or the replay could only ever fail. Only this generation's envelope
        // changes; the parent row keeps the original headers.
        if (message.InboxKey is { Generation: > 0 } replayKey)
        {
            if (RequestEnvelope.IsRequest(message.Lane, message.Origin.Headers))
            {
                message.Origin.Headers.Remove(Headers.ReplyTo);
                message.Origin.Headers.Remove(Headers.RequestDeadline);
                message.HasUnpersistedOriginChanges = true;
                logger.ReplayedRequestRunsWithoutCaller(message.StorageId, replayKey.Generation);
            }

            if (message.Origin.Headers.Remove(Headers.DeliverBy))
            {
                message.HasUnpersistedOriginChanges = true;
            }
        }

        if (!_TryResolveConsumer(message, ref descriptor, out _))
        {
            return await _EndWithoutSubscriptionAsync(message, dispatchServices, executionState, cancellationToken)
                .ConfigureAwait(false);
        }

        // The receive path stored the envelope already naming this host; only a row picked up by another host (a
        // retry or a lease takeover) changes the stamp, and only then does the stored envelope go stale.
        if (
            !message.Origin.Headers.TryGetValue(Headers.ExecutionInstanceId, out var storedInstanceId)
            || !string.Equals(storedInstanceId, _hostName, StringComparison.Ordinal)
        )
        {
            message.Origin.Headers[Headers.ExecutionInstanceId] = _hostName;
            message.HasUnpersistedOriginChanges = true;
        }

        var budget = new ConsumeRetryBudget(descriptor.FailurePolicy);

        return await _retryPipeline
            .ExecuteAsync(
                (_, ct) => _ExecuteWithoutRetryAsync(message, descriptor, budget, dispatchServices, executionState, ct),
                // The dispatch token, not the pipeline's linked one: a linked token learns of a host stop only when the
                // dispatch token's cancellation callbacks run, which CancelAsync defers, so a shutdown failure could
                // otherwise be judged before its token shows the stop and be recorded as a consumer failure.
                (_, exception, _, _) =>
                    _HandleRetryAsync(message, exception, dispatchServices, budget, executionState, cancellationToken),
                (_, exception, ct) =>
                    _HandleNonRetryableAsync(message, exception, dispatchServices, budget, executionState, ct),
                exception => _outcomes.IsRetryable(exception, budget.Policy, message.StorageId, cancellationToken),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Finds the consumer that can run <paramref name="message"/> now, and the handler to run when it is a runtime
    /// subscription's.
    /// </summary>
    /// <remarks>
    /// A runtime subscription can detach while its delivery waits in a dispatch channel or between two immediate retries.
    /// Running the descriptor of a detached subscription would fail and spend one of the message's retries, so the row is
    /// looked up again, as a retry pickup is. The second check covers a cached topology that still holds the detached
    /// subscription.
    /// </remarks>
    private bool _TryResolveConsumer(
        MediumMessage message,
        [NotNullWhen(true)] ref ConsumerExecutorDescriptor? descriptor,
        out IRuntimeMessageHandlerInvoker? runtimeHandler
    )
    {
        if (descriptor is not null && _IsRunnable(descriptor, out runtimeHandler))
        {
            return true;
        }

        runtimeHandler = null;

        return _methodMatcherCache.TryGetStoredMessageExecutor(message, out descriptor)
            && _IsRunnable(descriptor, out runtimeHandler);
    }

    private bool _IsRunnable(ConsumerExecutorDescriptor descriptor, out IRuntimeMessageHandlerInvoker? runtimeHandler)
    {
        runtimeHandler = null;

        // Every other consumer runs its generated dispatch, which cannot detach.
        return _runtimeConsumers is null
            || descriptor is not { Dispatch: null, EveryInstance: false, HandlerId: { Length: > 0 } handlerId }
            || _runtimeConsumers.TryGetInvoker(
                descriptor.MessageName,
                descriptor.SubscriptionName,
                handlerId,
                descriptor.Lane,
                out runtimeHandler
            );
    }

    /// <summary>
    /// Ends a dispatch whose consumer this host cannot run: the row waits for its runtime subscription, or fails for
    /// good when it may not wait any longer.
    /// </summary>
    private async Task<OperateResult> _EndWithoutSubscriptionAsync(
        MediumMessage message,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        var safeName = LogSanitizer.Sanitize(message.Origin.Name);
        var safeConsumer = LogSanitizer.Sanitize(message.Origin.GetConsumerIdentity());

        var exception = new SubscriberNotFoundException(
            $"Message (Name:{safeName},Consumer:{safeConsumer}) can not be found subscriber."
                + $"{Environment.NewLine} Ensure a consumer with this identity is registered for the message."
        );

        // Both writes below are CAS-guarded and need an active lease, which a row handed over without one does not hold
        // yet; a lost lease means another node owns the row, so stop.
        if (
            message.Lease.State is not RowLeaseState.Active
            && !await _LeaseAsync(message, cancellationToken).ConfigureAwait(false)
        )
        {
            _ReleaseHalfOpenProbe(message);
            return OperateResult.Failed(exception);
        }

        if (await _TryWaitForSubscriptionAsync(message, executionState).ConfigureAwait(false))
        {
            return OperateResult.Success;
        }

        // No host that runs this row's consumer took it in time, so the row is a terminal failure. No subscriber.invoke
        // span exists on this path (BeforeSubscriberInvoke never ran), so there is nothing to mark with error status.
        var ended = await _SetFailedState(
                message,
                exception,
                dispatchServices,
                new ConsumeRetryBudget(FailurePolicyDefinition.None),
                MessagingRetryDecision.Exhausted,
                budgetSpent: false,
                executionState,
                cancellationToken
            )
            .ConfigureAwait(false);

        // A refused write reports Stop: the row was not this host's to end, so the message did not fail here.
        if (ended.Outcome is MessagingRetryDecision.Kind.Exhausted)
        {
            logger.SubscriberNotFound(safeName, safeConsumer);
        }

        return OperateResult.Failed(exception);
    }

    /// <summary>
    /// Puts back a row whose runtime subscription this host does not run, without spending a retry, so that a host which
    /// attaches the subscription runs it. Returns <see langword="false"/> when the row must end instead: it waited past
    /// <see cref="MessagingOptions.MissingSubscriptionTimeout"/>, or it is not a runtime subscription's row.
    /// </summary>
    private async Task<bool> _TryWaitForSubscriptionAsync(MediumMessage message, RetryExecutionState? executionState)
    {
        // An inbox row belongs to a registered consumer, and the retry pickup handles a missing one as an orphan.
        if (message.InboxKey is not null || message.Origin.GetConsumerIdentity() is not { } consumerIdentity)
        {
            return false;
        }

        // A host that still runs the identity, for another message, claims this row again at every poll. Moving its due
        // time by one poll keeps it from filling the claims of other consumers' rows. A host that does not run the
        // identity leaves the row alone, so the due time stays and keeps measuring the wait.
        TimeSpan? delay = _hostOwnership?.Runs(consumerIdentity) == false ? null : _options.RetryProcessor.BaseInterval;

        // Not cancellable: a write cut off by shutdown would leave the row leased for the whole dispatch timeout.
        var waits = await dataStorage
            .DeferReceivedMissingSubscriptionAsync(
                message,
                _options.MissingSubscriptionTimeout,
                delay,
                CancellationToken.None
            )
            .ConfigureAwait(false);
        if (!waits)
        {
            return false;
        }

        executionState?.RecordLeaseTransition(affected: true, keepLease: false);
        var safeConsumer = LogSanitizer.Sanitize(consumerIdentity);
        logger.MessageWaitsForSubscription(message.StorageId, safeConsumer);
        _outcomes.StateObservers.Notify(MessageType.Subscribe, message, status: null, isTerminal: false);
        _ReleaseHalfOpenProbe(message);

        return true;
    }

    private async Task<MessagingRetryAttempt> _ExecuteWithoutRetryAsync(
        MediumMessage message,
        ConsumerExecutorDescriptor selected,
        ConsumeRetryBudget budget,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(message);

        cancellationToken.ThrowIfCancellationRequested();

        // A storage-returned lease is already acquired under the provider's authoritative clock.
        // Core must not reinterpret its expiry through the application clock; reservation and
        // state-write predicates validate the stored lease identity and activity.
        var needsLease = message.Lease.State is not RowLeaseState.Active;

        // A crashed dispatch that already reserved its final attempt must not run another; a row already past its
        // consumer's budget (the policy shrank since it was scheduled) must not run at all. Both end through the
        // retry decision without invoking the handler, which bounds a crash loop to the consumer's budget.
        if (
            (
                RetryHelper.DetectCrashRecoveredReservation(message.Retries, message.InlineAttempts, budget)
                ?? RetryHelper.DetectBudgetOverrun(message.Retries, budget)
            ) is
            { } recoveryAttempt
        )
        {
            // The recovery transition still writes CAS-guarded state, which requires an active
            // lease — take a plain lease (no fresh reservation; the crashed reservation is spent).
            if (needsLease && !await _LeaseAsync(message, cancellationToken).ConfigureAwait(false))
            {
                _ReleaseHalfOpenProbe(message);
                return MessagingRetryAttempt.Completed(OperateResult.Success);
            }

            // The recovery transition would exhaust the request, reporting a spent budget and faulting a caller that is
            // gone; an expired request ends as expired instead, as it does at any other attempt start.
            if (RequestEnvelope.IsExpired(message.Lane, message.Origin.Headers, timeProvider.GetUtcNow()))
            {
                return await _EndExpiredRequestAsync(
                        message,
                        budget,
                        dispatchServices,
                        executionState,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // A delivery deadline behaves the same at a recovery boundary: running the handler or exhausting the
            // budget for a message nobody can deliver anymore reports work that cannot matter.
            if (DeliverByEnvelope.IsExpired(message.Origin.Headers, timeProvider.GetUtcNow()))
            {
                return await _EndDeliverByExceededAsync(
                        message,
                        budget,
                        dispatchServices,
                        executionState,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            return recoveryAttempt;
        }

        // A rate-limited consumer waits for its permit before the attempt leases the row or opens the inbox transaction,
        // so a throttled delivery holds neither a database connection nor lease time while it waits. Each attempt, a
        // retry included, runs the handler again, so each one takes a permit. A message already past its request or
        // delivery deadline will not run the handler, so it skips the wait and leaves the permit to live work; the
        // checks after the reservation below end it.
        if (
            _rateLimiters is not null
            && !RequestEnvelope.IsExpired(message.Lane, message.Origin.Headers, timeProvider.GetUtcNow())
            && !DeliverByEnvelope.IsExpired(message.Origin.Headers, timeProvider.GetUtcNow())
        )
        {
            // A persisted retry holds its row's claim and its consumer's turn, so it takes a permit now or puts the row
            // back for later; its immediate retries land here too and do the same.
            if (
                executionState is { DefersWhenThrottled: true }
                && selected.RateLimit is { } rateLimit
                && dataStorage is ICircuitRetryDeferralStorage deferralStorage
                && message.Lease.State is RowLeaseState.Active
            )
            {
                if (!_rateLimiters.TryAcquire(selected))
                {
                    return await _DeferForRateLimitAsync(message, rateLimit, deferralStorage, executionState)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                await _WaitForPermitAsync(_rateLimiters, selected, message, cancellationToken).ConfigureAwait(false);
            }
        }

        // Before the reservation, so an attempt whose subscription detached is not counted. The handler is taken here and
        // kept, so a subscription that detaches later in this attempt still finishes it, as it does a running handler.
        ConsumerExecutorDescriptor? descriptor = selected;
        if (!_TryResolveConsumer(message, ref descriptor, out var runtimeHandler))
        {
            return MessagingRetryAttempt.Completed(
                await _EndWithoutSubscriptionAsync(message, dispatchServices, executionState, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        if (!needsLease && message.FirstAttemptLease is { HasStarted: false })
        {
            // The row's admission already took the lease and reserved this attempt, so it starts with no write at all
            // unless the row waited long enough to need a longer lease.
            if (
                !FirstAttemptLease.TryStart(message, timeProvider)
                && !await _ExtendFirstAttemptLeaseAsync(message, cancellationToken).ConfigureAwait(false)
            )
            {
                _ReleaseHalfOpenProbe(message);
                return MessagingRetryAttempt.Completed(OperateResult.Success);
            }

            _outcomes.RecordInboxMetric(message, InboxMetricKind.Attempt, InboxMetricOutcome.Reserved);
        }
        else if (needsLease)
        {
            // Fresh-dispatch fast path: acquire the lease AND durably reserve the first attempt in
            // one statement instead of two sequential writes (lease + reserve) on the same row.
            if (!await _LeaseAndReserveAttemptAsync(message, cancellationToken).ConfigureAwait(false))
            {
                _ReleaseHalfOpenProbe(message);
                return MessagingRetryAttempt.Completed(OperateResult.Success);
            }
        }
        else if (!await _ReserveAttemptAsync(message, cancellationToken).ConfigureAwait(false))
        {
            _ReleaseHalfOpenProbe(message);
            return MessagingRetryAttempt.Completed(OperateResult.Success);
        }

        // Checked at every attempt start, persisted pickups included: a request can wait in the inbox, behind an open
        // circuit, or for a crashed attempt's lease long after its caller gave up.
        if (RequestEnvelope.IsExpired(message.Lane, message.Origin.Headers, timeProvider.GetUtcNow()))
        {
            return await _EndExpiredRequestAsync(message, budget, dispatchServices, executionState, cancellationToken)
                .ConfigureAwait(false);
        }

        // A message can wait in the inbox or behind retries just as long: past its delivery deadline it ends without
        // running the consumer, like an expired request but with no reply to suppress.
        if (DeliverByEnvelope.IsExpired(message.Origin.Headers, timeProvider.GetUtcNow()))
        {
            return await _EndDeliverByExceededAsync(
                    message,
                    budget,
                    dispatchServices,
                    executionState,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // Slides the lease forward while the handler runs, so a handler that outlasts DispatchTimeout keeps its row.
        MessageLeaseRenewal? renewal = null;
        try
        {
            try
            {
                logger.ConsumerExecuting(
                    descriptor.ConsumerType.Name,
                    descriptor.MethodName,
                    descriptor.ResolvedConsumerIdentity
                );

                var startedAt = Stopwatch.GetTimestamp();
                var resolvedCulture = CultureContextScope.Resolve(message.Origin.Headers, logger);

                if (message.InboxKey is not null && _options.MinimumInboxGuarantee is InboxGuarantee.Transactional)
                {
                    message.ExpiresAt = timeProvider.GetUtcNow().Add(_options.SucceededMessageRetention);
                    // The runner and consumer must share the same DbContext, alive until commit or rollback.
                    await using var attemptScope = dispatchServices.CreateAsyncScope();
                    var attemptServices = attemptScope.ServiceProvider;
                    var middlewareRegistry = attemptServices.GetService<IMiddlewareDescriptorRegistry>();
                    var propagateTenant =
                        descriptor.MessageType is { } messageType
                        && middlewareRegistry is not null
                        && middlewareRegistry.TryGetConsumeDescriptors(
                            messageType,
                            descriptor.Lane,
                            out var middlewareDescriptors
                        )
                        && middlewareDescriptors.Any(m =>
                            m.MiddlewareType == typeof(TenantPropagationConsumeMiddleware)
                        );

                    // Tenant-aware services can read the tenant at resolution, and auto-save runs after consume middleware.
                    using var tenantScope = propagateTenant
                        ? TenantContextScope.ChangeFromEnvelope(attemptServices, message.Origin, logger)
                        : null;
                    using var cultureScope = CultureContextScope.Enter(resolvedCulture);
                    var transactionRunner = attemptServices.GetRequiredService<IInboxTransactionRunner>();
                    renewal = _StartLeaseRenewal(message, cancellationToken);
                    var leaseRenewal = renewal;
                    var rehearsed = false;
                    try
                    {
                        if (_rehearses && descriptor.Rehearse)
                        {
                            await _RehearseAsync(
                                    message,
                                    descriptor,
                                    runtimeHandler,
                                    dispatchServices,
                                    resolvedCulture,
                                    leaseRenewal
                                )
                                .ConfigureAwait(false);
                            rehearsed = true;
                        }

                        await transactionRunner
                            .ExecuteAsync(
                                message,
                                // The transactional tier binds the reply to the unit's commit, so the attempt returns none here.
                                async (unitOfWork, ct) =>
                                {
                                    try
                                    {
                                        _ = await _InvokeConsumerMethodAsync(
                                                message,
                                                descriptor,
                                                runtimeHandler,
                                                attemptServices,
                                                unitOfWork,
                                                resolvedCulture,
                                                ct
                                            )
                                            .ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        // The commit completes the inbox row fenced on the lease identity, which a renewal in
                                        // flight could still move, so the renewal stops before it.
                                        await leaseRenewal.StopAsync().ConfigureAwait(false);
                                    }

                                    // Rolls the unit back: another node may own the row now.
                                    leaseRenewal.ThrowIfLost();
                                },
                                leaseRenewal.AttemptToken
                            )
                            .ConfigureAwait(false);
                    }
                    catch (InboxAttemptNotStartedException notStarted) when (!_SparesRetryBudget(message))
                    {
                        // Past the pre-entry bound (or a request, whose caller waits on its deadline) the fault is
                        // counted as it always was, so the consumer's fail rules see the fault itself.
                        ExceptionDispatchInfo.Throw(notStarted.Fault);
                    }
                    catch (Exception exception)
                        when (rehearsed && InboxRehearsal.IsBrokenRepeat(exception, leaseRenewal.AttemptToken))
                    {
                        logger.ConsumerFailedAfterRehearsal(exception, descriptor.ResolvedConsumerIdentity);
                        throw;
                    }

                    executionState?.RecordLeaseTransition(affected: true, keepLease: false);
                    _outcomes.StateObservers.Notify(
                        MessageType.Subscribe,
                        message,
                        StatusName.Succeeded,
                        isTerminal: true
                    );
                    await _ReportSuccessfulStateAsync(message).ConfigureAwait(false);
                }
                else
                {
                    using var cultureScope = CultureContextScope.Enter(resolvedCulture);
                    renewal = _StartLeaseRenewal(message, cancellationToken);
                    var pendingReply = await _InvokeConsumerMethodAsync(
                            message,
                            descriptor,
                            runtimeHandler,
                            services: null,
                            unitOfWork: null,
                            resolvedCulture,
                            renewal.AttemptToken
                        )
                        .ConfigureAwait(false);

                    // The success write fences on the lease identity, which a renewal in flight could still move.
                    await renewal.StopAsync().ConfigureAwait(false);
                    renewal.ThrowIfLost();

                    bool updated;
                    try
                    {
                        updated = await _SetSuccessfulState(message, executionState).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!RetryHelper.IsCancellation(ex, cancellationToken))
                    {
                        // The handler's work is done, so this is not a consumer failure: running it again inline,
                        // exhausting the row, or counting it against the consumer's circuit would each misreport it.
                        // The row stays as it was, and the retry pickup settles it once its lease is released or
                        // expires; that may run the handler again, as after a crash at this point (at-least-once).
                        logger.ConsumerSucceededButStateWriteFailed(ex, message.StorageId);
                        await _ReportSuccessfulStateAsync(message).ConfigureAwait(false);
                        return MessagingRetryAttempt.Completed(OperateResult.Failed(ex));
                    }

                    // Only the attempt whose success write took effect answers: a row another attempt already finished
                    // was answered, or failed, by that attempt.
                    if (updated && pendingReply is { } reply)
                    {
                        await _SendReplyAsync(message, reply).ConfigureAwait(false);
                    }
                }

                _outcomes.RecordInboxMetric(message, InboxMetricKind.Terminal, InboxMetricOutcome.Succeeded);

                var elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

                MessageEventCounterSource.Log.WriteInvokeTimeMetrics(elapsedMilliseconds);
                if (logger.IsEnabled(LogLevel.Information))
                {
                    var executionInstanceId = message.Origin.GetExecutionInstanceId();
                    logger.ConsumerExecuted(
                        descriptor.ConsumerType.Name,
                        descriptor.MethodName,
                        descriptor.ResolvedConsumerIdentity,
                        elapsedMilliseconds,
                        executionInstanceId
                    );
                }

                return MessagingRetryAttempt.Completed(OperateResult.Success);
            }
            finally
            {
                // Every state write below fences on the lease identity, which a renewal in flight could still move.
                if (renewal is not null)
                {
                    await renewal.StopAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (renewal is { IsLost: true })
        {
            // Another node may own the row now, so the attempt writes nothing: any write would carry a lease identity
            // the row no longer has. The row is recovered like a crashed attempt.
            logger.ConsumerExecuteFailed(
                ex,
                LogSanitizer.Sanitize(message.Origin.Name),
                message.StorageId,
                message.Origin.GetExecutionInstanceId()
            );
            _ReleaseHalfOpenProbe(message);
            return MessagingRetryAttempt.Completed(OperateResult.Failed(ex));
        }
        catch (Exception ex) when (ex is StaleInboxAttemptException or IndeterminateInboxCommitException)
        {
            logger.ConsumerExecuteFailed(
                ex,
                LogSanitizer.Sanitize(message.Origin.Name),
                message.StorageId,
                message.Origin.GetExecutionInstanceId()
            );
            _ReleaseHalfOpenProbe(message);
            return MessagingRetryAttempt.Completed(OperateResult.Failed(ex));
        }
        catch (UncommittedInboxCommitException ex)
        {
            // The commit rolled back and the runner restored the pre-commit lease identity, so the attempt enters
            // ordinary failure handling with the real commit error instead of holding its lease until DispatchTimeout.
            var cause = ex.InnerException ?? ex;
            logger.ConsumerExecuteFailed(
                cause,
                LogSanitizer.Sanitize(message.Origin.Name),
                message.StorageId,
                message.Origin.GetExecutionInstanceId()
            );

            return MessagingRetryAttempt.Retryable(OperateResult.Failed(cause));
        }
        catch (InboxAttemptNotStartedException ex)
        {
            // The handler never ran, so the attempt is handed back instead of spent.
            await _RescheduleNotStartedAttemptAsync(message, ex, executionState).ConfigureAwait(false);
            return MessagingRetryAttempt.Completed(OperateResult.Failed(ex));
        }
        catch (Exception ex) when (_HasCause<ResponderNullResponseException>(ex))
        {
            // Retrying cannot turn a null response into one, so the request ends here, whatever the host's retry
            // classification says, and its caller gets the null_response fault.
            logger.ConsumerExecuteFailed(
                ex,
                LogSanitizer.Sanitize(message.Origin.Name),
                message.StorageId,
                message.Origin.GetExecutionInstanceId()
            );

            await _SetFailedState(
                    message,
                    ex,
                    dispatchServices,
                    budget,
                    MessagingRetryDecision.Stop,
                    budgetSpent: false,
                    executionState,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return MessagingRetryAttempt.Completed(OperateResult.Failed(ex));
        }
        catch (Exception ex)
            when (_HasCause<MessageDeserializationException>(ex) || _HasCause<MessageClaimCheckException>(ex))
        {
            logger.ConsumerExecuteFailed(
                ex,
                LogSanitizer.Sanitize(message.Origin.Name),
                message.StorageId,
                message.Origin.GetExecutionInstanceId()
            );

            await _SetFailedState(
                    message,
                    ex,
                    dispatchServices,
                    budget,
                    MessagingRetryDecision.Exhausted,
                    budgetSpent: false,
                    executionState,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return MessagingRetryAttempt.Completed(OperateResult.Failed(ex));
        }
        catch (Exception ex)
        {
            logger.ConsumerExecuteFailed(
                ex,
                LogSanitizer.Sanitize(message.Origin.Name),
                message.StorageId,
                message.Origin.GetExecutionInstanceId()
            );

            return MessagingRetryAttempt.Retryable(OperateResult.Failed(ex));
        }
        finally
        {
            if (renewal is not null)
            {
                await renewal.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Runs the consumer once in a scope of its own and rolls it back. A fault is the attempt's outcome, as if the
    /// consumer had run only once. The caller's tenant and culture are ambient, so this pass sees them too.
    /// </summary>
    private async Task _RehearseAsync(
        MediumMessage message,
        ConsumerExecutorDescriptor descriptor,
        IRuntimeMessageHandlerInvoker? runtimeHandler,
        IServiceProvider dispatchServices,
        ResolvedCulture resolvedCulture,
        MessageLeaseRenewal leaseRenewal
    )
    {
        await using var scope = dispatchServices.CreateAsyncScope();
        var services = scope.ServiceProvider;

        await services
            .GetRequiredService<IInboxTransactionRunner>()
            .RehearseAsync(
                message.StorageId,
                async (unitOfWork, ct) =>
                    _ = await _InvokeConsumerMethodAsync(
                            message,
                            descriptor,
                            runtimeHandler,
                            services,
                            unitOfWork,
                            resolvedCulture,
                            ct
                        )
                        .ConfigureAwait(false),
                leaseRenewal.AttemptToken
            )
            .ConfigureAwait(false);

        leaseRenewal.ThrowIfLost();
    }

    private MessageLeaseRenewal _StartLeaseRenewal(MediumMessage message, CancellationToken cancellationToken)
    {
        return MessageLeaseRenewal.Start(
            message,
            dataStorage.RenewReceiveLeaseAsync,
            _retryPolicy,
            clock: timeProvider,
            backoffClock: _backoffClock,
            logger,
            cancellationToken
        );
    }

    private async ValueTask<bool> _SetSuccessfulState(MediumMessage message, RetryExecutionState? executionState)
    {
        // The cancellation token parameter is unused since F30 switched the storage write
        // to CancellationToken.None below. The method is private; the parameter is removed
        // outright rather than discarded.
        message.ExpiresAt = timeProvider.GetUtcNow().Add(_options.SucceededMessageRetention);

        // Mirror the failure path's SkippingOnTerminalAlreadyTerminal log: when storage proves
        // the row is already terminal (typically Failed/NULL after a prior exhausted attempt),
        // surface the asymmetry for operators. Use CancellationToken.None so the must-complete
        // success-write semantics align with the publish-path's MessageSender._SetSuccessfulState.
        const bool keepLease = false;
        var updated = await dataStorage
            .ChangeReceiveRetryStateAsync(
                message,
                StatusName.Succeeded,
                // The envelope is stored already carrying this host's instance id, so a plain success leaves it
                // alone. It is rewritten only when this attempt changed it (another host's stamp replaced, an
                // exception recorded, a replayed request's reply address stripped).
                message.HasUnpersistedOriginChanges
                    ? MessageContentWrite.Refresh
                    : MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease,
                originalRetries: message.Retries,
                originalInlineAttempts: message.InlineAttempts,
                cancellationToken: CancellationToken.None
            )
            .ConfigureAwait(false);
        executionState?.RecordLeaseTransition(updated, keepLease);

        if (updated)
        {
            _outcomes.StateObservers.Notify(MessageType.Subscribe, message, StatusName.Succeeded, isTerminal: true);
        }
        else
        {
            logger.SkippingSuccessfulAlreadyTerminal(message.StorageId);
        }

        await _ReportSuccessfulStateAsync(message).ConfigureAwait(false);

        return updated;
    }

    private async ValueTask _ReportSuccessfulStateAsync(MediumMessage message)
    {
        if (circuitBreakerStateManager is not null)
        {
            var circuitKey = CircuitBreakerKeys.For(message);
            await circuitBreakerStateManager.ReportSuccessAsync(circuitKey, message.ProbeEpoch).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends this dispatch without running the handler and puts the row back unleased, due again once the rate adds
    /// permits. The attempt is not reserved yet, so the row keeps its retry budget and a later pickup goes on with the
    /// immediate retries it has left.
    /// </summary>
    private async Task<MessagingRetryAttempt> _DeferForRateLimitAsync(
        MediumMessage message,
        ConsumerRateLimit rateLimit,
        ICircuitRetryDeferralStorage deferralStorage,
        RetryExecutionState executionState
    )
    {
        logger.RetryAttemptDeferredForRateLimit(message.StorageId);
        _ReleaseHalfOpenProbe(message);

        var identity = new MessageLeaseIdentity(
            message.StorageId,
            message.Lease.Generation,
            message.Lane,
            message.InboxAttemptFence
        );
        var delay = ConsumerRateLimiters.DeferralFor(rateLimit, _retryPolicy.InitialDispatchGrace);

        // Not cancellable: a deferral cut off by shutdown would leave the row leased for the whole dispatch timeout.
        var deferred = await deferralStorage
            .DeferReceivedRetryAsync(new CircuitRetryDeferral(identity, delay), CancellationToken.None)
            .ConfigureAwait(false);

        // A refused deferral means the lease is no longer this attempt's, so there is nothing left to release either.
        executionState.RecordLeaseTransition(affected: true, keepLease: false);
        if (deferred)
        {
            _outcomes.StateObservers.Notify(MessageType.Subscribe, message, status: null, isTerminal: false);
        }

        return MessagingRetryAttempt.Completed(OperateResult.Success);
    }

    private async Task<bool> _HandleRetryAsync(
        MediumMessage message,
        Exception exception,
        IServiceProvider dispatchServices,
        ConsumeRetryBudget budget,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        var decision = budget.Decide(message.Retries, ConsumeOutcomes.InlineRetriesCompleted(message));
        if (_EndsRequestRetries(message, budget, decision))
        {
            decision = MessagingRetryDecision.Exhausted;
        }

        var persisted = await _SetFailedState(
                message,
                exception,
                dispatchServices,
                budget,
                decision,
                budgetSpent: true,
                executionState,
                cancellationToken
            )
            .ConfigureAwait(false);
        return persisted.Outcome == MessagingRetryDecision.Kind.Continue;
    }

    /// <summary>
    /// Whether a request's retry, which the host policy would schedule, ends the request instead. Its caller waits
    /// only until the deadline, so a retry that starts after it, or that waits for the persisted retry processor, can
    /// never answer the caller; ending now sends the caller a fault while it still listens.
    /// </summary>
    private bool _EndsRequestRetries(MediumMessage message, ConsumeRetryBudget budget, MessagingRetryDecision decision)
    {
        var headers = message.Origin.Headers;
        if (
            decision.Outcome != MessagingRetryDecision.Kind.Continue
            || !RequestEnvelope.IsRequest(message.Lane, headers)
        )
        {
            return false;
        }

        // Only an immediate retry runs in this dispatch; a delayed one waits for the persisted retry processor.
        if (!budget.HasMoreInlineAttempts(message.Retries, ConsumeOutcomes.InlineRetriesCompleted(message)))
        {
            return true;
        }

        return RequestEnvelope.GetDeadline(headers) is { } deadline
            && timeProvider.GetUtcNow() + decision.Delay >= deadline;
    }

    private async Task<MessagingRetryAttempt> _EndExpiredRequestAsync(
        MediumMessage message,
        ConsumeRetryBudget budget,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        logger.RequestExpiredBeforeAttempt(message.StorageId);

        var expired = new RequestExpiredException(RequestEnvelope.GetDeadline(message.Origin.Headers));
        await _SetFailedState(
                message,
                expired,
                dispatchServices,
                budget,
                MessagingRetryDecision.SilentExpiry,
                budgetSpent: false,
                executionState,
                cancellationToken
            )
            .ConfigureAwait(false);

        return MessagingRetryAttempt.Completed(OperateResult.Failed(expired));
    }

    /// <summary>
    /// Ends a stored message whose delivery deadline (<c>MessageOptions.DeliverWithin</c>) passed before an attempt
    /// could run: terminal Failed with the expiry reason, no consumer invocation, and no circuit-breaker report —
    /// nobody can deliver the message anymore, so its expiry is not a consumer failure. The terminal callback fires
    /// with <see cref="MessageTerminalReason.DeliveryDeadlineExpired"/>.
    /// </summary>
    private async Task<MessagingRetryAttempt> _EndDeliverByExceededAsync(
        MediumMessage message,
        ConsumeRetryBudget budget,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        logger.MessageDeliverByExceededBeforeAttempt(message.StorageId);

        var expired = new MessageDeliverByExceededException(DeliverByEnvelope.GetDeadline(message.Origin.Headers));
        await _SetFailedState(
                message,
                expired,
                dispatchServices,
                budget,
                MessagingRetryDecision.SilentExpiry,
                budgetSpent: false,
                executionState,
                cancellationToken
            )
            .ConfigureAwait(false);

        return MessagingRetryAttempt.Completed(OperateResult.Failed(expired));
    }

    private async Task _HandleNonRetryableAsync(
        MediumMessage message,
        Exception exception,
        IServiceProvider dispatchServices,
        ConsumeRetryBudget budget,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        // A fail rule or the built-in permanent set ends the message without spending the remaining retries. It is
        // still a terminal failure, so it fires OnTerminal like a spent budget; a host-shutdown cancellation never
        // gets that far because _SetFailedState writes nothing for it.
        await _SetFailedState(
                message,
                exception,
                dispatchServices,
                budget,
                MessagingRetryDecision.Exhausted,
                budgetSpent: false,
                executionState,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Whether an attempt that failed before its handler ran is handed back instead of spent: only while the row is
    /// under <see cref="RetryPolicyOptions.MaxPreEntryFailures"/>, so a fault that never clears still ends the row, and
    /// never for a request, whose caller waits only until its deadline and gets its fault from the ordinary path.
    /// </summary>
    private bool _SparesRetryBudget(MediumMessage message) =>
        message.PreEntryFailures < _retryPolicy.MaxPreEntryFailures
        && !RequestEnvelope.IsRequest(message.Lane, message.Origin.Headers);

    /// <summary>
    /// Reschedules a transactional attempt whose handler never ran. The reserved attempt goes back (the next pickup
    /// reserves the same attempt number), <see cref="MediumMessage.Retries"/> stays, and the row's pre-entry count
    /// advances. It is no consumer failure, so the circuit neither counts it nor stays held by it.
    /// </summary>
    private async Task _RescheduleNotStartedAttemptAsync(
        MediumMessage message,
        InboxAttemptNotStartedException exception,
        RetryExecutionState? executionState
    )
    {
        var fault = exception.Fault;
        var reservedInlineAttempts = message.InlineAttempts;
        message.PreEntryFailures++;
        var delay = ConsumeOutcomes.PreEntryBackoff.GetDelayedRetryDelay(message.PreEntryFailures);
        logger.InboxAttemptNotStartedRescheduled(
            fault,
            message.StorageId,
            message.PreEntryFailures,
            _retryPolicy.MaxPreEntryFailures,
            delay
        );

        message.InlineAttempts = Math.Max(0, reservedInlineAttempts - 1);
        message.RecordReceiveFailure(fault);
        message.ExceptionInfo = _telemetry.ExceptionInfoOf(fault);
        message.FailureFingerprint = MessagingFailureFingerprints.Of(fault);
        // The transactional branch stamped the success expiry before the attempt; a rescheduled row keeps a failure's.
        message.ExpiresAt = timeProvider.GetUtcNow().Add(_options.FailedMessageRetention);

        // Fenced on the reserved attempt like every other attempt write, with the delay added to the store's clock; a
        // refused write means another node owns the row now, so nothing more is done here.
        var affected = await dataStorage
            .ChangeReceiveRetryStateAsync(
                message,
                StatusName.Scheduled,
                MessageContentWrite.Refresh,
                RetryDelay.Exactly(delay),
                keepLease: false,
                originalRetries: message.Retries,
                originalInlineAttempts: reservedInlineAttempts,
                CancellationToken.None
            )
            .ConfigureAwait(false);
        executionState?.RecordLeaseTransition(affected, keepLease: false);
        if (affected)
        {
            _outcomes.StateObservers.Notify(MessageType.Subscribe, message, StatusName.Scheduled, isTerminal: false);
        }

        _ReleaseHalfOpenProbe(message);
    }

    private async Task<MessagingRetryDecision> _SetFailedState(
        MediumMessage message,
        Exception ex,
        IServiceProvider dispatchServices,
        ConsumeRetryBudget budget,
        MessagingRetryDecision decision,
        bool budgetSpent,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        // Host shutdown: an OCE bound to the dispatch cancellation token (linked to host stopping)
        // means the dispatch was aborted, not that the message failed. Returning without writing
        // state preserves the row's existing NextRetryAt/Status, and the persisted retry processor
        // will pick the row up on restart.
        if (RetryHelper.IsCancellation(ex, cancellationToken))
        {
            logger.StoredMessageExecutionCanceled(message.StorageId);
            _ReleaseHalfOpenProbe(message);
            return MessagingRetryDecision.Stop;
        }

        var write = _outcomes.PrepareFailure(message, ex, budget, decision, budgetSpent);
        var persisted = await _PersistFailedStateAsync(write, dispatchServices, executionState, cancellationToken)
            .ConfigureAwait(false);

        // A delayed retry ends this dispatch: the retry processor runs the next attempt.
        return decision.Outcome == MessagingRetryDecision.Kind.Continue && !write.State.IsInlineRetryInFlight
            ? MessagingRetryDecision.Stop
            : persisted;
    }

    private async Task<MessagingRetryDecision> _PersistFailedStateAsync(
        FailureWrite write,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        var message = write.Message;
        var decision = write.Decision;
        var ex = write.Exception;

        // The Retries and InlineAttempts the attempt read fence the write, so when two pickups race to a terminal write
        // only the first lands and fires OnTerminal; the loser sees a refused write.
        //
        // The write is not cancellable: once the decision is made, a host stopping between it and the write must still
        // land the row in its terminal or scheduled state, or the next pickup would run the consumer as if the budget
        // were not spent. A shutdown cancellation never gets here (the caller returns first).
        var affected = await dataStorage
            .ChangeReceiveRetryStateAsync(
                message,
                write.State.NextStatus,
                // The failure was stamped onto the envelope, so the persisted envelope is stale until this write
                // refreshes it.
                MessageContentWrite.Refresh,
                write.State.NextRetry,
                write.KeepLease,
                write.OriginalRetries,
                write.OriginalInlineAttempts,
                CancellationToken.None
            )
            .ConfigureAwait(false);
        executionState?.RecordLeaseTransition(affected, write.KeepLease);
        _outcomes.NotifyFailureWritten(write, affected);

        if (!affected)
        {
            _ReleaseHalfOpenProbe(message);
            return MessagingRetryDecision.Stop;
        }

        // The terminal write took effect, so this attempt owns the request's outcome and answers it, before the
        // terminal callback runs so the caller is not held up by it. An expired request's caller is gone.
        if (
            write.IsTerminal
            && !decision.IsSilentExpiry
            && RequestEnvelope.IsRequest(message.Lane, message.Origin.Headers)
            && _GetResponderReplies() is { } replies
        )
        {
            await replies.SendFaultAsync(message.Origin, ResponderReplies.FaultCodeFor(ex), ex).ConfigureAwait(false);
        }

        // Every terminal write that landed reaches the callback once: a spent budget, a permanent failure, and an
        // expired deadline alike.
        if (write.IsTerminal)
        {
            await _outcomes.FinishTerminalAsync(write, dispatchServices, cancellationToken).ConfigureAwait(false);
        }

        // Report the original (inner) exception to the circuit breaker so transient-classification predicates see the
        // real exception type, not the SubscriberExecutionFailedException wrapper.
        if (decision.IsSilentExpiry || ex is SubscriberNotFoundException)
        {
            // An expired request is no consumer failure, and a message no handler ran for says nothing about the
            // consumers that share its identity, so neither counts toward, closes, nor holds the circuit.
            _ReleaseHalfOpenProbe(message);
        }
        else if (circuitBreakerStateManager is not null)
        {
            await circuitBreakerStateManager
                .ReportFailureAsync(
                    CircuitBreakerKeys.For(message),
                    message.ProbeEpoch,
                    RetryExceptionClassifier.Unwrap(ex),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return decision;
    }

    private void _ReleaseHalfOpenProbe(MediumMessage message)
    {
        if (circuitBreakerStateManager is null)
        {
            return;
        }

        circuitBreakerStateManager.ReleaseHalfOpenProbe(CircuitBreakerKeys.For(message), message.ProbeEpoch);
    }

    private async Task<bool> _LeaseAsync(MediumMessage message, CancellationToken cancellationToken)
    {
        return await dataStorage
            .LeaseReceiveAsync(message, _retryPolicy.DispatchTimeout, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<bool> _LeaseAndReserveAttemptAsync(MediumMessage message, CancellationToken cancellationToken)
    {
        var originalInlineAttempts = message.InlineAttempts;
        message.InlineAttempts++;
        var reserved = await dataStorage
            .LeaseReceiveAndReserveAttemptAsync(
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
        else
        {
            _outcomes.RecordInboxMetric(message, InboxMetricKind.Attempt, InboxMetricOutcome.Reserved);
        }

        return reserved;
    }

    /// <summary>
    /// Extends the lease the row's admission took to the full dispatch lease, or takes the row again under the same
    /// reserved attempt when that lease already lapsed. Refused when another attempt took the row meanwhile.
    /// </summary>
    private async Task<bool> _ExtendFirstAttemptLeaseAsync(MediumMessage message, CancellationToken cancellationToken)
    {
        return await dataStorage
                .RenewReceiveLeaseAsync(message, _retryPolicy.DispatchTimeout, cancellationToken)
                .ConfigureAwait(false)
            || await dataStorage
                .LeaseReceiveAndReserveAttemptAsync(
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
        var reserved = await dataStorage
            .ReserveReceiveAttemptAsync(message, originalInlineAttempts, cancellationToken)
            .ConfigureAwait(false);
        if (!reserved)
        {
            message.InlineAttempts = originalInlineAttempts;
        }
        else
        {
            _outcomes.RecordInboxMetric(message, InboxMetricKind.Attempt, InboxMetricOutcome.Reserved);
        }

        return reserved;
    }

    /// <summary>Runs the consumer of one attempt and publishes its callback response, if any.</summary>
    /// <returns>
    /// The reply to send once the success write takes effect, or <see langword="null"/> when there is none to send by
    /// the caller: no request, or a transactional attempt whose reply is already bound to its commit.
    /// </returns>
    private async Task<PendingReply?> _InvokeConsumerMethodAsync(
        MediumMessage message,
        ConsumerExecutorDescriptor descriptor,
        IRuntimeMessageHandlerInvoker? runtimeHandler,
        IServiceProvider? services,
        IUnitOfWork? unitOfWork,
        ResolvedCulture resolvedCulture,
        CancellationToken cancellationToken
    )
    {
        var consumerContext = new ConsumerContext(descriptor, message, unitOfWork, resolvedCulture, runtimeHandler);
        // Resolved only when observed, so an unobserved host never touches the transport registrations here.
        var messagingSystem = _telemetry.IsEnabled ? _MessagingSystem(message.Lane) : null;
        var traceHandle = _TracingBefore(
            message.Origin,
            message.Lane,
            descriptor.MethodName,
            message.Retries,
            messagingSystem
        );
        try
        {
            var ret = services is null
                ? await invoker.InvokeAsync(consumerContext, cancellationToken).ConfigureAwait(false)
                : await invoker.InvokeInScopeAsync(consumerContext, services, cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(ret.CallbackName))
            {
                // TraceParent is NOT a reserved header, so it rides in PublishOptions.Headers alongside
                // any user-supplied AddResponseHeader keys. Lineage identifiers ARE reserved
                // (MessagePublishRequestFactory rejects them as custom headers), so they must flow through
                // the typed PublishOptions surface instead of CallbackHeader.
                if (message.Origin.Headers.TryGetValue(Headers.TraceParent, out var traceParent))
                {
                    ret.CallbackHeader ??= new Dictionary<string, string?>(StringComparer.Ordinal);
                    ret.CallbackHeader[Headers.TraceParent] = traceParent;
                }

                var callbackCorrelationId =
                    message.Origin.Headers.TryGetValue(Headers.CorrelationId, out var correlationId)
                    && !string.IsNullOrWhiteSpace(correlationId)
                        ? correlationId
                        : message.Origin.Id;
                var callbackCausationId = message.Origin.Id;
                var callbackSequence = message.Origin.GetCorrelationSequence() + 1;

                if (unitOfWork is not null)
                {
                    // Transactional tier: publish through the unit the inbox transaction runner enlisted and handed
                    // down, so the callback response joins the handler's transaction and is discarded when it
                    // rolls back. The autonomous IBus would leave the response behind.
                    await unitOfWork
                        .Outbox.PublishAsync(
                            ret.Result,
                            new OutboxOptions
                            {
                                MessageName = ret.CallbackName,
                                Headers = ret.CallbackHeader,
                                MessageType = ret.ResultMessageType,
                                CorrelationId = callbackCorrelationId,
                                CausationId = callbackCausationId,
                                CorrelationSequence = callbackSequence,
                                // Chain the next hop: the published response carries this callback name so its
                                // consumer can react and publish a further response.
                                CallbackName = ret.ResponseCallbackName,
                            },
                            // callback response write must not be interrupted by shutdown — mirrors _SetSuccessfulState
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                }
                else
                {
                    // Non-transactional tier: no unit of work is bound here, and the bus publishes autonomously,
                    // so the callback response is a standalone durable write that outlives the dispatch scope.
                    await provider
                        .GetRequiredService<IBus>()
                        .PublishAsync(
                            ret.Result,
                            new PublishOptions
                            {
                                DeliveryMode = DeliveryMode.Durable,
                                MessageName = ret.CallbackName,
                                Headers = ret.CallbackHeader,
                                MessageType = ret.ResultMessageType,
                                CorrelationId = callbackCorrelationId,
                                CausationId = callbackCausationId,
                                CorrelationSequence = callbackSequence,
                                CallbackName = ret.ResponseCallbackName,
                            },
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                }
            }

            var pendingReply = _ResolveReply(message, descriptor, ret, traceHandle);
            if (pendingReply is { } reply && unitOfWork is not null)
            {
                // Transactional tier: the reply leaves only after the attempt's commit is durable, and a rolled-back or
                // indeterminate commit never runs the callback, so the caller is never told of work that did not land.
                _RegisterReplyOnCommit(unitOfWork, message, reply);
                pendingReply = null;
            }

            // Fire the invoke success span only after the callback response publish completes so the success
            // event also reflects a successful callback publish; still fires on the no-callback path above.
            _TracingAfter(traceHandle, message.Origin, descriptor.MethodName, messagingSystem);

            return pendingReply;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only the consume token decides that the dispatch was cancelled: an HttpClient timeout or a
            // handler-owned CancelAfter carries its own already-cancelled token, yet it is a handler failure and
            // falls to the wrapping catch below. A cancellation of ours propagates raw so nothing terminal is
            // written; stop the span un-errored so it is exported rather than leaked into Activity.Current.
            traceHandle.Activity?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            var e = new SubscriberExecutionFailedException(LogSanitizer.Sanitize(ex.Message), ex);

            _TracingError(traceHandle, message.Origin, descriptor.MethodName, messagingSystem, e);

            throw e.ReThrow();
        }
    }

    #region tracing

    private MessagingTraceHandle _TracingBefore(
        Message message,
        MessageLane lane,
        string method,
        int retryCount,
        string? messagingSystem
    )
    {
        if (!_telemetry.IsEnabled)
        {
            return default;
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var activity = _telemetry.SubscriberInvokeStart(
            message,
            message.Name,
            lane,
            method,
            retryCount,
            now,
            messagingSystem
        );

        return new MessagingTraceHandle(activity, now);
    }

    // The process phase runs from the inbox, away from the transport that delivered the message, so its
    // messaging.system comes from the transport registered for the message's lane.
    private string? _MessagingSystem(MessageLane lane)
    {
        return lane switch
        {
            MessageLane.Bus => _busMessagingSystem.Value,
            MessageLane.Queue => _queueMessagingSystem.Value,
            _ => null,
        };
    }

    private void _TracingAfter(
        MessagingTraceHandle traceHandle,
        Message message,
        string method,
        string? messagingSystem
    )
    {
        MessageEventCounterSource.Log.WriteInvokeMetrics();

        if (!traceHandle.IsRecording)
        {
            return;
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        _telemetry.SubscriberInvokeStop(
            traceHandle.Activity,
            message,
            method,
            messagingSystem,
            traceHandle.StartTimestampMs!.Value,
            now
        );
    }

    private void _TracingError(
        MessagingTraceHandle traceHandle,
        Message message,
        string method,
        string? messagingSystem,
        Exception ex
    )
    {
        if (!traceHandle.IsRecording)
        {
            return;
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        _telemetry.SubscriberInvokeError(
            traceHandle.Activity,
            message,
            method,
            messagingSystem,
            ex,
            _telemetry.Masker,
            now - traceHandle.StartTimestampMs!.Value
        );
    }

    #endregion
    private PendingReply? _ResolveReply(
        MediumMessage message,
        ConsumerExecutorDescriptor descriptor,
        ConsumerExecutedResult result,
        MessagingTraceHandle traceHandle
    )
    {
        if (!descriptor.IsResponder)
        {
            return null;
        }

        if (!RequestEnvelope.IsRequest(message.Lane, message.Origin.Headers))
        {
            // A plain enqueue reaches a responder like any Queue consumer; nobody awaits its answer.
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.ResponderResultDiscarded(
                    descriptor.ResolvedConsumerIdentity,
                    LogSanitizer.Sanitize(message.Origin.Headers.TryGetValue(Headers.MessageId, out var id) ? id : null)
                );
            }

            return null;
        }

        // A responder that returned null and one whose dispatch recorded nothing both leave the caller without an answer.
        if (result.Reply is null)
        {
            throw new ResponderNullResponseException(descriptor.ConsumerType);
        }

        return new PendingReply(
            result.Reply,
            result.ReplyType ?? descriptor.ResponseType!,
            result.CallbackHeader,
            traceHandle.Activity?.Context ?? default
        );
    }

    private void _RegisterReplyOnCommit(IUnitOfWork unitOfWork, MediumMessage message, PendingReply reply)
    {
        if (_GetResponderReplies() is not { } replies)
        {
            return;
        }

        var request = message.Origin;
        unitOfWork.OnCompleted(() =>
            replies.SendResponseAsync(request, reply.Response, reply.ResponseType, reply.Headers, reply.ResponderSpan)
        );
    }

    private ValueTask _SendReplyAsync(MediumMessage message, PendingReply reply)
    {
        return _GetResponderReplies() is { } replies
            ? replies.SendResponseAsync(
                message.Origin,
                reply.Response,
                reply.ResponseType,
                reply.Headers,
                reply.ResponderSpan
            )
            : ValueTask.CompletedTask;
    }

    // Resolved on first use: a host that never receives a request never builds the reply path.
    private ResponderReplies? _GetResponderReplies()
    {
        return _responderReplies ??= provider.GetService<ResponderReplies>();
    }

    private static bool _HasCause<TException>(Exception? ex)
        where TException : Exception
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is TException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A responder's answer waiting for its attempt's success write, with the headers the responder set through
    /// <c>ConsumeContext.SetResponseHeader</c>, which already refused any a reply cannot carry.
    /// </summary>
    private readonly record struct PendingReply(
        object Response,
        Type ResponseType,
        IDictionary<string, string?>? Headers,
        ActivityContext ResponderSpan
    );
}
