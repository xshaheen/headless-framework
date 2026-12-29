// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Headless.Checks;
using RegexPatterns = Headless.RegexPatterns;

namespace System;

/// <summary>General-purpose extension methods for <see cref="string"/> and character sequences.</summary>
public static class HeadlessStringExtensions
{
    private static readonly SearchValues<char> _InvisibleFormattingMarks = SearchValues.Create(
        "\u061C\u200B\u200C\u200D\u200E\u200F\u202A\u202B\u202C\u202D\u202E\u2060\u2066\u2067\u2068\u2069\uFEFF"
    );

    /// <summary>
    /// Limits string length to a specified value by discarding any trailing characters after the specified length.
    /// </summary>
    /// <param name="input">The <see cref="string" /> value to limit to a specified length.</param>
    /// <param name="maxLength">The maximum length allowed for <paramref name="input"/>.</param>
    /// <returns>
    /// The <paramref name="input" /> string if its length is lesser or equal than
    /// <paramref name="maxLength"/>; otherwise first <c>n</c> characters of the <paramref name="input" />,
    /// where <c>n</c> is equal to <paramref name="maxLength"/>.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="maxLength"/> is negative.</exception>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? TruncateEnd(this string? input, int maxLength)
    {
        Argument.IsPositiveOrZero(maxLength);

        if (input is null)
        {
            return null;
        }

        if (input.Length <= maxLength)
        {
            return input;
        }

        // Back off one char when the cut would split a surrogate pair, avoiding a trailing lone surrogate.
        var end = _SplitsSurrogatePair(input, maxLength) ? maxLength - 1 : maxLength;

        return input[..end];
    }

    /// <summary>
    /// Keeps the first <paramref name="visibleLength"/> characters of <paramref name="input"/> and replaces the rest
    /// with <paramref name="mask"/>, so a log can name a token or identifier by its prefix without carrying it whole.
    /// </summary>
    /// <param name="input">The value to mask.</param>
    /// <param name="visibleLength">How many leading characters stay readable.</param>
    /// <param name="mask">The text that stands for the hidden characters. Defaults to <c>***</c>.</param>
    /// <returns>
    /// <see langword="null"/> for <see langword="null"/>; <paramref name="mask"/> alone when <paramref name="input"/> is
    /// no longer than <paramref name="visibleLength"/>, because showing all of a short value would hide nothing;
    /// otherwise the prefix followed by <paramref name="mask"/>.
    /// </returns>
    /// <remarks>The prefix never ends inside a surrogate pair, so the result is always valid UTF-16.</remarks>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? MaskEnd(this string? input, int visibleLength, string mask = "***")
    {
        Argument.IsPositiveOrZero(visibleLength);
        Argument.IsNotNull(mask);

        if (input is null)
        {
            return null;
        }

        if (input.Length <= visibleLength)
        {
            return mask;
        }

        var end = _SplitsSurrogatePair(input, visibleLength) ? visibleLength - 1 : visibleLength;

        return string.Concat(input.AsSpan(0, end), mask);
    }

    /// <summary>
    /// Limits string length to a specified value by discarding a number of trailing characters and adds a specified
    /// suffix (ex "...") if any characters were discarded.
    /// </summary>
    /// <param name="input">The <see cref="string" /> value to limit to a specified length.</param>
    /// <param name="maxLength">The maximum length allowed for <paramref name="input"/>.</param>
    /// <param name="suffix">The suffix added to the result if any characters are discarded.</param>
    /// <returns>
    /// The <paramref name="input" /> string if its length is lesser or equal than
    /// <paramref name="maxLength"/>; otherwise first <c>n</c> characters of the <paramref name="input" />
    /// followed by <paramref name="suffix" />, where <c>n</c> is equal to <paramref name="maxLength"/> - length of
    /// <paramref name="suffix"/>.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="maxLength"/> is negative.</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="suffix"/> is <see langword="null"/>.</exception>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? TruncateEnd(this string? input, int maxLength, string suffix)
    {
        Argument.IsPositiveOrZero(maxLength);
        Argument.IsNotNull(suffix);

        if (input is null)
        {
            return null;
        }

        if (input.Length == 0 || maxLength == 0)
        {
            return string.Empty;
        }

        if (input.Length <= maxLength)
        {
            return input;
        }

        if (maxLength <= suffix.Length)
        {
            var suffixEnd = _SplitsSurrogatePair(suffix, maxLength) ? maxLength - 1 : maxLength;

            return suffix[..suffixEnd];
        }

        var cut = maxLength - suffix.Length;

        // Back off one char when the cut would split a surrogate pair, avoiding a lone surrogate before the suffix.
        if (_SplitsSurrogatePair(input, cut))
        {
            cut--;
        }

        return input[..cut] + suffix;
    }

    /// <summary>
    /// Limits string length to a specified value by discarding any starting characters before the specified length.
    /// </summary>
    /// <param name="input">The <see cref="string" /> value to limit to a specified length.</param>
    /// <param name="maxLength">The maximum length allowed for <paramref name="input"/>.</param>
    /// <returns>
    /// The <paramref name="input" /> string if its length is lesser or equal than
    /// <paramref name="maxLength"/>; otherwise last <c>n</c> characters of the <paramref name="input" />,
    /// where <c>n</c> is equal to <paramref name="maxLength"/>.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="maxLength"/> is negative.</exception>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? TruncateStart(this string? input, int maxLength)
    {
        Argument.IsPositiveOrZero(maxLength);

        if (input is null)
        {
            return null;
        }

        if (input.Length <= maxLength)
        {
            return input;
        }

        var start = input.Length - maxLength;

        // Advance one char when the cut would split a surrogate pair, avoiding a leading lone low surrogate.
        if (_SplitsSurrogatePair(input, start))
        {
            start++;
        }

        return input[start..];
    }

    // True when cutting input at the given index would split a UTF-16 surrogate pair
    // (a high surrogate immediately before the cut and its low surrogate at the cut).
    private static bool _SplitsSurrogatePair(string input, int index)
    {
        return index > 0
            && index < input.Length
            && char.IsHighSurrogate(input[index - 1])
            && char.IsLowSurrogate(input[index]);
    }

