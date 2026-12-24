// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Threading.Channels;
using Headless.Checks;
using Microsoft.Extensions.Time.Testing;

namespace Headless.Testing;

/// <summary>
/// A <see cref="FakeTimeProvider"/> that reports every timer created against it, so a test moves time only after the
/// timer it means to fire exists.
/// </summary>
/// <remarks>
/// <para>
/// Code that waits on the clock (<c>Task.Delay(delay, timeProvider)</c>, a <see cref="PeriodicTimer"/>, a
/// <c>CancelAfter</c>) creates its timer on its own schedule. An advance that lands before the timer exists is lost:
/// the timer is then due at the advanced "now" plus its delay, with nothing left to move the clock. Each signal here
/// is raised only after the clock has scheduled the timer, so an advance the signal triggers fires it.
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
[PublicAPI]
public sealed class TimerSignalingFakeTimeProvider : FakeTimeProvider
{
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

    /// <summary>The number of timers created against this clock so far.</summary>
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
    public Task<TimeSpan> WaitForTimerAsync(CancellationToken cancellationToken = default)
    {
        return _unconsumed.Reader.ReadAsync(cancellationToken).Bounded();
    }

    /// <summary>
    /// Consumes timers in creation order until one due in <paramref name="dueTime"/> is found, skipping the others.
    /// </summary>
    /// <param name="dueTime">The due time the timer was created with.</param>
    /// <param name="cancellationToken">Cancels the wait, in addition to the running test's token.</param>
    /// <returns>A task that completes once the matching timer is consumed.</returns>
    /// <exception cref="TimeoutException">A wait for the next timer exceeded the limit.</exception>
    public async Task WaitForTimerAsync(TimeSpan dueTime, CancellationToken cancellationToken = default)
    {
        while (await WaitForTimerAsync(cancellationToken).ConfigureAwait(false) != dueTime) { }
    }

    /// <summary>
    /// Consumes timers in creation order until one whose due time satisfies <paramref name="match"/> is found,
    /// skipping the others, and returns its due time.
    /// </summary>
    /// <param name="match">Tells the timer the test waits for from the others, by due time.</param>
    /// <param name="cancellationToken">Cancels the wait, in addition to the running test's token.</param>
    /// <returns>The due time of the matching timer.</returns>
    /// <exception cref="TimeoutException">A wait for the next timer exceeded the limit.</exception>
    public async Task<TimeSpan> WaitForTimerAsync(
        Func<TimeSpan, bool> match,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(match);

        while (true)
        {
            var dueTime = await WaitForTimerAsync(cancellationToken).ConfigureAwait(false);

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
    /// Every timer is followed by at least one advance made after it was created, so no timer is missed. The code
    /// under test must keep creating timers until <paramref name="done"/> holds; a timer that never arrives fails the
    /// test instead of hanging it.
    /// </remarks>
    /// <param name="done">Checked before each wait; the loop ends when it returns <see langword="true"/>.</param>
    /// <param name="step">How far each advance moves the clock.</param>
    /// <param name="cancellationToken">Cancels the wait, in addition to the running test's token.</param>
    /// <returns>A task that completes once <paramref name="done"/> holds.</returns>
    /// <exception cref="TimeoutException">A wait for the next timer exceeded the limit.</exception>
    public async Task AdvanceUntilAsync(Func<bool> done, TimeSpan step, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(done);

        while (!done())
        {
            _ = await WaitForTimerAsync(cancellationToken).ConfigureAwait(false);
            Advance(step);
        }
    }

    /// <inheritdoc/>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        // Signaled only after the clock has scheduled the timer, so an advance the signal triggers fires it.
        var timer = base.CreateTimer(callback, state, dueTime, period);

        lock (_lock)
        {
            _created.Add(dueTime);

            for (var i = _dueTimeWaiters.Count - 1; i >= 0; i--)
            {
                if (_dueTimeWaiters[i].DueTime == dueTime)
                {
                    _dueTimeWaiters[i].Signal.TrySetResult();
                    _dueTimeWaiters.RemoveAt(i);
                }
            }

            for (var i = _countWaiters.Count - 1; i >= 0; i--)
            {
                if (_countWaiters[i].Count <= _created.Count)
                {
                    _countWaiters[i].Signal.TrySetResult();
                    _countWaiters.RemoveAt(i);
                }
            }
        }

        _unconsumed.Writer.TryWrite(dueTime);

        return timer;
    }

    private Task _AddDueTimeWaiter(TimeSpan dueTime)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dueTimeWaiters.Add((dueTime, signal));

        return signal.Task;
    }
}
