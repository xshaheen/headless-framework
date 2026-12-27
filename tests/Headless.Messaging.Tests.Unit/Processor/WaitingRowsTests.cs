// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Messaging.Retry;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests.Processor;

public sealed class WaitingRowsTests : TestBase
{
    [Fact]
    public async Task should_not_overflow_passes_per_renewal_under_extreme_valid_retry_policy()
    {
        // given: valid RetryPolicyOptions where renewalInterval.Ticks / _tick.Ticks exceeds int.MaxValue
        // InitialDispatchGrace = 4 ticks -> _tick = 1 tick; DispatchTimeout = 1h -> renewalInterval = 20m = 12_000_000_000 ticks.
        var policy = new RetryPolicyOptions
        {
            InitialDispatchGrace = TimeSpan.FromTicks(4),
            DispatchTimeout = TimeSpan.FromHours(1),
        };
        var validator = new RetryPolicyOptionsValidator();
        validator.Validate(policy).IsValid.Should().BeTrue();

        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var renewCalls = 0;
        var waitingRows = new WaitingRows(
            defer: static (_, _, _) => ValueTask.FromResult(true),
            renew: (_, _, _) =>
            {
                Interlocked.Increment(ref renewCalls);
                return ValueTask.FromResult(true);
            },
            policy: policy,
            clock: clock,
            backoffClock: clock,
            logger: NullLogger.Instance
        );

        var message = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(new Dictionary<string, string?>(StringComparer.Ordinal), null),
            Content = "{}",
            Lane = MessageLane.Queue,
            Lease = new RowLeaseSnapshot(
                Generation: 1,
                State: RowLeaseState.Active,
                ExpiresAt: clock.GetUtcNow().AddHours(1),
                Holder: "node-a",
                TakeoverCount: 0
            ),
        };

        var row = new WaitingRow(message);
        try
        {
            // when: add the claimed row; PassesUntilHold starts at half of _passesPerRenewal (~6_000_000_000 passes)
            waitingRows.Add(row);
        }
        finally
        {
            await waitingRows.StopAsync().Bounded();
        }

        // then: PassesUntilHold did not overflow to negative/1 and no immediate renewal ran
        row.PassesUntilHold.Should().BeGreaterThan(1_000_000_000);
        Volatile.Read(ref renewCalls).Should().Be(0);
    }
}