    /// <summary>
    /// Indicates whether the specified string is <see langword="null"/> or an <see cref="string.Empty">Empty</see> string.
    /// </summary>
    /// <param name="input">The string to test.</param>
    /// <returns>
    /// <see langword="true"/> if the <paramref name="input"/> is <see langword="null"/> or an empty string (""); otherwise, <see langword="false"/>.
    /// </returns>
    /// <seealso cref="string.IsNullOrEmpty" />
    [SystemPure]
    public static bool IsNullOrEmpty([NotNullWhen(false)] this string? input)
    {
        return string.IsNullOrEmpty(input);
    }

    /// <summary>
    /// Indicates whether a specified string is <see langword="null"/>, empty, or consists only of white-space characters.
    /// </summary>
    /// <param name="input">A <see cref="string" /> value.</param>
    /// <returns>
    /// <see langword="true"/> if the value parameter is <see langword="null"/> or <see cref="string.Empty" />, or if <paramref name="input"/> consists exclusively of white-space characters.
    /// </returns>
    /// <seealso cref="string.IsNullOrWhiteSpace" />
    [SystemPure]
    public static bool IsNullOrWhiteSpace([NotNullWhen(false)] this string? input)
    {
        return string.IsNullOrWhiteSpace(input);
    }

    /// <summary>Return the specified string if it is not <see cref="string.Empty">Empty</see>, or <see langword="null"/> otherwise.</summary>
    /// <param name="input">The string to test.</param>
    /// <example>
    /// <c>var displayName = name.NullIfEmpty() ?? "Unknown";</c>
    /// </example>
    /// <returns>
    /// <paramref name="input"/> if it is not <see langword="null"/> or empty; otherwise, <see langword="null"/>.
    /// </returns>
    [SystemPure]
    public static string? NullIfEmpty(this string? input)
    {
        return !string.IsNullOrEmpty(input) ? input : null;
    }

    /// <summary>Return the specified string if it is not white-space characters, <see cref="string.Empty">Empty</see>, or <see langword="null"/> otherwise.</summary>
    /// <param name="input">The string to test.</param>
    /// <example>
    /// <c>var displayName = name.NullIfWhiteSpace() ?? "Unknown";</c>
    /// </example>
    /// <returns>
    /// <paramref name="input"/> if it is not <see langword="null"/>, empty, or exclusively white-space characters; otherwise, <see langword="null"/>.
    /// </returns>
    [SystemPure]
    public static string? NullIfWhiteSpace(this string? input)
    {
        return !string.IsNullOrWhiteSpace(input) ? input : null;
    }

