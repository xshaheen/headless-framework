// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Search;

/// <summary>
/// Builds the Arabic search key of a text in .NET, with the same rules as the database function that builds stored
/// keys, finds where a term matches in the original text, and says when a key leaves letters out. Use it to highlight
/// matches or to search in memory; let the database normalize query terms, so a stored key and its query can never come
/// from two implementations.
/// </summary>
public static class ArabicSearchNormalizer
{
    /// <summary>Returns the search key of <paramref name="value" /> under <paramref name="version" />'s rules.</summary>
    /// <param name="value">The text to normalize.</param>
    /// <param name="version">
    /// The rule version. It has no default: pass the version the stored keys were built with, so moving the keys to a
    /// new version cannot leave a caller on the old one.
    /// </param>
    /// <returns>
    /// The search key: words in the output alphabet separated by single spaces, with no leading or trailing space;
    /// <see cref="string.Empty" /> when the text holds no searchable character; <see langword="null" /> for
    /// <see langword="null" />.
    /// </returns>
    /// <example><c>Normalize("أَحْمَد  عبد-الله", ArabicSearchVersion.V1)</c> returns <c>"احمد عبد الله"</c>.</example>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version" /> is not a defined version.</exception>
    [return: NotNullIfNotNull(nameof(value))]
    public static string? Normalize(string? value, ArabicSearchVersion version)
    {
        var rules = ArabicSearchRuleSet.For(version);

        return value is null ? null : rules.Normalize(value);
    }

    /// <summary>
    /// Says whether <paramref name="text" /> holds a letter <paramref name="version" />'s rules have no key for, such as
    /// a Chinese, Cyrillic, or Greek letter. The search key of such a text stands for only part of it, so call this
    /// before you compare keys as if they were the whole text.
    /// </summary>
    /// <param name="text">The original text, not its search key.</param>
    /// <param name="version">The rule version. Pass the version the stored keys were built with.</param>
    /// <returns>
    /// <see langword="true" /> when the key leaves out at least one letter; otherwise <see langword="false" />, including
    /// for <see langword="null" /> and empty text. Punctuation, symbols, emoji, white space, digits of other scripts, and
    /// the characters the rules delete on purpose (tatweel, tashkeel) do not count.
    /// <see cref="SearchRuleSet.HasLetterWithoutKey" /> describes what a letter is.
    /// </returns>
    /// <example>
    /// <c>HasLetterWithoutKey("咖啡 250g", ArabicSearchVersion.V1)</c> returns <see langword="true" />: the key is only
    /// <c>"250g"</c>.
    /// </example>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version" /> is not a defined version.</exception>
    public static bool HasLetterWithoutKey(string? text, ArabicSearchVersion version)
    {
        return ArabicSearchRuleSet.For(version).Rules.HasLetterWithoutKey(text);
    }

    /// <summary>
    /// Finds every place where <paramref name="term" /> matches <paramref name="text" /> under
    /// <paramref name="version" />'s rules, as ranges of the original text. Use it to highlight matches.
    /// </summary>
    /// <param name="text">The original text to search in, not its search key.</param>
    /// <param name="term">The search term as the user typed it.</param>
    /// <param name="version">The rule version. Pass the version the stored keys were built with.</param>
    /// <returns>
    /// The matches from left to right, never overlapping; empty when the term does not match, when either value is
    /// <see langword="null" />, or when the term holds no searchable character. <see cref="SearchRuleSet.FindMatches" />
    /// describes what each range covers.
    /// </returns>
    /// <example>
    /// <c>FindMatches("دليل الأَحْذِيَة", "احذيه", ArabicSearchVersion.V1)</c> returns one range, which slices the text to
    /// <c>"أَحْذِيَة"</c>.
    /// </example>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version" /> is not a defined version.</exception>
    public static IReadOnlyList<SearchMatchRange> FindMatches(string? text, string? term, ArabicSearchVersion version)
    {
        return ArabicSearchRuleSet.For(version).Rules.FindMatches(text, term);
    }
}
