// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Search;

/// <summary>
/// Builds a closed, immutable <see cref="SearchRuleSet" /> for custom script or domain search normalization.
/// </summary>
/// <remarks>
/// Declare the <see cref="Output(char)" /> alphabet first, then add <see cref="Map(char, char)" />,
/// <see cref="Expand(string, ReadOnlySpan{int})" />, and <see cref="Delete(int, int)" /> rules. Every character outside
/// those sets becomes a word separator.
/// </remarks>
public sealed class SearchRuleSetBuilder
{
    private readonly SortedSet<char> _output = [];
    private readonly Dictionary<char, char> _mappings = [];
    private readonly Dictionary<char, string> _expansions = [];
    private readonly SortedSet<char> _deletions = [];

    /// <summary>Adds a single character to the output alphabet.</summary>
    /// <param name="character">The character to allow in normalized search keys.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="character" /> is a control character, space, UTF-16 surrogate, or SQL <c>LIKE</c> metacharacter
    /// (<c>%</c>, <c>_</c>, <c>\</c>), or is already assigned as a mapping, expansion, or deletion source.
    /// </exception>
    public SearchRuleSetBuilder Output(char character)
    {
        _ValidateOutputChar(character);
        _EnsureUnassigned(character);
        _output.Add(character);

        return this;
    }

    /// <summary>Adds an inclusive UTF-16 code-point range to the output alphabet.</summary>
    /// <param name="from">The inclusive start code point.</param>
    /// <param name="to">The inclusive end code point.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The range is inverted or outside the UTF-16 BMP.</exception>
    /// <exception cref="ArgumentException">Any character in the range is invalid or already assigned.</exception>
    public SearchRuleSetBuilder Output(int from, int to)
    {
        _ValidateRange(from, to);

        for (var c = from; c <= to; c++)
        {
            Output((char)c);
        }

        return this;
    }

    /// <summary>Maps <paramref name="source" /> one-to-one to <paramref name="target" />.</summary>
    /// <param name="source">The source character.</param>
    /// <param name="target">The target character, which must be in the output alphabet.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="target" /> is not in the output alphabet, or <paramref name="source" /> is already assigned.
    /// </exception>
    public SearchRuleSetBuilder Map(char source, char target)
    {
        _ValidateSourceChar(source, nameof(source));
        _EnsureInOutput(target, nameof(target));
        _EnsureUnassigned(source);
        _mappings.Add(source, target);

        return this;
    }

    /// <summary>Maps each source code point in <paramref name="sources" /> to <paramref name="target" />.</summary>
    /// <param name="target">The target character, which must be in the output alphabet.</param>
    /// <param name="sources">The source UTF-16 code points.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A code point is outside the UTF-16 BMP.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="target" /> is not in the output alphabet, or a source is already assigned.
    /// </exception>
    public SearchRuleSetBuilder Map(char target, params ReadOnlySpan<int> sources)
    {
        _EnsureInOutput(target, nameof(target));

        foreach (var source in sources)
        {
            _ValidateCodePoint(source, nameof(sources));
            var ch = (char)source;
            _EnsureUnassigned(ch);
            _mappings.Add(ch, target);
        }

        return this;
    }

    /// <summary>Maps every code point in the inclusive range [<paramref name="from" />, <paramref name="to" />] to <paramref name="target" />.</summary>
    /// <param name="target">The target character, which must be in the output alphabet.</param>
    /// <param name="from">The inclusive start code point.</param>
    /// <param name="to">The inclusive end code point.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The range is inverted or outside the UTF-16 BMP.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="target" /> is not in the output alphabet, or a source is already assigned.
    /// </exception>
    public SearchRuleSetBuilder MapRange(char target, int from, int to)
    {
        _EnsureInOutput(target, nameof(target));
        _ValidateRange(from, to);

        for (var c = from; c <= to; c++)
        {
            var ch = (char)c;
            _EnsureUnassigned(ch);
            _mappings.Add(ch, target);
        }

        return this;
    }

    /// <summary>Expands each source code point in <paramref name="sources" /> to <paramref name="target" />.</summary>
    /// <param name="target">A non-empty string whose characters are all in the output alphabet.</param>
    /// <param name="sources">The source UTF-16 code points.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="target" /> is empty or contains a character outside the output alphabet, or a source is already
    /// assigned.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">A code point is outside the UTF-16 BMP.</exception>
    public SearchRuleSetBuilder Expand(string target, params ReadOnlySpan<int> sources)
    {
        Argument.IsNotNullOrEmpty(target);

        foreach (var ch in target)
        {
            _EnsureInOutput(ch, nameof(target));
        }

        foreach (var source in sources)
        {
            _ValidateCodePoint(source, nameof(sources));
            var ch = (char)source;
            _EnsureUnassigned(ch);
            _expansions.Add(ch, target);
        }

        return this;
    }

