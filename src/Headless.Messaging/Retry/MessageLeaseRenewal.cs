// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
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
/// A renewal that throws or times out says nothing about the lease, only that the store did not answer, so a short
/// store blip does not abort a healthy attempt. The loop tries again on the next tick while the lease it last
/// confirmed is still live, and gives up only once that lease could lapse before the next tick. That deadline counts
/// from the moment the last confirmed renewal started (or the loop started, right after the reservation stamped the
/// lease), which is no later than the store's own stamp, so the estimate errs on the early side. A later renewal is
/// still fenced on the identity the attempt holds, so tolerating a failure never revives a lease another node took.
/// </para>
/// <para>
/// Stopping never cancels a renewal already in flight. A renewal that committed but was cancelled before it returned
/// would leave the message holding the old lease identity, and the attempt's next fenced write would then fail against
/// its own row. Stopping waits for that renewal instead, which the interval bounds.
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
    private readonly TimeSpan _interval;
    private readonly TimeProvider _clock;
    private readonly TimeProvider _backoffClock;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _attempt;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _loop;
    private long _lastConfirmedAt;
    private int _lost;
    private int _stopped;
    private Guid _lostStorageId;

    private MessageLeaseRenewal(
        Guid storageId,
        Func<TimeSpan, CancellationToken, ValueTask<Guid?>> renew,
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
        _interval = interval;
        _clock = clock;
        _backoffClock = backoffClock;
        _logger = logger;
        _attempt = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
        _lastConfirmedAt = clock.GetTimestamp();
        _loop = _RenewLoopAsync();
    }

    /// <summary>The attempt's token: cancelled with the caller's token, and when the lease is lost.</summary>
    public CancellationToken AttemptToken => _attempt.Token;

    /// <summary>Whether a renewal found the lease gone; the attempt must then write no state.</summary>
    public bool IsLost => Volatile.Read(ref _lost) == 1;

    /// <summary>
    /// Starts renewing <paramref name="message"/>'s lease for <see cref="RetryPolicyOptions.DispatchTimeout"/> on the
    /// policy's renewal cadence.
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
                await renew(message, leaseDuration, cancellationToken).ConfigureAwait(false) ? null : message.StorageId,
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
    public async ValueTask StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
        }

        await _loop.ConfigureAwait(false);
    }

    /// <summary>Throws <see cref="MessageLeaseLostException"/> when the lease was lost.</summary>
    public void ThrowIfLost()
    {
        if (IsLost)
        {
            throw new MessageLeaseLostException(_lostStorageId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _stopping.Dispose();
        _attempt.Dispose();
    }

    private async Task _RenewLoopAsync()
    {
        // Waits one interval before the first renewal: an attempt that ends within one interval writes no renewal.
        while (true)
        {
            try
            {
                await Task.Delay(_interval, _clock, _stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var renewalStartedAt = _clock.GetTimestamp();
            Guid? lost;
            try
            {
                // Bounded by one interval, not by the stop signal; see the remarks. The bound runs on the back-off
                // clock: on an app clock that a test host fakes and never advances, a hung store call would never end.
                using var timeout = new CancellationTokenSource(_interval, _backoffClock);
                lost = await _renew(_leaseDuration, timeout.Token).ConfigureAwait(false);
            }
            catch (NotSupportedException)
            {
                // The store cannot renew; the attempt keeps the lease its reservation stamped.
                return;
            }
            catch (Exception exception)
            {
                // Lost only once the last confirmed lease could lapse before the next tick; until then, try again.
                if (_clock.GetElapsedTime(_lastConfirmedAt) + _interval < _leaseDuration)
                {
                    _logger.MessageLeaseRenewalFailed(exception, _storageId);
                    continue;
                }

                _logger.MessageLeaseRenewalFailedPastLease(exception, _storageId);
                lost = _storageId;
            }

            if (lost is not { } lostStorageId)
            {
                _lastConfirmedAt = renewalStartedAt;
            }
            else
            {
                _lostStorageId = lostStorageId;
                Volatile.Write(ref _lost, 1);
                _logger.MessageLeaseLost(lostStorageId);
                await _attempt.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
    }
}

/// <summary>The attempt's lease was lost while it ran, so the attempt ends without writing state.</summary>
internal sealed class MessageLeaseLostException(Guid storageId)
    : InvalidOperationException(
        $"The lease on message '{storageId}' was lost while its attempt ran; the attempt writes no state."
    );
