// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class IsNotDefault
{
    [Fact]
    public void should_return_or_pass_when_default_guards_succeed()
    {
        Argument.IsDefault(0);
        Argument.IsNotDefault(10).Should().Be(10);
        Argument.IsNotDefault((int?)15).Should().Be(15);
        Argument.IsNotDefault((int?)null).Should().BeNull();
    }

    [Fact]
    public void should_throw_when_is_default_receives_non_default()
    {
        const int argument = 5;
        var customMessage = $"Error {nameof(argument)} = {argument} is not default for int.";

        ((Action)(() => Argument.IsDefault(argument)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("The argument \"argument\" must be default. (Parameter 'argument')");

        ((Action)(() => Argument.IsDefault(argument, customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"{customMessage} (Parameter 'argument')");
    }

    [Fact]
    public void should_throw_when_is_not_default_receives_default()
    {
        const int argument = 0;
        var customMessage = $"Error {nameof(argument)} = {argument} is default for int.";

        ((Action)(() => Argument.IsNotDefault(argument)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(
                "The argument \"argument\" can NOT be the default value of <System.Int32>. (Parameter 'argument')"
            );

        ((Action)(() => Argument.IsNotDefault(argument, customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"{customMessage} (Parameter 'argument')");
    }

    [Fact]
    public void should_throw_when_is_not_default_nullable_value_is_default()
    {
        int? argument = 0;

        ((Action)(() => Argument.IsNotDefault(argument)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(
                "The argument \"argument\" can NOT be the default value of <System.Int32>. (Parameter 'argument')"
            );
    }
}