    /// <summary>Marks a single character for deletion without inserting a word separator.</summary>
    /// <param name="character">The character to delete.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="character" /> is already assigned.</exception>
    public SearchRuleSetBuilder Delete(char character)
    {
        _ValidateSourceChar(character, nameof(character));
        _EnsureUnassigned(character);
        _deletions.Add(character);

        return this;
    }

    /// <summary>Marks an inclusive UTF-16 code-point range for deletion without inserting a word separator.</summary>
    /// <param name="from">The inclusive start code point.</param>
    /// <param name="to">The inclusive end code point.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The range is inverted or outside the UTF-16 BMP.</exception>
    /// <exception cref="ArgumentException">Any character in the range is already assigned.</exception>
    public SearchRuleSetBuilder Delete(int from, int to)
    {
        _ValidateRange(from, to);

        for (var c = from; c <= to; c++)
        {
            Delete((char)c);
        }

        return this;
    }

    /// <summary>Builds the immutable <see cref="SearchRuleSet" />.</summary>
    /// <returns>The compiled rule set.</returns>
    /// <exception cref="InvalidOperationException">No characters were added to the output alphabet.</exception>
    public SearchRuleSet Build()
    {
        if (_output.Count == 0)
        {
            throw new InvalidOperationException("A SearchRuleSet requires at least one character in OutputAlphabet.");
        }

        return new SearchRuleSet(_output, _mappings, _expansions, _deletions);
    }

    private static void _ValidateOutputChar(char character)
    {
        if (char.IsControl(character) || character == ' ')
        {
            throw new ArgumentException(
                $"Output alphabet character U+{(int)character:X4} cannot be a control character or space.",
                nameof(character)
            );
        }

        if (char.IsSurrogate(character))
        {
            throw new ArgumentException(
                $"Output alphabet character U+{(int)character:X4} cannot be a UTF-16 surrogate.",
                nameof(character)
            );
        }

        if (character is '%' or '_' or '\\')
        {
            throw new ArgumentException(
                $"Output alphabet character '{character}' cannot be a SQL LIKE metacharacter ('%', '_', or '\\').",
                nameof(character)
            );
        }
    }

    private static void _ValidateSourceChar(char character, string paramName)
    {
        if (character == '\0')
        {
            throw new ArgumentException("Rule character cannot be U+0000 (NUL).", paramName);
        }

        if (char.IsSurrogate(character))
        {
            throw new ArgumentException(
                $"Rule character U+{(int)character:X4} cannot be a UTF-16 surrogate.",
                paramName
            );
        }
    }

    private static void _ValidateCodePoint(int codePoint, string paramName)
    {
        if (codePoint is <= char.MinValue or > char.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                codePoint,
                "Code point must be a non-NUL UTF-16 BMP scalar value (U+0001..U+FFFF, excluding surrogates)."
            );
        }

        if (codePoint is >= 0xD800 and <= 0xDFFF)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                codePoint,
                "Code point cannot be a UTF-16 surrogate (U+D800..U+DFFF)."
            );
        }
    }

    private static void _ValidateRange(int from, int to)
    {
        _ValidateCodePoint(from, nameof(from));
        _ValidateCodePoint(to, nameof(to));

        if (from > to)
        {
            throw new ArgumentOutOfRangeException(nameof(to), to, "Range end must be greater than or equal to start.");
        }

        if (from <= 0xDFFF && to >= 0xD800)
        {
            throw new ArgumentOutOfRangeException(
                nameof(to),
                to,
                "Range cannot include UTF-16 surrogate code points (U+D800..U+DFFF)."
            );
        }
    }

    private void _EnsureInOutput(char target, string paramName)
    {
        if (!_output.Contains(target))
        {
            throw new ArgumentException(
                $"Target character U+{(int)target:X4} must be declared in OutputAlphabet before referencing it.",
                paramName
            );
        }
    }

    private void _EnsureUnassigned(char character)
    {
        if (
            _output.Contains(character)
            || _mappings.ContainsKey(character)
            || _expansions.ContainsKey(character)
            || _deletions.Contains(character)
        )
        {
            throw new ArgumentException(
                $"Character U+{(int)character:X4} already has an assigned rule in this SearchRuleSetBuilder.",
                nameof(character)
            );
        }
    }
}
