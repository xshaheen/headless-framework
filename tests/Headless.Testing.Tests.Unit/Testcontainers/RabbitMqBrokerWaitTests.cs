// Copyright (c) Mahmoud Shaheen. All rights reserved.

using DotNet.Testcontainers.Containers;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;

namespace Tests.Testcontainers;

public sealed class RabbitMqBrokerWaitTests : TestBase
{
    [Fact]
    public async Task should_measure_broker_readiness_deadline_monotonically_ignoring_wall_clock_jumps()
    {
        var clock = new IndependentClockTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var calls = 0;
        var container = Substitute.For<IContainer>();
        container
            .ExecAsync(Arg.Any<IList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                calls++;

                if (calls == 1)
                {
                    // Simulate a forward wall-clock jump (for example NTP adjustment) without advancing monotonic time.
                    clock.UtcNow = clock.UtcNow.AddHours(1);
                    return Task.FromResult(new ExecResult(string.Empty, "booting", 1));
                }

                return Task.FromResult(new ExecResult("/", string.Empty, 0));
            });

        await HeadlessRabbitMqFixture.WaitUntilBrokerAnswersAsync(
            container,
            AbortToken,
            timeProvider: clock,
            timeout: TimeSpan.FromMinutes(2),
            pollInterval: TimeSpan.Zero
        );

        calls.Should().Be(2);
    }

    [Fact]
    public async Task should_fail_broker_readiness_once_monotonic_elapsed_time_reaches_timeout()
    {
        var clock = new IndependentClockTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var calls = 0;
        var container = Substitute.For<IContainer>();
        container
            .ExecAsync(Arg.Any<IList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                calls++;
                clock.AdvanceMonotonic(TimeSpan.FromMinutes(1));
                return Task.FromResult(new ExecResult(string.Empty, "still booting", 1));
            });

        var act = () =>
            HeadlessRabbitMqFixture.WaitUntilBrokerAnswersAsync(
                container,
                AbortToken,
                timeProvider: clock,
                timeout: TimeSpan.FromMinutes(2),
                pollInterval: TimeSpan.Zero
            );

        await act.Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("*did not start answering*still booting*");
        calls.Should().Be(2);
    }

    private sealed class IndependentClockTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private long _monotonicTicks;

        public DateTimeOffset UtcNow { get; set; } = start;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => UtcNow;

        public override long GetTimestamp() => _monotonicTicks;

        public void AdvanceMonotonic(TimeSpan delta) => _monotonicTicks += delta.Ticks;
    }
}
