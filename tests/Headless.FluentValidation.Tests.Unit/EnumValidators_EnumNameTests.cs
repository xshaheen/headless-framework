// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class EnumValidatorsEnumNameTests
{
    private enum Color
    {
        Red,
        Green,
        Blue,
    }

    private static readonly InlineValidator<Box<string?>> _CaseSensitive = ValidatorAssert.Rule<string?>(r =>
        r.EnumName(typeof(Color))
    );

    private static readonly InlineValidator<Box<string?>> _CaseInsensitive = ValidatorAssert.Rule<string?>(r =>
        r.EnumName(typeof(Color), ignoreCase: true)
    );

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(false, "Red", true)]
    [InlineData(false, "Green", true)]
    [InlineData(false, "Blue", true)]
    [InlineData(false, "red", false)]
    [InlineData(false, "RED", false)]
    [InlineData(false, "Yellow", false)]
    [InlineData(false, "0", false)]
    [InlineData(false, "1", false)]
    [InlineData(false, "", false)]
    [InlineData(false, " ", false)]
    [InlineData(true, "red", true)]
    [InlineData(true, "RED", true)]
    [InlineData(true, "green", true)]
    [InlineData(true, "Blue", true)]
    [InlineData(true, "Yellow", false)]
    [InlineData(true, "purple", false)]
    [InlineData(true, "0", false)]
    [InlineData(true, "", false)]
    public void should_validate_enum_name(bool ignoreCase, string? value, bool isValid)
    {
        var validator = ignoreCase ? _CaseInsensitive : _CaseSensitive;
        validator.AssertValid(value, isValid, "g:invalid_enum_name");
    }
}
