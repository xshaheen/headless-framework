// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Reliability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Internal;

/// <summary>
/// How a consume attempt's outcome reaches a received row, shared by the single-message and the batch executor: the
/// failure classification, the failure state a row moves to, and what follows a state write that landed (the state
/// observers, the inbox and terminal metrics, and <c>OnTerminal</c>).
/// </summary>
/// <remarks>
/// Only the store write itself differs between the two executors: one row at a time, or many rows in one bulk write,
/// inside or outside the inbox transaction. Everything a row's outcome decides runs here, so the two paths cannot drift
/// on what a failure costs a row or when the terminal callback fires.
/// </remarks>
internal sealed class ConsumeOutcomes(
    IServiceProvider provider,
    TimeProvider timeProvider,
    MessagingOptions options,
    MessagingTelemetry telemetry,
    ILogger logger
)
{
    private readonly RetryPolicyOptions _retryPolicy = options.RetryPolicy;

    // The terminal callback's timeout cuts off a hung callback, which must happen in real time even on a frozen app clock.
    private readonly TimeProvider _backoffClock = BackoffClock.Resolve(provider);

    private readonly InboxMetricPolicy _inboxMetricPolicy = provider.GetService<InboxMetricPolicy>()
        ?? new InboxMetricPolicy(TenantTagName: null);

    private readonly IMessagingCapabilityModel? _capabilityModel = provider.GetService<IMessagingCapabilityModel>();

    public MessageStateObservers StateObservers { get; } =
        provider.GetService<MessageStateObservers>() ?? new MessageStateObservers(provider);

    /// <summary>
    /// How long an attempt the store kept from running waits before its row is due again. Such a fault is usually a
    /// pool or connection fault that clears on its own: start at one second and back off to five minutes, jittered like
    /// a consumer's delayed retries so rows that failed together do not return together.
    /// </summary>
    public static FailurePolicyDefinition PreEntryBackoff { get; } =
        new FailurePolicyBuilder()
            .Delayed(FailurePolicyDefinition.MaxRetriesPerTier, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5))
            .Build();

    /// <summary>
    /// Classifies a failed consume attempt. Once the consume token is cancelled (host shutdown, dispatcher stop), an
    /// <see cref="OperationCanceledException"/> is never classified, whatever token it carries, because a cancelled
    /// dispatch writes nothing and the fail rules must not turn it into a terminal failure. While the consume token is
    /// live, a cancellation is an ordinary failure: the handler's own (an HttpClient timeout, a CancelAfter) arrives
    /// wrapped, and the transactional inbox runner's own post-handler work (consumer SaveChanges interceptors,
    /// completing the inbox row) can surface one raw; both reach the fail rules and the retry budget. The built-in
    /// permanent set always fails. Otherwise the consumer's fail rules see the handler's own exception, unwrapped from
    /// the executor's wrapper exactly once, and anything they do not match is retried.
    /// </summary>
    /// <param name="exception">The attempt's failure.</param>
    /// <param name="policy">The consumer's failure policy.</param>
    /// <param name="storageId">The message row, for logging a throwing fail rule.</param>
    /// <param name="cancellationToken">
    /// The consume token, not the attempt's: the attempt token is also cancelled when the retry burst ends, which is
    /// not a cancelled dispatch.
    /// </param>
    public bool IsRetryable(
        Exception exception,
        FailurePolicyDefinition policy,
        Guid storageId,
        CancellationToken cancellationToken
    )
    {
        if (RetryHelper.IsCancellation(exception, cancellationToken))
        {
            return false;
        }

        if (RetryExceptionClassifier.IsPermanent(exception))
        {
            return false;
        }

        var effective = RetryExceptionClassifier.Unwrap(exception);
        if (!policy.ShouldFail(effective, out var ruleException))
        {
            return true;
        }

        if (ruleException is not null)
        {
            logger.FailurePolicyRuleThrew(ruleException, storageId, effective.GetType().Name);
        }

        return false;
    }

    /// <summary>
    /// Records <paramref name="exception"/> on <paramref name="message"/> and works out the state the failure moves the
    /// row to. A decision that schedules a delayed retry charges it here: <see cref="MediumMessage.Retries"/> advances
    /// and the inline-attempt counter starts over for the next pickup.
    /// </summary>
    /// <param name="message">The row that failed; its failure fields are updated in place.</param>
    /// <param name="exception">Why the row failed.</param>
    /// <param name="budget">The consumer's retry budget.</param>
    /// <param name="decision">What the failure leads to.</param>
    /// <param name="budgetSpent">
    /// Whether the decision came from the retry budget, as opposed to a rule, a permanent failure, or an expiry that ends
    /// the row without spending it.
    /// </param>
    public FailureWrite PrepareFailure(
        MediumMessage message,
        Exception exception,
        ConsumeRetryBudget budget,
        MessagingRetryDecision decision,
        bool budgetSpent
    )
    {
        _LogRetryDecision(message, exception, decision, budget, budgetSpent);
        var originalInlineAttempts = message.InlineAttempts;
        var originalRetries = message.Retries;

        message.Origin.AddOrUpdateException(exception);
        message.HasUnpersistedOriginChanges = true;
        message.ExceptionInfo = telemetry.ExceptionInfoOf(exception);
        // The fingerprint comes from the live exception: the stored text keeps too little of it to derive one later.
        // An expired deadline is not the consumer's failure, so it groups under the fixed expiry cause.
        message.FailureFingerprint = decision.IsSilentExpiry
            ? MessagingFailureFingerprints.Expired
            : MessagingFailureFingerprints.Of(exception);
        message.ExpiresAt = timeProvider.GetUtcNow().Add(options.FailedMessageRetention);

        // Inline-retry budget still available: persist as Scheduled/NULL so a crash mid-delay leaves the row picked up
        // by the polling query on restart (Failed/NULL is filtered out). Only transition to Failed on terminal
        // decisions (Stop, Exhausted) or when persisting for the persisted-retry processor (Continue with inline budget
        // exhausted, NextRetryAt set).
        var state = RetryHelper.ResolveNextState(
            decision,
            message.Retries,
            InlineRetriesCompleted(message),
            budget,
            _retryPolicy.InitialDispatchGrace
        );

        // The only place the persisted-pickup count advances: the inline budget is consumed and the decision continues,
        // so the next attempt is a delayed retry.
        if (decision.Outcome == MessagingRetryDecision.Kind.Continue && !state.IsInlineRetryInFlight)
        {
            message.Retries++;
            message.InlineAttempts = 0;
        }

        // An inline retry in flight keeps the pickup lease, so the retry processor cannot take the row mid-burst; a
        // persisted-retry transition ends it so the row can be picked up again.
        var keepLease = state.IsInlineRetryInFlight && message.Lease.State is RowLeaseState.Active;

        return new FailureWrite(
            message,
            exception,
            decision,
            state,
            keepLease,
            originalRetries,
            originalInlineAttempts,
            _TerminalReasonOf(decision, budgetSpent)
        );
    }

    /// <summary>Tells the state observers about a failure write that landed, and logs a terminal write another writer beat.</summary>
    public void NotifyFailureWritten(FailureWrite write, bool affected)
    {
        if (affected)
        {
            StateObservers.Notify(MessageType.Subscribe, write.Message, write.State.NextStatus, write.IsTerminal);
        }
        else if (write.IsTerminal)
        {
            // Storage proves the row is already terminal: a redelivered message, or a racing writer that won the
            // terminal write. OnTerminal fires once, from the writer whose terminal write lands; this loser stops.
            logger.SkippingOnTerminalAlreadyTerminal(write.Message.StorageId);
        }
    }

    /// <summary>
    /// Records the terminal metrics of a terminal failure write that landed and runs <c>OnTerminal</c> for it, once.
    /// </summary>
    /// <param name="write">A terminal write whose store write applied.</param>
    /// <param name="dispatchServices">The dispatch scope <c>OnTerminal</c> sees.</param>
    /// <param name="cancellationToken">The dispatch token.</param>
    public async Task FinishTerminalAsync(
        FailureWrite write,
        IServiceProvider dispatchServices,
        CancellationToken cancellationToken
    )
    {
        var message = write.Message;

        // An expired row (a request whose caller gave up, or a message past its delivery deadline) gets its own outcome;
        // any other terminal write ends the row Failed like a spent budget and counts with it.
        RecordInboxMetric(
            message,
            InboxMetricKind.Terminal,
            write.Decision.IsSilentExpiry ? InboxMetricOutcome.FailedExpired : InboxMetricOutcome.FailedExhausted
        );
        telemetry.Metrics.RecordConsumeTerminal(
            ConsumerIdentityOf(message),
            message.Lane,
            MessagingTelemetry.ErrorTypeOf(write.Exception)
        );

        await RetryHelper
            .RunOnTerminalAsync(
                _retryPolicy,
                message,
                write.Exception,
                dispatchServices,
                MessageType.Subscribe,
                write.TerminalReason,
                logger,
                _backoffClock,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>Records one inbox metric for <paramref name="message"/> when it is an inbox row and inbox metrics apply.</summary>
    public void RecordInboxMetric(MediumMessage message, InboxMetricKind kind, InboxMetricOutcome outcome)
    {
        if (message.InboxKey is not { } key || _capabilityModel is null)
        {
            return;
        }

        var storageCapability = _capabilityModel.StorageProvider;
        if (storageCapability?.InboxGuarantee is not { } guarantee)
        {
            return;
        }

        telemetry.Metrics.RecordInbox(
            kind,
            key.ConsumerIdentity,
            key.Lane,
            outcome,
            guarantee,
            storageCapability.Provider,
            message.Origin.Headers.TryGetValue(Headers.TenantId, out var tenantId) ? tenantId : null,
            _inboxMetricPolicy.TenantTagName
        );
    }

    /// <summary>
    /// Ends a persisted-retry dispatch without running the handler and puts <paramref name="message"/> back unleased,
    /// due again once the rate adds permits. The attempt is not reserved yet, so the row keeps its retry budget and a
    /// later pickup goes on with the immediate retries it has left.
    /// </summary>
    public async Task DeferForRateLimitAsync(
        MediumMessage message,
        ConsumerRateLimit rateLimit,
        ICircuitRetryDeferralStorage deferralStorage,
        RetryExecutionState executionState
    )
    {
        logger.RetryAttemptDeferredForRateLimit(message.StorageId);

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
            StateObservers.Notify(MessageType.Subscribe, message, status: null, isTerminal: false);
        }
    }

    /// <summary>The back-to-back retries a row's dispatch has run: the durable counter counts reserved attempts, the first one included.</summary>
    public static int InlineRetriesCompleted(MediumMessage message) => Math.Max(0, message.InlineAttempts - 1);

    // An inbox row carries its consumer in its key; a runtime subscription's row only in the header the receive stage
    // stamped, which every received row's stored envelope keeps.
    public static string ConsumerIdentityOf(MediumMessage message) =>
        message.InboxKey?.ConsumerIdentity
        ?? (message.Origin.Headers.TryGetValue(Headers.ConsumerIdentity, out var identity) ? identity : null)
        ?? "";

    // A silent expiry ends a request whose caller gave up or a message past its delivery deadline. An Exhausted decision
    // that spent no budget comes from a fail rule, the built-in permanent set, a payload that cannot deserialize, or an
    // unregistered consumer; any other Stop (a responder's null response) cannot succeed on retry either.
    private static MessageTerminalReason _TerminalReasonOf(MessagingRetryDecision decision, bool budgetSpent)
    {
        return decision.IsSilentExpiry ? MessageTerminalReason.DeliveryDeadlineExpired
            : decision.Outcome == MessagingRetryDecision.Kind.Exhausted && budgetSpent
                ? MessageTerminalReason.RetriesExhausted
            : MessageTerminalReason.PermanentFailure;
    }

    private void _LogRetryDecision(
        MediumMessage message,
        Exception ex,
        MessagingRetryDecision decision,
        ConsumeRetryBudget budget,
        bool budgetSpent
    )
    {
        switch (decision.Outcome)
        {
            // An expired request or delivery deadline already logged its own drop; it is not a consumer failure.
            case MessagingRetryDecision.Kind.Stop when decision.IsSilentExpiry:
                break;
            case MessagingRetryDecision.Kind.Stop:
            case MessagingRetryDecision.Kind.Exhausted when !budgetSpent:
                logger.StoredMessageNonRetryableFailure(message.StorageId, ex.GetType().Name);
                break;
            case MessagingRetryDecision.Kind.Exhausted:
                logger.ConsumerStoredMessageAfterThreshold(message.StorageId, budget.Policy.TotalAttempts);
                break;
            case MessagingRetryDecision.Kind.Continue:
                logger.ConsumerExecutionRetrying(message.StorageId, message.Retries);
                break;
        }
    }
}

