// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Retry;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Retry;

/// <summary>The lease a row's insert takes is short, and an attempt may start on it only while most of it is left.</summary>
public sealed class FirstAttemptLeaseTests : TestBase
{
    private readonly FakeTimeProvider _clock = new();

    [Theory]
    [InlineData(30, 300, 30)]
    [InlineData(60, 20, 20)]
    [InlineData(10, 300, 10)]
    public void should_ask_for_the_shorter_of_the_dispatch_grace_and_the_dispatch_timeout(
        int graceSeconds,
        int dispatchTimeoutSeconds,
        int expectedSeconds
    )
    {
        // when
        var lease = FirstAttemptLease.Request(_Policy(graceSeconds, dispatchTimeoutSeconds), _clock);

        // then
        lease.Should().Be(new FirstAttemptLease(_clock.GetTimestamp(), TimeSpan.FromSeconds(expectedSeconds)));
    }

    [Theory]
    [InlineData(9, 300)]
    [InlineData(30, 9)]
    public void should_ask_for_no_lease_when_the_policy_makes_it_too_short_to_renew(
        int graceSeconds,
        int dispatchTimeoutSeconds
    )
    {
        // when
        var lease = FirstAttemptLease.Request(_Policy(graceSeconds, dispatchTimeoutSeconds), _clock);

        // then
        lease.Should().BeNull();
    }

    [Fact]
    public void should_start_the_reserved_attempt_once_while_the_lease_is_fresh()
    {
        // given
        var message = _LeasedMessage();
        _clock.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1));

        // when
        var started = FirstAttemptLease.TryStart(message, _clock);
        var stillHeld = message.FirstAttemptLease;
        var startedAgain = FirstAttemptLease.TryStart(message, _clock);

        // then
        started.Should().BeTrue();
        stillHeld!.Value.HasStarted.Should().BeTrue("the renewal still has to know the lease is the short one");
        startedAgain.Should().BeFalse("a later attempt reserves its own");
    }

    [Fact]
    public void should_not_start_the_attempt_when_a_third_of_the_lease_has_passed()
    {
        // given
        var message = _LeasedMessage();
        _clock.Advance(TimeSpan.FromSeconds(10));

        // when
        var started = FirstAttemptLease.TryStart(message, _clock);

        // then
        started.Should().BeFalse();
        message.FirstAttemptLease.Should().BeNull("the caller extends the lease or takes the row again");
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void should_count_a_coming_wait_against_the_lease(int waitSeconds, bool expected)
    {
        // given
        var lease = new FirstAttemptLease(_clock.GetTimestamp(), TimeSpan.FromSeconds(30));
        _clock.Advance(TimeSpan.FromSeconds(4));

        // when
        var fresh = lease.IsFresh(_clock, TimeSpan.FromSeconds(waitSeconds));

        // then
        fresh.Should().Be(expected);
    }

    private MediumMessage _LeasedMessage()
    {
        return new()
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(new Dictionary<string, string?>(StringComparer.Ordinal), "{}"),
            Content = "{}",
            Lane = MessageLane.Bus,
            FirstAttemptLease = new FirstAttemptLease(_clock.GetTimestamp(), TimeSpan.FromSeconds(30)),
        };
    }

    private static RetryPolicyOptions _Policy(int graceSeconds, int dispatchTimeoutSeconds)
    {
        return new()
        {
            InitialDispatchGrace = TimeSpan.FromSeconds(graceSeconds),
            DispatchTimeout = TimeSpan.FromSeconds(dispatchTimeoutSeconds),
        };
    }
}
