// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Aws;

namespace Tests;

/// <summary>SQS takes the visibility timeout and the receive wait as whole seconds within its own limits.</summary>
public sealed class AmazonSqsMessagingOptionsValidatorTests
{
    [Theory]
    [InlineData(0.0, 5.0)]
    [InlineData(43201.0, 5.0)]
    [InlineData(30.5, 5.0)]
    [InlineData(30.0, 21.0)]
    [InlineData(30.0, -1.0)]
    [InlineData(30.0, 2.5)]
    public void should_reject_values_sqs_cannot_take(double visibilitySeconds, double waitSeconds)
    {
        // given
        var options = new AmazonSqsMessagingOptions
        {
            Region = "us-east-1",
            VisibilityTimeout = TimeSpan.FromSeconds(visibilitySeconds),
            ReceiveWaitTime = TimeSpan.FromSeconds(waitSeconds),
        };

        // when
        var result = new AmazonSqsMessagingOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(null, "*AWS_REGION*")]
    [InlineData("us-esat-1", "*'us-esat-1'*")]
    [InlineData("cn-nroth-1", "*'cn-nroth-1'*")]
    [InlineData("aws-global", "*'aws-global'*")]
    [InlineData("not a region", "*'not a region'*")]
    public void should_reject_a_missing_or_unknown_region(string? region, string message)
    {
        var options = new AmazonSqsMessagingOptions { Region = region };

        var result = new AmazonSqsMessagingOptionsValidator().Validate(options);

        result.Errors.Should().ContainSingle().Which.ErrorMessage.Should().Match(message);
    }

    [Theory]
    [InlineData("us-east-1")]
    [InlineData("cn-northwest-1")]
    [InlineData("us-gov-west-1")]
    public void should_accept_a_known_region(string region)
    {
        var options = new AmazonSqsMessagingOptions { Region = region };

        new AmazonSqsMessagingOptionsValidator().Validate(options).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(1.0, 0.0)]
    [InlineData(43200.0, 20.0)]
    public void should_accept_the_sqs_limits(double visibilitySeconds, double waitSeconds)
    {
        var options = new AmazonSqsMessagingOptions
        {
            Region = "us-east-1",
            VisibilityTimeout = TimeSpan.FromSeconds(visibilitySeconds),
            ReceiveWaitTime = TimeSpan.FromSeconds(waitSeconds),
        };

        new AmazonSqsMessagingOptionsValidator().Validate(options).IsValid.Should().BeTrue();
    }
}