/// <summary>
/// A failure a consume attempt is about to write to one received row: the state it moves to and the counters the write
/// is fenced on.
/// </summary>
/// <param name="Message">The row, with its failure already recorded.</param>
/// <param name="Exception">Why the row failed.</param>
/// <param name="Decision">What the failure leads to.</param>
/// <param name="State">The persisted state the decision resolves to.</param>
/// <param name="KeepLease">Whether the write keeps the lease for an inline retry still in flight.</param>
/// <param name="OriginalRetries">The retry counter the attempt read; the write applies only while the row holds it.</param>
/// <param name="OriginalInlineAttempts">The inline-attempt counter the attempt read.</param>
/// <param name="TerminalReason">Why the row ends, when the write is terminal.</param>
internal sealed record FailureWrite(
    MediumMessage Message,
    Exception Exception,
    MessagingRetryDecision Decision,
    RetryNextState State,
    bool KeepLease,
    int OriginalRetries,
    int OriginalInlineAttempts,
    MessageTerminalReason TerminalReason
)
{
    /// <summary>Whether the write ends the row instead of scheduling another attempt.</summary>
    public bool IsTerminal => Decision.Outcome != MessagingRetryDecision.Kind.Continue;

    /// <summary>The bulk-write form of this failure.</summary>
    /// <param name="settleWitness">The witness an in-transaction write records so its commit can be probed, if any.</param>
    public ReceiveRetryStateChange ToChange(Guid? settleWitness = null)
    {
        return new ReceiveRetryStateChange
        {
            Message = Message,
            State = State.NextStatus,
            // The failure was stamped onto the envelope, so the persisted envelope is stale until this write refreshes it.
            ContentWrite = MessageContentWrite.Refresh,
            RetryDelay = State.NextRetry,
            KeepLease = KeepLease,
            OriginalRetries = OriginalRetries,
            OriginalInlineAttempts = OriginalInlineAttempts,
            SettleWitness = settleWitness,
        };
    }
}
