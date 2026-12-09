// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class EnsureTests
{
    [Fact]
    public void ensure_true_and_false()
    {
        Ensure.True(condition: true);
        Ensure.False(condition: false);
    }

    [Fact]
    public void should_throw_when_condition_is_reverse()
    {
        const bool trueCondition = false;
        const string customMessageEnsureTrue = $"Error {nameof(trueCondition)} not true.";

        _AssertThrows<InvalidOperationException>(
            () => Ensure.True(trueCondition),
            () => Ensure.True(trueCondition, customMessageEnsureTrue),
            "The condition \"trueCondition\" must be true.",
            customMessageEnsureTrue
        );

        const bool falseCondition = true;
        const string customMessageEnsureFalse = $"Error {nameof(trueCondition)} not false.";

        _AssertThrows<InvalidOperationException>(
            () => Ensure.False(falseCondition),
            () => Ensure.False(falseCondition, customMessageEnsureFalse),
            "The condition \"falseCondition\" must be false.",
            customMessageEnsureFalse
        );
    }

    [Fact]
    public void should_not_throw_when_not_disposed_not_disposed()
    {
        Ensure.NotDisposed(disposed: false, new object());
    }

    [Fact]
    public void should_throw_when_not_disposed_is_disposed()
    {
        const bool disposed = true;
        const bool isShutDown = true;
        object? nullObj = null;
        object strObj = "test string";
        var customObj = new TestDisposableObject();
        const string customMessage = "Custom disposal message";

        ((Action)(() => Ensure.NotDisposed(disposed, nullObj)))
            .Should()
            .ThrowExactly<ObjectDisposedException>()
            .WithMessage("Cannot access a disposed object.*");

        ((Action)(() => Ensure.NotDisposed(isShutDown, disposedValue: null)))
            .Should()
            .ThrowExactly<ObjectDisposedException>()
            .Which.ObjectName.Should()
            .Be("isShutDown");

        ((Action)(() => Ensure.NotDisposed(disposed, strObj)))
            .Should()
            .ThrowExactly<ObjectDisposedException>()
            .WithMessage("Cannot access a disposed object.*System.String*");

        ((Action)(() => Ensure.NotDisposed(disposed, new object(), customMessage)))
            .Should()
            .ThrowExactly<ObjectDisposedException>()
            .WithMessage($"*{customMessage}*");

        ((Action)(() => Ensure.NotDisposed(disposed, customObj)))
            .Should()
            .ThrowExactly<ObjectDisposedException>()
            .WithMessage("*Tests.EnsureTests+TestDisposableObject*");
    }

    [Fact]
    public void should_return_value_when_not_null_not_null()
    {
        const string reference = "value";
        Ensure.NotNull(reference).Should().Be("value");
        Ensure.NotNull((int?)5).Should().Be(5);
    }

    [Fact]
    public void should_throw_when_not_null_is_null()
    {
        const string? reference = null;
        int? value = null;

        _AssertThrows<InvalidOperationException>(
            () => Ensure.NotNull(reference),
            () => Ensure.NotNull(reference, "must be set"),
            "Expected \"reference\" to not be null.",
            "must be set"
        );

        ((Action)(() => Ensure.NotNull(value)))
            .Should()
            .ThrowExactly<InvalidOperationException>()
            .WithMessage("Expected \"value\" to not be null.");
    }

    [Fact]
    public void should_not_format_interpolated_message_when_true_condition_holds()
    {
        var formatted = 0;

        Ensure.True(condition: true, $"never built {_CountFormat(ref formatted)}");

        formatted.Should().Be(0);
    }

    [Fact]
    public void should_throw_with_invariant_interpolated_message_when_true_condition_fails()
    {
        const double ratio = 1.5;
        const int limit = 3;
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

        try
        {
            var action = () => Ensure.True(ratio > limit, $"Ratio {ratio} exceeds {limit:D2}.");
            action.Should().ThrowExactly<InvalidOperationException>().WithMessage("Ratio 1.5 exceeds 03.");
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void should_honor_alignment_and_format_in_interpolated_message_when_true_condition_fails()
    {
        object boxed = 7;
        const string text = "ab";

        var action = () =>
        {
            ReadOnlySpan<char> span = "xy";
            Ensure.True(
                condition: false,
                $"[{1:D2}][{2, 3}][{3, -4:D2}][{span}][{span, 3}][{text}][{text, -3}][{boxed}][{boxed, 3:D2}]"
            );
        };

        action
            .Should()
            .ThrowExactly<InvalidOperationException>()
            .WithMessage("[01][  2][03  ][xy][ xy][ab][ab ][7][ 07]");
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

    private static int _CountFormat(ref int formatted) => ++formatted;

    private sealed class TestDisposableObject;
}
