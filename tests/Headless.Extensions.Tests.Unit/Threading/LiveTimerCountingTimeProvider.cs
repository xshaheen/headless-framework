// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Time.Testing;

namespace Tests.Threading;

/// <summary>
/// A fake clock that counts the timers its callers have not disposed yet, so a test can prove that a wait which ended
/// early left no timer behind.
/// </summary>
// create-timer: counts live timers, which the shared TimerSignalingFakeTimeProvider does not expose
internal sealed class LiveTimerCountingTimeProvider : FakeTimeProvider
{
    private int _created;
    private int _live;

    public int TimersCreated => Volatile.Read(ref _created);

    public int LiveTimers => Volatile.Read(ref _live);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Interlocked.Increment(ref _created);
        Interlocked.Increment(ref _live);

        return new CountedTimer(this, base.CreateTimer(callback, state, dueTime, period));
    }

    private sealed class CountedTimer(LiveTimerCountingTimeProvider owner, ITimer inner) : ITimer
    {
        private int _disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

        public void Dispose()
        {
            _MarkDisposed();
            inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            _MarkDisposed();

            return inner.DisposeAsync();
        }

        private void _MarkDisposed()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner._live);
            }
        }
    }
}
