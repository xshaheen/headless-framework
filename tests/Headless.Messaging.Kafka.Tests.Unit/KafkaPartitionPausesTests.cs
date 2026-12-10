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
        var resumable = pauses.Unheld([_First, _Second]);

        // then
        resumable.Should().Equal(_Second);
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
