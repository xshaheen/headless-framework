// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Numerics;
using Headless.Checks;
using Tests.Helpers;

namespace Tests;

public sealed class IsNegativeOrZeroTests
{
    private readonly InputsTestArgument _validValues = new()
    {
        IntValue = -5,
        DecimalValue = 0,
        DoubleValue = 0,
        FloatValue = -1f,
        TimeSpanValue = TimeSpan.FromDays(-5),
    };

    [Fact]
    public void should_return_same_value_when_is_negative_or_zero_positive()
    {
        Argument.IsNegativeOrZero(_validValues.IntValue).Should().Be(_validValues.IntValue);
        Argument.IsNegativeOrZero(_validValues.DecimalValue).Should().Be(_validValues.DecimalValue);
        Argument.IsNegativeOrZero(_validValues.DoubleValue).Should().Be(_validValues.DoubleValue);
        Argument.IsNegativeOrZero(_validValues.FloatValue).Should().Be(_validValues.FloatValue);
        Argument.IsNegativeOrZero(_validValues.TimeSpanValue).Should().Be(_validValues.TimeSpanValue);
    }

    public enum NumericKind
    {
        Short,
        Int,
        Long,
        Float,
        Double,
        TimeSpan,
    }

    [Theory]
    [InlineData(NumericKind.Short)]
    [InlineData(NumericKind.Int)]
    [InlineData(NumericKind.Long)]
    [InlineData(NumericKind.Float)]
    [InlineData(NumericKind.Double)]
    [InlineData(NumericKind.TimeSpan)]
    public void should_throw_argument_out_of_range_exception_when_is_negative_or_zero_receives_positive(
        NumericKind kind
    )
    {
        switch (kind)
        {
            case NumericKind.Short:
                _AssertNegativeOrZeroThrows((short)3);
                break;
            case NumericKind.Int:
                _AssertNegativeOrZeroThrows(3);
                break;
            case NumericKind.Long:
                _AssertNegativeOrZeroThrows(5L);
                break;
            case NumericKind.Float:
                _AssertNegativeOrZeroThrows(5.5f);
                break;
            case NumericKind.Double:
                _AssertNegativeOrZeroThrows(7.5);
                break;
            case NumericKind.TimeSpan:
                _AssertNegativeOrZeroThrows(TimeSpan.FromSeconds(10));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private static void _AssertNegativeOrZeroThrows<T>(T value)
        where T : INumber<T>
    {
        const string message = "Error argument must be negative or zero.";
        ((Action)(() => Argument.IsNegativeOrZero(value))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsNegativeOrZero(value, message)))
            .Should()
            .Throw<ArgumentOutOfRangeException>()
            .WithMessage($"{message} (Parameter 'value')");
    }

    private static void _AssertNegativeOrZeroThrows(TimeSpan value)
    {
        const string message = "Error argument must be negative or zero.";
        ((Action)(() => Argument.IsNegativeOrZero(value))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsNegativeOrZero(value, message)))
            .Should()
            .Throw<ArgumentOutOfRangeException>()
            .WithMessage($"{message} (Parameter 'value')");
    }
}
