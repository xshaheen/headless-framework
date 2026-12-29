// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Tests.Helpers;

namespace Tests;

public sealed class ComparableTypesTests
{
    [Fact]
    public void should_return_argument_when_comparison_guards_pass()
    {
        InputsTestArgument lessOrEqual = new() { IntValue = 1 };
        InputsTestArgument less = new()
        {
            IntValue = 1,
            DecimalValue = 1m,
            DoubleValue = 1,
            FloatValue = 1,
            TimeSpanValue = TimeSpan.Zero,
        };
        InputsTestArgument expected = new();

        Argument.IsLessThanOrEqualTo(lessOrEqual, expected).Should().Be(lessOrEqual);
        Argument.IsGreaterThanOrEqualTo(10, 5).Should().Be(10);
        Argument.IsGreaterThanOrEqualTo(5, 5).Should().Be(5);
        Argument.IsLessThan(less, expected).Should().Be(less);
        Argument.IsGreaterThan(10, 5).Should().Be(10);
        Argument.Range(5, 10);
        Argument.IsInclusiveBetween(5, 3, 10).Should().Be(5);
        Argument.IsInclusiveBetween(3, 3, 10).Should().Be(3);
        Argument.IsInclusiveBetween(10, 3, 10).Should().Be(10);
        Argument.IsExclusiveBetween(5, 3, 10).Should().Be(5);
        Argument.IsLessThanOrEqualTo(1.0, 1.0).Should().Be(1.0);
        Argument.IsLessThan(0.5f, 1f).Should().Be(0.5f);
    }

    [Fact]
    public void should_throw_when_is_less_than_or_equal_to_greater_than()
    {
        const int argument = 15;
        const int expected = 10;
        const string customMessage = $"Error {nameof(argument)} greater than {nameof(expected)}";

        _AssertThrows<ArgumentOutOfRangeException>(
            () => Argument.IsLessThanOrEqualTo(argument, expected),
            () => Argument.IsLessThanOrEqualTo(argument, expected, customMessage),
            "The argument \"argument\" must be less than or equal to 10. (Parameter 'argument')",
            $"{customMessage} (Parameter 'argument')"
        );
    }

    [Fact]
    public void should_throw_when_is_greater_than_or_equal_to_less_than()
    {
        const int argument = 3;
        const int expected = 5;
        const string customMessage = $"Error {nameof(argument)} less than {nameof(expected)}";

        _AssertThrows<ArgumentOutOfRangeException>(
            () => Argument.IsGreaterThanOrEqualTo(argument, expected),
            () => Argument.IsGreaterThanOrEqualTo(argument, expected, customMessage),
            "The argument \"argument\" must be greater than or equal to 5. (Parameter 'argument')",
            $"{customMessage} (Parameter 'argument')"
        );
    }

    [Fact]
    public void should_throw_when_is_less_than_greater_than_or_equal()
    {
        const int argument = 5;
        const int expected = 5;
        var customMessage =
            $"Error {nameof(argument)} is equal {nameof(expected)} must be {nameof(argument)} less than {expected}";

        _AssertThrows<ArgumentOutOfRangeException>(
            () => Argument.IsLessThan(argument, expected),
            () => Argument.IsLessThan(argument, expected, customMessage),
            "The argument \"argument\" must be less than 5. (Parameter 'argument')",
            $"{customMessage} (Parameter 'argument')"
        );
    }

    [Fact]
    public void should_throw_when_is_greater_than_less_than_or_equal()
    {
        const int argument = 3;
        const int expected = 5;
        const string customMessage = $"Error {nameof(argument)} less than {nameof(expected)}.";

        _AssertThrows<ArgumentOutOfRangeException>(
            () => Argument.IsGreaterThan(argument, expected),
            () => Argument.IsGreaterThan(argument, expected, customMessage),
            "The argument \"argument\" must be greater than 5. (Parameter 'argument')",
            $"{customMessage} (Parameter 'argument')"
        );
    }

