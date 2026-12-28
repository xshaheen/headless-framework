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

    [Fact]
    public void should_throw_argument_null_exception_when_argument_or_type_is_null()
    {
        object? value = null;
        Type? targetType = null;

        ((Action)(() => Argument.IsOfType<int>(value!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(value));
        ((Action)(() => Argument.IsOfType(value!, typeof(int))))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(value));
        ((Action)(() => Argument.IsOfType(123, targetType!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName("type");

        ((Action)(() => Argument.IsNotOfType<int>(value!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(value));
        ((Action)(() => Argument.IsNotOfType(value!, typeof(int))))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(value));
        ((Action)(() => Argument.IsNotOfType(123, targetType!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName("type");

        ((Action)(() => Argument.IsAssignableToType<string>(value!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(value));
        ((Action)(() => Argument.IsAssignableToType(value!, typeof(string))))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(value));
        ((Action)(() => Argument.IsAssignableToType(123, targetType!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName("type");

        ((Action)(() => Argument.IsNotAssignableToType<string>(value!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(value));
        ((Action)(() => Argument.IsNotAssignableToType(value!, typeof(string))))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName(nameof(value));
        ((Action)(() => Argument.IsNotAssignableToType(123, targetType!)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName("type");
    }
}
