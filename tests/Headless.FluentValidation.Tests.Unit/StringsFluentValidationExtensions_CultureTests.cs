// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class StringsFluentValidationExtensionsCultureTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r => r.Culture());

    [Theory]
    [InlineData(null, true)]
    [InlineData("en", true)]
    [InlineData("en-US", true)]
    [InlineData("ar", true)]
    [InlineData("ar-EG", true)]
    [InlineData("fr-FR", true)]
    [InlineData("zh-CN", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData(" en ", false)]
    [InlineData("xx-XX", false)]
    [InlineData("aa-AA-x-1", false)]
    [InlineData("und", false)]
    [InlineData("this is not a culture", false)]
    [InlineData("??", false)]
    [InlineData("12 34", false)]
    [InlineData("!@#$", false)]
    public void should_validate_culture(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:invalid_culture");
    }
}
