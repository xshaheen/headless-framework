// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Simulation;

namespace Tests;

/// <summary>
/// The step driver against a distributed-lock lease monitor. The monitor renews on a thread-pool continuation after its
/// cadence fires, and arms its next cadence on that thread, while its loss deadline fires inline on the thread that
/// advances the clock, so a driver that steps on while that continuation waits for a thread reports a held lease lost
/// that the real clock would have kept.
/// </summary>
public sealed class LeaseRenewalStepTests : TestBase
{
    private static readonly TimeSpan _Lease = TimeSpan.FromSeconds(30);

    // A 30-second lease is renewed every 10 seconds and declared lost 27 seconds after its last renewal was sent, so an
    // advance longer than the 17 seconds between the two reaches the deadline before any renewal it releases can land.
    private static readonly TimeSpan _FirstRenewal = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _PastRenewalWindow = TimeSpan.FromSeconds(45);

    [Fact]
    public async Task should_hold_the_clock_while_a_lease_renewal_is_owed()
    {
        // given: a 30-second auto-extended lease on the host's clock, whose monitor wakes late, as it does when the
        // continuations of the code stepping the clock keep its thread busy
        await using var host = await PipelineHosts.StartAsync(new PipelineProbe(), AbortToken);
        var clock = new LateClock(host.Clock);
        await using var locks = _Locks(clock);
        var start = host.Clock.GetUtcNow();
        var mark = host.Clock.WaitMark;
        await using var lease = await _AcquireAsync(locks);

        // The monitor arms its cadence on its own task; wait for it, so its first renewal falls due at 10 seconds.
        await host.WhenWaitArmedAsync(mark, due => due == _FirstRenewal, AbortToken);
        clock.HoldWakes();
        await host.RunForAsync(_FirstRenewal, AbortToken);

        // when: the cadence fired on the last step, and its renewal is still queued. Retry pickup is parked, so a driver
        // that does not wait for the renewal advances before this call returns.
        var step = host.RunRetryPickupAsync(PipelineHosts.PollInterval, AbortToken);

        // then: the clock stays put until the renewal runs, and the lease outlives the step
        host.Clock.GetUtcNow().Should().Be(start + _FirstRenewal, "the clock must not move while a renewal is owed");
        clock.ReleaseWakes();
        await host.WithinBoundAsync(step, AbortToken);
        lease!.IsLost.Should().BeFalse();
        lease.RenewalCount.Should().Be(1);
    }

    [Fact]
    public async Task should_hold_the_clock_until_a_new_lease_has_scheduled_its_first_renewal()
    {
        // given: a 30-second auto-extended lease whose monitor arms its first cadence late, as its loop does when it
        // starts on a busy thread pool, so a clock that moved first would push that renewal past the loss deadline
        await using var host = await PipelineHosts.StartAsync(new PipelineProbe(), AbortToken);
        var clock = new LateClock(host.Clock);
        await using var locks = _Locks(clock);
        var start = host.Clock.GetUtcNow();
        clock.HoldArms();
        await using var lease = await _AcquireAsync(locks);

        // when: a step starts with no renewal scheduled yet
        var step = host.RunRetryPickupAsync(PipelineHosts.PollInterval, AbortToken);

        // then: the clock stays put until the monitor arms its cadence, and the lease is renewed on time
        host.Clock.GetUtcNow()
            .Should()
            .Be(start, "the clock must not move before the lease's next renewal is scheduled");
        clock.ReleaseArms();
        await host.WithinBoundAsync(step, AbortToken);
        await host.RunForAsync(_Lease, AbortToken);
        lease!.IsLost.Should().BeFalse();
        lease.RenewalCount.Should().BePositive();
    }

    [Fact]
    public async Task should_hold_the_clock_for_a_lease_whose_first_renewal_is_unscheduled_while_another_lease_has_one()
    {
        // given: two 30-second auto-extended leases on one clock. The first one's monitor arms its first cadence late;
        // the second one's arms on time, after the first lease's loss deadline was set and due before it, so a driver
        // that takes any lease's cadence for any other's sees both leases scheduled.
        await using var host = await PipelineHosts.StartAsync(new PipelineProbe(), AbortToken);
        var lateClock = new LateClock(host.Clock);
        await using var lateLocks = _Locks(lateClock);
        await using var onTimeLocks = _Locks(host.Clock);
        var start = host.Clock.GetUtcNow();
        lateClock.HoldArms();
        await using var lateLease = await _AcquireAsync(lateLocks, "tests.step-driver.late-lease");
        var mark = host.Clock.WaitMark;
        await using var onTimeLease = await _AcquireAsync(onTimeLocks, "tests.step-driver.on-time-lease");
        await host.WhenWaitArmedAsync(mark, due => due == _FirstRenewal, AbortToken);

        // when: a step starts with the first lease's renewal still unscheduled
        var step = host.RunRetryPickupAsync(PipelineHosts.PollInterval, AbortToken);

        // then: the other lease's cadence does not stand in for it, and both leases outlive the run
        host.Clock.GetUtcNow()
            .Should()
            .Be(start, "the clock must not move before every lease's own next renewal is scheduled");
        lateClock.ReleaseArms();
        await host.WithinBoundAsync(step, AbortToken);
        await host.RunForAsync(_Lease, AbortToken);
        lateLease!.IsLost.Should().BeFalse();
        onTimeLease!.IsLost.Should().BeFalse();
        lateLease.RenewalCount.Should().BePositive();
        onTimeLease.RenewalCount.Should().BePositive();
    }

