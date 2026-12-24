// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class FloatingPointSpecialValuesTests
{
    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.NaN)]
    public void non_finite_double_throws_for_sign_guards(double argument)
    {
        _AssertThrowsOutOfRange(() => Argument.IsPositive(argument));
        _AssertThrowsOutOfRange(() => Argument.IsNegative(argument));
        _AssertThrowsOutOfRange(() => Argument.IsPositiveOrZero(argument));
        _AssertThrowsOutOfRange(() => Argument.IsNegativeOrZero(argument));
    }

    [Theory]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    [InlineData(float.NaN)]
    public void non_finite_float_throws_for_sign_guards(float argument)
    {
        _AssertThrowsOutOfRange(() => Argument.IsPositive(argument));
        _AssertThrowsOutOfRange(() => Argument.IsNegative(argument));
        _AssertThrowsOutOfRange(() => Argument.IsPositiveOrZero(argument));
        _AssertThrowsOutOfRange(() => Argument.IsNegativeOrZero(argument));
    }

    [Fact]
    public void is_positive_or_zero_half_with_infinity_throws()
    {
        _AssertThrowsOutOfRange(() => Argument.IsPositiveOrZero(Half.PositiveInfinity));
    }

    [Fact]
    public void is_not_nan_with_nan_throws()
    {
        ((Action)(() => Argument.IsNotNaN(double.NaN))).Should().ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.IsNotNaN(float.NaN))).Should().ThrowExactly<ArgumentException>();
    }

    [Theory]
    [InlineData(42.5)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void is_not_nan_with_non_nan_returns_value(double value)
    {
        Argument.IsNotNaN(value).Should().Be(value);
    }

    [Fact]
    public void sign_guards_accept_extreme_and_epsilon_values()
    {
        Argument.IsPositive(double.Epsilon).Should().Be(double.Epsilon);
        Argument.IsPositive(double.MaxValue).Should().Be(double.MaxValue);
        Argument.IsNegative(double.MinValue).Should().Be(double.MinValue);
        Argument.IsPositive(int.MaxValue).Should().Be(int.MaxValue);
        Argument.IsNegative(int.MinValue).Should().Be(int.MinValue);
    }

    [Fact]
    public void strict_sign_guards_reject_zero()
    {
        _AssertThrowsOutOfRange(() => Argument.IsPositive(0));
        _AssertThrowsOutOfRange(() => Argument.IsPositive(0.0));
        _AssertThrowsOutOfRange(() => Argument.IsPositive(0.0f));
        _AssertThrowsOutOfRange(() => Argument.IsPositive(TimeSpan.Zero));
        _AssertThrowsOutOfRange(() => Argument.IsNegative(0));
        _AssertThrowsOutOfRange(() => Argument.IsNegative(0.0));
        _AssertThrowsOutOfRange(() => Argument.IsNegative(0.0f));
        _AssertThrowsOutOfRange(() => Argument.IsNegative(TimeSpan.Zero));
    }

    [Fact]
    public void or_zero_sign_guards_accept_zero()
    {
        Argument.IsPositiveOrZero(0).Should().Be(0);
        Argument.IsPositiveOrZero(0.0).Should().Be(0.0);
        Argument.IsPositiveOrZero(0.0f).Should().Be(0.0f);
        Argument.IsPositiveOrZero(TimeSpan.Zero).Should().Be(TimeSpan.Zero);
        Argument.IsNegativeOrZero(0).Should().Be(0);
        Argument.IsNegativeOrZero(0.0).Should().Be(0.0);
        Argument.IsNegativeOrZero(0.0f).Should().Be(0.0f);
        Argument.IsNegativeOrZero(TimeSpan.Zero).Should().Be(TimeSpan.Zero);
    }

    private static void _AssertThrowsOutOfRange(Action action) =>
        action.Should().ThrowExactly<ArgumentOutOfRangeException>();
}
