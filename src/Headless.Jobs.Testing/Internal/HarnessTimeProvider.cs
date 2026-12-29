// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Time.Testing;

namespace Headless.Jobs.Testing.Internal;

/// <summary>
/// <see cref="FakeTimeProvider"/> wrapper that notifies the harness lifecycle hook only after
/// <see cref="FakeTimeProvider.CreateTimer"/> has actually registered a retry timer, eliminating the window between
/// Polly's <c>OnRetry</c> callback and timer arming.
/// </summary>
internal sealed class HarnessTimeProvider(DateTimeOffset startDateTime) : FakeTimeProvider(startDateTime)
{
    private Func<TimeSpan, DateTimeOffset, Action?>? _onTimerCreated;

    internal void AttachTimerObserver(Func<TimeSpan, DateTimeOffset, Action?> observer) => _onTimerCreated = observer;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime <= TimeSpan.Zero || dueTime == Timeout.InfiniteTimeSpan || _onTimerCreated is null)
        {
            return base.CreateTimer(callback, state, dueTime, period);
        }

        Action? onFinished = null;

        void wrappedCallback(object? s)
        {
            onFinished?.Invoke();
            callback(s);
        }

        var timer = base.CreateTimer(wrappedCallback, state, dueTime, period);
        var cleanup = _onTimerCreated.Invoke(dueTime, GetUtcNow() + dueTime);
        if (cleanup is null)
        {
            return timer;
        }

        var tracked = new TrackedTimer(timer, cleanup);
        onFinished = tracked.NotifyFired;
        return tracked;
    }

    private sealed class TrackedTimer(ITimer inner, Action onFinished) : ITimer
    {
        private int _completed;

        public void NotifyFired()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
            {
                onFinished();
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

        public void Dispose()
        {
            NotifyFired();
            inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            NotifyFired();
            return inner.DisposeAsync();
        }
    }
}
