// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Threading.Channels;
using Headless.Checks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Headless.Testing;

/// <summary>
/// A <see cref="FakeTimeProvider"/> that reports every timer created or armed against it, so a test moves time only
/// after the timer it means to fire exists.
/// </summary>
/// <remarks>
/// <para>
/// Code that waits on the clock (<c>Task.Delay(delay, timeProvider)</c>, a <see cref="PeriodicTimer"/>, a
/// <c>CancelAfter</c>, or an <see cref="ITimer.Change"/> call) schedules its timer on its own schedule. An advance
/// that lands before the timer exists is lost: the timer is then due at the advanced "now" plus its delay, with
/// nothing left to move the clock. Each signal here is raised only after the clock has scheduled the timer, so an
/// advance the signal triggers fires it.
/// </para>
/// <para>
/// Three views of the same timers serve three kinds of test. <see cref="WhenTimerCreated"/> and
/// <see cref="WhenTimersCreated"/> describe state: they also match timers created before the call.
/// <see cref="WatchForTimer"/> matches only a timer created after the call. <see cref="WaitForTimerAsync(CancellationToken)"/>
/// and its siblings consume the timers in creation order, each one once, for a loop the test steps wait by wait.
/// </para>
/// <para>
/// The <c>When…</c> and <c>Watch…</c> methods return the signal itself with no time limit; await it with
/// <see cref="HeadlessTestTaskExtensions.Bounded(Task, TimeSpan?, string?)"/>. The <c>…Async</c> methods apply that
/// limit themselves.
/// </para>
/// </remarks>
public sealed class TimerSignalingFakeTimeProvider : FakeTimeProvider
{
    private static readonly TimeSpan _DonePollInterval = TimeSpan.FromMilliseconds(10);

    private readonly Lock _lock = new();
    private readonly List<TimeSpan> _created = [];
    private readonly List<(TimeSpan DueTime, TaskCompletionSource Signal)> _dueTimeWaiters = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> _countWaiters = [];
    private readonly Channel<TimeSpan> _unconsumed = Channel.CreateUnbounded<TimeSpan>();

    /// <summary>Creates a clock starting at the <see cref="FakeTimeProvider"/> default time.</summary>
    public TimerSignalingFakeTimeProvider() { }

    /// <summary>Creates a clock starting at <paramref name="startDateTime"/>.</summary>
    /// <param name="startDateTime">The initial time the clock reports.</param>
    public TimerSignalingFakeTimeProvider(DateTimeOffset startDateTime)
        : base(startDateTime) { }

    /// <summary>Timeout applied by <c>...Async</c> waits. Overridable internally for unit tests.</summary>
    internal TimeSpan WaitTimeout { get; init; } = HeadlessTestTaskExtensions.DefaultTimeout;

    /// <summary>The number of armed timers created or re-armed against this clock so far.</summary>
    public int TimersCreated
    {
        get
        {
            lock (_lock)
            {
                return _created.Count;
            }
        }
    }

    /// <summary>
    /// Returns a task that completes once a timer due in <paramref name="dueTime"/> has been created: already
    /// completed when one was, otherwise when the next one is.
    /// </summary>
    /// <param name="dueTime">The due time the timer was created with.</param>
    /// <returns>The signal, with no time limit of its own.</returns>
    public Task WhenTimerCreated(TimeSpan dueTime)
    {
        lock (_lock)
        {
            return _created.Contains(dueTime) ? Task.CompletedTask : _AddDueTimeWaiter(dueTime);
        }
    }

