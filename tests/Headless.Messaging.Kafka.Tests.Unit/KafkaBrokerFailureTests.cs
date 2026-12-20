// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Headless.Messaging.Kafka;
using Headless.Testing.Tests;

namespace Tests;

public sealed class KafkaBrokerFailureTests : TestBase
{
    [Theory]
    [InlineData(ErrorCode.Local_Transport)]
    [InlineData(ErrorCode.Local_AllBrokersDown)]
    [InlineData(ErrorCode.Local_MsgTimedOut)]
    [InlineData(ErrorCode.BrokerNotAvailable)]
    public void should_count_a_delivery_that_found_no_broker(ErrorCode code)
    {
        KafkaTransport.IsBrokerUnreachable(new KafkaException(new Error(code))).Should().BeTrue();
    }

    [Theory]
    [InlineData(ErrorCode.MsgSizeTooLarge)]
    [InlineData(ErrorCode.TopicAuthorizationFailed)]
    [InlineData(ErrorCode.UnknownTopicOrPart)]
    public void should_not_count_a_message_the_broker_refused(ErrorCode code)
    {
        KafkaTransport.IsBrokerUnreachable(new KafkaException(new Error(code))).Should().BeFalse();
    }

    [Theory]
    [InlineData(ErrorCode.MsgSizeTooLarge)]
    [InlineData(ErrorCode.RecordListTooLarge)]
    public void should_end_a_message_over_the_size_limit_for_good(ErrorCode code)
    {
        var exception = new KafkaException(new Error(code));

        KafkaTransport.IsMessageTooLarge(exception).Should().BeTrue();
        KafkaTransport.IsAccessDenied(exception).Should().BeFalse();
        KafkaTransport.IsBrokerUnreachable(exception).Should().BeFalse();
    }

    [Theory]
    [InlineData(ErrorCode.TopicAuthorizationFailed)]
    [InlineData(ErrorCode.ClusterAuthorizationFailed)]
    [InlineData(ErrorCode.TransactionalIdAuthorizationFailed)]
    [InlineData(ErrorCode.SaslAuthenticationFailed)]
    public void should_end_a_publish_the_credentials_may_not_perform_for_good(ErrorCode code)
    {
        var exception = new KafkaException(new Error(code));

        KafkaTransport.IsAccessDenied(exception).Should().BeTrue();
        KafkaTransport.IsMessageTooLarge(exception).Should().BeFalse();
        KafkaTransport.IsBrokerUnreachable(exception).Should().BeFalse();
    }

    [Theory]
    [InlineData(ErrorCode.UnknownTopicOrPart)]
    [InlineData(ErrorCode.Local_MsgTimedOut)]
    [InlineData(ErrorCode.NotEnoughReplicas)]
    public void should_keep_retrying_a_missing_topic_or_a_transient_failure(ErrorCode code)
    {
        var exception = new KafkaException(new Error(code));

        KafkaTransport.IsMessageTooLarge(exception).Should().BeFalse();
        KafkaTransport.IsAccessDenied(exception).Should().BeFalse();
    }
}
