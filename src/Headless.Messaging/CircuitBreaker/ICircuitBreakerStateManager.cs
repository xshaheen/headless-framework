// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;

namespace Headless.Messaging;

/// <summary>
/// Manages per-consumer circuit breaker state, tracking failure rates and coordinating
/// Open/HalfOpen/Closed transitions. Intended as an internal singleton service.
/// </summary>
internal interface ICircuitBreakerStateManager : ICircuitBreakerMonitor
{
    /// <summary>
    /// Atomically classifies a claimed persisted retry against the lane-qualified circuit and,
    /// when eligible, reserves the same HalfOpen probe slot used by transport deliveries.
    /// </summary>
    CircuitRetryDecision GetRetryDecision(MessageLane lane, string consumerIdentity);

    /// <summary>
    /// Freezes the set of valid consumer names. After this call, unrecognized consumer names
    /// receive a no-op circuit state to prevent unbounded OTel cardinality. Should be called once
    /// during startup after all consumers are registered.
    /// </summary>
    /// <param name="consumers">The known consumer names.</param>
    void RegisterKnownConsumers(IEnumerable<string> consumers);

    /// <summary>
    /// Registers pause and resume callbacks for a consumer.
    /// The <paramref name="onPause"/> callback is invoked when the circuit opens;
    /// <paramref name="onResume"/> is invoked when the circuit transitions to half-open.
    /// </summary>
    /// <param name="consumerKey">The consumer name.</param>
    /// <param name="onPause">Invoked when the circuit transitions to <see cref="CircuitBreakerState.Open"/>.</param>
    /// <param name="onResume">Invoked when the circuit transitions to <see cref="CircuitBreakerState.HalfOpen"/>.</param>
    void RegisterConsumerCallbacks(string consumerKey, Func<long, ValueTask> onPause, Func<long, ValueTask> onResume);

