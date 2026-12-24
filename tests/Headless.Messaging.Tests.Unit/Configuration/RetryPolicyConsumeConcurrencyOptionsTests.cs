// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;

namespace Tests.Configuration;

public sealed class RetryPolicyConsumeConcurrencyOptionsTests : TestBase
{
    [Fact]
    public void should_run_one_consume_retry_per_processor_by_default()
    {
        new RetryPolicyOptions().ConsumeRetryConcurrency.Should().Be(Environment.ProcessorCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1024)]
    public void should_accept_a_consume_retry_concurrency_inside_the_range(int concurrency)
    {
        var options = new RetryPolicyOptions { ConsumeRetryConcurrency = concurrency };

        new RetryPolicyOptionsValidator().Validate(options).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1025)]
    public void should_reject_a_consume_retry_concurrency_outside_the_range(int concurrency)
    {
        var options = new RetryPolicyOptions { ConsumeRetryConcurrency = concurrency };

        var result = new RetryPolicyOptionsValidator().Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(x => x.PropertyName == nameof(RetryPolicyOptions.ConsumeRetryConcurrency));
    }

    [Fact]
    public void should_copy_the_consume_retry_concurrency()
    {
        var source = new MessagingOptions { RetryPolicy = { ConsumeRetryConcurrency = 3 } };
        var target = new MessagingOptions();

        source.RetryPolicy.CopyTo(target.RetryPolicy);

        target.RetryPolicy.ConsumeRetryConcurrency.Should().Be(3);
    }
}
