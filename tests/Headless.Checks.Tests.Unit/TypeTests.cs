// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class TypeTests
{
    [Fact]
    public void should_not_throw_when_type_guards_match()
    {
        Argument.IsOfType<int>(123);
        Argument.IsNotOfType<int>("string value");
        Argument.IsAssignableToType<string>("string value");
        Argument.IsNotAssignableToType<string>(123);
    }

    [Fact]
    public void should_throw_when_string_fails_int_or_not_assignable_to_string_guards()
    {
        object testArgument = "string value";

        ((Action)(() => Argument.IsOfType<int>(testArgument)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(
                "The argument \"testArgument\" must be of type <System.Int32>. (Actual type <System.String>) (Parameter 'testArgument')"
            );

        ((Action)(() => Argument.IsNotAssignableToType<string>(testArgument)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(
                "The argument \"testArgument\" must NOT be assignable to <System.String>. (Parameter 'testArgument')"
            );
    }

    [Fact]
    public void should_throw_when_int_fails_not_of_type_or_assignable_to_string_guards()
    {
        object testArgument = 123;

        ((Action)(() => Argument.IsNotOfType<int>(testArgument)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(
                "The argument \"testArgument\" must NOT be of type <System.Int32>. (Parameter 'testArgument')"
            );

        ((Action)(() => Argument.IsAssignableToType<string>(testArgument)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(
                "The argument \"testArgument\" must be assignable to <System.String>. (Actual type <System.Int32>) (Parameter 'testArgument')"
            );
    }
}
