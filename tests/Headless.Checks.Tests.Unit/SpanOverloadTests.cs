// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class SpanOverloadTests
{
    [Fact]
    public void is_not_empty_span_and_readonly_span_with_items_do_not_throw()
    {
        Span<int> intSpan = [1, 2, 3];
        ReadOnlySpan<int> readOnlyIntSpan = [1, 2, 3];
        string[] items = ["a", "b", "c"];
        Span<string> stringSpan = items;
        ReadOnlySpan<string> readOnlyStringSpan = items;

        Argument.IsNotEmpty(intSpan);
        Argument.IsNotEmpty(readOnlyIntSpan);
        Argument.IsNotEmpty(stringSpan);
        Argument.IsNotEmpty(readOnlyStringSpan);
    }

    [Fact]
    public void is_not_empty_empty_span_and_readonly_span_throw()
    {
        const string spanMessage = "Span cannot be empty";
        const string readOnlyMessage = "ReadOnlySpan cannot be empty";

        ((Action)(() => Argument.IsNotEmpty(Span<int>.Empty))).Should().ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.IsNotEmpty(Span<int>.Empty, spanMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"*{spanMessage}*");

        ((Action)(() => Argument.IsNotEmpty(ReadOnlySpan<int>.Empty))).Should().ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.IsNotEmpty(ReadOnlySpan<int>.Empty, readOnlyMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"*{readOnlyMessage}*");
    }

    [Fact]
    public void is_one_of_with_readonly_span_valid_argument_does_not_throw()
    {
        ReadOnlySpan<int> validInts = [1, 2, 3];
        string[] items = ["a", "b", "c"];
        ReadOnlySpan<string> validStrings = items;

        Argument.IsOneOf(2, validInts);
        Argument.IsOneOf("b", validStrings);
    }

    [Fact]
    public void is_one_of_with_readonly_span_invalid_argument_throws()
    {
        const string customMessage = "Value must be 1, 2, or 3";
        string[] items = ["a", "b", "c"];

        ((Action)(() => Argument.IsOneOf(5, [1, 2, 3]))).Should().ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.IsOneOf(5, [1, 2, 3], customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"*{customMessage}*");
        ((Action)(() => Argument.IsOneOf("d", items.AsSpan()))).Should().ThrowExactly<ArgumentException>();
    }
}
