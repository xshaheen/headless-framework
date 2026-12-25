// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Threading;

/// <summary>
/// Renews a lease on a fixed cadence while a piece of work runs under it, and cancels the work when the lease is lost.
/// </summary>
/// <remarks>
/// <para>
/// A renewal that answers <see cref="LeaseRenewalOutcome.Lost"/> means the lease may already belong to another holder,
/// so the work must stop and settle nothing under it.
/// </para>
/// <para>
/// A renewal that throws or times out says nothing about the lease, only that the store did not answer, so a short
/// store blip does not abort healthy work. The loop tries again on the next tick while the lease it last confirmed is
/// still live, and gives up only once that lease could lapse before the next tick. That deadline counts from the moment
/// the last confirmed renewal started, which is no later than the store's own stamp, so the estimate errs on the early
/// side. Until a renewal confirms the lease it counts from the loop's start, so start the loop right after taking the
/// lease. The renewal must itself be fenced on the holder's identity, so tolerating a failure never revives a lease
/// another holder took.
/// </para>
/// <para>
/// Each renewal call ends within one interval, and within half of what the last confirmed lease has left when that is
/// shorter. Without the second limit, a call that starts late in the lease and hangs would keep the work running after
/// another holder could take it. Half, so the work still has time to stop once the call ends. A lease that ended during
/// the wait, as on a paused host, is lost without another call: the work must not run on while the store answers.
/// </para>
/// <para>
/// Stopping never cancels a renewal already in flight. A renewal that committed but was cancelled before it returned
/// would leave the holder with an identity the store has already replaced, and its next fenced write would then fail
/// against its own lease. Stopping waits for that renewal instead, which the limit above bounds as long as the renewal
/// honors its token.
/// </para>
/// <para>
/// Cancelling the caller's token cancels the work but not the renewals: the work still holds the lease while it winds
/// down, so the loop runs until it is stopped.
/// </para>
/// </remarks>
internal sealed class LeaseRenewalLoop : IAsyncDisposable
{
    private readonly TimeSpan _leaseDuration;
    private readonly TimeSpan _interval;
    private readonly Func<CancellationToken, ValueTask<LeaseRenewalOutcome>> _renew;
    private readonly Action<Exception> _onRenewalFailed;
    private readonly Action<Exception?> _onLost;
    private readonly TimeProvider _clock;
    private readonly TimeProvider _timeoutClock;
    private readonly CancellationTokenSource _work;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _stopGate = new();
    private Task? _stop;

    // The lease last confirmed: the one the holder came with until a renewal confirms the first full one.
    private long _lastConfirmedAt;
    private TimeSpan _confirmedDuration;
    private TimeSpan _cadence;
    private int _lost;

    private LeaseRenewalLoop(
        long takenAt,
        TimeSpan takenDuration,
        TimeSpan leaseDuration,
        TimeSpan interval,
        Func<CancellationToken, ValueTask<LeaseRenewalOutcome>> renew,
        Action<Exception> onRenewalFailed,
        Action<Exception?> onLost,
        TimeProvider clock,
        TimeProvider timeoutClock,
        CancellationToken cancellationToken
    )
    {
        _leaseDuration = leaseDuration;
        _interval = interval;
        _renew = renew;
        _onRenewalFailed = onRenewalFailed;
        _onLost = onLost;
        _clock = clock;
        _timeoutClock = timeoutClock;
        _work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _lastConfirmedAt = takenAt;
        _confirmedDuration = takenDuration;
        _cadence = _CadenceOf(takenDuration, leaseDuration, interval);
        Completion = _RenewLoopAsync();
    }

    /// <summary>The work's token: cancelled with the caller's token, and when the lease is lost.</summary>
    public CancellationToken WorkToken => _work.Token;

    /// <summary>Whether the lease was lost; the work must then settle nothing under it.</summary>
    public bool IsLost => Volatile.Read(ref _lost) == 1;

