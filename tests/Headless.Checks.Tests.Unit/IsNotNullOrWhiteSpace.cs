// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class IsNotNullOrWhiteSpace
{
    [Fact]
    public void should_return_argument_when_valid()
    {
        Argument.IsNotNullOrWhiteSpace("valid").Should().Be("valid");
    }

    [Fact]
    public void should_throw_when_argument_is_null_empty_or_white_space()
    {
        const string? nullArgument = null;
        const string nullMessage = "Error argument is null";
        _AssertThrows<ArgumentNullException>(
            () => Argument.IsNotNullOrWhiteSpace(nullArgument),
            () => Argument.IsNotNullOrWhiteSpace(nullArgument, nullMessage),
            $"Required argument \"{nameof(nullArgument)}\" was null. (Parameter '{nameof(nullArgument)}')",
            $"{nullMessage} (Parameter '{nameof(nullArgument)}')"
        );

        const string emptyArgument = "";
        const string emptyMessage = "Error argument is empty";
        _AssertThrows<ArgumentException>(
            () => Argument.IsNotNullOrWhiteSpace(emptyArgument),
            () => Argument.IsNotNullOrWhiteSpace(emptyArgument, emptyMessage),
            $"Required argument \"{nameof(emptyArgument)}\" was empty. (Parameter '{nameof(emptyArgument)}')",
            $"{emptyMessage} (Parameter '{nameof(emptyArgument)}')"
        );

        const string argument = "   ";
        _AssertThrows<ArgumentException>(
            () => Argument.IsNotNullOrWhiteSpace(argument),
            () => Argument.IsNotNullOrWhiteSpace(argument, emptyMessage),
            $"Required argument \"{nameof(argument)}\" was empty or white space. (Parameter '{nameof(argument)}')",
            $"{emptyMessage} (Parameter '{nameof(argument)}')"
        );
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