    /// <summary>
    /// Reports a failure for the specified consumer. If the exception is transient and
    /// the failure threshold is reached, the circuit will open and <c>onPause</c> will be invoked.
    /// </summary>
    /// <remarks>
    /// A report made while the circuit is HalfOpen moves it only when <paramref name="admissionEpoch"/>
    /// equals the circuit's current epoch, so only the in-flight probe decides the HalfOpen outcome.
    /// A message admitted under an earlier epoch can finish after the circuit opened and moved on;
    /// its failure would otherwise reopen and escalate the circuit, or close it, on stale evidence.
    /// </remarks>
    /// <param name="consumerKey">The consumer name.</param>
    /// <param name="admissionEpoch">The epoch under which the message was admitted for processing.</param>
    /// <param name="exception">The exception that caused the failure.</param>
    /// <param name="cancellationToken">Token to cancel the operation (e.g. transport pause callback).</param>
    ValueTask ReportFailureAsync(
        string consumerKey,
        long admissionEpoch,
        Exception exception,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reports a failure that happened before the consumer ran, such as the store failing to take a delivery in. A
    /// transient failure counts like any other, so a lasting outage still opens the circuit. A non-transient one says
    /// nothing about the dependency a half-open probe tests, so it never closes the circuit: it only releases the probe
    /// acquired with <paramref name="probeEpoch"/>.
    /// </summary>
    /// <param name="consumerKey">The consumer name.</param>
    /// <param name="exception">The exception that caused the failure.</param>
    /// <param name="probeEpoch">The epoch <see cref="TryAcquireHalfOpenProbe"/> returned for the delivery.</param>
    /// <param name="cancellationToken">Token to cancel the operation (e.g. transport pause callback).</param>
    ValueTask ReportPreHandlerFailureAsync(
        string consumerKey,
        Exception exception,
        long probeEpoch,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Attempts to acquire the single HalfOpen probe slot for the specified consumer.
    /// Returns the current admission epoch when the probe slot was acquired successfully
    /// or when the consumer is not HalfOpen; returns <see langword="null"/> when the probe slot is already held.
    /// </summary>
    /// <param name="consumerKey">The consumer name.</param>
    /// <returns>The admission epoch if admitted, or <see langword="null"/> if the probe is taken.</returns>
    long? TryAcquireHalfOpenProbe(string consumerKey);

    /// <summary>
    /// Returns whether <paramref name="epoch"/> currently holds the single <see cref="CircuitBreakerState.HalfOpen"/>
    /// probe slot for <paramref name="consumerKey"/>.
    /// </summary>
    /// <param name="consumerKey">The consumer name.</param>
    /// <param name="epoch">The epoch carried by a message.</param>
    bool HoldsHalfOpenProbe(string consumerKey, long epoch);

    /// <summary>
    /// Releases a previously acquired HalfOpen probe slot without changing circuit state.
    /// Does nothing when the circuit is no longer <see cref="CircuitBreakerState.HalfOpen"/>,
    /// when an outcome was already reported for <paramref name="epoch"/> (which moves the circuit
    /// to a new epoch), or when another epoch holds the slot.
    /// </summary>
    /// <param name="consumerKey">The consumer name.</param>
    /// <param name="epoch">The epoch returned when the probe slot was acquired.</param>
    void ReleaseHalfOpenProbe(string consumerKey, long epoch);

    /// <summary>
    /// Reports a successful message processing for the specified consumer.
    /// Resets the consecutive failure counter and, if in half-open state and
    /// <paramref name="admissionEpoch"/> is the current epoch, closes the circuit.
    /// </summary>
    /// <param name="consumerKey">The consumer name.</param>
    /// <param name="admissionEpoch">The epoch under which the message was admitted for processing.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    ValueTask ReportSuccessAsync(
        string consumerKey,
        long admissionEpoch,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Removes all tracked state for the specified consumer, including timers and callbacks.
    /// Intended for consumer teardown/restart paths.
    /// </summary>
    /// <param name="consumerKey">The consumer name.</param>
    ValueTask RemoveConsumerAsync(string consumerKey);

    /// <summary>
    /// Called during transport restart when a consumer is in <see cref="CircuitBreakerState.HalfOpen"/>.
    /// Invalidates the aborted probe and transitions back to <see cref="CircuitBreakerState.Open"/>,
    /// preserving all failure and escalation history. Does NOT invoke the pause callback — the caller
    /// is responsible for pausing the new transport.
    /// </summary>
    /// <param name="consumerKey">The consumer name.</param>
    ValueTask AbortHalfOpenProbeAsync(string consumerKey);

    /// <summary>
    /// Returns the epoch of the consumer's current Open state. Restart uses it to apply the
    /// replacement transport's pre-pause through the same fence that judges later intents.
    /// </summary>
    bool TryGetOpenEpoch(string consumerKey, out long epoch);
}

internal enum CircuitRetryDecisionKind
{
    Closed,
    Defer,
    ProbeAcquired,
    ProbePending,

    /// <summary>
    /// The circuit is open but no <see cref="ICircuitBreakerStateManager"/> is available to defer the
    /// claim or reserve a probe generation; the claimed lease is retained until it expires.
    /// </summary>
    Retain,
}

internal readonly record struct CircuitRetryDecision(
    CircuitRetryDecisionKind Kind,
    DateTimeOffset? NextProbeAt,
    Task<CircuitRetryProbeOutcome>? ProbeOutcome,
    long Epoch = 0
)
{
    public static CircuitRetryDecision Closed { get; } =
        new(CircuitRetryDecisionKind.Closed, NextProbeAt: null, ProbeOutcome: null);
}

internal enum CircuitRetryProbeOutcomeKind
{
    Closed,
    Reopened,
    Uncertain,
}

[StructLayout(LayoutKind.Auto)]
internal readonly record struct CircuitRetryProbeOutcome(
    CircuitRetryProbeOutcomeKind Kind,
    DateTimeOffset? NextProbeAt
);
