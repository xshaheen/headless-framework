// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Threading.Channels;
using Headless.Settings;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Tests.Fakes;

namespace Tests.Values;

public sealed class SettingsSnapshotHostedServiceTests : TestBase
{
    private readonly TimerCountingTimeProvider _timeProvider = new();

    [Fact]
    public async Task should_start_without_waiting_for_the_first_load()
    {
        // given - a store that does not answer
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new FakeEntry(TimeSpan.FromMinutes(1)) { LoadGate = gate };
        using var sut = new SettingsSnapshotHostedService(
            [entry],
            _timeProvider,
            NullLogger<SettingsSnapshotHostedService>.Instance
        );

        // when
        await sut.StartAsync(AbortToken).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then - the load runs in the background and completes once the store answers
        await entry.WaitForLoadsAsync(1);
        entry.IsLoaded.Should().BeFalse();
        gate.SetResult();
        await TimerCountingTimeProvider.WaitUntilAsync(() => entry.IsLoaded, AbortToken);
        await sut.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_load_every_snapshot_in_the_background()
    {
        // given
        var first = new FakeEntry(TimeSpan.FromMinutes(1));
        var second = new FakeEntry(TimeSpan.FromMinutes(1));
        using var sut = new SettingsSnapshotHostedService(
            [first, second],
            _timeProvider,
            NullLogger<SettingsSnapshotHostedService>.Instance
        );

        // when
        await sut.StartAsync(AbortToken);
        await TimerCountingTimeProvider.WaitUntilAsync(() => first.IsLoaded && second.IsLoaded, AbortToken);
        await sut.StopAsync(AbortToken);

        // then
        first.Loads.Should().Be(1);
        second.Loads.Should().Be(1);
    }

    [Fact]
    public async Task should_retry_a_failed_first_load_with_backoff()
    {
        // given
        var entry = new FakeEntry(TimeSpan.FromMinutes(1)) { FailedLoads = 2 };
        using var sut = new SettingsSnapshotHostedService(
            [entry],
            _timeProvider,
            NullLogger<SettingsSnapshotHostedService>.Instance
        );
        await sut.StartAsync(AbortToken);
        await entry.WaitForLoadsAsync(1);
        await _timeProvider.WaitForTimersAsync(1, AbortToken);

        // when - the first retry waits the initial delay, the second twice that, each jittered by ±10%
        _timeProvider.Advance(SettingsSnapshotHostedService.InitialRetryDelay * 0.85);
        var beforeFirstRetry = entry.Loads;
        _timeProvider.Advance(SettingsSnapshotHostedService.InitialRetryDelay * 0.3);
        await entry.WaitForLoadsAsync(2);
        await _timeProvider.WaitForTimersAsync(2, AbortToken);
        _timeProvider.Advance(SettingsSnapshotHostedService.InitialRetryDelay * 1.75);
        var beforeDoubledDelay = entry.Loads;
        _timeProvider.Advance(SettingsSnapshotHostedService.InitialRetryDelay * 0.5);
        await entry.WaitForLoadsAsync(3);

        // then
        beforeFirstRetry.Should().Be(1);
        beforeDoubledDelay.Should().Be(2);
        await TimerCountingTimeProvider.WaitUntilAsync(() => entry.IsLoaded, AbortToken);
        entry.Backstops.Should().Be(0);
        await sut.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_re_read_after_the_backstop_interval()
    {
        // given
        var entry = new FakeEntry(TimeSpan.FromMinutes(1));
        using var sut = new SettingsSnapshotHostedService(
            [entry],
            _timeProvider,
            NullLogger<SettingsSnapshotHostedService>.Instance
        );
        await sut.StartAsync(AbortToken);
        await _timeProvider.WaitForTimersAsync(1, AbortToken); // ExecuteAsync runs on a background thread

        // when - short of the interval minus its maximum jitter, then past the interval plus it
        _timeProvider.Advance(TimeSpan.FromSeconds(50));
        var beforeInterval = entry.Backstops;
        _timeProvider.Advance(TimeSpan.FromSeconds(20));
        await entry.WaitForBackstopsAsync(1);

        // then
        beforeInterval.Should().Be(0);
        entry.Backstops.Should().Be(1);
        entry.Reasons.Should().OnlyContain(reason => reason == SettingsSnapshotReloadReason.Backstop);
        await sut.StopAsync(AbortToken);
    }

    [Theory]
    [InlineData(-25 * 365)] // longer than Task.Delay accepts
    [InlineData(-1.0 / 24)]
    [InlineData(1.0 / 24)]
    public async Task should_keep_the_backstop_interval_when_the_wall_clock_changes(double shiftInDays)
    {
        // given
        var entry = new FakeEntry(TimeSpan.FromMinutes(1));
        using var sut = new SettingsSnapshotHostedService(
            [entry],
            _timeProvider,
            NullLogger<SettingsSnapshotHostedService>.Instance
        );
        _timeProvider.SetUtcNow(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await sut.StartAsync(AbortToken);
        await _timeProvider.WaitForTimersAsync(1, AbortToken);
        _timeProvider.ShiftWallClock(TimeSpan.FromDays(shiftInDays));

        // when - the first interval ends after the change, then one more interval passes
        _timeProvider.Advance(TimeSpan.FromSeconds(50));
        var beforeInterval = entry.Backstops;
        _timeProvider.Advance(TimeSpan.FromSeconds(20));
        await TimerCountingTimeProvider.WaitUntilAsync(
            () => _timeProvider.TimersCreated >= 2 || sut.ExecuteTask!.IsCompleted,
            AbortToken
        );
        var afterFirstInterval = entry.Backstops;
        _timeProvider.Advance(TimeSpan.FromSeconds(70));
        await TimerCountingTimeProvider.WaitUntilAsync(
            () => _timeProvider.TimersCreated >= 3 || sut.ExecuteTask!.IsCompleted,
            AbortToken
        );

        // then
        sut.ExecuteTask!.IsCompleted.Should().BeFalse();
        beforeInterval.Should().Be(0);
        afterFirstInterval.Should().Be(1);
        entry.Backstops.Should().Be(2);
        await sut.StopAsync(AbortToken);
    }

    [Theory]
    [InlineData(-25 * 365)] // longer than Task.Delay accepts
    [InlineData(-1.0 / 24)]
    public async Task should_re_read_within_the_interval_when_the_provider_timestamp_moves_back(double shiftInDays)
    {
        // given - FakeTimeProvider derives its timestamp from the wall clock, so AdjustTime moves both back
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entry = new FakeEntry(TimeSpan.FromMinutes(1));
        using var sut = new SettingsSnapshotHostedService(
            [entry],
            clock,
            NullLogger<SettingsSnapshotHostedService>.Instance
        );
        await sut.StartAsync(AbortToken);
        await clock.WaitForTimerAsync(AbortToken);
        clock.AdjustTime(clock.GetUtcNow().AddDays(shiftInDays));

        // when
        clock.Advance(TimeSpan.FromSeconds(70));
        await Task.WhenAny(clock.WhenTimersCreated(2), sut.ExecuteTask!).Bounded();
        var afterFirstInterval = entry.Backstops;
        clock.Advance(TimeSpan.FromSeconds(70));
        await Task.WhenAny(clock.WhenTimersCreated(3), sut.ExecuteTask!).Bounded();

        // then - the first interval re-reads on time, and the next one is measured from the moved timestamp
        sut.ExecuteTask!.IsCompleted.Should().BeFalse();
        afterFirstInterval.Should().Be(1);
        entry.Backstops.Should().Be(2);
        await sut.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_yield_when_the_backstop_timer_wakes_less_than_a_millisecond_early()
    {
        // A 2 ms backstop with ±10% jitter is due at 1.8–2.2 ms, so this wake leaves 0.3–0.7 ms.
        var clock = new EarlyWakeTimeProvider(TimeSpan.FromMicroseconds(1_500));
        var entry = new FakeEntry(TimeSpan.FromMilliseconds(2));
        using var sut = new SettingsSnapshotHostedService(
            [entry],
            clock,
            NullLogger<SettingsSnapshotHostedService>.Instance
        );
        await sut.StartAsync(AbortToken);

        try
        {
            clock.Advance(await clock.WaitForTimerAsync(AbortToken));

            var remainingDelay = await clock.WaitForTimerAsync(AbortToken);
            remainingDelay.Should().Be(TimeSpan.FromMilliseconds(1));
            entry.Backstops.Should().Be(0);

            clock.Advance(remainingDelay);
            await clock.WaitForTimerAsync(AbortToken);
            entry.Backstops.Should().Be(1);
        }
        finally
        {
            await sut.StopAsync(AbortToken);
        }

        sut.ExecuteTask.Should().Match<Task>(task => task.IsCompletedSuccessfully);
        entry.Backstops.Should().Be(1);
    }

    [Fact]
    public async Task should_keep_each_snapshot_on_its_own_interval()
    {
        // given
        var fast = new FakeEntry(TimeSpan.FromMinutes(1));
        var slow = new FakeEntry(TimeSpan.FromMinutes(10));
        using var sut = new SettingsSnapshotHostedService(
            [fast, slow],
            _timeProvider,
            NullLogger<SettingsSnapshotHostedService>.Instance
        );
        await sut.StartAsync(AbortToken);
        await _timeProvider.WaitForTimersAsync(1, AbortToken); // ExecuteAsync runs on a background thread

        // when - five steps, each past the fast interval plus its jitter
        for (var i = 1; i <= 5; i++)
        {
            _timeProvider.Advance(TimeSpan.FromSeconds(70));
            await fast.WaitForBackstopsAsync(i);
            await _timeProvider.WaitForTimersAsync(i + 1, AbortToken); // the loop waits again before the next step
        }

        // then
        fast.Backstops.Should().Be(5);
        slow.Backstops.Should().Be(0);
        await sut.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_keep_looping_after_a_failed_re_read()
    {
        // given
        var entry = new FakeEntry(TimeSpan.FromMinutes(1)) { FailFirstBackstop = true };
        using var sut = new SettingsSnapshotHostedService(
            [entry],
            _timeProvider,
            NullLogger<SettingsSnapshotHostedService>.Instance
        );
        await sut.StartAsync(AbortToken);
        await _timeProvider.WaitForTimersAsync(1, AbortToken); // ExecuteAsync runs on a background thread

        // when
        _timeProvider.Advance(TimeSpan.FromSeconds(70));
        await entry.WaitForBackstopsAsync(1);
        await _timeProvider.WaitForTimersAsync(2, AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(70));
        await entry.WaitForBackstopsAsync(2);

        // then
        entry.Backstops.Should().Be(2);
        await sut.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_stop_the_loop_without_throwing()
    {
        // given
        var entry = new FakeEntry(TimeSpan.FromMinutes(1));
        using var sut = new SettingsSnapshotHostedService(
            [entry],
            _timeProvider,
            NullLogger<SettingsSnapshotHostedService>.Instance
        );
        await sut.StartAsync(AbortToken);
        await _timeProvider.WaitForTimersAsync(1, AbortToken); // ExecuteAsync runs on a background thread

        // when
        var act = () => sut.StopAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    private sealed class EarlyWakeTimeProvider(TimeSpan firstWake) : FakeTimeProvider
    {
        private readonly Channel<TimeSpan> _timers = Channel.CreateUnbounded<TimeSpan>();
        private int _clockReads;
        private bool _firstTimer = true;

        public override DateTimeOffset GetUtcNow()
        {
            // A spinning continuation can run inside Advance, so bound clock reads rather than waiting for a timeout.
            if (Interlocked.Increment(ref _clockReads) > 32)
            {
                var exception = new InvalidOperationException(
                    "The snapshot worker kept reading the clock without waiting."
                );
                _timers.Writer.TryComplete(exception);
                throw exception;
            }

            return base.GetUtcNow();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var delay = _firstTimer ? firstWake : dueTime;
            _firstTimer = false;

            var timer = base.CreateTimer(callback, state, delay, period);
            _timers.Writer.TryWrite(delay);

            return timer;
        }

        public ValueTask<TimeSpan> WaitForTimerAsync(CancellationToken cancellationToken) =>
            _timers.Reader.ReadAsync(cancellationToken);
    }

    private sealed class FakeEntry(TimeSpan backstop) : ISettingsSnapshotEntry
    {
        private readonly List<SettingsSnapshotReloadReason> _reasons = [];
        private int _backstops;

        private int _loads;
        private volatile bool _loaded;

        public int Loads => Volatile.Read(ref _loads);

        public int Backstops => Volatile.Read(ref _backstops);

        /// <summary>How many first-load attempts fail before one succeeds.</summary>
        public int FailedLoads { get; init; }

        /// <summary>When set, a load waits on it, so a test can hold the first load open.</summary>
        public TaskCompletionSource? LoadGate { get; init; }

        public bool FailFirstBackstop { get; init; }

        public IReadOnlySet<string> Names { get; } = new HashSet<string>(StringComparer.Ordinal) { "App.Theme" };

        public TimeSpan Backstop { get; } = backstop;

        public bool IsLoaded => _loaded;

        public async Task EnsureLoadedAsync(CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _loads);

            if (LoadGate is not null)
            {
                await LoadGate.Task.WaitAsync(cancellationToken);
            }

            if (attempt <= FailedLoads)
            {
                throw new InvalidOperationException("store down");
            }

            _loaded = true;
        }

        public Task WaitForLoadsAsync(int count) =>
            TimerCountingTimeProvider.WaitUntilAsync(() => Loads >= count, AbortToken);

        public Task ReloadAsync(
            SettingsSnapshotReloadReason reason,
            IReadOnlyCollection<string>? announcedNames,
            CancellationToken cancellationToken
        )
        {
            // Recorded rather than asserted here: the loop catches and logs whatever this throws.
            lock (_reasons)
            {
                _reasons.Add(reason);
            }

            var count = Interlocked.Increment(ref _backstops);

            // The real snapshot logs and swallows its failures; a fault here proves the loop does not depend on that.
            return FailFirstBackstop && count == 1
                ? Task.FromException(new InvalidOperationException("store down"))
                : Task.CompletedTask;
        }

        public IReadOnlyList<SettingsSnapshotReloadReason> Reasons
        {
            get
            {
                lock (_reasons)
                {
                    return [.. _reasons];
                }
            }
        }

        public Task WaitForBackstopsAsync(int count) =>
            TimerCountingTimeProvider.WaitUntilAsync(() => Backstops >= count, AbortToken);
    }
}
