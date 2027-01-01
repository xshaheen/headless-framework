// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Messaging.Retry;
using Polly;
using Polly.Retry;

namespace Headless.Messaging;

/// <summary>
/// Configures publish retries, the dispatch lease and grace shared by publishing and consuming, and the
/// <see cref="OnTerminal"/> callback.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="RetryStrategy"/> and <see cref="MaxPersistedRetries"/> govern publishing only. A failed publish is
/// attempted at most <c>(RetryStrategy.MaxRetryAttempts + 1) × (MaxPersistedRetries + 1)</c> times: inline retries
/// burst on each persisted pickup. To disable publish retry, set both to 0.
/// </para>
/// <para>
/// Consuming follows each consumer's resolved failure policy instead (<c>Headless.Reliability.FailurePolicy</c>,
/// declared on the consumer attribute, tuned, or the host default set through
/// <c>MessagingSetupBuilder.DefaultFailurePolicy</c>). A failing message is attempted at most
/// <c>1 + ImmediateRetries + DelayedRetries</c> times: the immediate retries run back-to-back in the first dispatch,
/// and each delayed retry is one later pickup scheduled with the policy's exponential backoff.
/// </para>
/// </remarks>
public sealed class RetryPolicyOptions
{
    /// <summary>
    /// Gets the default retry classification used by <see cref="RetryStrategy"/>: retry any
    /// exception that is not a cancellation and not classified permanent by
    /// <see cref="RetryExceptionClassifier"/>. Reuse (or compose) this predicate when supplying a
    /// custom <see cref="RetryStrategy"/> value so replacing the strategy does not silently drop
    /// the framework's failure classification.
    /// </summary>
    public static Func<RetryPredicateArguments<object>, ValueTask<bool>> DefaultShouldHandle { get; } =
        static args =>
            ValueTask.FromResult(
                args.Outcome.Exception is { } exception
                    && exception is not OperationCanceledException
                    && !RetryExceptionClassifier.IsPermanent(exception)
            );

    /// <summary>
    /// Gets or sets the Polly retry strategy used for bounded inline publish attempts. It does not affect consuming,
    /// whose retries and classification come from each consumer's failure policy.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>RetryStrategy.MaxRetryAttempts</c> excludes the original execution; its
    /// default value here is 2, so each publish pickup reserves at most three observable attempts.
    /// </para>
    /// <para>
    /// <c>RetryStrategy.ShouldHandle</c> is required and defaults to
    /// <see cref="DefaultShouldHandle"/>, which excludes permanent Messaging failures and
    /// cancellation. The pipeline is built once from this configuration and reused; mutating the
    /// options after service-provider construction does not reconfigure a running pipeline.
    /// </para>
    /// <para>
    /// A send the transport reports as <see cref="OperateResult.IsPermanent"/>, such as a body over the broker's size
    /// limit or a publish the credentials may not perform, never reaches <c>ShouldHandle</c>: the row ends
    /// <c>Failed</c> after that one attempt, whatever the strategy returns.
    /// </para>
    /// </remarks>
    public RetryStrategyOptions RetryStrategy { get; set; } =
        new()
        {
            MaxRetryAttempts = 2,
            Delay = TimeSpan.FromSeconds(1),
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            MaxDelay = TimeSpan.FromMinutes(5),
            ShouldHandle = DefaultShouldHandle,
        };

    /// <summary>
    /// Gets or sets the maximum number of persisted-retry pickups the retry processor will
    /// attempt for a failed publish. Default is 15. It does not cap consume retries, which a consumer's failure policy
    /// bounds through its delayed retries.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Persisted publish pickups burst inline retries on each pickup. Total observable publish attempts =
    /// <c>(RetryStrategy.MaxRetryAttempts + 1) × (MaxPersistedRetries + 1)</c>; with defaults this is
    /// <c>(2 + 1) × (15 + 1) = 48</c> attempts before <see cref="OnTerminal"/> fires.
    /// </para>
    /// <para>
    /// Set to 0 to disable persisted publish retry (failure becomes terminal after the inline budget is consumed).
    /// </para>
    /// </remarks>
    public int MaxPersistedRetries { get; set; } = 15;

    /// <summary>
    /// Gets or sets how many transactional inbox attempts of one received message may fail before the handler runs
    /// without spending the consumer's retry budget. Default is 10.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A transactional inbox attempt can fail before its handler runs: opening the connection (a pool timeout under
    /// load), beginning the transaction, or the delivery-coordination check. The handler did not run, so such a
    /// failure reschedules the message with a back-off that starts at one second and doubles up to five minutes, with
    /// jitter, and leaves the message's retry count unchanged.
    /// </para>
    /// <para>
    /// The count is stored on the received row and never resets while the row lives. Once it reaches this value, a
    /// later pre-entry failure is counted like a handler failure and spends the consumer's failure policy, so a fault
    /// that never clears (a wrong connection string, a revoked login) still ends the message <c>Failed</c> and fires
    /// <see cref="OnTerminal"/>. Set to 0 to count every pre-entry failure against the retry budget. A request
    /// (request/reply) always counts it, because its caller waits only until the request's deadline.
    /// </para>
    /// </remarks>
    public int MaxPreEntryFailures { get; set; } = 10;

