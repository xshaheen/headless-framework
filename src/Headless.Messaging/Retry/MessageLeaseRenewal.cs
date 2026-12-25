// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Threading;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Retry;

/// <summary>
/// Slides the dispatch lease of a message, or of every message of a batch, forward while one publish or consume attempt
/// runs, and cancels the attempt when a lease is lost.
/// </summary>
/// <remarks>
/// <para>
/// A renewal that finds the lease gone means it may already belong to another node, so the attempt must stop and write
/// nothing: its fenced state write would carry an identity the row no longer has.
/// </para>
/// <para>
/// <see cref="LeaseRenewalLoop"/> owns the cadence, the tolerance for a store that does not answer, and the stop that
/// waits for a renewal in flight. A renewal that committed but was cancelled before it returned would leave the message
/// holding the old lease identity, and the attempt's next fenced write would then fail against its own row.
/// </para>
/// <para>
/// The cadence runs on the app clock, so a test advances it like any other schedule; the bound on each renewal call
/// runs on the back-off clock (<see cref="MessagingOptions.BackoffClockServiceKey"/>); the lease itself is stamped by
/// the store's clock.
/// </para>
/// </remarks>
internal sealed class MessageLeaseRenewal : IAsyncDisposable
{
    private readonly Guid _storageId;
    private readonly Func<TimeSpan, CancellationToken, ValueTask<Guid?>> _renew;
    private readonly TimeSpan _leaseDuration;
    private readonly ILogger _logger;
    private readonly LeaseRenewalLoop _loop;
    private Guid _lostStorageId;

    private MessageLeaseRenewal(
        Guid storageId,
        Func<TimeSpan, CancellationToken, ValueTask<Guid?>> renew,
        FirstAttemptLease? firstLease,
        TimeSpan leaseDuration,
        TimeSpan interval,
        TimeProvider clock,
        TimeProvider backoffClock,
        ILogger logger,
        CancellationToken attemptToken
    )
    {
        _storageId = storageId;
        _lostStorageId = storageId;
        _renew = renew;
        _leaseDuration = leaseDuration;
        _logger = logger;
        _loop = LeaseRenewalLoop.Start(
            firstLease?.TakenAt ?? clock.GetTimestamp(),
            firstLease?.Duration ?? leaseDuration,
            leaseDuration,
            interval,
            _RenewAsync,
            exception => _logger.MessageLeaseRenewalFailed(exception, _storageId),
            _OnLost,
            clock,
            timeoutClock: backoffClock,
            attemptToken
        );
    }

    /// <summary>The attempt's token: cancelled with the caller's token, and when the lease is lost.</summary>
    public CancellationToken AttemptToken => _loop.WorkToken;

    /// <summary>Whether a renewal found the lease gone; the attempt must then write no state.</summary>
    public bool IsLost => _loop.IsLost;

    /// <summary>
    /// Starts renewing <paramref name="message"/>'s lease for <see cref="RetryPolicyOptions.DispatchTimeout"/> on the
    /// policy's renewal cadence. An attempt still under the shorter lease its row's insert took renews that one early.
    /// </summary>
    public static MessageLeaseRenewal Start(
        MediumMessage message,
        Func<MediumMessage, TimeSpan, CancellationToken, ValueTask<bool>> renew,
        RetryPolicyOptions policy,
        TimeProvider clock,
        TimeProvider backoffClock,
        ILogger logger,
        CancellationToken attemptToken
    )
    {
        return new MessageLeaseRenewal(
            message.StorageId,
            async (leaseDuration, cancellationToken) =>
            {
                if (!await renew(message, leaseDuration, cancellationToken).ConfigureAwait(false))
                {
                    return message.StorageId;
                }

                message.FirstAttemptLease = null;
                return null;
            },
            message.FirstAttemptLease,
            policy.DispatchTimeout,
            policy.ResolveLeaseRenewalInterval(),
            clock,
            backoffClock,
            logger,
            attemptToken
        );
    }

    /// <summary>
    /// Starts renewing the leases of every message of a batch in one bulk call per tick. The batch runs as one attempt,
    /// so losing any one row's lease cancels it: the rows are written together, and a write for the lost row would carry
    /// an identity the row no longer has.
    /// </summary>
    public static MessageLeaseRenewal StartMany(
        IReadOnlyList<MediumMessage> messages,
        Func<
            IReadOnlyList<MediumMessage>,
            TimeSpan,
            CancellationToken,
            ValueTask<IReadOnlyList<ReceivedRowResult>>
        > renew,
        RetryPolicyOptions policy,
        TimeProvider clock,
        TimeProvider backoffClock,
        ILogger logger,
        CancellationToken attemptToken
    )
    {
        return new MessageLeaseRenewal(
            messages[0].StorageId,
            async (leaseDuration, cancellationToken) =>
            {
                var results = await renew(messages, leaseDuration, cancellationToken).ConfigureAwait(false);
                foreach (var result in results)
                {
                    if (!result.IsApplied)
                    {
                        return result.StorageId;
                    }
                }

                return null;
            },
            firstLease: null,
            policy.DispatchTimeout,
            policy.ResolveLeaseRenewalInterval(),
            clock,
            backoffClock,
            logger,
            attemptToken
        );
    }

    /// <summary>
    /// Stops renewing and waits for a renewal in flight, so the message's lease identity is settled before the attempt
    /// writes state with it. Safe to call more than once.
    /// </summary>
    public ValueTask StopAsync()
    {
        return _loop.StopAsync();
    }

    /// <summary>Throws <see cref="MessageLeaseLostException"/> when the lease was lost.</summary>
    public void ThrowIfLost()
    {
        if (IsLost)
        {
            throw new MessageLeaseLostException(_lostStorageId);
        }
    }

    public ValueTask DisposeAsync()
    {
        return _loop.DisposeAsync();
    }

    private async ValueTask<LeaseRenewalOutcome> _RenewAsync(CancellationToken cancellationToken)
    {
        Guid? lost;
        try
        {
            lost = await _renew(_leaseDuration, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            // The store cannot renew; the attempt keeps the lease its reservation stamped.
            return LeaseRenewalOutcome.CannotRenew;
        }

        if (lost is not { } lostStorageId)
        {
            return LeaseRenewalOutcome.Renewed;
        }

        _lostStorageId = lostStorageId;
        return LeaseRenewalOutcome.Lost;
    }

    private void _OnLost(Exception? failure)
    {
        if (failure is not null)
        {
            _logger.MessageLeaseRenewalFailedPastLease(failure, _storageId);
        }

        _logger.MessageLeaseLost(_lostStorageId);
    }
}

/// <summary>The attempt's lease was lost while it ran, so the attempt ends without writing state.</summary>
internal sealed class MessageLeaseLostException(Guid storageId)
    : InvalidOperationException(
        $"The lease on message '{storageId}' was lost while its attempt ran; the attempt writes no state."
    );