    /// <summary>
    /// Returns a task that completes once at least <paramref name="count"/> timers have been created, counting the
    /// ones created before the call.
    /// </summary>
    /// <param name="count">The total number of timers to wait for.</param>
    /// <returns>The signal, with no time limit of its own.</returns>
    public Task WhenTimersCreated(int count)
    {
        lock (_lock)
        {
            if (_created.Count >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _countWaiters.Add((count, signal));

            return signal.Task;
        }
    }

    /// <summary>
    /// Returns a task that completes when the next timer due in <paramref name="dueTime"/> is created. Call it before
    /// starting the operation that creates the timer, so a timer created earlier never matches.
    /// </summary>
    /// <param name="dueTime">The due time the timer will be created with.</param>
    /// <returns>The signal, with no time limit of its own.</returns>
    public Task WatchForTimer(TimeSpan dueTime)
    {
        lock (_lock)
        {
            return _AddDueTimeWaiter(dueTime);
        }
    }

    /// <summary>
    /// Waits for the oldest timer no earlier call consumed, or the next one created, and returns its due time.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait, in addition to the running test's token.</param>
    /// <returns>The due time the timer was created with.</returns>
    /// <exception cref="TimeoutException">No timer was created within the limit.</exception>
    public async Task<TimeSpan> WaitForTimerAsync(CancellationToken cancellationToken = default)
    {
        using var deadline = new CancellationTokenSource(WaitTimeout);
        return await _ReadNextTimerAsync(deadline, "the next timer", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Consumes timers in creation order until one due in <paramref name="dueTime"/> is found, skipping the others.
    /// One shared deadline covers the whole search so unrelated timers cannot extend the wait indefinitely.
    /// </summary>
    /// <param name="dueTime">The due time the timer was created with.</param>
    /// <param name="cancellationToken">Cancels the wait, in addition to the running test's token.</param>
    /// <returns>A task that completes once the matching timer is consumed.</returns>
    /// <exception cref="TimeoutException">No matching timer arrived within the limit.</exception>
    public async Task WaitForTimerAsync(TimeSpan dueTime, CancellationToken cancellationToken = default)
    {
        using var deadline = new CancellationTokenSource(WaitTimeout);
        var description = $"a timer due in {dueTime}";

        while (await _ReadNextTimerAsync(deadline, description, cancellationToken).ConfigureAwait(false) != dueTime) { }
    }

    /// <summary>
    /// Consumes timers in creation order until one whose due time satisfies <paramref name="match"/> is found,
    /// skipping the others, and returns its due time. One shared deadline covers the whole search so unrelated timers
    /// cannot extend the wait indefinitely.
    /// </summary>
    /// <param name="match">Tells the timer the test waits for from the others, by due time.</param>
    /// <param name="cancellationToken">Cancels the wait, in addition to the running test's token.</param>
    /// <returns>The due time of the matching timer.</returns>
    /// <exception cref="TimeoutException">No matching timer arrived within the limit.</exception>
    public async Task<TimeSpan> WaitForTimerAsync(
        Func<TimeSpan, bool> match,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(match);

        using var deadline = new CancellationTokenSource(WaitTimeout);

        while (true)
        {
            var dueTime = await _ReadNextTimerAsync(deadline, "a matching timer", cancellationToken)
                .ConfigureAwait(false);

            if (match(dueTime))
            {
                return dueTime;
            }
        }
    }

    /// <summary>Consumes the oldest timer no earlier call consumed, without waiting.</summary>
    /// <param name="dueTime">The due time the timer was created with, when one was waiting.</param>
    /// <returns><see langword="false"/> when every created timer was consumed already.</returns>
    public bool TryTakeTimer(out TimeSpan dueTime)
    {
        return _unconsumed.Reader.TryRead(out dueTime);
    }

    /// <summary>
    /// Consumes the next timer as <see cref="WaitForTimerAsync(CancellationToken)"/> does, then advances the clock by
    /// <paramref name="delta"/>, so the advance lands after a timer exists to observe it.
    /// </summary>
    /// <param name="delta">How far to move the clock.</param>
    /// <param name="cancellationToken">Cancels the wait, in addition to the running test's token.</param>
    /// <returns>A task that completes once the clock has advanced.</returns>
    /// <exception cref="TimeoutException">No timer was created within the limit.</exception>
    public async Task AdvanceOnTimerAsync(TimeSpan delta, CancellationToken cancellationToken = default)
    {
        _ = await WaitForTimerAsync(cancellationToken).ConfigureAwait(false);
        Advance(delta);
    }

    /// <summary>
    /// Advances the clock by <paramref name="step"/> once for each timer consumed, until <paramref name="done"/> holds.
    /// </summary>
    /// <remarks>
    /// Every timer is followed by at least one advance made after it was created, so no timer is missed. Re-checks
    /// <paramref name="done"/> while waiting for the next timer so an async continuation that completes after the last
    /// advance returns promptly without needing another timer.
    /// </remarks>
    /// <param name="done">Checked before each wait and while waiting; the loop ends when it returns <see langword="true"/>.</param>
    /// <param name="step">How far each advance moves the clock.</param>
    /// <param name="cancellationToken">Cancels the wait, in addition to the running test's token.</param>
    /// <returns>A task that completes once <paramref name="done"/> holds.</returns>
    /// <exception cref="TimeoutException">Neither <paramref name="done"/> held nor another timer arrived within the limit.</exception>
    public async Task AdvanceUntilAsync(Func<bool> done, TimeSpan step, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(done);

        using var abort = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken,
            cancellationToken
        );

        while (!done())
        {
            abort.Token.ThrowIfCancellationRequested();

            if (!_unconsumed.Reader.TryRead(out _))
            {
                var gotTimer = await _WaitForTimerOrDoneAsync(done, abort.Token).ConfigureAwait(false);

                if (!gotTimer || done())
                {
                    return;
                }
            }

            Advance(step);
            await Task.Yield();
        }
    }

    /// <inheritdoc/>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Argument.IsNotNull(callback);

        var wrapper = new SignalingTimer(this, callback);

        if (dueTime == TimeSpan.Zero)
        {
            wrapper.ArmZeroCallbackGuard();
        }

        // Signaled only after the clock has scheduled the timer, so an advance the signal triggers fires it.
        var inner = base.CreateTimer(wrapper.Callback, state, dueTime, period);
        wrapper.Attach(inner);

        if (dueTime == TimeSpan.Zero)
        {
            wrapper.FlushZeroCallbackGuard();
        }
        else if (dueTime != Timeout.InfiniteTimeSpan)
        {
            _RecordTimer(dueTime);
        }

        return wrapper;
    }

    private async Task<bool> _WaitForTimerOrDoneAsync(Func<bool> done, CancellationToken abortToken)
    {
        using var deadline = new CancellationTokenSource(WaitTimeout);

        while (!done())
        {
            abortToken.ThrowIfCancellationRequested();

            if (_unconsumed.Reader.TryRead(out _))
            {
                return true;
            }

            if (deadline.IsCancellationRequested)
            {
                throw new TimeoutException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Waited {WaitTimeout.TotalSeconds:0.###} s in {nameof(AdvanceUntilAsync)} for the condition to hold or a timer to arrive."
                    )
                );
            }

            using var slice = CancellationTokenSource.CreateLinkedTokenSource(abortToken, deadline.Token);
            slice.CancelAfter(_DonePollInterval);

            try
            {
                _ = await _unconsumed.Reader.ReadAsync(slice.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
                when (!abortToken.IsCancellationRequested && !deadline.IsCancellationRequested)
            {
                // Poll slice expired; loop to re-check done().
            }
            catch (OperationCanceledException e)
                when (deadline.IsCancellationRequested && !abortToken.IsCancellationRequested)
            {
                if (done())
                {
                    return false;
                }

                throw new TimeoutException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Waited {WaitTimeout.TotalSeconds:0.###} s in {nameof(AdvanceUntilAsync)} for the condition to hold or a timer to arrive."
                    ),
                    e
                );
            }
        }

        return false;
    }

    private async Task<TimeSpan> _ReadNextTimerAsync(
        CancellationTokenSource deadline,
        string description,
        CancellationToken cancellationToken
    )
    {
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken,
            cancellationToken
        );
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(abort.Token, deadline.Token);

        try
        {
            return await _unconsumed.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (deadline.IsCancellationRequested && !abort.IsCancellationRequested)
        {
            throw new TimeoutException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Waited {WaitTimeout.TotalSeconds:0.###} s for {description}, which did not arrive."
                ),
                e
            );
        }
    }

