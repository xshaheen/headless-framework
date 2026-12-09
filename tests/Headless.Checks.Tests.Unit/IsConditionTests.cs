// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class IsConditionTests
{
    [Fact]
    public void should_not_throw_when_conditions_match()
    {
        Argument.IsTrue(1 < 2);
        Argument.IsFalse(1 > 2);
    }

    [Fact]
    public void should_throw_when_conditions_fail()
    {
        const int value = 5;

        ((Action)(() => Argument.IsTrue(value > 10)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("The condition \"value > 10\" must be true. (Parameter 'value > 10')");
        ((Action)(() => Argument.IsTrue(value > 10, "value too small")))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("value too small*");

        ((Action)(() => Argument.IsFalse(value < 10)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("The condition \"value < 10\" must be false. (Parameter 'value < 10')");
        ((Action)(() => Argument.IsFalse(value < 10, "value too large")))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("value too large*");
    }

    [Fact]
    public void should_not_format_interpolated_message_when_is_true_condition_holds()
    {
        var formatted = 0;

        Argument.IsTrue(condition: true, $"never built {_CountFormat(ref formatted)}", "value");

        formatted.Should().Be(0);
    }

    [Fact]
    public void should_throw_with_interpolated_message_and_param_name_when_is_true_condition_fails()
    {
        const int value = 5;
        const int minimum = 10;

        ((Action)(() => Argument.IsTrue(value > minimum, $"{value} is below {minimum}.", nameof(value))))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("5 is below 10. (Parameter 'value')")
            .Which.ParamName.Should()
            .Be("value");

        ((Action)(() => Argument.IsTrue(value > minimum, $"{value} is below {minimum}.")))
            .Should()
            .ThrowExactly<ArgumentException>()
            .Which.ParamName.Should()
            .Be("value > minimum");
    }

    private static int _CountFormat(ref int formatted) => ++formatted;
}
