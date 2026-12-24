// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;

namespace Tests.ApiDescription;

public sealed class ProducesErrorCodeAttributeTests : TestBase
{
    [Fact]
    public void should_store_explicit_status_code_and_error_code()
    {
        var declared = new ProducesErrorCodeAttribute(409, "shop:out_of_stock");

        declared.StatusCode.Should().Be(409);
        declared.Code.Should().Be("shop:out_of_stock");
    }

    [Theory]
    [InlineData(200)]
    [InlineData(302)]
    [InlineData(399)]
    [InlineData(600)]
    public void should_reject_a_status_outside_400_to_599(int statusCode)
    {
        var create = () => new ProducesErrorCodeAttribute(statusCode, "shop:out_of_stock");

        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void should_reject_a_blank_code(string code)
    {
        var create = () => new ProducesErrorCodeAttribute(409, code);

        create.Should().Throw<ArgumentException>();
    }
}
