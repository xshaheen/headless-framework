// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class IsCloseToTests
{
    [Theory]
    [InlineData(5, 7, 3)]
    [InlineData(5, 5, 0)]
    [InlineData(10, 8, 2)]
    public void should_return_value_when_is_close_to_within_delta(int value, int target, int delta)
    {
        Argument.IsCloseTo(value, target, delta).Should().Be(value);
    }

    [Fact]
    public void should_work_for_floating_point_when_is_close_to()
    {
        Argument.IsCloseTo(0.1 + 0.2, 0.3, 1e-9).Should().BeApproximately(0.3, 1e-9);
        Argument.IsCloseTo(1.0f, 1.05f, 0.1f).Should().Be(1.0f);
    }

    [Fact]
    public void should_throw_when_is_close_to_outside_delta()
    {
        const int value = 5;
        var action = () => Argument.IsCloseTo(value, 10, 2);

        action
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("The argument \"value\" = 5 must be within 2 of 10. (Parameter 'value')");
    }

    [Fact]
    public void should_treat_nan_as_not_close_when_is_close_to()
    {
        var action = () => Argument.IsCloseTo(double.NaN, 1.0, 0.5);
        action.Should().ThrowExactly<ArgumentException>();
    }

    [Theory]
    [InlineData(5, 10, 2)]
    [InlineData(0, 100, 50)]
    public void should_return_value_when_is_not_close_to_outside_delta(int value, int target, int delta)
    {
        Argument.IsNotCloseTo(value, target, delta).Should().Be(value);
    }

    [Fact]
    public void should_throw_when_is_not_close_to_within_delta()
    {
        const int value = 5;
        var action = () => Argument.IsNotCloseTo(value, 6, 2);

        action
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("The argument \"value\" = 5 must not be within 2 of 6. (Parameter 'value')");
    }

    [Fact]
    public void should_treat_nan_as_not_close_when_is_not_close_to()
    {
        Argument.IsNotCloseTo(double.NaN, 1.0, 0.5).Should().Be(double.NaN);
    }

    [Fact]
    public void should_not_false_positive_at_integer_extremes_when_is_close_to()
    {
        // The true distance (~4.29e9) overflows int's signed range; it must NOT be reported as "close" to a small delta.
        var closeAction = () => Argument.IsCloseTo(int.MaxValue, int.MinValue, 5);
        closeAction.Should().ThrowExactly<ArgumentException>();

        Argument.IsNotCloseTo(int.MaxValue, int.MinValue, 5).Should().Be(int.MaxValue);
    }

    [Fact]
    public void is_close_to_unsigned_delta_can_express_full_int_distance()
    {
        // The full int span distance is uint.MaxValue (4_294_967_295) — not expressible with a signed int delta.
        Argument.IsCloseTo(int.MaxValue, int.MinValue, uint.MaxValue).Should().Be(int.MaxValue);

        // A delta below the true distance still rejects it (and stays overflow-safe).
        var action = () => Argument.IsCloseTo(int.MaxValue, int.MinValue, 3_000_000_000u);
        action.Should().ThrowExactly<ArgumentException>();
    }

    [Fact]
    public void is_close_to_unsigned_delta_overloads_match_message_format()
    {
        const int value = 5;
        var action = () => Argument.IsCloseTo(value, 10, 2u);

        action
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("The argument \"value\" = 5 must be within 2 of 10. (Parameter 'value')");
    }

    [Fact]
    public void is_close_to_unsigned_delta_works_for_long()
    {
        Argument.IsCloseTo(100L, 90L, 20UL).Should().Be(100L);

        var action = () => Argument.IsCloseTo(100L, 50L, 10UL);
        action.Should().ThrowExactly<ArgumentException>();

        Argument.IsNotCloseTo(100L, 50L, 10UL).Should().Be(100L);
    }

    [Theory]
    [InlineData(5, 7)]
    [InlineData(7, 5)]
    public void unsigned_delta_overloads_measure_the_distance_in_both_directions(int value, int target)
    {
        // The distance is 2, so a delta of 2 (the inclusive bound) is close and a delta of 1 is not.
        Argument.IsCloseTo(value, target, 2u).Should().Be(value);
        Argument.IsCloseTo((long)value, target, 2UL).Should().Be(value);
        Argument.IsCloseTo((nint)value, target, (nuint)2).Should().Be(value);
        Argument.IsNotCloseTo(value, target, 1u).Should().Be(value);
        Argument.IsNotCloseTo((long)value, target, 1UL).Should().Be(value);
        Argument.IsNotCloseTo((nint)value, target, (nuint)1).Should().Be(value);

        _AssertThrows(() => Argument.IsCloseTo(value, target, 1u));
        _AssertThrows(() => Argument.IsCloseTo((long)value, target, 1UL));
        _AssertThrows(() => Argument.IsCloseTo((nint)value, target, (nuint)1));
        _AssertThrows(() => Argument.IsNotCloseTo(value, target, 2u));
        _AssertThrows(() => Argument.IsNotCloseTo((long)value, target, 2UL));
        _AssertThrows(() => Argument.IsNotCloseTo((nint)value, target, (nuint)2));
    }

    [Fact]
    public void should_not_overflow_on_distant_decimal_values()
    {
        Argument.IsNotCloseTo(decimal.MaxValue, -1m, 1m).Should().Be(decimal.MaxValue);
        Argument.IsNotCloseTo(decimal.MinValue, 1m, 1m).Should().Be(decimal.MinValue);
        Argument.IsNotCloseTo(decimal.MaxValue, decimal.MinValue, decimal.MaxValue).Should().Be(decimal.MaxValue);
        Argument.IsCloseTo(decimal.MaxValue - 1m, -1m, decimal.MaxValue).Should().Be(decimal.MaxValue - 1m);

        _AssertThrows(() => Argument.IsCloseTo(decimal.MaxValue, decimal.MinValue, 1m));
        _AssertThrows(() => Argument.IsCloseTo(decimal.MaxValue, -1m, decimal.MaxValue));
    }

    [Fact]
    public void should_treat_infinities_as_not_close_even_with_infinite_delta()
    {
        _AssertThrows(() => Argument.IsCloseTo(double.PositiveInfinity, 0.0, double.PositiveInfinity));
        _AssertThrows(() => Argument.IsCloseTo(double.NegativeInfinity, 0.0, double.PositiveInfinity));
        _AssertThrows(() => Argument.IsCloseTo(0.0, double.PositiveInfinity, double.PositiveInfinity));
        _AssertThrows(() => Argument.IsCloseTo(float.PositiveInfinity, 0f, float.PositiveInfinity));

        Argument
            .IsNotCloseTo(double.PositiveInfinity, 0.0, double.PositiveInfinity)
            .Should()
            .Be(double.PositiveInfinity);
        Argument
            .IsNotCloseTo(double.NegativeInfinity, 0.0, double.PositiveInfinity)
            .Should()
            .Be(double.NegativeInfinity);
        Argument.IsNotCloseTo(0.0, double.PositiveInfinity, double.PositiveInfinity).Should().Be(0.0);
    }

    private static void _AssertThrows(Action action) => action.Should().ThrowExactly<ArgumentException>();
}
