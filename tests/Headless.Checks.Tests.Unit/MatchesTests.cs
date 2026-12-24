// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using AwesomeAssertions.Extensions;
using Headless.Checks;

namespace Tests;

public sealed class MatchesTests
{
    [Theory]
    [InlineData("Sleem123", "^[a-zA-Z0-9]+$", RegexOptions.None)]
    [InlineData("user@example.com", @"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.None)]
    [InlineData("Hello", "^[a-z]+$", RegexOptions.IgnoreCase)]
    public void should_return_argument_when_matches_pattern(string argument, string regex, RegexOptions options)
    {
        var pattern = new Regex(regex, options, 1.Seconds());

        Argument.Matches(argument, pattern).Should().Be(argument);
    }

    [Fact]
    public void should_throw_when_matches_fails_or_argument_is_null()
    {
        var pattern = new Regex("^[a-zA-Z0-9]+$", RegexOptions.None, 1.Seconds());
        const string? value = null;

        ((Action)(() => Argument.Matches("sleem@123", pattern))).Should().Throw<ArgumentException>();
        ((Action)(() => Argument.Matches(value!, pattern)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(value));
    }
}