    /// <summary>Completes once renewing has ended: stopped, lost, or refused by a store that cannot renew.</summary>
    public Task Completion { get; }

    /// <summary>Starts renewing a lease the caller has just taken. The first renewal runs one interval from now.</summary>
    /// <param name="leaseDuration">How long the lease lasts from each renewal that confirms it.</param>
    /// <param name="interval">
    /// The time between renewals, and the longest one renewal call may take; shorter than
    /// <paramref name="leaseDuration"/>. A third of it leaves room for one failed renewal.
    /// </param>
    /// <param name="renew">Renews the lease once. It must honor its token, which ends a call that hangs.</param>
    /// <param name="onRenewalFailed">
    /// Called with the exception of a renewal that failed while the last confirmed lease is still live; the renewal runs
    /// again on the next tick. Must not throw.
    /// </param>
    /// <param name="onLost">
    /// Called at most once, before <see cref="WorkToken"/> is cancelled, with <see langword="null"/> when a renewal
    /// answered <see cref="LeaseRenewalOutcome.Lost"/>, or with the exception of the failed renewal after which the last
    /// confirmed lease could lapse. When that lease ended during the wait, it is the last failure since the lease was
    /// confirmed, or <see langword="null"/> when there was none. Must not throw.
    /// </param>
    /// <param name="clock">The clock the cadence and the lapse estimate run on.</param>
    /// <param name="timeoutClock">
    /// The clock the bound on each renewal call runs on. It must keep running when a test fakes
    /// <paramref name="clock"/>, or a call that hangs never ends.
    /// </param>
    /// <param name="cancellationToken">The caller's token, which <see cref="WorkToken"/> is linked to.</param>
    public static LeaseRenewalLoop Start(
        TimeSpan leaseDuration,
        TimeSpan interval,
        Func<CancellationToken, ValueTask<LeaseRenewalOutcome>> renew,
        Action<Exception> onRenewalFailed,
        Action<Exception?> onLost,
        TimeProvider clock,
        TimeProvider timeoutClock,
        CancellationToken cancellationToken
    )
    {
        return Start(
            clock.GetTimestamp(),
            leaseDuration,
            leaseDuration,
            interval,
            renew,
            onRenewalFailed,
            onLost,
            clock,
            timeoutClock,
            cancellationToken
        );
    }

    /// <summary>
    /// Starts renewing a lease the caller took earlier, for a shorter time than each renewal grants. Until a renewal
    /// confirms the first full lease, the loop renews on a third of the shorter one, counted from when it was taken.
    /// </summary>
    /// <param name="takenAt">
    /// The <paramref name="clock"/> timestamp the lease counts from, read no later than the store stamped it.
    /// </param>
    /// <param name="takenDuration">
    /// How long the lease the caller took lasts; no longer than <paramref name="leaseDuration"/>.
    /// </param>
    /// <inheritdoc cref="Start(TimeSpan, TimeSpan, Func{CancellationToken, ValueTask{LeaseRenewalOutcome}}, Action{Exception}, Action{Exception?}, TimeProvider, TimeProvider, CancellationToken)"/>
    public static LeaseRenewalLoop Start(
        long takenAt,
        TimeSpan takenDuration,
        TimeSpan leaseDuration,
        TimeSpan interval,
        Func<CancellationToken, ValueTask<LeaseRenewalOutcome>> renew,
        Action<Exception> onRenewalFailed,
        Action<Exception?> onLost,
        TimeProvider clock,
        TimeProvider timeoutClock,
        CancellationToken cancellationToken
    )
    {
        // A zero interval would renew in a tight loop, and one as long as the lease would renew it too late.
        Argument.IsPositive(interval);
        Argument.IsLessThan(interval, leaseDuration);
        Argument.IsPositive(takenDuration);
        Argument.IsLessThanOrEqualTo(takenDuration, leaseDuration);

        return new LeaseRenewalLoop(
            takenAt,
            takenDuration,
            leaseDuration,
            interval,
            renew,
            onRenewalFailed,
            onLost,
            clock,
            timeoutClock,
            cancellationToken
        );
    }

