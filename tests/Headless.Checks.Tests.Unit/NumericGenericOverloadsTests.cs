// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Numerics;
using Headless.Checks;

namespace Tests;

public sealed class NumericGenericOverloadsTests
{
    [Fact]
    public void is_positive_generic_numeric_overloads()
    {
        BigInteger positiveBig = new(12345);
        BigInteger negativeBig = new(-12345);
        var positiveHalf = (Half)5.5;
        var negativeHalf = (Half)(-5.5);

        Argument.IsPositive(positiveBig).Should().Be(positiveBig);
        Argument.IsPositive(positiveHalf).Should().Be(positiveHalf);

        ((Action)(() => Argument.IsPositive(0u))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsPositive(negativeBig))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsPositive(negativeHalf))).Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void is_negative_generic_numeric_overloads()
    {
        BigInteger negativeBig = new(-12345);
        BigInteger positiveBig = new(12345);
        var negativeHalf = (Half)(-5.5);
        var positiveHalf = (Half)5.5;

        Argument.IsNegative(negativeBig).Should().Be(negativeBig);
        Argument.IsNegative(negativeHalf).Should().Be(negativeHalf);

        ((Action)(() => Argument.IsNegative(positiveBig))).Should().ThrowExactly<ArgumentOutOfRangeException>();
        ((Action)(() => Argument.IsNegative(positiveHalf))).Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void or_zero_generic_numeric_overloads_accept_zero()
    {
        Argument.IsPositiveOrZero(Half.Zero).Should().Be(Half.Zero);
        Argument.IsNegativeOrZero(Half.Zero).Should().Be(Half.Zero);
    }
}
