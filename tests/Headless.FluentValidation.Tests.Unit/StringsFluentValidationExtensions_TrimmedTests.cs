// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class StringsFluentValidationExtensionsTrimmedTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r => r.Trimmed());

    [Theory]
    [InlineData(null, true)]
    [InlineData("abc", true)]
    [InlineData("hello world", true)]
    [InlineData("123", true)]
    [InlineData("", true)]
    [InlineData(" abc", false)]
    [InlineData("abc ", false)]
    [InlineData("  x  ", false)]
    [InlineData("\tabc", false)]
    [InlineData("abc\n", false)]
    public void should_validate_trimmed(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:not_trimmed");
    }
}
