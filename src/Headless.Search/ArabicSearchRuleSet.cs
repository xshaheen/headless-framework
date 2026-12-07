// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Search;

/// <summary>
/// One closed, versioned table of Arabic search rules: what each character becomes in a search key. It is the single
/// source both the C# normalizer and every database function are built from, so the two never disagree.
/// </summary>
/// <remarks>
/// <para>
/// A search key is built in four steps: each <see cref="Expansions" /> character becomes its string; each
/// <see cref="Mappings" /> character becomes its target and each <see cref="Deletions" /> character is removed; every run
/// of characters outside <see cref="OutputAlphabet" /> becomes one space; leading and trailing spaces are trimmed.
/// </para>
/// <para>
/// The rules use no Unicode categories, normalization, or culture-dependent case mapping, so a database and .NET built
/// on different Unicode versions produce the same key. A released version never changes; new rules ship as a new
/// <see cref="ArabicSearchVersion" />.
/// </para>
/// </remarks>
[PublicAPI]
public sealed class ArabicSearchRuleSet
{
    internal ArabicSearchRuleSet(
        ArabicSearchVersion version,
        SortedSet<char> outputAlphabet,
        Dictionary<char, char> mappings,
        Dictionary<char, string> expansions,
        SortedSet<char> deletions
    )
    {
        Version = version;
        Rules = new SearchRuleSet(outputAlphabet, mappings, expansions, deletions);
    }

    /// <summary>The first rule set.</summary>
    public static ArabicSearchRuleSet V1 { get; } = ArabicSearchRulesV1.Create();

    /// <summary>Returns the rule set of <paramref name="version" />.</summary>
    /// <param name="version">The rule version.</param>
    /// <returns>The rule set.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version" /> is not a defined version.</exception>
    public static ArabicSearchRuleSet For(ArabicSearchVersion version)
    {
        return version switch
        {
            ArabicSearchVersion.V1 => V1,
            _ => throw new ArgumentOutOfRangeException(nameof(version), version, "Unknown Arabic search version."),
        };
    }

    /// <summary>The rule version.</summary>
    public ArabicSearchVersion Version { get; }

    /// <summary>The underlying script-agnostic <see cref="SearchRuleSet" />.</summary>
    public SearchRuleSet Rules { get; }

    /// <summary>The characters a search key may contain besides the single space between words, in code point order.</summary>
    public IReadOnlyList<char> OutputAlphabet => Rules.OutputAlphabet;

    /// <summary>The characters replaced one-to-one, each by a character of <see cref="OutputAlphabet" />.</summary>
    public IReadOnlyDictionary<char, char> Mappings => Rules.Mappings;

    /// <summary>The characters replaced by a string of <see cref="OutputAlphabet" /> characters.</summary>
    public IReadOnlyDictionary<char, string> Expansions => Rules.Expansions;

    /// <summary>The characters removed without a space, so a mark inside a word keeps the word joined, in code point order.</summary>
    public IReadOnlyList<char> Deletions => Rules.Deletions;

    internal string Normalize(string value) => Rules.Normalize(value);
}
