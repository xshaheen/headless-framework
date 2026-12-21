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
    private Action<TimeSpan, DateTimeOffset>? _onTimerCreated;

    internal void AttachTimerObserver(Action<TimeSpan, DateTimeOffset> observer) => _onTimerCreated = observer;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);

        if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
        {
            _onTimerCreated?.Invoke(dueTime, GetUtcNow() + dueTime);
        }

        return timer;
    }
}
