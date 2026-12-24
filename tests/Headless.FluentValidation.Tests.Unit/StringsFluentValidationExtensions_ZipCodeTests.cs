// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class StringsFluentValidationExtensionsZipCodeTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r => r.ZipCode());

    [Theory]
    [InlineData(null, true)]
    [InlineData("12345", true)]
    [InlineData("12345-6789", true)]
    [InlineData("SW1A 1AA", true)]
    [InlineData("AB", true)]
    [InlineData("90210", true)]
    [InlineData("1", false)]
    [InlineData("-12", false)]
    [InlineData("12-", false)]
    [InlineData("12_34", false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("123456789012345", false)]
    public void should_validate_zip_code(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:invalid_zip_code");
    }
}
