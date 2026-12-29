// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Processor;

/// <summary>
/// Circuit-breaker aware disposition of claimed received retries: dispatch of the acquired probe,
/// deferral to the authoritative next-probe boundary, and retention of sibling probe claims.
/// </summary>
internal sealed partial class MessageNeedToRetryProcessor
{
    private async ValueTask<bool> _DispatchReceivedAsync(MediumMessage message, CancellationToken cancellationToken)
    {
        if (_dispatcher is IRetryDispatcher retryDispatcher)
        {
            return await retryDispatcher.DispatchReceivedAsync(message, cancellationToken).ConfigureAwait(false);
        }

        await _dispatcher.EnqueueToExecute(message, descriptor: null, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Hands the acquired probe to the dispatcher. Once the row is transferred, the dispatcher's
    /// attempt owns the probe generation: it releases it if the attempt is abandoned before execution,
    /// and the executor's normal reporting completes it otherwise.
    /// </summary>
    private async ValueTask<bool> _DispatchProbeAsync(HalfOpenProbeHandle probe, CancellationToken cancellationToken)
    {
        var transferred = false;

        // The executor reports the outcome, and releases an abandoned probe, under the message's
        // admission epoch. A persisted row carries none of its own, so stamp the probe generation
        // this claim reserved; without it the probe's own report would look stale to the breaker.
        probe.Work.Message.ProbeEpoch = probe.Work.Decision.Epoch;

        try
        {
            transferred = _dispatcher is IRetryDispatcher retryDispatcher
                ? await retryDispatcher
                    .DispatchReceivedAsync(probe.Work.Message, probe.Release, cancellationToken)
                    .ConfigureAwait(false)
                : await _DispatchReceivedAsync(probe.Work.Message, cancellationToken).ConfigureAwait(false);
            if (transferred)
            {
                probe.MarkTransferred();
            }
        }
        catch (Exception ex)
        {
            _logger.CircuitRetryDispositionFailed(
                ex,
                probe.Work.Message.StorageId,
                LogSanitizer.Sanitize(probe.Work.ConsumerIdentity)
            );
        }

        if (!transferred)
        {
            probe.Release();
        }

        return transferred;
    }

    private CircuitRetryDecision _GetCircuitRetryDecision(MessageLane lane, string consumerIdentity)
    {
        if (_circuitBreakerStateManager is not null)
        {
            return _circuitBreakerStateManager.GetRetryDecision(lane, consumerIdentity);
        }

        // A read-only monitor cannot reserve the shared probe generation. Conservatively retain
        // an open claim rather than recreating the old clear-without-deferral hot loop.
        return _circuitBreakerMonitor?.IsOpen(CircuitBreakerKeys.For(lane, consumerIdentity)) == true
            ? new CircuitRetryDecision(CircuitRetryDecisionKind.Retain, NextProbeAt: null, ProbeOutcome: null)
            : CircuitRetryDecision.Closed;
    }

    /// <summary>Stable ordering: deferrals before retained claims.</summary>
    private static IEnumerable<CircuitRetryWork> _OrderDispositions(List<CircuitRetryWork> circuitWork)
    {
        return circuitWork
            .Where(static work => work.Decision.Kind is not CircuitRetryDecisionKind.ProbeAcquired)
            .OrderBy(static work =>
                work.Decision.Kind switch
                {
                    CircuitRetryDecisionKind.Defer => 0,
                    CircuitRetryDecisionKind.Retain => 1,
                    _ => 2,
                }
            );
    }

    /// <summary>
    /// Disposes one classified circuit-open claim. <paramref name="deferralRejectionLogged"/> carries
    /// EventId 3121 suppression across a pickup cycle and is returned updated: one warning per poll,
    /// not per row and not per process.
    /// </summary>
    private async ValueTask<bool> _DisposeCircuitClaimAsync(
        IDataStorage storage,
        ProcessingContext context,
        CircuitRetryWork work,
        bool deferralRejectionLogged
    )
    {
        try
        {
            switch (work.Decision.Kind)
            {
                case CircuitRetryDecisionKind.Defer:
                    // The circuit's boundary is an application-clock instant, so only the time left until it is
                    // sent; the store adds that to its own clock, and a skewed application clock cannot move it.
                    var probeDelay = work.Decision.NextProbeAt!.Value - context.GetUtcNow();
                    var outcome = await _DeferCircuitClaimAsync(
                            storage,
                            work.Message,
                            probeDelay > TimeSpan.Zero ? probeDelay : TimeSpan.Zero
                        )
                        .ConfigureAwait(false);
                    // Only a genuine fence rejection: an unsupported provider reports itself via 3120,
                    // and a claim with no live lease never reached the store. All three outcomes leave
                    // the row on ordinary lease-expiry recovery.
                    if (outcome is CircuitDeferralOutcome.FenceRejected && !deferralRejectionLogged)
                    {
                        // The row keeps its stale owner and past NextRetryAt, so the next poll reclaims
                        // it — the churn this path exists to prevent.
                        _logger.CircuitRetryDeferralRejected(
                            work.Message.StorageId,
                            LogSanitizer.Sanitize(work.ConsumerIdentity)
                        );
                        deferralRejectionLogged = true;
                    }

                    break;
                case CircuitRetryDecisionKind.Retain:
                    if (Interlocked.Exchange(ref _monitorOnlyRetainWarned, 1) == 0)
                    {
                        _logger.CircuitRetryRetainedWithoutStateManager(
                            work.Message.StorageId,
                            LogSanitizer.Sanitize(work.ConsumerIdentity)
                        );
                    }

                    break;
                case CircuitRetryDecisionKind.ProbePending:
                    // This row does not own the shared probe generation. Retain its exact claim for
                    // store-authoritative expiry without blocking healthy pickup in this quadrant.
                    break;
            }
        }
        catch (Exception ex)
        {
            // An exception, cancellation, or unknown provider outcome leaves this exact lease in
            // place. In particular, do not route it through the generic abandoned-claim releaser.
            _logger.CircuitRetryDispositionFailed(
                ex,
                work.Message.StorageId,
                LogSanitizer.Sanitize(work.ConsumerIdentity)
            );
        }

        return deferralRejectionLogged;
    }

    private async ValueTask<CircuitDeferralOutcome> _DeferCircuitClaimAsync(
        IDataStorage storage,
        MediumMessage message,
        TimeSpan delay
    )
    {
        if (storage is not ICircuitRetryDeferralStorage deferralStorage)
        {
            if (_unsupportedCircuitDeferralProviders.TryAdd(storage.GetType(), 0))
            {
                _logger.CircuitRetryDeferralUnsupported(storage.GetType().FullName ?? storage.GetType().Name);
            }

            return CircuitDeferralOutcome.Unsupported;
        }

        if (message.Lease.State is not RowLeaseState.Active)
        {
            return CircuitDeferralOutcome.NoLiveLease;
        }

        var identity = new MessageLeaseIdentity(
            message.StorageId,
            message.Lease.Generation,
            message.Lane,
            message.InboxAttemptFence
        );
        var deferred = await deferralStorage
            .DeferReceivedRetryAsync(new CircuitRetryDeferral(identity, delay), CancellationToken.None)
            .ConfigureAwait(false);

        return deferred ? CircuitDeferralOutcome.Deferred : CircuitDeferralOutcome.FenceRejected;
    }

    private readonly record struct CircuitRetryWork(
        MediumMessage Message,
        string ConsumerIdentity,
        CircuitRetryDecision Decision
    );

    /// <summary>Distinguishes why a circuit-open claim's deferral write did or did not land.</summary>
    private enum CircuitDeferralOutcome
    {
        /// <summary>The provider does not implement <see cref="ICircuitRetryDeferralStorage"/> (reported as EventId 3120).</summary>
        Unsupported,

        /// <summary>The claim carries no live lease, so there is no exact generation to fence the write on.</summary>
        NoLiveLease,

        /// <summary>The provider's fence matched no row: stale generation, lapsed lease, or terminal status.</summary>
        FenceRejected,

        /// <summary>The row was moved to the authoritative next-probe boundary.</summary>
        Deferred,
    }

    /// <summary>
    /// Owns one acquired half-open probe generation for the duration of a pickup cycle. Release is
    /// idempotent so the processor's own cleanup and the dispatcher's pre-execution abandonment hook
    /// can both call it without double-releasing the shared slot.
    /// </summary>
    private sealed class HalfOpenProbeHandle(
        ICircuitBreakerStateManager? stateManager,
        string probeKey,
        CircuitRetryWork work
    )
    {
        private int _released;
        private bool _transferred;

        public CircuitRetryWork Work { get; } = work;

        public void MarkTransferred()
        {
            _transferred = true;
        }

        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                if (Work.Message.ProbeEpoch > 0 && !Work.Message.TryClaimProbeRelease(out _))
                {
                    return;
                }

                stateManager?.ReleaseHalfOpenProbe(probeKey, Work.Decision.Epoch);
            }
        }

        /// <summary>Cycle cleanup: a probe that never reached the dispatcher still owns its slot.</summary>
        public void ReleaseUnlessTransferred()
        {
            if (!_transferred)
            {
                Release();
            }
        }
    }
}
