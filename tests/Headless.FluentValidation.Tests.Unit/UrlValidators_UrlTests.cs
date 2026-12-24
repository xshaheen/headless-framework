// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class UrlValidatorsUrlTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r => r.Url());

    [Theory]
    [InlineData(null, true)]
    [InlineData("http://example.com", true)]
    [InlineData("https://example.com", true)]
    [InlineData("ftp://example.com", true)]
    [InlineData("invalid-url", false)]
    [InlineData("http:/example.com", false)]
    [InlineData("://example.com", false)]
    public void should_validate_url(string? url, bool isValid)
    {
        _Validator.AssertValid(url, isValid);
    }
}