    /// <summary>
    /// Gets or sets the delay applied to <c>NextRetryAt</c> when a message is first stored.
    /// Default is 30 seconds.
    /// </summary>
    /// <remarks>
    /// On initial store the message's <c>NextRetryAt</c> is set to <c>UtcNow + InitialDispatchGrace</c>.
    /// The persisted retry processor will not pick the row up until that timestamp elapses,
    /// which gives the normal dispatch + inline-retry path room to complete first. After that grace
    /// window the processor treats the row as crash-recovery work (a never-dispatched or
    /// dispatch-crashed message) and picks it up.
    /// Lower this for faster crash-recovery; raise it to reduce storage scan pressure during
    /// burst publishes.
    /// <para>
    /// A row whose first attempt follows at once is stored leased for this long, or for <see cref="DispatchTimeout"/> when
    /// that is shorter, so the attempt starts without a second write. Below 10 seconds the row is stored unleased and the
    /// attempt takes its own lease.
    /// </para>
    /// </remarks>
    public TimeSpan InitialDispatchGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets how long a persisted retry row is leased while a publish or consume attempt is active.
    /// Default is 5 minutes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// While the row's lease is live, the persisted retry processor excludes the row.
    /// Handlers that run longer than this lease remain at-least-once and may be re-dispatched.
    /// </para>
    /// <para>
    /// <b>Rolling-restart retry gap:</b> graceful shutdown releases only the exact lease generations
    /// of locally completed attempts or work abandoned before execution. A handler still running at
    /// the shutdown deadline, or a process that crashes, keeps its lease until it
    /// expires. Startup warns when this value exceeds <see cref="InitialDispatchGrace"/> by more than
    /// two minutes. Measure the longest valid handler duration before aligning the values; shortening
    /// the lease below valid execution time increases overlapping at-least-once delivery.
    /// </para>
    /// </remarks>
    public TimeSpan DispatchTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets or sets how often a running publish or consume attempt slides its lease forward, so an attempt that runs
    /// longer than <see cref="DispatchTimeout"/> keeps its row and is not dispatched a second time on another node.
    /// <see langword="null"/> (the default) renews every third of <see cref="DispatchTimeout"/>, so a single missed
    /// renewal cannot let the lease lapse.
    /// </summary>
    /// <remarks>
    /// Each renewal moves the lease expiry to the store's clock plus <see cref="DispatchTimeout"/> and is fenced on
    /// the lease the attempt holds. A renewal that finds the lease gone cancels the attempt's token and the attempt writes no
    /// state; the row is then recovered like a crashed attempt. A renewal that throws or times out is retried on the next
    /// tick while the lease it last confirmed is still live, and cancels the attempt only once that lease could lapse
    /// before the next tick (the second failure in a row at the default cadence). <see cref="DispatchTimeout"/> sizes how long a stalled attempt keeps its row, not how long a healthy
    /// attempt may run. An explicit value must be greater than zero and less than <see cref="DispatchTimeout"/>.
    /// </remarks>
    public TimeSpan? LeaseRenewalInterval { get; set; }

    /// <summary>The effective renewal cadence: <see cref="LeaseRenewalInterval"/>, or a third of <see cref="DispatchTimeout"/>.</summary>
    internal TimeSpan ResolveLeaseRenewalInterval()
    {
        return LeaseRenewalInterval ?? TimeSpan.FromTicks(DispatchTimeout.Ticks / 3);
    }

    /// <summary>
    /// Gets or sets how many persisted consume retries one host runs at once. Default is
    /// <see cref="Environment.ProcessorCount"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The retry pickup hands each claimed retry to its consumer's queue and moves on. A consumer runs its retries one at
    /// a time, in claim order, and different consumers run side by side up to this cap, so one consumer's slow handler
    /// does not hold another consumer's retry while a slot is free. Once every slot is taken by a running retry, the next
    /// retry of any consumer waits for one to finish.
    /// </para>
    /// <para>
    /// It does not apply to <c>Sequential()</c> consumers, whose retries keep their per-key order through the consumer's
    /// own concurrency, or to first deliveries. Must be between 1 and 1024.
    /// </para>
    /// </remarks>
    public int ConsumeRetryConcurrency { get; set; } = Environment.ProcessorCount;

