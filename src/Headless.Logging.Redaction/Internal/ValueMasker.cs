// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.Logging.Internal;

/// <summary>Decides how a log value is scanned, so every channel masks the same values the same way.</summary>
internal static class ValueMasker
{
    public delegate bool SpanMatcher<in TState>(ReadOnlySpan<char> text, TState state);

    /// <summary>
    /// Returns <paramref name="value"/> itself when its text has no match; otherwise its masked text. A non-string value is
    /// scanned in its invariant text form. A value whose text or mask throws becomes a placeholder naming the exception
    /// type, so the unscanned value never reaches a provider.
    /// </summary>
    public static object? Mask<TState>(
        object? value,
        Func<string, TState, string> mask,
        TState state,
        SpanMatcher<TState>? mightMatch = null
    )
    {
        try
        {
            return _Mask(value, mask, state, mightMatch);
        }
#pragma warning disable CA1031 // A log call is the boundary: an exception's virtual ToString or a redactor can throw, and the entry still logs.
        catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
        {
            return value is null ? null : RedactionFailure.Text(value, ex);
        }
    }

    private static object? _Mask<TState>(
        object? value,
        Func<string, TState, string> mask,
        TState state,
        SpanMatcher<TState>? mightMatch
    )
    {
        switch (value)
        {
            case null:
                return null;
            case string text:
                var masked = mask(text, state);
                return string.Equals(masked, text, StringComparison.Ordinal) ? text : masked;
        }

        // These render to text no value shape can hide in, so formatting them would only cost an allocation.
        // Integers are still scanned: a 14-digit id held as a long renders as that id.
        if (value is bool or Guid or Enum or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan)
        {
            return value;
        }

        // Format numbers and other span-formattable values on the stack so non-matching values allocate no string.
        if (mightMatch is not null && value is ISpanFormattable spanFormattable)
        {
            Span<char> buffer = stackalloc char[128];

            if (spanFormattable.TryFormat(buffer, out var charsWritten, default, CultureInfo.InvariantCulture))
            {
                var span = buffer[..charsWritten];

                if (!mightMatch(span, state))
                {
                    return value;
                }

                var text = new string(span);
                var masked = mask(text, state);

                return string.Equals(masked, text, StringComparison.Ordinal) ? value : masked;
            }
        }

        var formatted = Convert.ToString(value, CultureInfo.InvariantCulture);

        if (formatted is null)
        {
            return value;
        }

        var scrubbed = mask(formatted, state);

        return string.Equals(scrubbed, formatted, StringComparison.Ordinal) ? value : scrubbed;
    }
}