    private void _RecordTimer(TimeSpan dueTime)
    {
        List<TaskCompletionSource>? toComplete = null;

        lock (_lock)
        {
            _created.Add(dueTime);
            // Write inside the lock before releasing waiters so creation order matches _created and TryTakeTimer
            // immediately observes the timer when WhenTimerCreated/WhenTimersCreated wakes a caller.
            _unconsumed.Writer.TryWrite(dueTime);

            for (var i = _dueTimeWaiters.Count - 1; i >= 0; i--)
            {
                if (_dueTimeWaiters[i].DueTime == dueTime)
                {
                    toComplete ??= [];
                    toComplete.Add(_dueTimeWaiters[i].Signal);
                    _dueTimeWaiters.RemoveAt(i);
                }
            }

            for (var i = _countWaiters.Count - 1; i >= 0; i--)
            {
                if (_countWaiters[i].Count <= _created.Count)
                {
                    toComplete ??= [];
                    toComplete.Add(_countWaiters[i].Signal);
                    _countWaiters.RemoveAt(i);
                }
            }
        }

        if (toComplete is not null)
        {
            foreach (var signal in toComplete)
            {
                signal.TrySetResult();
            }
        }
    }

    private Task _AddDueTimeWaiter(TimeSpan dueTime)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dueTimeWaiters.Add((dueTime, signal));

