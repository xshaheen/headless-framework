// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests.ConnectionScopedLocks;

public sealed class PollingReleaseSignalTests : TestBase
{
    private static readonly TimeSpan _SafetyGuard = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task should_return_when_polling_fallback_elapses_without_a_signal()
    {
        var timeProvider = new FakeTimeProvider();
        var signal = new PollingReleaseSignal(timeProvider);
        var fallback = TimeSpan.FromSeconds(5);

        var wait = signal.WaitAsync("resource", fallback, AbortToken).AsTask();

        wait.IsCompleted.Should().BeFalse(); // no signal yet, fallback has not elapsed

        timeProvider.Advance(fallback);

        await wait.Bounded(); // completes on the fallback — the correctness floor
        wait.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task should_wake_a_pending_waiter_before_the_fallback_when_published()
    {
        var timeProvider = new FakeTimeProvider();
        var signal = new PollingReleaseSignal(timeProvider);

        // A long fallback means only a real signal — not the clock — can complete this promptly.
        var wait = signal.WaitAsync("resource", TimeSpan.FromMinutes(10), AbortToken).AsTask();

        await signal.PublishAsync("resource", AbortToken);

        await wait.WaitAsync(_SafetyGuard, AbortToken); // completes without advancing the fake clock
        wait.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task should_not_reuse_a_completed_signal_for_a_later_waiter()
    {
        var timeProvider = new FakeTimeProvider();
        var signal = new PollingReleaseSignal(timeProvider);
        var fallback = TimeSpan.FromSeconds(5);
        var first = signal.WaitAsync("resource", TimeSpan.FromMinutes(10), AbortToken).AsTask();

        await signal.PublishAsync("resource", AbortToken);
        await first.Bounded();

        var later = signal.WaitAsync("resource", fallback, AbortToken).AsTask();

        later.IsCompleted.Should().BeFalse();

        timeProvider.Advance(fallback);
        await later.Bounded();

        later.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task should_not_deadlock_when_a_signal_precedes_the_wait()
    {
        var timeProvider = new FakeTimeProvider();
        var signal = new PollingReleaseSignal(timeProvider);
        var fallback = TimeSpan.FromSeconds(5);

        // Publish with no registered waiter is absorbed; the later wait must still fall back to polling.
        await signal.PublishAsync("resource", AbortToken);

        var wait = signal.WaitAsync("resource", fallback, AbortToken).AsTask();

        wait.IsCompleted.Should().BeFalse(); // the earlier publish was absorbed, not retained

        timeProvider.Advance(fallback);

        await wait.Bounded(); // completes on the fallback rather than hanging
        wait.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task should_throw_when_the_wait_is_cancelled()
    {
        var timeProvider = new FakeTimeProvider();
        var signal = new PollingReleaseSignal(timeProvider);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        var wait = signal.WaitAsync("resource", TimeSpan.FromMinutes(10), cts.Token).AsTask();

        await cts.CancelAsync();

        var act = async () => await wait.Bounded();
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_throw_when_caller_token_is_cancelled_concurrently_with_publish()
    {
        // given
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var cancelInvoked = false;
        var timeProvider = new CancelOnTimerDisposeTimeProvider(() =>
        {
            cancelInvoked = true;
            cts.Cancel();
        });
        var signal = new PollingReleaseSignal(timeProvider);

        var wait = signal.WaitAsync("resource", TimeSpan.FromMinutes(10), cts.Token).AsTask();

        // when — signal wins WaitAsync's race; cancelling the fallback delay disposes its timer before
        // WaitAsync checks cancellationToken.ThrowIfCancellationRequested(), avoiding a thread-pool race.
        await signal.PublishAsync("resource", AbortToken);

        // then
        var act = async () => await wait.Bounded();
        await act.Should().ThrowAsync<OperationCanceledException>();
        cancelInvoked.Should().BeTrue();
    }

    // create-timer: cancels the caller token on fallback timer disposal so cancellation runs after the signal wins the race
    private sealed class CancelOnTimerDisposeTimeProvider(Action onTimerDispose) : TimeProvider
    {
        private readonly FakeTimeProvider _inner = new();

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override TimeZoneInfo LocalTimeZone => _inner.LocalTimeZone;

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            return new InterceptingTimer(_inner.CreateTimer(callback, state, dueTime, period), onTimerDispose);
        }

        private sealed class InterceptingTimer(ITimer inner, Action onDispose) : ITimer
        {
            private int _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                inner.Dispose();
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    onDispose();
                }
            }

            public async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync().ConfigureAwait(false);
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    onDispose();
                }
            }
        }
    }
}
