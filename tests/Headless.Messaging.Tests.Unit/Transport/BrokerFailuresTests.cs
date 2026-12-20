// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;

namespace Tests.Transport;

public sealed class BrokerFailuresTests : TestBase
{
    [Fact]
    public void should_end_a_message_too_large_for_good_and_name_claim_check_as_the_fix()
    {
        var brokerError = new InvalidOperationException("Broker: Message size too large");

        var result = BrokerFailures.MessageTooLarge("Broker: Message size too large", brokerError);

        result.Succeeded.Should().BeFalse();
        result.IsPermanent.Should().BeTrue();
        result.IsBrokerUnreachable.Should().BeFalse();
        result.Exception.Should().BeOfType<PublisherSentFailedException>();
        result.Exception!.InnerException.Should().BeSameAs(brokerError);
        result.Exception.Message.Should().Contain("Broker: Message size too large").And.Contain("ClaimCheck(");
    }

    [Fact]
    public void should_build_the_too_large_result_without_a_broker_exception()
    {
        var result = BrokerFailures.MessageTooLarge("The body exceeds the 1024-byte limit.");

        result.IsPermanent.Should().BeTrue();
        result.Exception!.InnerException.Should().BeNull();
        result.Exception.Message.Should().StartWith("The body exceeds the 1024-byte limit.");
    }
}