    [Fact]
    public void should_throw_when_is_greater_than_receives_an_equal_value()
    {
        var action = () => Argument.IsGreaterThan(5, 5);
        action.Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_blame_the_bounds_when_between_guards_receive_an_inverted_range()
    {
        const int minimum = 10;
        const int maximum = 5;

        // ArgumentOutOfRangeException would blame the checked value for the caller's inverted bounds.
        ((Action)(() => Argument.IsInclusiveBetween(7, minimum, maximum)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithParameterName(nameof(minimum));
        ((Action)(() => Argument.IsExclusiveBetween(7, minimum, maximum)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithParameterName(nameof(minimum));
    }

    [Fact]
    public void should_throw_when_range_minimum_is_greater_than_maximum()
    {
        const int minimumValue = 10;
        const int maximumValue = 5;
        const string customMessage =
            $"Error on range {nameof(minimumValue)} must less or equal {nameof(maximumValue)}.";

        _AssertThrows<ArgumentException>(
            () => Argument.Range(minimumValue, maximumValue),
            () => Argument.Range(minimumValue, maximumValue, customMessage),
            "The argument \"minimumValue\" should be less or equal than \"maximumValue\". (Parameter 'minimumValue')",
            $"{customMessage} (Parameter 'minimumValue')"
        );
    }

    [Fact]
    public void should_throw_when_is_inclusive_between_out_of_range()
    {
        const int argument = 5;
        const int minimumValue = 10;
        const int maximumValue = 20;
        const string customMessage =
            $"Error {nameof(argument)} not between {nameof(minimumValue)} and {nameof(maximumValue)}.";

        _AssertThrows<ArgumentOutOfRangeException>(
            () => Argument.IsInclusiveBetween(argument, minimumValue, maximumValue),
            () => Argument.IsInclusiveBetween(argument, minimumValue, maximumValue, customMessage),
            "The argument argument = 5 must be between 10 and 20 inclusively (10, 20). (Parameter 'argument')",
            $"{customMessage} (Parameter 'argument')"
        );
    }

    [Fact]
    public void should_throw_when_is_exclusive_between_out_of_range()
    {
        const int argument = 1;
        const int minimumValue = 3;
        const int maximumValue = 10;
        const string customMessage =
            $"Error {nameof(minimumValue)} not between {nameof(minimumValue)} and {nameof(maximumValue)}.";

        _AssertThrows<ArgumentOutOfRangeException>(
            () => Argument.IsExclusiveBetween(argument, minimumValue, maximumValue),
            () => Argument.IsExclusiveBetween(argument, minimumValue, maximumValue, customMessage),
            "The argument argument = 1 must be between 3 and 10 exclusively (3, 10). (Parameter 'argument')",
            $"{customMessage} (Parameter 'argument')"
        );
    }

    [Theory]
    [InlineData(3)]
    [InlineData(10)]
    public void should_throw_is_exclusive_between_when_value_equals_bound(int argument)
    {
        Action action = () => Argument.IsExclusiveBetween(argument, 3, 10);
        action.Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_work_with_datetime_and_timespan()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var past = now.AddDays(-1);
        var future = now.AddDays(1);

        Argument.IsInclusiveBetween(now, past, future).Should().Be(now);
        Argument.IsGreaterThan(now, past).Should().Be(now);
        Argument.IsLessThan(now, future).Should().Be(now);

        var oneHour = TimeSpan.FromHours(1);
        var thirtyMinutes = TimeSpan.FromMinutes(30);
        var twoHours = TimeSpan.FromHours(2);

        Argument.IsInclusiveBetween(oneHour, thirtyMinutes, twoHours).Should().Be(oneHour);
        Argument.IsGreaterThan(oneHour, thirtyMinutes).Should().Be(oneHour);
        Argument.IsLessThan(oneHour, twoHours).Should().Be(oneHour);
    }

    [Fact]
    public void should_throw_when_comparison_guard_receives_nan()
    {
        // IComparable orders NaN below every number, which used to let NaN through the "less than" guards.
        ((Action)(() => Argument.IsLessThanOrEqualTo(double.NaN, 1.0)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsLessThan(float.NaN, 1f))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsLessThan(Half.NaN, Half.One))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsGreaterThanOrEqualTo(double.NaN, 0.0)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsGreaterThan(Half.NaN, Half.Zero)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsGreaterThan(5.0, double.NaN))).Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_throw_when_range_or_between_guards_receive_nan_values_or_bounds()
    {
        ((Action)(() => Argument.Range(double.NaN, 10.0))).Should().ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.Range(double.NaN, double.NaN))).Should().ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.Range(1.0f, float.NaN))).Should().ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.Range(Half.NaN, Half.One))).Should().ThrowExactly<ArgumentException>();

        ((Action)(() => Argument.IsInclusiveBetween(double.NaN, 0.0, 10.0)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsInclusiveBetween(double.NaN, double.NaN, 10.0)))
            .Should()
            .ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.IsInclusiveBetween(5.0, double.NaN, 10.0))).Should().ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.IsExclusiveBetween(5.0, double.NaN, 10.0))).Should().ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.IsLeftOpenedBetween(5.0, double.NaN, 10.0)))
            .Should()
            .ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.IsRightOpenedBetween(double.NaN, double.NaN, 10.0)))
            .Should()
            .ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.IsRightOpenedBetween(double.NaN, 0.0, 10.0)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.HaveAllItemsInRange([double.NaN], 0.0, 10.0)))
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.HaveAllItemsInRange([double.NaN], double.NaN, 10.0)))
            .Should()
            .ThrowExactly<ArgumentException>();
    }

    [Fact]
    public void should_throw_argument_null_exception_with_caller_param_name_when_have_all_items_in_range_is_null()
    {
        IEnumerable<int>? items = null;

        ((Action)(() => Argument.HaveAllItemsInRange(items!, 0, 10)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(items));
    }

    private static void _AssertThrows<TException>(
        Action defaultCall,
        Action customCall,
        string defaultMessage,
        string customMessage
    )
        where TException : Exception
    {
        defaultCall.Should().ThrowExactly<TException>().WithMessage(defaultMessage);
        customCall.Should().ThrowExactly<TException>().WithMessage(customMessage);
    }
}
