// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class StringsFluentValidationExtensionsOnlyDecimalsTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r =>
        r.OnlyDecimals()
    );

    [Theory]
    [InlineData(null, true)]
    [InlineData("0", true)]
    [InlineData("1", true)]
    [InlineData("123", true)]
    [InlineData("-1", true)]
    [InlineData("-1.5", true)]
    [InlineData("1,5", true)]
    [InlineData("1.0", true)]
    [InlineData("-999.999", true)]
    [InlineData("abc", false)]
    [InlineData("1a", false)]
    [InlineData("1.", false)]
    [InlineData(" ", false)]
    [InlineData("", false)]
    [InlineData("+1", false)]
    [InlineData("1 2", false)]
    [InlineData(".5", false)]
    public void should_validate_only_decimals(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:only_decimals");
    }
}
