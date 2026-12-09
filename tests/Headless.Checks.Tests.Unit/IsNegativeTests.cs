// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Numerics;
using Headless.Checks;
using Tests.Helpers;

namespace Tests;

public sealed class IsNegativeTests
{
    private readonly InputsTestArgument _validValues = new()
    {
        IntValue = -5,
        DecimalValue = -9.5m,
        DoubleValue = -9,
        FloatValue = -1f,
        TimeSpanValue = TimeSpan.FromDays(-5),
    };

    [Fact]
    public void should_return_same_value_when_is_negative_positive()
    {
        Argument.IsNegative(_validValues.IntValue).Should().Be(_validValues.IntValue);
        Argument.IsNegative(_validValues.DecimalValue).Should().Be(_validValues.DecimalValue);
        Argument.IsNegative(_validValues.DoubleValue).Should().Be(_validValues.DoubleValue);
        Argument.IsNegative(_validValues.FloatValue).Should().Be(_validValues.FloatValue);
        Argument.IsNegative(_validValues.TimeSpanValue).Should().Be(_validValues.TimeSpanValue);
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
    public void should_throw_argument_out_of_range_exception_when_is_negative_receives_positive(NumericKind kind)
    {
        switch (kind)
        {
            case NumericKind.Short:
                _AssertNegativeThrows((short)5);
                break;
            case NumericKind.Int:
                _AssertNegativeThrows(5);
                break;
            case NumericKind.Long:
                _AssertNegativeThrows(5L);
                break;
            case NumericKind.Float:
                _AssertNegativeThrows(5.5f);
                break;
            case NumericKind.Double:
                _AssertNegativeThrows(7.5);
                break;
            case NumericKind.TimeSpan:
                _AssertNegativeThrows(TimeSpan.FromSeconds(10));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    [Fact]
    public void should_throw_argument_exception_when_is_not_of_type_argument_is_of_type()
    {
        object argument = "test";
        const string customMessage = $"Error {nameof(argument)} is string";

        ((Action)(() => Argument.IsNotOfType<string>(argument)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("The argument \"argument\" must NOT be of type <System.String>. (Parameter 'argument')");

        ((Action)(() => Argument.IsNotOfType<string>(argument, customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"{customMessage} (Parameter 'argument')");
    }

    private static void _AssertNegativeThrows<T>(T value)
        where T : INumber<T>
    {
        const string message = "Error argument must be negative.";
        ((Action)(() => Argument.IsNegative(value))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsNegative(value, message)))
            .Should()
            .Throw<ArgumentOutOfRangeException>()
            .WithMessage($"{message} (Parameter 'value')");
    }

    private static void _AssertNegativeThrows(TimeSpan value)
    {
        const string message = "Error argument must be negative.";
        ((Action)(() => Argument.IsNegative(value))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsNegative(value, message)))
            .Should()
            .Throw<ArgumentOutOfRangeException>()
            .WithMessage($"{message} (Parameter 'value')");
    }
}