    /// <summary>
    /// Gets or sets the upper bound on how long the framework will await the
    /// <see cref="OnTerminal"/> callback before logging a timeout and continuing.
    /// Default is 30 seconds.
    /// </summary>
    /// <remarks>
    /// A callback that does not return within this window is observed via <c>Task.WaitAsync</c>
    /// and a <c>OnTerminalTimedOut</c> log event is emitted. The orphaned callback continues
    /// running in the background but the dispatch loop is no longer blocked by it. Keep callbacks
    /// short and honor the supplied <see cref="CancellationToken"/> to avoid leaking resources.
    /// The window runs on the messaging back-off clock (<see cref="MessagingOptions.BackoffClockServiceKey"/>,
    /// <see cref="TimeProvider.System"/> by default), not the registered <see cref="TimeProvider"/>, so a frozen app
    /// clock in a test does not keep a hung callback running forever.
    /// </remarks>
    public TimeSpan OnTerminalTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Returns <see langword="true"/> when more inline publish attempts remain within the policy
    /// budget. Pass the count of inline retries already completed on this pickup; the helper is
    /// the single source of truth so the publish call sites in the Polly inline pipeline and the retry helper
    /// cannot drift.
    /// </summary>
    /// <remarks>
    /// Semantics: <c>HasMoreInlineAttempts(0)</c> with <c>RetryStrategy.MaxRetryAttempts=0</c> returns
    /// <see langword="false"/> (the initial attempt is the only attempt — no inline retries
    /// configured); <c>HasMoreInlineAttempts(0)</c> with <c>RetryStrategy.MaxRetryAttempts=3</c> returns
    /// <see langword="true"/> (three inline retries still available).
    /// </remarks>
    internal bool HasMoreInlineAttempts(int attemptsCompleted)
    {
        return attemptsCompleted < RetryStrategy.MaxRetryAttempts;
    }

    /// <summary>
    /// Copies all properties of this instance to <paramref name="target"/>.
    /// </summary>
    internal void CopyTo(RetryPolicyOptions target)
    {
        target.RetryStrategy = RetryStrategy;
        target.MaxPersistedRetries = MaxPersistedRetries;
        target.MaxPreEntryFailures = MaxPreEntryFailures;
        target.InitialDispatchGrace = InitialDispatchGrace;
        target.DispatchTimeout = DispatchTimeout;
        target.LeaseRenewalInterval = LeaseRenewalInterval;
        target.ConsumeRetryConcurrency = ConsumeRetryConcurrency;
        target.OnTerminal = OnTerminal;
        target.OnTerminalTimeout = OnTerminalTimeout;
    }

