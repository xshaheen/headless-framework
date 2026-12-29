// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Logging;

namespace Headless.RateLimiting;

/// <summary>Per-call store policy for direct acquisitions. Keep security budgets fail-closed.</summary>
public sealed class AttemptAcquireOptions
{
    /// <summary>Defaults to throwing on store failure. Fail-open never overrides a quota refusal.</summary>
    /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The failure behavior is undefined.</exception>
    public AttemptStoreFailureBehavior StoreFailureBehavior
    {
        get;
        init
        {
            Argument.IsInEnum(value);
            field = value;
        }
    }

    /// <summary>Optional real-time wait bound. A timed-out charge may still reach the store.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The duration is not positive or exceeds the timer range.</exception>
    public TimeSpan? StoreTimeout
    {
        get;
        init
        {
            if (value is { } timeout)
            {
                Argument.IsPositive(timeout);
                Argument.IsLessThanOrEqualTo(timeout, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
            }

            field = value;
        }
    }

    /// <summary>Invoked before applying the failure policy. Never receives the raw subject.</summary>
    public Action<AttemptStoreFailureContext>? OnStoreUnavailable { get; init; }

    internal async ValueTask<AttemptResult> ChargeAsync(
        IAttemptLimiter limiter,
        string purpose,
        string subject,
        AttemptQuota quota,
        bool partitioned,
        ILogger? logger,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return StoreTimeout is { } timeout
                ? await _ChargeBoundedAsync(limiter, purpose, subject, quota, timeout, cancellationToken)
                    .ConfigureAwait(false)
                : await limiter.AcquireAsync(purpose, subject, quota, cancellationToken).ConfigureAwait(false);
        }
        // The partition adapter historically handles arbitrary custom limiter faults. Direct callers only
        // opt into handling the store failures in IAttemptLimiter's contract.
        catch (Exception exception)
            when (partitioned || exception is AttemptLimiterUnavailableException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var timedOut =
                exception
                is TimeoutException
                    or AttemptLimiterUnavailableException { InnerException: TimeoutException };
            logger?.LogAttemptStoreUnavailable(
                timedOut ? "timeout" : "error",
                purpose,
                exception.GetType().FullName ?? exception.GetType().Name
            );

            if (OnStoreUnavailable is { } onStoreUnavailable)
            {
                try
                {
                    onStoreUnavailable(new AttemptStoreFailureContext(purpose, timedOut, exception));
                }
#pragma warning disable CA1031 // Observational callback must never defeat FailOpen or replace AttemptLimiterUnavailableException.
                catch (Exception callbackException)
#pragma warning restore CA1031
                {
                    logger?.LogAttemptStoreUnavailableCallbackFailed(
                        purpose,
                        callbackException.GetType().FullName ?? callbackException.GetType().Name,
                        callbackException
                    );
                }
            }

            if (StoreFailureBehavior == AttemptStoreFailureBehavior.FailOpen)
            {
                return new AttemptResult(purpose, quota.Limit);
            }

            if (exception is TimeoutException)
            {
                throw new AttemptLimiterUnavailableException(purpose, exception);
            }

            throw;
        }
    }

    private static async ValueTask<AttemptResult> _ChargeBoundedAsync(
        IAttemptLimiter limiter,
        string purpose,
        string subject,
        AttemptQuota quota,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        Task<AttemptResult>? charge = null;
        try
        {
            charge = limiter.AcquireAsync(purpose, subject, quota, deadline.Token).AsTask();
            // Some providers can only cancel between round trips. Bound the wait even for an in-flight write.
            return await charge.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
        {
            charge?.Forget();
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("The attempt store did not respond within the configured timeout.", exception);
        }
    }
}

/// <summary>Applies a store policy to a single <see cref="IAttemptLimiter"/> acquisition.</summary>
public static class AttemptLimiterExtensions
{
    extension(IAttemptLimiter limiter)
    {
        /// <summary>Charges one attempt with a per-call timeout and store failure policy.</summary>
        /// <returns>The counted result, or an allowed <see cref="AttemptResult.IsFailOpen"/> result on opted-in fallback.</returns>
        /// <exception cref="ArgumentException">The purpose or subject is empty, or a required argument is null.</exception>
        /// <exception cref="AttemptLimiterUnavailableException">The store fails or times out in fail-closed mode.</exception>
        /// <exception cref="OperationCanceledException">The caller cancelled the acquisition.</exception>
        public ValueTask<AttemptResult> AcquireAsync(
            string purpose,
            string subject,
            AttemptQuota quota,
            AttemptAcquireOptions options,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(limiter);
            Argument.IsNotNullOrEmpty(purpose);
            Argument.IsNotNullOrEmpty(subject);
            Argument.IsNotNull(quota);
            Argument.IsNotNull(options);
            return options.ChargeAsync(
                limiter,
                purpose,
                subject,
                quota,
                partitioned: false,
                logger: null,
                cancellationToken
            );
        }
    }
}
