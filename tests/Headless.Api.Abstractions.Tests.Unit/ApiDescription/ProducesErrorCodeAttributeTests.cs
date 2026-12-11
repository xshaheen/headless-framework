// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;

namespace Tests.ApiDescription;

public sealed class ProducesErrorCodeAttributeTests : TestBase
{
    [Fact]
    public void should_keep_the_code_and_status()
    {
        var declared = new ProducesErrorCodeAttribute("orders:out_of_stock", 409);

        declared.Code.Should().Be("orders:out_of_stock");
        declared.StatusCode.Should().Be(409);
    }

    [Theory]
    [InlineData(399)]
    [InlineData(600)]
    public void should_reject_a_status_that_is_not_an_error(int statusCode)
    {
        var create = () => new ProducesErrorCodeAttribute("orders:out_of_stock", statusCode);

        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void should_reject_a_blank_code(string code)
    {
        var create = () => new ProducesErrorCodeAttribute(code, 409);

        create.Should().Throw<ArgumentException>();
    }
}
