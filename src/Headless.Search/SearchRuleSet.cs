// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Text;

namespace Headless.Search;

/// <summary>
/// A closed, immutable character-folding table: what each UTF-16 code unit becomes in a search key. Both the C#
/// normalizer and database function generators compile from the same table, so in-memory highlighting and database
/// queries never disagree.
/// </summary>
/// <remarks>
/// <para>
/// A search key is built in four steps: each <see cref="Expansions" /> character becomes its string; each
/// <see cref="Mappings" /> character becomes its target and each <see cref="Deletions" /> character is removed; every
/// run of characters outside <see cref="OutputAlphabet" /> becomes one space; leading and trailing spaces are trimmed.
/// </para>
/// <para>
/// The table uses no Unicode categories, normalization, or culture-dependent case mapping, so a database and .NET
/// built on different Unicode versions produce the same key. Build custom rule sets with
/// <see cref="SearchRuleSetBuilder" />, or use built-in presets such as <see cref="ArabicSearchRuleSet.V1" />.
/// </para>
/// </remarks>
public sealed class SearchRuleSet
{
    private const char _SeparatorAction = '\0';
    private const char _DeleteAction = '\u0001';
    private const char _ExpandAction = '\u0002';

    private readonly char[] _actions;

    // The most output characters one input character can produce: its longest expansion, else one.
    private readonly int _maxOutputPerInput;

    internal SearchRuleSet(
        SortedSet<char> outputAlphabet,
        Dictionary<char, char> mappings,
        Dictionary<char, string> expansions,
        SortedSet<char> deletions
    )
    {
        OutputAlphabet = [.. outputAlphabet];
        Mappings = mappings.ToFrozenDictionary();
        Expansions = expansions.ToFrozenDictionary();
        Deletions = [.. deletions];

        // One action per UTF-16 code unit: the output character itself, or a marker. The markers are control
        // characters, which are never in the output alphabet, so they cannot collide with an output.
        _actions = new char[char.MaxValue + 1];

        foreach (var c in outputAlphabet)
        {
            _actions[c] = c;
        }

        foreach (var (source, target) in mappings)
        {
            _actions[source] = target;
        }

        foreach (var source in expansions.Keys)
        {
            _actions[source] = _ExpandAction;
        }

        foreach (var source in deletions)
        {
            _actions[source] = _DeleteAction;
        }

        _maxOutputPerInput = Math.Max(1, expansions.Values.Select(static e => e.Length).DefaultIfEmpty(1).Max());
    }

    /// <summary>The characters a search key may contain besides the single space between words, in code point order.</summary>
    public IReadOnlyList<char> OutputAlphabet { get; }

    /// <summary>The characters replaced one-to-one, each by a character of <see cref="OutputAlphabet" />.</summary>
    public IReadOnlyDictionary<char, char> Mappings { get; }

    /// <summary>The characters replaced by a string of <see cref="OutputAlphabet" /> characters.</summary>
    public IReadOnlyDictionary<char, string> Expansions { get; }

    /// <summary>The characters removed without a space, so a mark inside a word keeps the word joined, in code point order.</summary>
    public IReadOnlyList<char> Deletions { get; }

    /// <summary>Returns the search key of <paramref name="value" /> under this rule set.</summary>
    /// <param name="value">The text to normalize.</param>
    /// <returns>
    /// The search key: words in <see cref="OutputAlphabet" /> separated by single spaces, with no leading or trailing
    /// space; <see cref="string.Empty" /> when the text holds no searchable character; <see langword="null" /> for
    /// <see langword="null" />.
    /// </returns>
    [return: NotNullIfNotNull(nameof(value))]
    public string? Normalize(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var capacity = _GetMaxKeyLength(value);
        Span<char> buffer = capacity <= 1024 ? stackalloc char[capacity] : new char[capacity];
        var length = _Fold(value, buffer, sourceIndexes: []);

        return new string(buffer[..length]);
    }