    [Fact]
    public async Task should_keep_a_lease_through_one_advance_longer_than_its_renewal_window()
    {
        // given: a 30-second auto-extended lease on the host's clock, its first renewal scheduled
        await using var host = await PipelineHosts.StartAsync(new PipelineProbe(), AbortToken);
        await using var locks = _Locks(host.Clock);
        var start = host.Clock.GetUtcNow();
        var mark = host.Clock.WaitMark;
        await using var lease = await _AcquireAsync(locks);
        await host.WhenWaitArmedAsync(mark, due => due == _FirstRenewal, AbortToken);

        // when: one step moves the clock past the loss deadline, which only a renewal that same step releases can move
        await host.RunRetryPickupAsync(_PastRenewalWindow, AbortToken);

        // then: the whole step ran, and the lease survived it
        host.Clock.GetUtcNow().Should().Be(start + _PastRenewalWindow);
        lease!.IsLost.Should().BeFalse();
        lease.RenewalCount.Should().BePositive();
    }

    private static ServiceProvider _Locks(TimeProvider clock) =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton(clock)
            .AddHeadlessDistributedLocks(static setup => setup.UseInMemory())
            .BuildServiceProvider();

    private static async Task<IDistributedLease?> _AcquireAsync(
        ServiceProvider locks,
        string resource = "tests.step-driver.lease"
    )
    {
        var lease = await locks
            .GetRequiredService<IDistributedLock>()
            .TryAcquireAsync(
                resource,
                new DistributedLockAcquireOptions
                {
                    TimeUntilExpires = _Lease,
                    Monitoring = LockMonitoringMode.AutoExtend,
                },
                AbortToken
            );
        lease.Should().NotBeNull();

        return lease;
    }

    /// <summary>
    /// Forwards to the simulation clock, but can hold the timers a lease monitor waits for its cadence on: <see cref="HoldWakes"/> keeps each one's callback until <see cref="ReleaseWakes"/>, so the monitor wakes late
    /// while its loss deadline, a plain timer, still fires on time; <see cref="HoldArms"/> keeps each new one unarmed
    /// until <see cref="ReleaseArms"/>, so the monitor schedules its renewal late.
    /// </summary>
    // create-timer: holds wakes and arms back on the simulation clock
    private sealed class LateClock(SimulationClock clock) : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<Action> _heldWakes = [];
        private readonly List<LateTimer> _heldArms = [];
        private bool _holdingWakes;
        private bool _holdingArms;

        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public override long GetTimestamp() => clock.GetTimestamp();

        public override long TimestampFrequency => clock.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => clock.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (!string.Equals(state?.GetType().FullName, PipelineHosts.LeaseCadenceState, StringComparison.Ordinal))
            {
                return clock.CreateTimer(callback, state, dueTime, period);
            }

            void wake(object? wakeState)
            {
                lock (_gate)
                {
                    if (_holdingWakes)
                    {
                        _heldWakes.Add(() => callback(wakeState));
                        return;
                    }
                }

                callback(wakeState);
            }

            lock (_gate)
            {
                if (_holdingArms)
                {
                    var held = new LateTimer(clock, wake, state, dueTime, period);
                    _heldArms.Add(held);
                    return held;
                }
            }

            return clock.CreateTimer(wake, state, dueTime, period);
        }

        public void HoldWakes()
        {
            lock (_gate)
            {
                _holdingWakes = true;
            }
        }

        public void ReleaseWakes()
        {
            List<Action> held;
            lock (_gate)
            {
                _holdingWakes = false;
                held = [.. _heldWakes];
                _heldWakes.Clear();
            }

            foreach (var wake in held)
            {
                wake();
            }
        }

        public void HoldArms()
        {
            lock (_gate)
            {
                _holdingArms = true;
            }
        }

        public void ReleaseArms()
        {
            List<LateTimer> held;
            lock (_gate)
            {
                _holdingArms = false;
                held = [.. _heldArms];
                _heldArms.Clear();
            }

            foreach (var timer in held)
            {
                timer.Arm();
            }
        }
    }

    /// <summary>A timer that exists but is armed on the simulation clock only once <see cref="Arm"/> runs.</summary>
    private sealed class LateTimer(
        SimulationClock clock,
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    ) : ITimer
    {
        private readonly Lock _gate = new();
        private ITimer? _armed;
        private TimeSpan _dueTime = dueTime;
        private TimeSpan _period = period;
        private bool _disposed;

        public void Arm()
        {
            lock (_gate)
            {
                if (!_disposed && _armed is null)
                {
                    _armed = clock.CreateTimer(callback, state, _dueTime, _period);
                }
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                if (_armed is not null)
                {
                    return _armed.Change(dueTime, period);
                }

                _dueTime = dueTime;
                _period = period;
                return true;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _armed?.Dispose();
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