        return signal.Task;
    }

    private sealed class SignalingTimer : ITimer
    {
        private readonly TimerSignalingFakeTimeProvider _owner;
        private readonly TimerCallback _innerCallback;
        private ITimer? _inner;
        private int _pendingZeroRecord;

        public SignalingTimer(TimerSignalingFakeTimeProvider owner, TimerCallback innerCallback)
        {
            _owner = owner;
            _innerCallback = innerCallback;
            Callback = _Invoke;
        }

        public TimerCallback Callback { get; }

        public void Attach(ITimer inner) => _inner = inner;

        public void ArmZeroCallbackGuard() => Volatile.Write(ref _pendingZeroRecord, 1);

        public void FlushZeroCallbackGuard()
        {
            if (Interlocked.Exchange(ref _pendingZeroRecord, 0) == 1)
            {
                _owner._RecordTimer(TimeSpan.Zero);
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            var inner = _inner!;

            if (dueTime == TimeSpan.Zero)
            {
                ArmZeroCallbackGuard();

                bool changed;

                try
                {
                    changed = inner.Change(dueTime, period);
                }
                catch
                {
                    Volatile.Write(ref _pendingZeroRecord, 0);
                    throw;
                }

                if (changed)
                {
                    FlushZeroCallbackGuard();
                }
                else
                {
                    Volatile.Write(ref _pendingZeroRecord, 0);
                }

                return changed;
            }

            var updated = inner.Change(dueTime, period);

            if (updated && dueTime != Timeout.InfiniteTimeSpan)
            {
                _owner._RecordTimer(dueTime);
            }

            return updated;
        }

        public void Dispose() => _inner?.Dispose();

        public ValueTask DisposeAsync() => _inner?.DisposeAsync() ?? ValueTask.CompletedTask;

        private void _Invoke(object? state)
        {
            // When FakeTimeProvider fires a TimeSpan.Zero timer synchronously inside CreateTimer/Change, record this
            // timer before invoking the user callback so any nested timer it creates is recorded afterwards.
            if (Interlocked.Exchange(ref _pendingZeroRecord, 0) == 1)
            {
                _owner._RecordTimer(TimeSpan.Zero);
            }

            _innerCallback(state);
        }
    }
}
