// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Simulation;

namespace Tests;

/// <summary>
/// The step driver against a distributed-lock lease monitor. The monitor renews on a thread-pool continuation after its
/// cadence fires, while its loss deadline fires inline on the thread that advances the clock, so a driver that steps
/// on while that continuation waits for a thread reports a held lease lost that the real clock would have kept.
/// </summary>
public sealed class LeaseRenewalStepTests : TestBase
{
    private static readonly TimeSpan _Lease = TimeSpan.FromSeconds(30);

    // A 30-second lease is renewed every 10 seconds and declared lost 27 seconds after its last renewal was sent.
    private static readonly TimeSpan _FirstRenewal = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _BeforeLossDeadline = TimeSpan.FromSeconds(26);

    [Fact]
    public async Task should_hold_the_clock_before_a_lease_loss_deadline_until_the_owed_renewal_runs()
    {
        // given: a 30-second auto-extended lease on the host's clock, whose monitor wakes late, as it does when the
        // continuations of the code stepping the clock keep its thread busy
        await using var host = await PipelineHosts.StartAsync(new PipelineProbe(), AbortToken);
        var clock = new LateWakeClock(host.Clock);
        await using var locks = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(clock)
            .AddHeadlessDistributedLocks(static setup => setup.UseInMemory())
            .BuildServiceProvider();
        var start = host.Clock.GetUtcNow();
        var mark = host.Clock.WaitMark;

        await using var lease = await locks
            .GetRequiredService<IDistributedLock>()
            .TryAcquireAsync(
                "tests.step-driver.lease",
                new DistributedLockAcquireOptions
                {
                    TimeUntilExpires = _Lease,
                    Monitoring = LockMonitoringMode.AutoExtend,
                },
                AbortToken
            );
        lease.Should().NotBeNull();

        // The monitor arms its cadence on its own task; wait for it, so its first renewal falls due at 10 seconds.
        await host.WhenWaitArmedAsync(mark, due => due == _FirstRenewal, AbortToken);
        clock.HoldWakes();
        await host.RunForAsync(_BeforeLossDeadline, AbortToken);

        // when: the next step would reach the loss deadline, with the renewal owed since 10 seconds still queued.
        // Retry pickup is parked, so a driver that does not wait for the renewal advances before this call returns.
        var step = host.RunRetryPickupAsync(PipelineHosts.PollInterval, AbortToken);

        // then: the clock stays put until the renewal runs, and the lease outlives the step
        host.Clock.GetUtcNow()
            .Should()
            .Be(start + _BeforeLossDeadline, "the step must not reach the loss deadline while its renewal is owed");
        clock.ReleaseWakes();
        await host.WithinBoundAsync(step, AbortToken);
        lease!.IsLost.Should().BeFalse();
        lease.RenewalCount.Should().Be(1);
    }

    /// <summary>
    /// Forwards to the simulation clock, but while <see cref="HoldWakes"/> is in force it keeps each cancellation-token
    /// timer's callback until <see cref="ReleaseWakes"/>. A lease monitor waits for its cadence on such a timer, so its
    /// wake-up lands late while its loss deadline, a plain timer, still fires on time.
    /// </summary>
    private sealed class LateWakeClock(SimulationClock clock) : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<Action> _held = [];
        private bool _holding;

        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public override long GetTimestamp() => clock.GetTimestamp();

        public override long TimestampFrequency => clock.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => clock.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (state is not CancellationTokenSource)
            {
                return clock.CreateTimer(callback, state, dueTime, period);
            }

            return clock.CreateTimer(
                wake =>
                {
                    lock (_gate)
                    {
                        if (_holding)
                        {
                            _held.Add(() => callback(wake));
                            return;
                        }
                    }

                    callback(wake);
                },
                state,
                dueTime,
                period
            );
        }

        public void HoldWakes()
        {
            lock (_gate)
            {
                _holding = true;
            }
        }

        public void ReleaseWakes()
        {
            List<Action> held;
            lock (_gate)
            {
                _holding = false;
                held = [.. _held];
                _held.Clear();
            }

            foreach (var wake in held)
            {
                wake();
            }
        }
    }
}
