// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class StringsFluentValidationExtensionsOnlyIntegersTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r =>
        r.OnlyIntegers()
    );

    [Theory]
    [InlineData(null, true)]
    [InlineData("0", true)]
    [InlineData("1", true)]
    [InlineData("9", true)]
    [InlineData("123", true)]
    [InlineData("999999", true)]
    [InlineData("-1", true)]
    [InlineData("-123", true)]
    [InlineData("-999999", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("abc", false)]
    [InlineData("1a", false)]
    [InlineData("a1", false)]
    [InlineData("1.5", false)]
    [InlineData("1,5", false)]
    [InlineData("1.0", false)]
    [InlineData(" 1", false)]
    [InlineData("1 ", false)]
    [InlineData(" 1 ", false)]
    [InlineData("1 2", false)]
    [InlineData("+1", false)]
    [InlineData("1+", false)]
    [InlineData("--1", false)]
    [InlineData("1-", false)]
    public void should_validate_only_integers(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:only_numbers");
    }
}
