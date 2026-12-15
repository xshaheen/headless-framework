// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Headless.Messaging.Kafka;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class KafkaPartitionPausesTests : TestBase
{
    private static readonly TopicPartition _First = new("orders.created", new Partition(0));
    private static readonly TopicPartition _Second = new("orders.created", new Partition(1));

    private readonly FakeTimeProvider _clock = new();

    [Fact]
    public void should_release_a_hold_only_once_its_delay_has_passed()
    {
        // given
        var pauses = new KafkaPartitionPauses(_clock);
        pauses.HoldForRedelivery(_First, TimeSpan.FromSeconds(2));
        pauses.HoldForRedelivery(_Second, TimeSpan.FromSeconds(8));

        // when
        _clock.Advance(TimeSpan.FromSeconds(2));
        var due = pauses.ReleaseDue();

        // then
        due.Should().Equal(_First);
        pauses.IsHeld(_First).Should().BeFalse();
        pauses.IsHeld(_Second).Should().BeTrue();
        pauses.ReleaseDue().Should().BeEmpty();
    }

    [Fact]
    public void should_restart_the_delay_when_a_held_partition_is_held_again()
    {
        // given
        var pauses = new KafkaPartitionPauses(_clock);
        pauses.HoldForRedelivery(_First, TimeSpan.FromSeconds(2));
        _clock.Advance(TimeSpan.FromSeconds(1));

        // when
        pauses.HoldForRedelivery(_First, TimeSpan.FromSeconds(4));
        _clock.Advance(TimeSpan.FromSeconds(3));

        // then
        pauses.ReleaseDue().Should().BeEmpty();
        _clock.Advance(TimeSpan.FromSeconds(1));
        pauses.ReleaseDue().Should().Equal(_First);
    }

    [Fact]
    public void should_leave_held_partitions_out_of_a_resume()
    {
        // given
        var pauses = new KafkaPartitionPauses(_clock);
        pauses.HoldForRedelivery(_First, TimeSpan.FromSeconds(2));

        // when
        var resumable = pauses.Resumable([_First, _Second]);

        // then
        resumable.Should().Equal(_Second);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void should_resume_nothing_while_a_reason_pauses_the_whole_assignment(bool circuitOpen, bool backpressured)
    {
        // given
        var pauses = new KafkaPartitionPauses(_clock);
        pauses.HoldForRedelivery(_First, TimeSpan.FromSeconds(2));

        if (circuitOpen)
        {
            pauses.OpenCircuit();
        }

        if (backpressured)
        {
            pauses.StartBackpressure();
        }

        // when
        _clock.Advance(TimeSpan.FromSeconds(2));
        var due = pauses.ReleaseDue();

        // then: the hold ended, but the assignment-wide reason still pauses every partition
        due.Should().BeEmpty();
        pauses.IsHeld(_First).Should().BeFalse();
        pauses.IsPaused(_First).Should().BeTrue();
        pauses.IsPaused(_Second).Should().BeTrue();
        pauses.Resumable([_First, _Second]).Should().BeEmpty();
    }

    [Fact]
    public void should_resume_only_once_the_circuit_backpressure_and_redelivery_hold_have_all_ended()
    {
        // given: every reason holds the first partition
        var pauses = new KafkaPartitionPauses(_clock);
        pauses.HoldForRedelivery(_First, TimeSpan.FromSeconds(2));
        pauses.OpenCircuit().Should().BeTrue();
        pauses.StartBackpressure().Should().BeTrue();

        // when: the circuit closes first
        pauses.CloseCircuit().Should().BeTrue();

        // then: backpressure still holds the whole assignment
        pauses.Resumable([_First, _Second]).Should().BeEmpty();

        // when: a handler slot frees
        pauses.EndBackpressure().Should().BeTrue();

        // then: only the partition still waiting out its redelivery delay stays paused
        pauses.Resumable([_First, _Second]).Should().Equal(_Second);
        pauses.IsPaused(_First).Should().BeTrue();
        pauses.IsPaused(_Second).Should().BeFalse();

        // when: the delay passes
        _clock.Advance(TimeSpan.FromSeconds(2));

        // then
        pauses.ReleaseDue().Should().Equal(_First);
        pauses.IsPaused(_First).Should().BeFalse();
    }

    [Fact]
    public void should_report_a_transition_only_once_per_reason()
    {
        // given
        var pauses = new KafkaPartitionPauses(_clock);

        // when, then
        pauses.OpenCircuit().Should().BeTrue();
        pauses.OpenCircuit().Should().BeFalse();
        pauses.StartBackpressure().Should().BeTrue();
        pauses.StartBackpressure().Should().BeFalse();
        pauses.CloseCircuit().Should().BeTrue();
        pauses.CloseCircuit().Should().BeFalse();
        pauses.EndBackpressure().Should().BeTrue();
        pauses.EndBackpressure().Should().BeFalse();
    }

    [Fact]
    public void should_drop_the_hold_of_a_removed_partition()
    {
        // given
        var pauses = new KafkaPartitionPauses(_clock);
        pauses.HoldForRedelivery(_First, TimeSpan.FromSeconds(2));

        // when
        pauses.Remove(_First);

        // then
        pauses.IsHeld(_First).Should().BeFalse();
        _clock.Advance(TimeSpan.FromSeconds(2));
        pauses.ReleaseDue().Should().BeEmpty();
    }
}
