// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class IsNotNullOrEmptyTests
{
    [Fact]
    public void is_not_null_or_empty_returns_valid_inputs()
    {
        IReadOnlyCollection<int> readOnlyCollection = [1, 2, 3];
        IEnumerable<int> enumerable = new List<int> { 1, 2, 3 };

        Argument.IsNotNullOrEmpty("valid input").Should().Be("valid input");
        Argument.IsNotNullOrEmpty("   ").Should().Be("   ");
        Argument.IsNotNullOrEmpty(readOnlyCollection).Should().Equal(readOnlyCollection);
        Argument.IsNotNullOrEmpty(enumerable).Should().Equal(enumerable);
    }

    [Fact]
    public void is_not_null_or_empty_throws_for_null_or_empty_string()
    {
        const string? argumentNull = null;
        const string argumentEmpty = "";
        const string nullCustomMessage = "Error is null";
        const string emptyCustomMessage = "Error is empty";

        _AssertThrows<ArgumentNullException>(
            () => Argument.IsNotNullOrEmpty(argumentNull),
            () => Argument.IsNotNullOrEmpty(argumentNull, nullCustomMessage),
            "Required argument \"argumentNull\" was null. (Parameter 'argumentNull')",
            $"{nullCustomMessage} (Parameter 'argumentNull')"
        );

        _AssertThrows<ArgumentException>(
            () => Argument.IsNotNullOrEmpty(argumentEmpty),
            () => Argument.IsNotNullOrEmpty(argumentEmpty, emptyCustomMessage),
            "Required argument \"argumentEmpty\" was empty. (Parameter 'argumentEmpty')",
            $"{emptyCustomMessage} (Parameter 'argumentEmpty')"
        );
    }

    [Fact]
    public void is_not_null_or_empty_throws_for_null_or_empty_readonly_collection()
    {
        IReadOnlyCollection<int>? argumentNull = null;
        IReadOnlyCollection<int> argumentEmpty = [];
        const string nullCustomMessage = "Error collection is null";
        const string emptyCustomMessage = "Error collection is empty";

        _AssertThrows<ArgumentNullException>(
            () => Argument.IsNotNullOrEmpty(argumentNull),
            () => Argument.IsNotNullOrEmpty(argumentNull, nullCustomMessage),
            "Required argument \"argumentNull\" was null. (Parameter 'argumentNull')",
            $"{nullCustomMessage} (Parameter 'argumentNull')"
        );

        _AssertThrows<ArgumentException>(
            () => Argument.IsNotNullOrEmpty(argumentEmpty),
            () => Argument.IsNotNullOrEmpty(argumentEmpty, emptyCustomMessage),
            "Required argument \"argumentEmpty\" was empty. (Parameter 'argumentEmpty')",
            $"{emptyCustomMessage} (Parameter 'argumentEmpty')"
        );
    }

    [Fact]
    public void is_not_null_or_empty_throws_for_null_or_empty_enumerable()
    {
        IEnumerable<int>? argumentNull = null;
        IEnumerable<int> argumentEmpty = new List<int>();
        const string nullCustomMessage = "Error elements are null";
        const string emptyCustomMessage = "Error elements are empty";

        _AssertThrows<ArgumentNullException>(
            () => Argument.IsNotNullOrEmpty(argumentNull),
            () => Argument.IsNotNullOrEmpty(argumentNull, nullCustomMessage),
            "Required argument \"argumentNull\" was null. (Parameter 'argumentNull')",
            $"{nullCustomMessage} (Parameter 'argumentNull')"
        );

        _AssertThrows<ArgumentException>(
            () => Argument.IsNotNullOrEmpty(argumentEmpty),
            () => Argument.IsNotNullOrEmpty(argumentEmpty, emptyCustomMessage),
            "Required argument \"argumentEmpty\" was empty. (Parameter 'argumentEmpty')",
            $"{emptyCustomMessage} (Parameter 'argumentEmpty')"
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
