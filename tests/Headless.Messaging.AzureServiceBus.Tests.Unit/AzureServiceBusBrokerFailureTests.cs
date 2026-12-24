// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Messaging.ServiceBus;
using Headless.Messaging.AzureServiceBus;
using Headless.Testing.Tests;

namespace Tests;

public sealed class AzureServiceBusBrokerFailureTests : TestBase
{
    [Theory]
    [InlineData(ServiceBusFailureReason.ServiceCommunicationProblem)]
    [InlineData(ServiceBusFailureReason.ServiceTimeout)]
    public void should_count_a_namespace_it_could_not_reach(ServiceBusFailureReason reason)
    {
        AzureServiceBusFailures.IsUnreachable(new ServiceBusException("down", reason)).Should().BeTrue();
    }

    [Theory]
    [InlineData(ServiceBusFailureReason.MessagingEntityNotFound)]
    [InlineData(ServiceBusFailureReason.MessageSizeExceeded)]
    [InlineData(ServiceBusFailureReason.QuotaExceeded)]
    [InlineData(ServiceBusFailureReason.ServiceBusy)]
    public void should_not_count_a_refusal(ServiceBusFailureReason reason)
    {
        AzureServiceBusFailures.IsUnreachable(new ServiceBusException("refused", reason)).Should().BeFalse();
    }

    [Fact]
    public void should_end_a_message_over_the_size_limit_for_good()
    {
        var result = AzureServiceBusFailures.SendFailed(
            new ServiceBusException("too large", ServiceBusFailureReason.MessageSizeExceeded)
        );

        result.IsPermanent.Should().BeTrue();
        result.IsBrokerUnreachable.Should().BeFalse();
        result.Exception!.Message.Should().Contain("ClaimCheck(");
    }

    [Fact]
    public void should_end_a_send_the_credentials_may_not_perform_for_good()
    {
        var result = AzureServiceBusFailures.SendFailed(new UnauthorizedAccessException("Unauthorized"));

        result.IsPermanent.Should().BeTrue();
        result.IsBrokerUnreachable.Should().BeFalse();
        result.Exception!.InnerException.Should().BeOfType<UnauthorizedAccessException>();
    }

    [Theory]
    [InlineData(ServiceBusFailureReason.MessagingEntityNotFound)]
    [InlineData(ServiceBusFailureReason.QuotaExceeded)]
    [InlineData(ServiceBusFailureReason.ServiceBusy)]
    public void should_keep_retrying_a_missing_entity_or_a_busy_service(ServiceBusFailureReason reason)
    {
        var result = AzureServiceBusFailures.SendFailed(new ServiceBusException("refused", reason));

        result.Succeeded.Should().BeFalse();
        result.IsPermanent.Should().BeFalse();
        result.IsBrokerUnreachable.Should().BeFalse();
    }

    [Fact]
    public void should_report_a_namespace_it_could_not_reach_as_unreachable()
    {
        var result = AzureServiceBusFailures.SendFailed(
            new ServiceBusException("down", ServiceBusFailureReason.ServiceCommunicationProblem)
        );

        result.IsBrokerUnreachable.Should().BeTrue();
        result.IsPermanent.Should().BeFalse();
    }
}
