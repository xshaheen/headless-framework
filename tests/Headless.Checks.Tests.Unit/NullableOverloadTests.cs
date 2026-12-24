// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class NullableOverloadTests
{
    [Fact]
    public void null_time_span_and_int_return_null_for_sign_guards()
    {
        TimeSpan? nullTimeSpan = null;
        Argument.IsPositive(nullTimeSpan).Should().BeNull();
        Argument.IsNegative(nullTimeSpan).Should().BeNull();
        Argument.IsPositiveOrZero(nullTimeSpan).Should().BeNull();
        Argument.IsNegativeOrZero(nullTimeSpan).Should().BeNull();

        int? nullInt = null;
        Argument.IsPositive(nullInt).Should().BeNull();
        Argument.IsPositive(nullInt, "Custom error").Should().BeNull();
        Argument.IsNegative(nullInt).Should().BeNull();
        Argument.IsPositiveOrZero(nullInt).Should().BeNull();
        Argument.IsNegativeOrZero(nullInt).Should().BeNull();
    }

    [Fact]
    public void valid_nullable_time_span_returns_value()
    {
        TimeSpan? positive = TimeSpan.FromHours(1);
        TimeSpan? negative = TimeSpan.FromHours(-1);

        Argument.IsPositive(positive).Should().Be(positive);
        Argument.IsNegative(negative).Should().Be(negative);
    }

    [Fact]
    public void invalid_nullable_time_span_throws()
    {
        TimeSpan? negative = TimeSpan.FromSeconds(-10);
        TimeSpan? positive = TimeSpan.FromSeconds(10);

        ((Action)(() => Argument.IsPositive(negative))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsNegative(positive))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsPositiveOrZero(negative))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsNegativeOrZero(positive))).Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void invalid_nullable_int_with_custom_message_throws()
    {
        int? negative = -5;
        int? positive = 5;

        _AssertThrowsWithMessage(
            () => Argument.IsPositive(negative, "Value must be positive"),
            "Value must be positive"
        );
        _AssertThrowsWithMessage(
            () => Argument.IsNegative(positive, "Value must be negative"),
            "Value must be negative"
        );
        _AssertThrowsWithMessage(
            () => Argument.IsPositiveOrZero(negative, "Value must be positive or zero"),
            "Value must be positive or zero"
        );
        _AssertThrowsWithMessage(
            () => Argument.IsNegativeOrZero(positive, "Value must be negative or zero"),
            "Value must be negative or zero"
        );
    }

    [Fact]
    public void nullable_numbers_follow_the_same_sign_rules_as_plain_numbers()
    {
        double? positive = 1.5;
        double? negative = -1.5;
        double? zero = 0;
        double? notANumber = double.NaN;

        Argument.IsPositive(positive).Should().Be(positive);
        Argument.IsPositiveOrZero(positive).Should().Be(positive);
        Argument.IsPositiveOrZero(zero).Should().Be(zero);
        Argument.IsNegative(negative).Should().Be(negative);
        Argument.IsNegativeOrZero(negative).Should().Be(negative);
        Argument.IsNegativeOrZero(zero).Should().Be(zero);

        ((Action)(() => Argument.IsPositive(zero))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsNegative(zero))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsPositive(notANumber))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsPositiveOrZero(notANumber))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsNegative(notANumber))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsNegativeOrZero(notANumber))).Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void nullable_zero_time_span_passes_only_the_or_zero_guards()
    {
        TimeSpan? zero = TimeSpan.Zero;

        Argument.IsPositiveOrZero(zero).Should().Be(zero);
        Argument.IsNegativeOrZero(zero).Should().Be(zero);
        ((Action)(() => Argument.IsPositive(zero))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsNegative(zero))).Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void is_positive_with_datetime_and_datetimeoffset_ticks_throws()
    {
        ((Action)(() => Argument.IsPositive(DateTime.MinValue.Ticks)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsPositive(DateTimeOffset.MinValue.Ticks)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>();
    }

    private static void _AssertThrowsWithMessage(Action action, string customMessage) =>
        action.Should().ThrowExactly<ArgumentOutOfRangeException>().WithMessage($"*{customMessage}*");
}
