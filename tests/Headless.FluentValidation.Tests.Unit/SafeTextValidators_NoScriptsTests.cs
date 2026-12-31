// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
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
    [InlineData("<SCRIPT>alert(1)</SCRIPT>", false)]
    [InlineData("<Script>alert(1)</Script>", false)]
    [InlineData("<script>alert(1)</script >", false)]
    [InlineData("<script>alert(1)", false)]
    [InlineData("<scripture>ok</scripture>", true)]
    [InlineData("<script src='x'></script>", false)]
    [InlineData("<script/>", false)]
    [InlineData("text<script>evil</script>more", false)]
    public void should_validate_no_scripts(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:contains_scripts");
    }

    [Fact]
    public void should_find_the_same_scripts_as_the_backtracking_pattern_when_any_markup()
    {
        // given
        var replaced = new Regex(
            @"<script\b[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            Regex.InfiniteMatchTimeout
        );
        string[] tokens = ["<script", "<SCRIPT", "</script", "<scr\u0130pt", ">", " ", "x", "\u0661", "\n"];
        List<string> inputs = [""];

        // when
        for (var length = 0; length < 4; length++)
        {
            inputs = [.. inputs.Concat(inputs.SelectMany(prefix => tokens.Select(token => prefix + token))).Distinct()];
        }

        // then
        inputs
            .Should()
            .NotContain(input => _Validator.Validate(new Box<string?>(input)).IsValid == replaced.IsMatch(input));
    }
}
