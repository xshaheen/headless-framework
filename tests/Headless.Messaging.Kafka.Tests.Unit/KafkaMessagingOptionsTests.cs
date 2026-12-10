// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Headless.Messaging.Kafka;
using Headless.Testing.Tests;

namespace Tests;

public sealed class KafkaMessagingOptionsTests : TestBase
{
    [Fact]
    public void should_require_servers_to_be_set()
    {
        // given, when
        var options = new KafkaMessagingOptions { Servers = "localhost:9092" };

        // then
        options.Servers.Should().Be("localhost:9092");
    }

    [Fact]
    public void should_have_default_topic_options()
    {
        // given, when
        var options = new KafkaMessagingOptions { Servers = "localhost:9092" };

        // then
        options.TopicOptions.Should().NotBeNull();
        options.TopicOptions.NumPartitions.Should().Be(-1);
        options.TopicOptions.ReplicationFactor.Should().Be(-1);
    }

    [Fact]
    public void should_have_default_retriable_error_codes()
    {
        // given, when
        var options = new KafkaMessagingOptions { Servers = "localhost:9092" };

        // then
        options.RetriableErrorCodes.Should().NotBeEmpty();
        options.RetriableErrorCodes.Should().Contain((int)ErrorCode.GroupLoadInProgress);
        options.RetriableErrorCodes.Should().Contain((int)ErrorCode.Local_Retry);
        options.RetriableErrorCodes.Should().Contain((int)ErrorCode.Local_TimedOut);
        options.RetriableErrorCodes.Should().Contain((int)ErrorCode.RequestTimedOut);
        options.RetriableErrorCodes.Should().Contain((int)ErrorCode.LeaderNotAvailable);
        options.RetriableErrorCodes.Should().Contain((int)ErrorCode.NotLeaderForPartition);
        options.RetriableErrorCodes.Should().Contain((int)ErrorCode.RebalanceInProgress);
        options.RetriableErrorCodes.Should().Contain((int)ErrorCode.NotCoordinatorForGroup);
        options.RetriableErrorCodes.Should().Contain((int)ErrorCode.NetworkException);
        options.RetriableErrorCodes.Should().Contain((int)ErrorCode.GroupCoordinatorNotAvailable);
    }

    [Fact]
    public void should_default_the_delivery_budget_to_ten()
    {
        new KafkaMessagingOptions { Servers = "localhost:9092" }
            .MaxDeliveryCount.Should()
            .Be(10);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(10)]
    public void should_accept_an_unlimited_or_positive_delivery_budget(int? maxDeliveryCount)
    {
        var options = new KafkaMessagingOptions { Servers = "localhost:9092", MaxDeliveryCount = maxDeliveryCount };

        var result = new KafkaMessagingOptionsValidator().Validate(options);

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_a_delivery_budget_below_one(int maxDeliveryCount)
    {
        var options = new KafkaMessagingOptions { Servers = "localhost:9092", MaxDeliveryCount = maxDeliveryCount };

        var result = new KafkaMessagingOptionsValidator().Validate(options);

        result.Errors.Should().ContainSingle(e => e.PropertyName == nameof(KafkaMessagingOptions.MaxDeliveryCount));
    }
}
