// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Validators;

namespace Tests.Validators;

public sealed class HttpTokenValidatorTests
{
    [Theory]
    [InlineData("X-Api-Key")]
    [InlineData("X-Requested-With")]
    [InlineData("__Host-headless_session")]
    [InlineData("a")]
    [InlineData("0")]
    [InlineData("!#$%&'*+-.^_`|~")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789")]
    public void should_return_true_for_valid_http_token(string value)
    {
        var result = HttpTokenValidator.IsValid(value);

        result.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("X Api Key")]
    [InlineData("X-Api-Key ")]
    [InlineData(" X-Api-Key")]
    [InlineData("X-Api-Key:value")]
    [InlineData("X-Api-Key\r\n")]
    [InlineData("X-Api-Key\t")]
    [InlineData("X/Api")]
    [InlineData("X(Api)")]
    [InlineData("X=Api")]
    [InlineData("X;Api")]
    [InlineData("X\"Api\"")]
    [InlineData("X-Ápi-Key")]
    [InlineData("مفتاح")]
    public void should_return_false_for_invalid_http_token(string? value)
    {
        var result = HttpTokenValidator.IsValid(value);

        result.Should().BeFalse();
    }
}
