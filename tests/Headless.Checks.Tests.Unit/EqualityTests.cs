// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class EqualityTests
{
    [Fact]
    public void should_return_value_when_equality_guards_succeed()
    {
        Argument.IsEqualTo(5, 5).Should().Be(5);
        Argument.IsEqualTo("abc", "abc", StringComparer.Ordinal).Should().Be("abc");
        Argument.IsEqualTo("ABC", "abc", StringComparer.OrdinalIgnoreCase).Should().Be("ABC");
        Argument.IsNotEqualTo(5, 6).Should().Be(5);
        Argument.IsNotEqualTo("ABC", "xyz", StringComparer.OrdinalIgnoreCase).Should().Be("ABC");
    }

    [Fact]
    public void should_throw_when_is_equal_to_fails()
    {
        const int value = 5;
        const string customMessage = "values differ";

        ((Action)(() => Argument.IsEqualTo(value, 6)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("The argument \"value\" must be equal to <6>. (Parameter 'value')");

        ((Action)(() => Argument.IsEqualTo(value, 6, customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"{customMessage} (Parameter 'value')");

        ((Action)(() => Argument.IsEqualTo("ABC", "abd", StringComparer.OrdinalIgnoreCase)))
            .Should()
            .ThrowExactly<ArgumentException>();

        ((Action)(() => Argument.IsEqualTo(1, 1, comparer: null!))).Should().ThrowExactly<ArgumentNullException>();
    }

    [Fact]
    public void should_throw_when_is_not_equal_to_fails()
    {
        const int value = 5;

        ((Action)(() => Argument.IsNotEqualTo(value, 5)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("The argument \"value\" must not be equal to <5>. (Parameter 'value')");

        ((Action)(() => Argument.IsNotEqualTo("ABC", "abc", StringComparer.OrdinalIgnoreCase)))
            .Should()
            .ThrowExactly<ArgumentException>();
    }
}
