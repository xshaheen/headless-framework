// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class UrlValidatorsHttpUrlTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r => r.HttpUrl());

    [Theory]
    [InlineData(null, true)]
    [InlineData("http://example.com", true)]
    [InlineData("https://example.com", true)]
    [InlineData("invalid-url", false)]
    [InlineData("ftp://example.com", false)]
    [InlineData("http:/example.com", false)]
    [InlineData("://example.com", false)]
    public void should_validate_http_url(string? httpUrl, bool isValid)
    {
        _Validator.AssertValid(httpUrl, isValid);
    }
}