    /// <summary>
    /// Stops renewing and waits for a renewal in flight, so nothing touches the lease after this returns and the caller
    /// can settle or release it. Read <see cref="IsLost"/> afterwards: the renewal in flight may have found the lease
    /// gone. Safe to call more than once, also concurrently. Rethrows what a callback registered on
    /// <see cref="WorkToken"/> threw when the loss cancelled it.
    /// </summary>
    public ValueTask StopAsync()
    {
        lock (_stopGate)
        {
            // Shared, so no caller goes on to dispose the token sources while another is still cancelling one.
            _stop ??= _StopCoreAsync();
            return new ValueTask(_stop);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _stopping.Dispose();
            _work.Dispose();
        }
    }

    // A lease shorter than the renewals grant needs its own cadence: the full lease's may be longer than all of it.
    private static TimeSpan _CadenceOf(TimeSpan takenDuration, TimeSpan leaseDuration, TimeSpan interval)
    {
        var third = takenDuration / 3;

        return takenDuration < leaseDuration && third < interval ? third : interval;
    }

    private async Task _StopCoreAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await Completion.ConfigureAwait(false);
    }

    private async Task _RenewLoopAsync()
    {
        // Waits one interval before the first renewal: work that ends within one interval causes no renewal. A lease
        // taken before the loop started has already used part of that wait.
        var elapsed = _clock.GetElapsedTime(_lastConfirmedAt);
        var wait = elapsed < _cadence ? _cadence - elapsed : TimeSpan.Zero;
        Exception? failure = null;

        while (true)
        {
            try
            {
                await Task.Delay(wait, _clock, _stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            wait = _cadence;
            var renewalStartedAt = _clock.GetTimestamp();
            var remaining = _confirmedDuration - _clock.GetElapsedTime(_lastConfirmedAt, renewalStartedAt);
            if (remaining <= TimeSpan.Zero)
            {
                await _LoseAsync(failure).ConfigureAwait(false);
                return;
            }

            LeaseRenewalOutcome outcome;
            try
            {
                // Bounded by the interval and the lease, not by the stop signal; see the remarks.
                var limit = remaining / 2 < _cadence ? remaining / 2 : _cadence;
                using var timeout = new CancellationTokenSource(limit, _timeoutClock);
                outcome = await _renew(timeout.Token).ConfigureAwait(false);
                failure = null;
            }
            catch (Exception exception)
            {
                failure = exception;

                // Lost only once the last confirmed lease could lapse before the next tick; until then, try again.
                if (_clock.GetElapsedTime(_lastConfirmedAt) + _cadence < _confirmedDuration)
                {
                    _onRenewalFailed(exception);
                    continue;
                }

                outcome = LeaseRenewalOutcome.Lost;
            }

            switch (outcome)
            {
                case LeaseRenewalOutcome.Renewed:
                    _lastConfirmedAt = renewalStartedAt;
                    _confirmedDuration = _leaseDuration;
                    _cadence = _interval;
                    wait = _interval;
                    break;
                case LeaseRenewalOutcome.CannotRenew:
                    return;
                default:
                    await _LoseAsync(failure).ConfigureAwait(false);
                    return;
            }
        }
    }

    private async Task _LoseAsync(Exception? failure)
    {
        Volatile.Write(ref _lost, 1);
        _onLost(failure);
        await _work.CancelAsync().ConfigureAwait(false);
    }
}

/// <summary>What one renewal found. A renewal that throws has no outcome: the store did not answer.</summary>
internal enum LeaseRenewalOutcome
{
    /// <summary>The lease is gone and may belong to another holder; the work is cancelled.</summary>
    Lost = 0,

    /// <summary>The lease is confirmed for another full duration.</summary>
    Renewed = 1,

    /// <summary>
    /// The store cannot renew a lease. Renewing ends, and the work keeps running under the lease it started with.
    /// </summary>
    CannotRenew = 2,
}
