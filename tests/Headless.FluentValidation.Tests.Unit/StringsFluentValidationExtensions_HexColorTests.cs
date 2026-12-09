// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class StringsFluentValidationExtensionsHexColorTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r => r.HexColor());

    [Theory]
    [InlineData(null, true)]
    [InlineData("#fff", true)]
    [InlineData("#FFF", true)]
    [InlineData("fff", true)]
    [InlineData("#1a2b3c", true)]
    [InlineData("1A2B3C", true)]
    [InlineData("abc", true)]
    [InlineData("ABCDEF", true)]
    [InlineData("#ff", false)]
    [InlineData("#ffff", false)]
    [InlineData("#1234567", false)]
    [InlineData("#gggggg", false)]
    [InlineData("#", false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("red", false)]
    public void should_validate_hex_color(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:invalid_hex_color");
    }
}
