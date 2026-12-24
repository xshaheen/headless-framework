// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class StringsFluentValidationExtensionsSlugTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r => r.Slug());

    [Theory]
    [InlineData(null, true)]
    [InlineData("hello", true)]
    [InlineData("hello-world", true)]
    [InlineData("456", true)]
    [InlineData("a1-b2", true)]
    [InlineData("hello-456-world", true)]
    [InlineData("Hello", false)]
    [InlineData("hello_world", false)]
    [InlineData("-hello", false)]
    [InlineData("hello-", false)]
    [InlineData("hello--world", false)]
    [InlineData("hello world", false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    public void should_validate_slug(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:invalid_slug");
    }
}
