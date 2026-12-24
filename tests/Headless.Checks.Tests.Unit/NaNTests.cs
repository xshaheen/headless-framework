// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class NaNTests
{
    [Fact]
    public void should_throw_when_is_nan_receives_non_nan_value()
    {
        const double zero = 0;
        var positive = Random.Shared.NextDouble() + Random.Shared.Next(1, int.MaxValue - 1);
        var negative = -1 * (Random.Shared.NextDouble() + Random.Shared.Next(1, int.MaxValue - 1));

        ((Action)(() => Argument.IsNaN(zero))).Should().Throw<ArgumentException>().WithParameterName(nameof(zero));
        ((Action)(() => Argument.IsNaN(positive)))
            .Should()
            .Throw<ArgumentException>()
            .WithParameterName(nameof(positive));
        ((Action)(() => Argument.IsNaN(negative)))
            .Should()
            .Throw<ArgumentException>()
            .WithParameterName(nameof(negative));
    }

    [Fact]
    public void should_not_throw_when_is_nan_receives_nan_value()
    {
        Argument.IsNaN(double.NaN).Should().Be(double.NaN);
        Argument.IsNaN(float.NaN).Should().Be(float.NaN);
    }

    [Fact]
    public void should_throw_when_is_not_nan_receives_nan_value()
    {
        const double doubleNaN = double.NaN;
        const float floatNaN = float.NaN;

        ((Action)(() => Argument.IsNotNaN(doubleNaN)))
            .Should()
            .Throw<ArgumentException>()
            .WithParameterName(nameof(doubleNaN));
        ((Action)(() => Argument.IsNotNaN(floatNaN)))
            .Should()
            .Throw<ArgumentException>()
            .WithParameterName(nameof(floatNaN));
    }

    [Fact]
    public void should_not_throw_when_is_not_nan_receives_non_nan_value()
    {
        var positive = Random.Shared.NextDouble() + Random.Shared.Next(1, int.MaxValue - 1);
        var negative = -1 * (Random.Shared.NextDouble() + Random.Shared.Next(1, int.MaxValue - 1));

        Argument.IsNotNaN(0d).Should().Be(0d);
        Argument.IsNotNaN(positive).Should().Be(positive);
        Argument.IsNotNaN(negative).Should().Be(negative);
    }
}
