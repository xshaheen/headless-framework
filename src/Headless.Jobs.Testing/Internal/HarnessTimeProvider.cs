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
            lock (_lock)
            {
                _registration = registration;

                if (_disposed || _pendingRemoval)
                {
                    _pendingRemoval = false;
                    _pendingWakeAt = null;
                    registration.Remove();
                }
                else if (_pendingWakeAt is { } wakeAt)
                {
                    _pendingWakeAt = null;
                    registration.UpdateWakeAt(wakeAt);
                }
            }
        }

        public void NotifyFired()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _generation++;

                if (_period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan)
                {
                    var nextWakeAt = clock.GetUtcNow() + _period;
                    if (_registration is { } registration)
                    {
                        registration.UpdateWakeAt(nextWakeAt);
                    }
                    else
                    {
                        _pendingWakeAt = nextWakeAt;
                        _pendingRemoval = false;
                    }
                }
                else if (_registration is { } registration)
                {
                    registration.Remove();
                }
                else
                {
                    _pendingRemoval = true;
                    _pendingWakeAt = null;
                }
            }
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

            if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
            {
                var nextWakeAt = clock.GetUtcNow() + dueTime;
                lock (_lock)
                {
                    if (!_disposed && _generation == generation)
                    {
                        if (_registration is { } registration)
                        {
                            registration.UpdateWakeAt(nextWakeAt);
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
                            registration.Remove();
                        }
                        else
                        {
                            _pendingRemoval = true;
                            _pendingWakeAt = null;
                        }
                    }
                }
            }

            return true;
        }

        public void Dispose()
        {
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
                _registration?.Remove();
            }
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
