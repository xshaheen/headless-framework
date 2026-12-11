// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests.ApiDescription;

public sealed class ProducesErrorCodeAttributeTests : TestBase
{
    [Fact]
    public void should_take_the_statuses_from_the_constant_error_code_status()
    {
        var declared = new ProducesErrorCodeAttribute(typeof(ShopErrorCodes), ShopErrorCodes.OutOfStock);

        declared.ErrorCodes.Should().Be(typeof(ShopErrorCodes));
        declared.Code.Should().Be("shop:out_of_stock");
        declared.Statuses.Should().Equal(409, 422);
    }

    [Fact]
    public void should_answer_every_status_of_an_aliased_code()
    {
        var declared = new ProducesErrorCodeAttribute(typeof(ShopErrorCodes), ShopErrorCodes.Closed);

        declared.Statuses.Should().Equal(409, 503);
    }

    [Theory]
    [InlineData("shop:unknown")]
    [InlineData("shop:undocumented")]
    public void should_reject_a_code_without_a_status_attribute_in_the_class(string code)
    {
        var create = () => new ProducesErrorCodeAttribute(typeof(ShopErrorCodes), code);

        create.Should().Throw<ArgumentException>().WithMessage("*ShopErrorCodes*[ErrorCodeStatus]*");
    }

    [Theory]
    [InlineData("shop:field")]
    [InlineData("shop:redirect")]
    public void should_reject_a_field_code_or_a_status_that_is_not_an_error(string declaredCode)
    {
        var create = () => new ProducesErrorCodeAttribute(typeof(ShopErrorCodes), declaredCode);

        create.Should().Throw<ArgumentException>().WithMessage($"*'{declaredCode}'*");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void should_reject_a_blank_code(string code)
    {
        var create = () => new ProducesErrorCodeAttribute(typeof(ShopErrorCodes), code);

        create.Should().Throw<ArgumentException>();
    }
}

public static class ShopErrorCodes
{
    [ErrorCodeStatus(409, 422)]
    public const string OutOfStock = "shop:out_of_stock";

    [ErrorCodeStatus(409)]
    public const string Closed = "shop:closed";

    [ErrorCodeStatus(503)]
    public const string ClosedForMaintenance = Closed;

    public const string Undocumented = "shop:undocumented";

    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string Field = "shop:field";

    [ErrorCodeStatus(302)]
    public const string Redirect = "shop:redirect";
}
