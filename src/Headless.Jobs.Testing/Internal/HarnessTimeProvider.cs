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
    internal readonly record struct HandlerTimerRegistration(Action Remove, Action<DateTimeOffset> UpdateWakeAt);

    private Func<TimeSpan, DateTimeOffset, HandlerTimerRegistration?>? _onTimerCreated;

    internal void AttachTimerObserver(Func<TimeSpan, DateTimeOffset, HandlerTimerRegistration?> observer) =>
        _onTimerCreated = observer;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime <= TimeSpan.Zero || dueTime == Timeout.InfiniteTimeSpan || _onTimerCreated is null)
        {
            return base.CreateTimer(callback, state, dueTime, period);
        }

        // Create the state holder before arming or publishing the timer so a callback that fires immediately after
        // _onTimerCreated wakes the test thread still records its completion and applies it on Attach.
        var registrationState = new TrackedTimerState(this, period);

        void wrappedCallback(object? s)
        {
            registrationState.NotifyFired();
            callback(s);
        }

        var timer = base.CreateTimer(wrappedCallback, state, dueTime, period);
        var registration = _onTimerCreated.Invoke(dueTime, GetUtcNow() + dueTime);
        if (registration is null)
        {
            return timer;
        }

        registrationState.Attach(registration.Value);
        return new TrackedTimer(timer, registrationState);
    }

    private sealed class TrackedTimerState(HarnessTimeProvider clock, TimeSpan period)
    {
        private readonly Lock _lock = new();
        private HandlerTimerRegistration? _registration;
        private TimeSpan _period = period;
        private bool _disposed;
        private long _generation;
        private bool _pendingRemoval;
        private DateTimeOffset? _pendingWakeAt;

        public void Attach(HandlerTimerRegistration registration)
        {
            Action? remove = null;
            Action<DateTimeOffset>? update = null;
            DateTimeOffset nextWakeAt = default;

            lock (_lock)
            {
                _registration = registration;

                if (_disposed || _pendingRemoval)
                {
                    _pendingRemoval = false;
                    _pendingWakeAt = null;
                    remove = registration.Remove;
                }
                else if (_pendingWakeAt is { } wakeAt)
                {
                    _pendingWakeAt = null;
                    update = registration.UpdateWakeAt;
                    nextWakeAt = wakeAt;
                }
            }

            remove?.Invoke();
            update?.Invoke(nextWakeAt);
        }

        public void NotifyFired()
        {
            Action? remove = null;
            Action<DateTimeOffset>? update = null;
            DateTimeOffset nextWakeAt = default;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _generation++;

                if (_period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan)
                {
                    nextWakeAt = clock.GetUtcNow() + _period;
                    if (_registration is { } registration)
                    {
                        update = registration.UpdateWakeAt;
                    }
                    else
                    {
                        _pendingWakeAt = nextWakeAt;
                        _pendingRemoval = false;
                    }
                }
                else if (_registration is { } registration)
                {
                    remove = registration.Remove;
                }
                else
                {
                    _pendingRemoval = true;
                    _pendingWakeAt = null;
                }
            }

            remove?.Invoke();
            update?.Invoke(nextWakeAt);
        }

        public bool Change(ITimer inner, TimeSpan dueTime, TimeSpan newPeriod)
        {
            long generation;
            lock (_lock)
            {
                if (_disposed)
                {
                    return false;
                }

                _period = newPeriod;
                generation = ++_generation;
            }

            if (!inner.Change(dueTime, newPeriod))
            {
                return false;
            }

            Action? remove = null;
            Action<DateTimeOffset>? update = null;
            DateTimeOffset nextWakeAt = default;

            if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
            {
                nextWakeAt = clock.GetUtcNow() + dueTime;
                lock (_lock)
                {
                    if (!_disposed && _generation == generation)
                    {
                        if (_registration is { } registration)
                        {
                            update = registration.UpdateWakeAt;
                        }
                        else
                        {
                            _pendingWakeAt = nextWakeAt;
                            _pendingRemoval = false;
                        }
                    }
                }
            }
            else
            {
                lock (_lock)
                {
                    if (_generation == generation)
                    {
                        if (_registration is { } registration)
                        {
                            remove = registration.Remove;
                        }
                        else
                        {
                            _pendingRemoval = true;
                            _pendingWakeAt = null;
                        }
                    }
                }
            }

            remove?.Invoke();
            update?.Invoke(nextWakeAt);
            return true;
        }

        public void Dispose()
        {
            Action? remove;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _generation++;
                _pendingRemoval = false;
                _pendingWakeAt = null;
                remove = _registration?.Remove;
            }

            remove?.Invoke();
        }
    }

    private sealed class TrackedTimer(ITimer inner, TrackedTimerState state) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => state.Change(inner, dueTime, period);

        public void Dispose()
        {
            state.Dispose();
            inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            state.Dispose();
            return inner.DisposeAsync();
        }
    }
}
