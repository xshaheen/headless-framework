// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class StringLengthTests
{
    [Fact]
    public void should_validate_exact_length_when_has_length()
    {
        const string value = "abc";
        Argument.HasLength(value, 3).Should().Be(value);

        ((Action)(() => Argument.HasLength(value, 4)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>()
            .WithMessage("The argument \"value\" must have a length of 4 (Actual length 3). (Parameter 'value')");
        ((Action)(() => Argument.HasLength(null, 3))).Should().ThrowExactly<ArgumentNullException>();
    }

    [Fact]
    public void should_validate_min_and_max_length()
    {
        Argument.HasMinLength("abc", 2).Should().Be("abc");
        Argument.HasMinLength("abc", 3).Should().Be("abc");
        ((Action)(() => Argument.HasMinLength("a", 2)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>()
            .WithMessage("*at least 2*Actual length 1*");

        Argument.HasMaxLength("abc", 3).Should().Be("abc");
        Argument.HasMaxLength("abc", 5).Should().Be("abc");
        ((Action)(() => Argument.HasMaxLength("abcd", 3)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>()
            .WithMessage("*at most 3*Actual length 4*");
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("abc")]
    [InlineData("abcd")]
    public void should_return_value_when_has_length_between_in_range(string value)
    {
        Argument.HasLengthBetween(value, 2, 4).Should().Be(value);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("abcde")]
    public void should_throw_when_has_length_between_out_of_range(string value)
    {
        ((Action)(() => Argument.HasLengthBetween(value, 2, 4))).Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_throw_when_has_length_between_bounds_inverted()
    {
        ((Action)(() => Argument.HasLengthBetween("abc", 5, 2))).Should().ThrowExactly<ArgumentException>();
    }

    [Fact]
    public void should_validate_exclusive_lower_and_upper_bounds()
    {
        Argument.HasLengthGreaterThan("abcd", 3).Should().Be("abcd");
        const string value = "abc";
        ((Action)(() => Argument.HasLengthGreaterThan(value, 3)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>()
            .WithMessage(
                "The argument \"value\" must have a length greater than 3 (Actual length 3). (Parameter 'value')"
            );
        ((Action)(() => Argument.HasLengthGreaterThan("ab", 3))).Should().ThrowExactly<ArgumentOutOfRangeException>();

        Argument.HasLengthLessThan("ab", 3).Should().Be("ab");
        ((Action)(() => Argument.HasLengthLessThan("abc", 3)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>()
            .WithMessage("*less than 3*Actual length 3*");
        ((Action)(() => Argument.HasLengthLessThan("abcd", 3))).Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_reject_exact_length_when_has_length_not_equal_to()
    {
        Argument.HasLengthNotEqualTo("abcd", 3).Should().Be("abcd");
        Argument.HasLengthNotEqualTo("ab", 3).Should().Be("ab");

        ((Action)(() => Argument.HasLengthNotEqualTo("abc", 3)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>()
            .WithMessage("*must not have a length of 3*");
    }

    [Fact]
    public void should_throw_argument_null_when_strict_length_guards_null()
    {
        ((Action)(() => Argument.HasLengthGreaterThan(null, 1))).Should().ThrowExactly<ArgumentNullException>();
        ((Action)(() => Argument.HasLengthLessThan(null, 1))).Should().ThrowExactly<ArgumentNullException>();
        ((Action)(() => Argument.HasLengthNotEqualTo(null, 1))).Should().ThrowExactly<ArgumentNullException>();
    }
}
