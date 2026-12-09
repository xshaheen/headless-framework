// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class SafeTextValidatorsNoScriptsTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r =>
        r.NoScripts()
    );

    [Theory]
    [InlineData(null, true)]
    [InlineData("hello", true)]
    [InlineData("<b>bold</b>", true)]
    [InlineData("<div>x</div>", true)]
    [InlineData("plain text", true)]
    [InlineData("<script>alert(1)</script>", false)]
    [InlineData("<script src='x'></script>", false)]
    [InlineData("<script/>", false)]
    [InlineData("text<script>evil</script>more", false)]
    public void should_validate_no_scripts(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:contains_scripts");
    }
}