    /// <summary>
    /// Says whether <paramref name="text" /> holds a letter this rule set has no rule for, so its search key stands for
    /// only part of the text. Call it before you compare keys as if they were the whole text.
    /// </summary>
    /// <param name="text">The original text, not its search key.</param>
    /// <returns>
    /// <see langword="true" /> when at least one letter is neither in <see cref="OutputAlphabet" /> nor in
    /// <see cref="Mappings" />, <see cref="Expansions" />, or <see cref="Deletions" />; otherwise
    /// <see langword="false" />, including for <see langword="null" /> and empty text.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A letter is a character of Unicode category Lu, Ll, Lt, Lm, or Lo, on any plane. Digits of other scripts,
    /// punctuation, symbols, emoji, white space, and unpaired surrogates are not letters, so they never count, although
    /// the key leaves them out too. The method stops at the first such letter and allocates nothing.
    /// </para>
    /// <para>
    /// Unlike the search key, the answer depends on the Unicode version of the .NET runtime: a letter assigned in a
    /// later Unicode version counts only on a runtime that knows it. Do not store it beside a key.
    /// </para>
    /// </remarks>
    public bool HasLetterWithoutKey(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (_actions[c] != _SeparatorAction)
            {
                continue;
            }

            if (char.IsLetter(c))
            {
                return true;
            }

            // No rule can name a surrogate, so a letter outside the basic plane never has a key.
            if (char.IsHighSurrogate(c) && Rune.TryGetRuneAt(text, i, out var rune))
            {
                if (Rune.IsLetter(rune))
                {
                    return true;
                }

                i++;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds every place where <paramref name="term" /> matches <paramref name="text" /> under this rule set, as ranges
    /// of the original text. Use it to highlight matches.
    /// </summary>
    /// <param name="text">The original text to search in, not its search key.</param>
    /// <param name="term">The search term as the user typed it.</param>
    /// <returns>
    /// The matches from left to right, never overlapping. The list is empty exactly when the search key of
    /// <paramref name="text" /> does not contain the search key of <paramref name="term" />, when either is
    /// <see langword="null" />, or when the term holds no searchable character.
    /// </returns>
    /// <remarks>
    /// A range starts at the character that produced the first matched key character and ends after the one that
    /// produced the last, so it includes the deleted characters and separators between them. It also takes in the
    /// deleted characters right after the last one, so a slice keeps every mark in <see cref="Deletions" /> with its
    /// letter; a mark outside the table is a separator, so one after the last letter stays outside the range. A match
    /// that starts or ends inside an expansion covers the whole source character. The search continues after the end of
    /// each range, so an occurrence that shares a source character with the previous match is not reported.
    /// </remarks>
    public IReadOnlyList<SearchMatchRange> FindMatches(string? text, string? term)
    {
        var termKey = Normalize(term);

        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(termKey))
        {
            return [];
        }

        var capacity = _GetMaxKeyLength(text);
        Span<char> keyBuffer = capacity <= 1024 ? stackalloc char[capacity] : new char[capacity];
        Span<int> sourceIndexes = capacity <= 1024 ? stackalloc int[capacity] : new int[capacity];
        var keyLength = _Fold(text, keyBuffer, sourceIndexes);
        ReadOnlySpan<char> key = keyBuffer[..keyLength];

        List<SearchMatchRange>? matches = null;
        var keyIndex = 0;

        while (key[keyIndex..].IndexOf(termKey, StringComparison.Ordinal) is var offset and >= 0)
        {
            var matchIndex = keyIndex + offset;
            keyIndex = matchIndex + termKey.Length;

            // A term key starts and ends with an alphabet character, so both ends have a source character.
            var start = sourceIndexes[matchIndex];
            var end = sourceIndexes[keyIndex - 1] + 1;

            while (end < text.Length && _actions[text[end]] == _DeleteAction)
            {
                end++;
            }

            (matches ??= []).Add(new SearchMatchRange(start, end - start));

            // The rest of an expansion the match ended inside belongs to a source character this range already covers.
            while (keyIndex < keyLength && sourceIndexes[keyIndex] < end)
            {
                keyIndex++;
            }
        }

        return matches ?? (IReadOnlyList<SearchMatchRange>)[];
    }

    // Each input character produces at most its longest expansion, and an inserted space always stands in for a
    // separator character that produced nothing, so this bounds the key.
    private int _GetMaxKeyLength(string value) => value.Length * _maxOutputPerInput;

    // Writes the search key of value and returns its length. When sourceIndexes is not empty, it receives, for each key
    // character, the index of the source character that produced it; an inserted space takes the index of the character
    // after it.
    private int _Fold(string value, Span<char> key, Span<int> sourceIndexes)
    {
        var length = 0;
        var pendingSpace = false;

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var action = _actions[c];

            switch (action)
            {
                case _DeleteAction:
                    continue;
                case _SeparatorAction:
                    pendingSpace = length > 0;

                    continue;
            }

            var outputStart = length;

            if (pendingSpace)
            {
                key[length++] = ' ';
                pendingSpace = false;
            }

            if (action == _ExpandAction)
            {
                var expansion = Expansions[c];
                expansion.AsSpan().CopyTo(key[length..]);
                length += expansion.Length;
            }
            else
            {
                key[length++] = action;
            }

            if (!sourceIndexes.IsEmpty)
            {
                sourceIndexes[outputStart..length].Fill(i);
            }
        }

        return length;
    }
}
