// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;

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
[PublicAPI]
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

        // Each input character produces at most its longest expansion, and an inserted space always stands in for a
        // separator character that produced nothing, so this bounds the key.
        var capacity = value.Length * _maxOutputPerInput;
        Span<char> buffer = capacity <= 1024 ? stackalloc char[capacity] : new char[capacity];
        var length = 0;
        var pendingSpace = false;

        foreach (var c in value)
        {
            var action = _actions[c];

            switch (action)
            {
                case _DeleteAction:
                    continue;
                case _SeparatorAction:
                    pendingSpace = length > 0;

                    continue;
            }

            if (pendingSpace)
            {
                buffer[length++] = ' ';
                pendingSpace = false;
            }

            if (action == _ExpandAction)
            {
                var expansion = Expansions[c];
                expansion.AsSpan().CopyTo(buffer[length..]);
                length += expansion.Length;
            }
            else
            {
                buffer[length++] = action;
            }
        }

        return new string(buffer[..length]);
    }
}
