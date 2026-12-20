// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;

namespace Tests;

public sealed class OperateResultTests : TestBase
{
    [Fact]
    public void should_not_mark_a_result_permanent_when_built_through_the_public_constructor()
    {
        var failure = new InvalidOperationException("refused");

        var result = new OperateResult(succeeded: false, failure, error: null, isBrokerUnreachable: false);

        result.Succeeded.Should().BeFalse();
        result.IsPermanent.Should().BeFalse();
        OperateResult.Failed(failure).IsPermanent.Should().BeFalse();
        OperateResult.BrokerUnreachable(failure).IsPermanent.Should().BeFalse();
        OperateResult.Success.IsPermanent.Should().BeFalse();
    }

    [Fact]
    public void should_mark_only_the_permanent_flag_when_built_through_permanent()
    {
        var failure = new InvalidOperationException("too large");
        var error = new OperateError { Code = "406", Description = "too large" };

        var result = OperateResult.Permanent(failure, error);

        result.Succeeded.Should().BeFalse();
        result.IsPermanent.Should().BeTrue();
        result.IsBrokerUnreachable.Should().BeFalse();
        result.Exception.Should().BeSameAs(failure);
        result.ToString().Should().Be("Failed : 406");
    }

    [Fact]
    public void should_not_equal_a_failed_result_with_the_same_exception()
    {
        var failure = new InvalidOperationException("refused");

        var permanent = OperateResult.Permanent(failure);
        var failed = OperateResult.Failed(failure);

        permanent.Should().NotBe(failed);
        (permanent == failed).Should().BeFalse();
        permanent.GetHashCode().Should().NotBe(failed.GetHashCode());
        permanent.Should().Be(OperateResult.Permanent(failure));
    }
}