    /// <summary>
    /// Gets or sets the callback invoked once for each stored message the framework gives up on, with the reason in
    /// <see cref="TerminalMessageInfo.Reason"/> and the envelope's tenant in <see cref="TerminalMessageInfo.TenantId"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It fires for every terminal outcome the framework persists, on publish and on consume:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <see cref="MessageTerminalReason.RetriesExhausted"/>: the publish budget
    /// <c>(RetryStrategy.MaxRetryAttempts + 1) × (MaxPersistedRetries + 1)</c> or the consumer's failure policy budget
    /// is spent, or a request's remaining retries could no longer finish before its response deadline.
    /// </description></item>
    /// <item><description>
    /// <see cref="MessageTerminalReason.PermanentFailure"/>: a failure the publish retry classification calls
    /// non-retryable, a send the transport reports as <see cref="OperateResult.IsPermanent"/>, a consumer fail rule, the built-in permanent set (for example an argument validation error), a
    /// payload that fails to deserialize, a runtime subscription no host attached within
    /// <see cref="MessagingOptions.MissingSubscriptionTimeout"/>, a responder that ended without a response, or a message poisoned on
    /// arrival.
    /// </description></item>
    /// <item><description>
    /// <see cref="MessageTerminalReason.DeliveryDeadlineExpired"/>: a stored message's delivery deadline
    /// (<c>MessageOptions.DeliverWithin</c>) or a stored request's response deadline passed before it could be sent or
    /// consumed.
    /// </description></item>
    /// <item><description>
    /// <see cref="MessageTerminalReason.NoTransport"/>: no registered transport can send a stored message's lane.
    /// </description></item>
    /// </list>
    /// <para>
    /// It fires only when this node's terminal write lands: a node that finds the row already terminal (a redelivery,
    /// or a racing replica that won the write) skips it, so each stored message reaches it once. A host-shutdown
    /// cancellation is not a failure and never invokes it.
    /// </para>
    /// <para>
    /// It never fires for a message that has no stored row to end: a direct send (which is not stored), or a delivery
    /// whose deadline had already passed when a consumer received it, which is dropped before the inbox stores it.
    /// Watch <c>headless.messaging.send.expired</c> and <c>headless.messaging.receive.outcomes</c> for those.
    /// </para>
    /// <para>
    /// It is best-effort across crashes: the terminal write commits first and the callback runs after it, so a process
    /// that dies between the two never invokes it for that message, and nothing replays it on restart. Treat it as a
    /// notification, not as the record of terminal messages; the stored <c>Failed</c> row is that record.
    /// </para>
    /// <para>
    /// The callback runs inside the live dispatch scope carried by <see cref="TerminalMessageInfo.ServiceProvider"/>
    /// and is awaited before the dispatch scope is disposed. The supplied <see cref="CancellationToken"/> reflects host
    /// shutdown — handle it to fail fast on stop. Throwing from the callback is caught and logged; it does not crash
    /// the dispatch loop.
    /// </para>
    /// <para>
    /// Scope nuance: for poisoned-on-arrival messages (failed to deserialize or no subscriber
    /// registered) no consume execution ever runs, so the framework creates a fresh DI scope for
    /// the callback instead of reusing a dispatch scope. <see cref="TerminalMessageInfo.ServiceProvider"/>
    /// is still valid for the duration of the callback in both paths, but services resolved on
    /// the bypass path will be fresh instances unrelated to any (never-happened) consume.
    /// </para>
    /// <para>
    /// <b>Resource lifetime:</b> the supplied <see cref="CancellationToken"/> is the framework's
    /// signal that the dispatch scope is winding down (timeout via <see cref="OnTerminalTimeout"/>
    /// or host shutdown). Callbacks MUST observe the token and unwind promptly; do NOT capture or
    /// retain <see cref="TerminalMessageInfo.ServiceProvider"/> beyond the awaited window because the
    /// dispatch scope is disposed once this method returns or the timeout fires (whichever comes
    /// first). An orphaned callback that touches scope-bound services after timeout will race
    /// scope disposal and may observe <see cref="ObjectDisposedException"/>.
    /// </para>
    /// </remarks>
    public Func<TerminalMessageInfo, CancellationToken, Task>? OnTerminal { get; set; }
}

internal sealed class RetryPolicyOptionsValidator : AbstractValidator<RetryPolicyOptions>
{
    public RetryPolicyOptionsValidator()
    {
        // Caps intentionally well above any realistic production budget
        RuleFor(x => x.RetryStrategy).NotNull().WithMessage("RetryStrategy must not be null.");
        When(
            x => x.RetryStrategy is not null,
            () =>
                RuleFor(x => x.RetryStrategy.MaxRetryAttempts)
                    .GreaterThanOrEqualTo(0)
                    .LessThanOrEqualTo(100)
                    .WithMessage("RetryStrategy.MaxRetryAttempts must be in the range [0, 100].")
        );
        RuleFor(x => x.MaxPersistedRetries)
            .GreaterThanOrEqualTo(0)
            .LessThanOrEqualTo(1_000)
            .WithMessage("MaxPersistedRetries must be in the range [0, 1000].");
        RuleFor(x => x.MaxPreEntryFailures)
            .GreaterThanOrEqualTo(0)
            .LessThanOrEqualTo(100)
            .WithMessage("MaxPreEntryFailures must be in the range [0, 100].");
        RuleFor(x => x.InitialDispatchGrace)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("InitialDispatchGrace must be greater than zero.")
            .LessThanOrEqualTo(TimeSpan.FromHours(1))
            .WithMessage("InitialDispatchGrace must not exceed 1 hour.");
        RuleFor(x => x.DispatchTimeout)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("DispatchTimeout must be greater than zero.")
            .LessThanOrEqualTo(TimeSpan.FromHours(1))
            .WithMessage("DispatchTimeout must not exceed 1 hour.");
        RuleFor(x => x.LeaseRenewalInterval)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("LeaseRenewalInterval must be greater than zero.")
            .LessThan(x => x.DispatchTimeout)
            .WithMessage(
                "LeaseRenewalInterval must be less than DispatchTimeout, so a renewal lands before the lease ends."
            )
            .When(x => x.LeaseRenewalInterval is not null);
        RuleFor(x => x.ConsumeRetryConcurrency)
            .InclusiveBetween(1, 1024)
            .WithMessage("ConsumeRetryConcurrency must be in the range [1, 1024].");
        RuleFor(x => x.OnTerminalTimeout)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("OnTerminalTimeout must be greater than zero.")
            .LessThanOrEqualTo(TimeSpan.FromHours(1))
            .WithMessage("OnTerminalTimeout must not exceed 1 hour.");
    }
}
