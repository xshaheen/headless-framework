// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class StringsFluentValidationExtensionsBase64Tests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r => r.Base64());

    [Theory]
    [InlineData(null, true)]
    [InlineData("aGVsbG8=", true)]
    [InlineData("YWJj", true)]
    [InlineData("AAAA", true)]
    [InlineData("Zm9vYmE=", true)]
    // Base64.IsValid ignores whitespace, so the empty and whitespace-only strings are valid base64.
    // Combine .Base64() with .NotEmpty() when a non-empty value is required.
    [InlineData("", true)]
    [InlineData(" ", true)]
    [InlineData("a", false)]
    [InlineData("ab", false)]
    [InlineData("abc", false)]
    [InlineData("!!!!", false)]
    [InlineData("====", false)]
    [InlineData("abcde", false)]
    public void should_validate_base64(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:invalid_base64");
    }
}