    /// <summary>Converts all line endings in the string to <see cref="Environment.NewLine"/>.</summary>
    /// <param name="value">The string whose line endings are normalized.</param>
    /// <returns>A copy of <paramref name="value"/> with every <c>\r\n</c>, <c>\r</c>, and <c>\n</c> replaced by <see cref="Environment.NewLine"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="value"/> is <see langword="null"/>.</exception>
    [SystemPure]
    public static string NormalizeLineEndings(this string value)
    {
        Argument.IsNotNull(value);

        var span = value.AsSpan();
        var firstBreak = span.IndexOfAny('\r', '\n');

        // No line breaks: nothing to normalize, return the original instance.
        if (firstBreak < 0)
        {
            return value;
        }

        var newLine = Environment.NewLine;
        var sb = new StringBuilder(value.Length);

        // Copy the untouched prefix verbatim, then rewrite line breaks in a single pass.
        sb.Append(span[..firstBreak]);

        for (var i = firstBreak; i < value.Length; i++)
        {
            var c = value[i];

            if (c == '\r')
            {
                sb.Append(newLine);

                // Treat "\r\n" as a single line break.
                if (i + 1 < value.Length && value[i + 1] == '\n')
                {
                    i++;
                }
            }
            else if (c == '\n')
            {
                sb.Append(newLine);
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>Splits the string into lines using <see cref="Environment.NewLine"/> as the delimiter.</summary>
    /// <param name="input">The string to split.</param>
    /// <param name="options">Options to control whether empty entries are omitted from the result.</param>
    /// <returns>An array of substrings produced by splitting on <see cref="Environment.NewLine"/>.</returns>
    [SystemPure]
    public static string[] SplitToLines(this string input, StringSplitOptions options = StringSplitOptions.None)
    {
        return input.Split(Environment.NewLine, options);
    }

    /// <summary>Ensures the string starts with <paramref name="c"/>, prepending it if not already present.</summary>
    /// <param name="input">The string to check.</param>
    /// <param name="c">The character that must appear at the start.</param>
    /// <param name="comparisonType">The comparison rule used to test for the leading character.</param>
    /// <returns><paramref name="input"/> unchanged if it already starts with <paramref name="c"/>; otherwise <paramref name="c"/> prepended to <paramref name="input"/>.</returns>
    [SystemPure]
    public static string EnsureStartsWith(
        this string input,
        char c,
        StringComparison comparisonType = StringComparison.Ordinal
    )
    {
        // Compare via a single-char span to avoid allocating a one-char string for the non-ordinal path.
        ReadOnlySpan<char> needle = [c];

        var startsWithChar =
            comparisonType == StringComparison.Ordinal
                ? input.StartsWith(c, StringComparison.Ordinal)
                : input.AsSpan().StartsWith(needle, comparisonType);

        return startsWithChar ? input : c + input;
    }

    /// <summary>Ensures the string starts with <paramref name="suffix"/>, prepending it if not already present.</summary>
    /// <param name="input">The string to check.</param>
    /// <param name="suffix">The prefix string that must appear at the start.</param>
    /// <param name="comparisonType">The comparison rule used to test for the leading prefix.</param>
    /// <returns><paramref name="input"/> unchanged if it already starts with <paramref name="suffix"/>; otherwise <paramref name="suffix"/> prepended to <paramref name="input"/>.</returns>
    [SystemPure]
    public static string EnsureStartsWith(
        this string input,
        string suffix,
        StringComparison comparisonType = StringComparison.Ordinal
    )
    {
        return input.StartsWith(suffix, comparisonType) ? input : suffix + input;
    }

    /// <summary>Ensures the string ends with <paramref name="suffix"/>, appending it if not already present.</summary>
    /// <param name="input">The string to check.</param>
    /// <param name="suffix">The character that must appear at the end.</param>
    /// <param name="comparisonType">The comparison rule used to test for the trailing character.</param>
    /// <returns><paramref name="input"/> unchanged if it already ends with <paramref name="suffix"/>; otherwise <paramref name="input"/> with <paramref name="suffix"/> appended.</returns>
    [SystemPure]
    public static string EnsureEndsWith(
        this string input,
        char suffix,
        StringComparison comparisonType = StringComparison.Ordinal
    )
    {
        // Compare via a single-char span to avoid allocating a one-char string for the non-ordinal path.
        ReadOnlySpan<char> needle = [suffix];

        var endsWithChar =
            comparisonType == StringComparison.Ordinal
                ? input.EndsWith(suffix, StringComparison.Ordinal)
                : input.AsSpan().EndsWith(needle, comparisonType);

        return endsWithChar ? input : input + suffix;
    }

    /// <summary>Ensures the string ends with <paramref name="suffix"/>, appending it if not already present.</summary>
    /// <param name="input">The string to check.</param>
    /// <param name="suffix">The suffix string that must appear at the end.</param>
    /// <param name="comparisonType">The comparison rule used to test for the trailing suffix.</param>
    /// <returns><paramref name="input"/> unchanged if it already ends with <paramref name="suffix"/>; otherwise <paramref name="input"/> with <paramref name="suffix"/> appended.</returns>
    [SystemPure]
    public static string EnsureEndsWith(
        this string input,
        string suffix,
        StringComparison comparisonType = StringComparison.Ordinal
    )
    {
        return input.EndsWith(suffix, comparisonType) ? input : input + suffix;
    }

    /// <summary>Removes the first matching postfix string from the end of the string using ordinal comparison.</summary>
    /// <param name="input">The string.</param>
    /// <param name="postfixes">One or more candidate postfixes; the first match is removed.</param>
    /// <returns>The string without its trailing matched postfix, or the same string if none of <paramref name="postfixes"/> match, or <see langword="null"/> if <paramref name="input"/> is <see langword="null"/>.</returns>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? RemovePostfix(this string? input, params ReadOnlySpan<string> postfixes)
    {
        return input.RemovePostfix(StringComparison.Ordinal, postfixes);
    }

    /// <summary>
    /// Removes the first matching postfix string from the end of the string using the specified comparison.
    /// </summary>
    /// <param name="input">The string.</param>
    /// <param name="comparisonType">The comparison rule used to match each postfix.</param>
    /// <param name="postfixes">One or more candidate postfixes; the first match is removed.</param>
    /// <returns>The string without its trailing matched postfix, or the same string if none of <paramref name="postfixes"/> match, or <see langword="null"/> if <paramref name="input"/> is <see langword="null"/>.</returns>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? RemovePostfix(
        this string? input,
        StringComparison comparisonType,
        params ReadOnlySpan<string> postfixes
    )
    {
        if (input is null)
        {
            return null;
        }

        if (postfixes.IsEmpty)
        {
            return input;
        }

        foreach (var postfix in postfixes)
        {
            if (string.IsNullOrEmpty(postfix))
            {
                continue;
            }

            if (_TryMatchSuffix(input, postfix, comparisonType, out var matchLength))
            {
                return input[..^matchLength];
            }
        }

        return input;
    }

    private static bool _TryMatchPrefix(
        string input,
        string prefix,
        StringComparison comparisonType,
        out int matchLength
    )
    {
        if (comparisonType is StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase)
        {
            if (input.StartsWith(prefix, comparisonType))
            {
                matchLength = prefix.Length;
                return true;
            }

            matchLength = 0;
            return false;
        }

        var (compareInfo, options) = _GetCompareInfo(comparisonType);
        return compareInfo.IsPrefix(input, prefix, options, out matchLength);
    }

    private static bool _TryMatchSuffix(
        string input,
        string postfix,
        StringComparison comparisonType,
        out int matchLength
    )
    {
        if (comparisonType is StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase)
        {
            if (input.EndsWith(postfix, comparisonType))
            {
                matchLength = postfix.Length;
                return true;
            }

            matchLength = 0;
            return false;
        }

        var (compareInfo, options) = _GetCompareInfo(comparisonType);
        return compareInfo.IsSuffix(input, postfix, options, out matchLength);
    }

    private static (CompareInfo CompareInfo, CompareOptions Options) _GetCompareInfo(StringComparison comparisonType)
    {
#pragma warning disable RS0030 // Dispatches caller-supplied StringComparison values to their matching CompareInfo.
        return comparisonType switch
        {
            StringComparison.CurrentCulture => (CultureInfo.CurrentCulture.CompareInfo, CompareOptions.None),
            StringComparison.CurrentCultureIgnoreCase => (
                CultureInfo.CurrentCulture.CompareInfo,
                CompareOptions.IgnoreCase
            ),
            StringComparison.InvariantCulture => (CultureInfo.InvariantCulture.CompareInfo, CompareOptions.None),
            StringComparison.InvariantCultureIgnoreCase => (
                CultureInfo.InvariantCulture.CompareInfo,
                CompareOptions.IgnoreCase
            ),
            _ => throw new ArgumentException(
                "The string comparison type passed in is currently not supported.",
                nameof(comparisonType)
            ),
        };
#pragma warning restore RS0030
    }

    /// <summary>Removes the given postfix character from the end of the string if it is present.</summary>
    /// <param name="input">The string.</param>
    /// <param name="postfix">The postfix character to remove.</param>
    /// <returns>
    /// The string without its trailing <paramref name="postfix"/>, the same string if it does not end with
    /// <paramref name="postfix"/>, or <see langword="null"/> if <paramref name="input"/> is <see langword="null"/>.
    /// </returns>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? RemovePostfix(this string? input, char postfix)
    {
        if (input is null)
        {
            return null;
        }

        return input.EndsWith(postfix, StringComparison.Ordinal) ? input[..^1] : input;
    }

    /// <summary>Removes every occurrence of the given character from the string.</summary>
    /// <param name="input">The string.</param>
    /// <param name="character">The character to remove.</param>
    /// <returns>
    /// A copy of <paramref name="input"/> with all occurrences of <paramref name="character"/> removed, or
    /// <see langword="null"/> if <paramref name="input"/> is <see langword="null"/>.
    /// </returns>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? RemoveCharacter(this string? input, char character)
    {
        if (input is null)
        {
            return null;
        }

        // Nothing to remove: return the original instance instead of rebuilding it.
        if (!input.Contains(character, StringComparison.Ordinal))
        {
            return input;
        }

        // Single-pass copy of the retained chars; Split+Concat would allocate an intermediate array and substrings.
        var sb = new StringBuilder(input.Length);

        foreach (var c in input)
        {
            if (c != character)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>Removes every occurrence of the given characters from the string.</summary>
    /// <param name="input">The string.</param>
    /// <param name="unwantedCharacters">The characters to remove.</param>
    /// <returns>
    /// A copy of <paramref name="input"/> with all occurrences of any character in
    /// <paramref name="unwantedCharacters"/> removed, or <see langword="null"/> if <paramref name="input"/> is
    /// <see langword="null"/>.
    /// </returns>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? RemoveCharacters(this string? input, params ReadOnlySpan<char> unwantedCharacters)
    {
        if (input is null)
        {
            return null;
        }

        // Matches string.Split(ReadOnlySpan<char>): an empty separator set strips whitespace instead.
        var stripWhitespace = unwantedCharacters.IsEmpty;

        // Nothing to remove: return the original instance instead of rebuilding it.
        if (!stripWhitespace && !input.AsSpan().ContainsAny(unwantedCharacters))
        {
            return input;
        }

        // Single-pass copy of the retained chars; Split+Concat would allocate an intermediate array and substrings.
        var sb = new StringBuilder(input.Length);

        foreach (var c in input)
        {
            var unwanted = stripWhitespace ? char.IsWhiteSpace(c) : unwantedCharacters.Contains(c);

            if (!unwanted)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Removes the invisible Unicode formatting marks that pasted text often carries: the zero-width space,
    /// non-joiner, and joiner (U+200B to U+200D), the word joiner (U+2060), the byte order mark (U+FEFF), and the
    /// bidirectional marks, embeddings, overrides, and isolates (U+061C, U+200E, U+200F, U+202A to U+202E, and
    /// U+2066 to U+2069).
    /// </summary>
    /// <param name="input">The string.</param>
    /// <returns>
    /// <paramref name="input"/> without those marks, the same instance when it holds none, or
    /// <see langword="null"/> if <paramref name="input"/> is <see langword="null"/>.
    /// </returns>
    /// <remarks>
    /// Use it on identifiers and lookup keys, not on text a person reads: the joiners shape Persian and Indic words
    /// and join emoji sequences, and the bidirectional marks order mixed-direction text.
    /// </remarks>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? RemoveInvisibleFormattingMarks(this string? input)
    {
        if (input is null)
        {
            return null;
        }

        var first = input.AsSpan().IndexOfAny(_InvisibleFormattingMarks);

        // Nothing to remove: return the original instance instead of rebuilding it.
        if (first < 0)
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        sb.Append(input.AsSpan(0, first));

        foreach (var c in input.AsSpan(first))
        {
            if (!_InvisibleFormattingMarks.Contains(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Removes the first matching prefix string from the beginning of the string using ordinal comparison.
    /// </summary>
    /// <param name="input">The string.</param>
    /// <param name="prefixes">One or more candidate prefixes; the first match is removed.</param>
    /// <returns>The string without its leading matched prefix, or the same string if none of <paramref name="prefixes"/> match, or <see langword="null"/> if <paramref name="input"/> is <see langword="null"/>.</returns>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? RemovePrefix(this string? input, params ReadOnlySpan<string> prefixes)
    {
        return input.RemovePrefix(StringComparison.Ordinal, prefixes);
    }

    /// <summary>
    /// Removes the first matching prefix string from the beginning of the string using the specified comparison.
    /// </summary>
    /// <param name="input">The string.</param>
    /// <param name="comparisonType">The comparison rule used to match each prefix.</param>
    /// <param name="prefixes">One or more candidate prefixes; the first match is removed.</param>
    /// <returns>The string without its leading matched prefix, or the same string if none of <paramref name="prefixes"/> match, or <see langword="null"/> if <paramref name="input"/> is <see langword="null"/>.</returns>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? RemovePrefix(
        this string? input,
        StringComparison comparisonType,
        params ReadOnlySpan<string> prefixes
    )
    {
        if (input is null)
        {
            return null;
        }

        if (prefixes.IsEmpty)
        {
            return input;
        }

        foreach (var prefix in prefixes)
        {
            if (string.IsNullOrEmpty(prefix))
            {
                continue;
            }

            if (_TryMatchPrefix(input, prefix, comparisonType, out var matchLength))
            {
                return input[matchLength..];
            }
        }

        return input;
    }

    /// <summary>
    /// Removes the first matching prefix character from the beginning of the string.
    /// </summary>
    /// <param name="input">The string.</param>
    /// <param name="prefixes">One or more candidate prefix characters; the first match is removed.</param>
    /// <returns>
    /// The string without its leading matched prefix character, the same string if none of
    /// <paramref name="prefixes"/> match, or <see langword="null"/> if <paramref name="input"/> is
    /// <see langword="null"/>.
    /// </returns>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? RemovePrefix(this string? input, params ReadOnlySpan<char> prefixes)
    {
        if (input is null)
        {
            return null;
        }

        if (input.Length == 0 || prefixes.IsEmpty)
        {
            return input;
        }

        foreach (var prefix in prefixes)
        {
            if (input.StartsWith(prefix, StringComparison.Ordinal))
            {
                return input[1..];
            }
        }

        return input;
    }

    /// <summary>Removes the given prefix character from the beginning of the string if it is present.</summary>
    /// <param name="input">The string.</param>
    /// <param name="prefix">The prefix character to remove.</param>
    /// <returns>
    /// The string without its leading <paramref name="prefix"/>, the same string if it does not start with
    /// <paramref name="prefix"/>, or <see langword="null"/> if <paramref name="input"/> is <see langword="null"/>.
    /// </returns>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? RemovePrefix(this string? input, char prefix)
    {
        if (input is null)
        {
            return null;
        }

        if (input.Length == 0)
        {
            return input;
        }

        return input.StartsWith(prefix, StringComparison.Ordinal) ? input[1..] : input;
    }

    /// <summary>Encodes the string to a byte array using <see cref="Encoding.UTF8"/>.</summary>
    /// <param name="input">The string to encode.</param>
    /// <returns>The UTF-8 byte representation of <paramref name="input"/>.</returns>
    [SystemPure]
    public static byte[] GetBytes(this string input)
    {
        return input.GetBytes(Encoding.UTF8);
    }

    /// <summary>Encodes the string to a byte array using the given <paramref name="encoding"/>.</summary>
    /// <param name="input">The string to encode.</param>
    /// <param name="encoding">The encoding used to convert the string.</param>
    /// <returns>The encoded byte representation of <paramref name="input"/>.</returns>
    [SystemPure]
    public static byte[] GetBytes(this string input, Encoding encoding)
    {
        return encoding.GetBytes(input);
    }

    /// <summary>Applies a sequence of string replacements to the input, using <see cref="string.Replace(string,string,StringComparison)"/> for each pair.</summary>
    /// <param name="input">The string to transform.</param>
    /// <param name="replaces">Ordered pairs of (oldValue, newValue) to apply in sequence.</param>
    /// <param name="comparison">The comparison rule used for each replacement. Defaults to <see cref="StringComparison.Ordinal"/>.</param>
    /// <returns>A new string with all specified replacements applied in order.</returns>
    [SystemPure]
    public static string Replace(
        this string input,
        IEnumerable<(string oldValue, string newValue)> replaces,
        StringComparison comparison = StringComparison.Ordinal
    )
    {
        var output = input[..];

        foreach (var (oldValue, newValue) in replaces)
        {
            output = output.Replace(oldValue, newValue, comparison);
        }

        return output;
    }

    /// <summary>Convert any digit in the string to the equivalent Arabic digit [0-9].</summary>
    /// <example>"١٢٨" to "128"</example>
    /// <example>"١,٢٨" to "1,28"</example>
    /// <example>"١.٢٨" to "1.28"</example>
    /// <example>"This ١٢٨" to "This 128"</example>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? ToInvariantDigits(this string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);

        foreach (var c in input)
        {
            if (char.IsDigit(c))
            {
                // Map the Unicode decimal digit to its ASCII equivalent without allocating or touching culture.
                sb.Append((char)('0' + (int)char.GetNumericValue(c)));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>Converts any Unicode decimal digit in the character sequence to its ASCII equivalent [0-9].</summary>
    /// <param name="input">The character sequence to transform.</param>
    /// <returns>A new string with every Unicode decimal digit replaced by its ASCII equivalent; non-digit characters are unchanged.</returns>
    /// <example>"١٢٨" to "128"</example>
    /// <example>"١,٢٨" to "1,28"</example>
    /// <example>"١.٢٨" to "1.28"</example>
    /// <example>"This ١٢٨" to "This 128"</example>
    [SystemPure]
    public static string ToInvariantDigits(this IEnumerable<char> input)
    {
        // Pre-size when the source exposes a count (string, arrays, lists) without forcing enumeration.
        var sb = input.TryGetNonEnumeratedCount(out var count) ? new StringBuilder(count) : new StringBuilder();

        foreach (var c in input)
        {
            if (char.IsDigit(c))
            {
                // Map the Unicode decimal digit to its ASCII equivalent without allocating or touching culture.
                sb.Append((char)('0' + (int)char.GetNumericValue(c)));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Removes C0/C1 control characters (other than tab, CR, and LF), lone UTF-16 surrogates, and XML 1.0
    /// non-characters (<c>U+FFFE</c>, <c>U+FFFF</c>) while preserving valid surrogate pairs.
    /// </summary>
    /// <param name="input">The string to strip hidden/control characters from.</param>
    /// <returns>A copy of <paramref name="input"/> with disallowed control and invalid characters removed.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="input"/> is <see langword="null"/>.</exception>
    [SystemPure]
    public static string RemoveHiddenChars(this string input)
    {
        Argument.IsNotNull(input);

        StringBuilder? sb = null;

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
                {
                    sb?.Append(c).Append(input[i + 1]);
                    i++;
                    continue;
                }
            }
            else if (_IsAllowedVisibleOrXmlChar(c))
            {
                sb?.Append(c);
                continue;
            }

            sb ??= new StringBuilder(input.Length).Append(input, 0, i);
        }

        return sb is null ? input : sb.ToString();
    }

    private static bool _IsAllowedVisibleOrXmlChar(char c)
    {
        // Reject C0/C1 controls (U+0000-U+001F except tab/CR/LF, U+007F-U+009F), surrogates, and U+FFFE/U+FFFF.
        return c
            is '\t'
                or '\n'
                or '\r'
                or (>= '\u0020' and <= '\u007E')
                or (>= '\u00A0' and <= '\uD7FF')
                or (>= '\uE000' and <= '\uFFFD');
    }

    /// <summary>Strips any single quotes or double quotes from the beginning and end of a string.</summary>
    /// <param name="s">The string to strip surrounding quotes from.</param>
    /// <returns>A copy of <paramref name="s"/> with leading and trailing single or double quotes removed.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="s"/> is <see langword="null"/>.</exception>
    /// <exception cref="RegexMatchTimeoutException">Thrown when the match exceeds the pattern's 200 ms timeout.</exception>
    [SystemPure]
    public static string StripQuotes(this string s)
    {
        return RegexPatterns.Quotes.Replace(s, "");
    }

    /// <summary>Applies a sequence of character replacements to the input, using <see cref="string.Replace(char,char)"/> for each pair.</summary>
    /// <param name="input">The string to transform.</param>
    /// <param name="replaces">Ordered pairs of (oldValue, newValue) characters to apply in sequence.</param>
    /// <returns>A new string with all specified character replacements applied in order.</returns>
    [SystemPure]
    public static string Replace(this string input, IEnumerable<(char oldValue, char newValue)> replaces)
    {
        var output = input[..];

        foreach (var (oldValue, newValue) in replaces)
        {
            output = output.Replace(oldValue, newValue);
        }

        return output;
    }

    /// <summary>Trims the string and returns <see langword="null"/> if the result is <see langword="null"/>, empty, or all white-space.</summary>
    /// <param name="input">The string to trim.</param>
    /// <returns>The trimmed string, or <see langword="null"/> if <paramref name="input"/> is <see langword="null"/>, empty, or exclusively white-space.</returns>
    [SystemPure]
    public static string? NullableTrim(this string? input)
    {
        return input.IsNullOrWhiteSpace() ? null : input.Trim();
    }

    /// <summary>
    /// Replace any white space characters [\r\n\t\f\v ] with one white space.
    /// </summary>
    /// <param name="input">The string whose whitespace runs are collapsed.</param>
    /// <returns>A copy of <paramref name="input"/> with each run of whitespace replaced by a single space.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="input"/> is <see langword="null"/>.</exception>
    /// <exception cref="RegexMatchTimeoutException">Thrown when the match exceeds the pattern's 200 ms timeout.</exception>
    [SystemPure]
    public static string OneSpace(this string input)
    {
        return RegexPatterns.Spaces.Replace(input, " ");
    }

    /// <summary>
    /// Converts a string containing a defined enum member name to its <typeparamref name="T"/> value.
    /// Numeric values and comma-separated lists are rejected.
    /// </summary>
    /// <typeparam name="T">Type of enum.</typeparam>
    /// <param name="value">String value matching a defined member name of <typeparamref name="T"/>.</param>
    /// <param name="ignoreCase">Ignore case when matching the member name.</param>
    /// <returns>The matching enum value.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="value"/> does not match a defined name of <typeparamref name="T"/>.</exception>
    [SystemPure]
    public static T ToEnum<T>(this string value, bool ignoreCase = true)
        where T : struct, Enum
    {
        Argument.IsNotNull(value);

        var trimmed = value.AsSpan().Trim();

        if (
            trimmed.IsEmpty
            || trimmed.Contains(',')
            || char.IsAsciiDigit(trimmed[0])
            || trimmed[0] is '+' or '-'
            || !Enum.TryParse<T>(trimmed, ignoreCase, out var result)
            || !Enum.IsDefined(result)
        )
        {
            throw new ArgumentException($"Requested value '{value}' was not found.", nameof(value));
        }

        return result;
    }

    /// <summary>Returns the index of the <paramref name="n"/>th occurrence of <paramref name="c"/> in the string.</summary>
    /// <param name="input">The string to search.</param>
    /// <param name="c">The character to find.</param>
    /// <param name="n">The ordinal number of the occurrence to find (1-based).</param>
    /// <returns>The zero-based index of the <paramref name="n"/>th occurrence of <paramref name="c"/>, or <c>-1</c> if fewer than <paramref name="n"/> occurrences exist.</returns>
    [SystemPure]
    public static int NthIndexOf(this string input, char c, int n)
    {
        var count = 0;

        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] != c)
            {
                continue;
            }

            if (++count == n)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Compares two strings character by character and returns the index of the first differing position.
    /// </summary>
    /// <param name="s1">The first string to compare.</param>
    /// <param name="s2">The second string to compare.</param>
    /// <returns>
    /// The zero-based index of the first position where <paramref name="s1"/> and <paramref name="s2"/> differ;
    /// if one is a prefix of the other, the length of the shorter string; if the strings are identical,
    /// the length of the shorter string.
    /// </returns>
    [SystemPure]
    public static int Diff(this string s1, string s2)
    {
        var len1 = s1.Length;
        var len2 = s2.Length;
        var len = len1 < len2 ? len1 : len2;

        for (var i = 0; i < len; i++)
        {
            if (s1[i] != s2[i])
            {
                return i;
            }
        }

        return len;
    }

    /// <summary>Determines whether the string is a valid dotted-decimal IPv4 address.</summary>
    /// <param name="s">The string to test.</param>
    /// <returns><see langword="true"/> if <paramref name="s"/> consists of exactly four dot-separated octets each parsable as a <see cref="byte"/>; otherwise, <see langword="false"/>.</returns>
    [SystemPure]
    public static bool IsIp4(this string s)
    {
        // based on https://stackoverflow.com/a/29942932/62600
        if (string.IsNullOrEmpty(s))
        {
            return false;
        }

        var remaining = s.AsSpan();
        var parts = 0;

        // Span tokenization on '.' avoids the substring array allocated by Split + the LINQ closure.
        while (true)
        {
            var dot = remaining.IndexOf('.');
            var part = dot < 0 ? remaining : remaining[..dot];

            // NumberStyles.None rejects leading/trailing whitespace and a leading sign (e.g. "+1", " 1", "1 "),
            // and multi-digit octets starting with '0' are rejected to avoid octal-vs-decimal parser ambiguity.
            if (
                ++parts > 4
                || (part.Length > 1 && part[0] == '0')
                || !byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            )
            {
                return false;
            }

            if (dot < 0)
            {
                break;
            }

            remaining = remaining[(dot + 1)..];
        }

        return parts == 4;
    }

    /// <summary>
    /// Removes accent (diacritic) characters from the string, leaving only base characters.
    /// <para>"crème brûlée" to "creme brulee"</para>
    /// <para>"بِسْمِ اللَّهِ الرَّحْمَنِ الرَّحِيمِ" to "بسم الله الرحمن الرحيم"</para>
    /// </summary>
    /// <param name="input">The string to strip of accent marks.</param>
    /// <returns>
    /// A copy of <paramref name="input"/> with all non-spacing Unicode marks removed, or
    /// <paramref name="input"/> unchanged if it is <see langword="null"/> or white-space only.
    /// </returns>
    /// <remarks>
    /// <para>Normalizes to FormD to split accented letters into base letters plus combining marks, removes non-spacing marks, then re-normalizes to FormC.</para>
    /// </remarks>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(input))]
    public static string? RemoveAccentCharacters(this string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return input;
        }

        // FormD splits accented letters into base char + combining marks; drop the non-spacing marks, then recompose with FormC.
        var normalized = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);

        foreach (var c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) is not UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>Checks whether the text contains any right-to-left (Arabic-script) characters.</summary>
    /// <param name="text">Unicode text to test.</param>
    /// <returns><see langword="true"/> if at least one character falls in an RTL (Arabic-script) Unicode range; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="text"/> is <see langword="null"/>.</exception>
    /// <exception cref="RegexMatchTimeoutException">Thrown when the match exceeds the pattern's 200 ms timeout.</exception>
    [SystemPure]
    public static bool IsRtlText(this string text)
    {
        return RegexPatterns.RtlCharacters.IsMatch(text);
    }

    /// <summary>
    /// Returns <paramref name="defaultValue"/> when the string is <see langword="null"/>, empty, or consists only of white-space characters; otherwise returns the original string.
    /// </summary>
    /// <param name="str">The string to test.</param>
    /// <param name="defaultValue">The value to return when <paramref name="str"/> is blank.</param>
    /// <returns><paramref name="str"/> if it has non-whitespace content; otherwise <paramref name="defaultValue"/>.</returns>
    [SystemPure]
    public static string DefaultIfEmpty(this string? str, string defaultValue)
    {
        return string.IsNullOrWhiteSpace(str) ? defaultValue : str;
    }

    /// <summary>
    /// Normalizes directory separators in <paramref name="path"/> to the current platform's
    /// <see cref="Path.DirectorySeparatorChar"/>.
    /// </summary>
    /// <param name="path">The path to normalize.</param>
    /// <returns>
    /// <paramref name="path"/> with <c>/</c> and <c>\</c> replaced by the platform separator; the original value if
    /// it is <see langword="null"/> or empty.
    /// </returns>
    [SystemPure]
    public static string NormalizePath(this string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        return Path.DirectorySeparatorChar switch
        {
            '\\' => path.Replace('/', Path.DirectorySeparatorChar),
            '/' => path.Replace('\\', Path.DirectorySeparatorChar),
            _ => path,
        };
    }

    /// <summary>Computes the MD5 hash of the UTF-8 bytes of <paramref name="str"/> and returns it as an uppercase hex string.</summary>
    /// <param name="str">The string to hash.</param>
    /// <returns>The MD5 hash of <paramref name="str"/> encoded as an uppercase hexadecimal string.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="str"/> is <see langword="null"/>.</exception>
    [SuppressMessage(
        "Security",
        "CA5351:Do Not Use Broken Cryptographic Algorithms",
        Justification = "MD5 is used for file integrity check."
    )]
    [SystemPure]
    public static string ToMd5(this string str)
    {
        var data = MD5.HashData(Encoding.UTF8.GetBytes(str));
        return Convert.ToHexString(data);
    }

    /// <summary>Computes the SHA-256 hash of the UTF-8 bytes of <paramref name="str"/> and returns it as a lowercase hex string.</summary>
    /// <param name="str">The string to hash.</param>
    /// <returns>The SHA-256 hash of <paramref name="str"/> encoded as a lowercase hexadecimal string.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="str"/> is <see langword="null"/>.</exception>
    [SystemPure]
    public static string ToSha256(this string str)
    {
        var data = SHA256.HashData(Encoding.UTF8.GetBytes(str));
        return Convert.ToHexStringLower(data);
    }

    /// <summary>Computes the SHA-512 hash of the UTF-8 bytes of <paramref name="str"/> and returns it as a lowercase hex string.</summary>
    /// <param name="str">The string to hash.</param>
    /// <returns>The SHA-512 hash of <paramref name="str"/> encoded as a lowercase hexadecimal string.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="str"/> is <see langword="null"/>.</exception>
    [SystemPure]
    public static string ToSha512(this string str)
    {
        var data = SHA512.HashData(Encoding.UTF8.GetBytes(str));
        return Convert.ToHexStringLower(data);
    }

    /// <summary>Parses <paramref name="str"/> into a value of type <typeparamref name="T"/> using <see cref="ISpanParsable{TSelf}"/>.</summary>
    /// <typeparam name="T">The parsable target type.</typeparam>
    /// <param name="str">The string to parse.</param>
    /// <param name="format">(Optional) Culture-specific formatting information. Defaults to <see langword="null"/>.</param>
    /// <returns>The value of type <typeparamref name="T"/> parsed from <paramref name="str"/>.</returns>
    /// <exception cref="FormatException">Thrown when <paramref name="str"/> is not in a format recognized by <typeparamref name="T"/>.</exception>
    /// <exception cref="OverflowException">Thrown when <paramref name="str"/> represents a value outside the range of <typeparamref name="T"/>.</exception>
    [SystemPure]
    public static T Parse<T>(this string str, IFormatProvider? format = null)
        where T : ISpanParsable<T>
    {
        return T.Parse(str.AsSpan(), format);
    }

    /// <summary>Attempts to parse <paramref name="str"/> into a value of type <typeparamref name="T"/> using <see cref="ISpanParsable{TSelf}"/>.</summary>
    /// <typeparam name="T">The parsable target type.</typeparam>
    /// <param name="str">The string to parse.</param>
    /// <param name="format">Culture-specific formatting information.</param>
    /// <param name="value">When this method returns, the parsed value if parsing succeeded; otherwise the default value of <typeparamref name="T"/>.</param>
    /// <returns><see langword="true"/> if <paramref name="str"/> was parsed successfully; otherwise, <see langword="false"/>.</returns>
    [SystemPure]
    public static bool TryParse<T>(this string str, IFormatProvider? format, [NotNullWhen(true)] out T? value)
        where T : ISpanParsable<T>
    {
        return T.TryParse(str.AsSpan(), format, out value);
    }

    /// <summary>Attempts to parse <paramref name="str"/> into a value of type <typeparamref name="T"/> using <see cref="CultureInfo.InvariantCulture"/>.</summary>
    /// <typeparam name="T">The parsable target type.</typeparam>
    /// <param name="str">The string to parse.</param>
    /// <param name="value">When this method returns, the parsed value if parsing succeeded; otherwise the default value of <typeparamref name="T"/>.</param>
    /// <returns><see langword="true"/> if <paramref name="str"/> was parsed successfully; otherwise, <see langword="false"/>.</returns>
    [SystemPure]
    public static bool TryParse<T>(this string str, [NotNullWhen(true)] out T? value)
        where T : ISpanParsable<T>
    {
        return str.TryParse(CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// Turns an identifier-style name into a sentence: <c>ValueWithoutAttributes</c> becomes
    /// <c>Value without attributes</c>, <c>HTMLParser</c> becomes <c>HTML parser</c>, and <c>snake_case</c> becomes
    /// <c>Snake case</c>.
    /// </summary>
    /// <param name="name">The PascalCase, camelCase, snake_case, or kebab-case name to convert.</param>
    /// <returns>
    /// The sentence, or <paramref name="name"/> itself when it is <see langword="null"/> or empty.
    /// </returns>
    /// <remarks>
    /// Words split at underscores, hyphens, spaces, lower-to-upper transitions, letter/digit transitions, and before
    /// the last capital of an acronym run. All-caps words of two or more letters stay as acronyms; other words are
    /// lowercased, then the first letter of the result is capitalized.
    /// </remarks>
    /// <example>var result = "OrderLineItem".ToSentence(); // Returns "Order line item"</example>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(name))]
    public static string? ToSentence(this string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }

        var builder = new StringBuilder(name.Length + 8);
        var wordStart = -1;

        for (var i = 0; i <= name.Length; i++)
        {
            var atEnd = i == name.Length;
            var c = atEnd ? '\0' : name[i];

            if (atEnd || c is '_' or '-' or ' ')
            {
                appendWord(builder, name, ref wordStart, i);

                continue;
            }

            if (wordStart >= 0 && i > wordStart && _IsSentenceWordBoundary(name, i))
            {
                appendWord(builder, name, ref wordStart, i);
            }

            if (wordStart < 0)
            {
                wordStart = i;
            }
        }

        if (builder.Length > 0)
        {
            builder[0] = char.ToUpperInvariant(builder[0]);
        }

        return builder.ToString();

        static void appendWord(StringBuilder builder, string name, ref int wordStart, int end)
        {
            if (wordStart < 0)
            {
                return;
            }

            var word = name.AsSpan(wordStart, end - wordStart);
            wordStart = -1;

            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            if (word.Length > 1 && !word.ContainsAnyExceptInRange('A', 'Z'))
            {
                builder.Append(word);

                return;
            }

            foreach (var ch in word)
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
        }
    }

    private static bool _IsSentenceWordBoundary(string name, int index)
    {
        var previous = name[index - 1];
        var current = name[index];

        if (char.IsLower(previous) && char.IsUpper(current))
        {
            return true;
        }

        if (char.IsDigit(previous) != char.IsDigit(current))
        {
            return true;
        }

        // The last capital of an acronym run starts the next word: "HTMLParser" splits before "P".
        return char.IsUpper(previous)
            && char.IsUpper(current)
            && index + 1 < name.Length
            && char.IsLower(name[index + 1]);
    }

    /// <summary>
    /// Normalizes the format of a property path by ensuring each segment of the path is in camelCase.
    /// </summary>
    /// <param name="propertyName">The property path to normalize.</param>
    /// <returns>The normalized property path, with each segment formatted in camelCase.</returns>
    /// <example>var result = "User.FirstName".CamelizePropertyPath(); // Returns "user.firstName"</example>
    [SystemPure]
    [return: NotNullIfNotNull(nameof(propertyName))]
    public static string? CamelizePropertyPath(this string? propertyName)
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return propertyName;
        }

        var source = propertyName.AsSpan();

        // Detect whether anything would change before allocating. A leading '.' is dropped by the build below, and
        // any segment-leading character (index 0 or the char after a '.') may need lower-casing.
        var changeNeeded = source[0] == '.';

        if (!changeNeeded)
        {
            for (var i = 0; i < source.Length; i++)
            {
                if ((i == 0 || source[i - 1] == '.') && source[i] != char.ToLowerInvariant(source[i]))
                {
                    changeNeeded = true;

                    break;
                }
            }
        }

        if (!changeNeeded)
        {
            return propertyName;
        }

        // Output is never longer than the input (per-char 1:1, dots only dropped). Build in a single span pass,
        // emitting a '.' separator only once content exists — this preserves the leading-dot drop semantics.
        var buffer = new char[source.Length];
        var written = 0;
        var start = 0;

        while (true)
        {
            var dot = source[start..].IndexOf('.');
            var segment = dot < 0 ? source[start..] : source.Slice(start, dot);

            if (written > 0)
            {
                buffer[written++] = '.';
            }

            if (!segment.IsEmpty)
            {
                buffer[written++] = char.ToLowerInvariant(segment[0]);
                segment[1..].CopyTo(buffer.AsSpan(written));
                written += segment.Length - 1;
            }

            if (dot < 0)
            {
                break;
            }

            start += dot + 1;
        }

        return new string(buffer, 0, written);
    }

    /// <summary>Encodes the UTF-8 bytes of <paramref name="text"/> as a Base64 string.</summary>
    /// <param name="text">The text to encode.</param>
    /// <returns>The Base64 representation of the UTF-8 bytes of <paramref name="text"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="text"/> is <see langword="null"/>.</exception>
    public static string ToBase64(this string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>Encodes the given bytes as a Base64 string.</summary>
    /// <param name="bytes">The bytes to encode.</param>
    /// <returns>The Base64 representation of <paramref name="bytes"/>.</returns>
    public static string ToBase64(this ReadOnlySpan<byte> bytes)
    {
        return Convert.ToBase64String(bytes);
    }

    /// <summary>Encodes the given bytes as a Base64 string.</summary>
    /// <param name="bytes">The bytes to encode.</param>
    /// <returns>The Base64 representation of <paramref name="bytes"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="bytes"/> is <see langword="null"/>.</exception>
    public static string ToBase64(this byte[] bytes)
    {
        return Convert.ToBase64String(bytes);
    }

    /// <summary>Decodes a Base64 string into its UTF-8 text representation.</summary>
    /// <param name="base64Value">The Base64-encoded string to decode.</param>
    /// <returns>The UTF-8 text decoded from <paramref name="base64Value"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="base64Value"/> is <see langword="null"/>.</exception>
    /// <exception cref="FormatException">Thrown when <paramref name="base64Value"/> is not a valid Base64 string.</exception>
    public static string DecodeBase64(this string base64Value)
    {
        var bytes = Convert.FromBase64String(base64Value);

        return Encoding.UTF8.GetString(bytes);
    }
}
