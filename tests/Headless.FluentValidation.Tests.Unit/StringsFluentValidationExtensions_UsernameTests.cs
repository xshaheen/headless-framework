// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class StringsFluentValidationExtensionsUsernameTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r => r.Username());

    [Theory]
    [InlineData(null, true)]
    [InlineData("abc", true)]
    [InlineData("john.doe", true)]
    [InlineData("john_doe", true)]
    [InlineData("user-123", true)]
    [InlineData("aBc9", true)]
    [InlineData("ab", false)]
    [InlineData("a", false)]
    [InlineData(".john", false)]
    [InlineData("john.", false)]
    [InlineData("john..doe", false)]
    [InlineData("jo hn", false)]
    [InlineData("", false)]
    public void should_validate_username(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:invalid_username");
    }
}
