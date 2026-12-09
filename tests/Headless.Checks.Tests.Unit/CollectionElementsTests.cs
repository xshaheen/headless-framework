// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class CollectionElementsTests
{
    [Fact]
    public void should_return_argument_when_elements_are_valid()
    {
        IReadOnlyCollection<string?> valid = ["value1", "value2", "value3"];
        IReadOnlyCollection<string?> empty = [];

        Argument.HasNoNulls(valid).Should().Equal(valid);
        Argument.HasNoNulls(empty).Should().BeEmpty();
        Argument.HasNoNullOrEmptyElements(valid).Should().Equal(valid);
        Argument.HasNoNullOrWhiteSpaceElements(valid).Should().Equal(valid);
    }

    [Fact]
    public void has_no_nulls_throws_when_collection_contains_null_or_is_null()
    {
        IReadOnlyCollection<string?> argument = ["value1", null, "value3"];
        const string customMessage = "The collection must not contains null elements.";

        _AssertThrows<ArgumentException>(
            () => Argument.HasNoNulls(argument),
            () => Argument.HasNoNulls(argument, customMessage),
            "The argument \"argument\" cannot contains null elements. (Parameter 'argument')",
            $"{customMessage} (Parameter 'argument')"
        );

        // Test array overload specifically.
        string?[] array = ["value1", null, "value3"];
        ((Action)(() => Argument.HasNoNulls(array))).Should().ThrowExactly<ArgumentException>();

        // Variable intentionally NOT named "argument" to catch param-name mis-binding.
        IReadOnlyCollection<string?>? roles = null;
        const string nullMessage = "roles collection is required";

        _AssertThrows<ArgumentNullException>(
            () => Argument.HasNoNulls(roles),
            () => Argument.HasNoNulls(roles, nullMessage),
            $"Required argument \"{nameof(roles)}\" was null. (Parameter '{nameof(roles)}')",
            $"{nullMessage} (Parameter '{nameof(roles)}')"
        );
    }

    [Fact]
    public void has_no_null_or_empty_elements_throws_when_collection_contains_empty()
    {
        IReadOnlyCollection<string?> argument = ["value1", "", "value3"];
        const string customMessage = "The collection must not contains empty elements.";

        _AssertThrows<ArgumentException>(
            () => Argument.HasNoNullOrEmptyElements(argument),
            () => Argument.HasNoNullOrEmptyElements(argument, customMessage),
            "The argument \"argument\" cannot contains empty elements. (Parameter 'argument')",
            $"{customMessage} (Parameter 'argument')"
        );
    }

    [Theory]
    [InlineData(" ")]
    [InlineData(null)]
    public void has_no_null_or_white_space_elements_throws_for_invalid_element(string? invalidElement)
    {
        IReadOnlyCollection<string?> argument = ["value1", invalidElement, "value3"];
        const string customMessage = "The collection must not contains white space elements.";

        _AssertThrows<ArgumentException>(
            () => Argument.HasNoNullOrWhiteSpaceElements(argument),
            () => Argument.HasNoNullOrWhiteSpaceElements(argument, customMessage),
            "The argument \"argument\" cannot contains empty or white space elements. (Parameter 'argument')",
            $"{customMessage} (Parameter 'argument')"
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
