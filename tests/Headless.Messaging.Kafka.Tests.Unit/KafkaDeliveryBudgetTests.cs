// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Headless.Messaging.Kafka;
using Headless.Testing.Tests;

namespace Tests;

public sealed class KafkaDeliveryBudgetTests : TestBase
{
    private static readonly TopicPartition _First = new("orders.created", new Partition(0));
    private static readonly TopicPartition _Second = new("orders.created", new Partition(1));

    [Fact]
    public void should_count_failures_per_partition_and_offset()
    {
        // given
        var budget = new KafkaDeliveryBudget();

        // when
        budget.RecordFailure(_First, 5);
        budget.RecordFailure(_First, 5);
        budget.RecordFailure(_First, 6);

        // then
        budget.RecordFailure(_First, 5).Should().Be(3);
        budget.RecordFailure(_First, 6).Should().Be(2);
        budget.RecordFailure(_Second, 5).Should().Be(1);
    }

    [Fact]
    public void should_forget_only_the_settled_offset()
    {
        // given: with handlers running concurrently, offset 6 settles while offset 5 is still failing
        var budget = new KafkaDeliveryBudget();
        budget.RecordFailure(_First, 5);
        budget.RecordFailure(_First, 6);

        // when
        budget.Forget(_First, 6);

        // then
        budget.RecordFailure(_First, 5).Should().Be(2);
        budget.RecordFailure(_First, 6).Should().Be(1);
    }

    [Fact]
    public void should_forget_every_count_of_a_reset_partition()
    {
        // given
        var budget = new KafkaDeliveryBudget();
        budget.RecordFailure(_First, 5);
        budget.RecordFailure(_First, 6);
        budget.RecordFailure(_Second, 5);

        // when
        budget.Reset(_First);

        // then
        budget.RecordFailure(_First, 5).Should().Be(1);
        budget.RecordFailure(_First, 6).Should().Be(1);
        budget.RecordFailure(_Second, 5).Should().Be(2);
    }
}
