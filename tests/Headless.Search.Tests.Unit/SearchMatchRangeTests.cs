// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Search;
using Headless.Testing.Tests;

namespace Tests;

public sealed class SearchMatchRangeTests : TestBase
{
    [Theory]
    // Marks inside the word, and the mark on the letter before the final teh marbuta.
    [InlineData("دليل الأَحْذِيَة الرياضية", "احذيه", "أَحْذِيَة")]
    // A space in the term matches the whole run of separators.
    [InlineData("السيد عبد - الله", "عبد الله", "عبد - الله")]
    [InlineData("السيد عبد - الله", "عبد---الله", "عبد - الله")]
    // Deleted characters inside the separator run stay inside the range.
    [InlineData("a \u064E-\u0640 b", "a b", "a \u064E-\u0640 b")]
    // Every mark on the last matched letter is included, and the mark on the letter before the match is not.
    [InlineData("مُحَمَّد", "حم", "حَمَّ")]
    [InlineData("كِتَابٌ", "كتاب", "كِتَابٌ")]
    // A decomposed letter keeps its combining hamza.
    [InlineData("ما\u0654ب", "ما", "ما\u0654")]
    // A match that starts or ends inside an expansion covers the whole source character.
    [InlineData("ﻻ شيء", "لا", "ﻻ")]
    [InlineData("ﻻ شيء", "ل", "ﻻ")]
    [InlineData("ﻻ شيء", "ا", "ﻻ")]
    [InlineData("Encyclopædia", "pa", "pæ")]
    [InlineData("Encyclopædia", "ed", "æd")]
    [InlineData("!! أحمد !!", "احمد", "أحمد")]
    // An unfolded surrogate pair is a separator, and offsets count both of its code units.
    [InlineData("😀 أحمد", "احمد", "أحمد")]
    [InlineData("أحمد😀علي", "احمد علي", "أحمد😀علي")]
    public void should_cover_the_source_characters_of_the_match(string text, string term, string expected)
    {
        var match = _Find(text, term).Should().ContainSingle().Subject;

        text.Substring(match.Start, match.Length).Should().Be(expected);
        match.Start.Should().Be(text.IndexOf(expected, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, "احمد")]
    [InlineData("", "احمد")]
    [InlineData("!!!", "احمد")]
    [InlineData("أحمد", null)]
    [InlineData("أحمد", "")]
    [InlineData("أحمد", "!!!")]
    [InlineData("أَحمد", "\u064E\u0651")]
    [InlineData("أحمد", "محمد")]
    [InlineData("عبدالله", "عبد الله")]
    public void should_find_nothing_when_the_key_does_not_contain_a_searchable_term(string? text, string? term)
    {
        _Find(text, term).Should().BeEmpty();
    }

    [Fact]
    public void should_find_every_occurrence_from_left_to_right()
    {
        _Find("أحمد، اَحمَد و إحمد", "احمد")
            .Should()
            .Equal(new SearchMatchRange(0, 4), new SearchMatchRange(6, 6), new SearchMatchRange(15, 4));
    }

    [Fact]
    public void should_not_overlap_when_occurrences_share_characters()
    {
        _Find("aaaaa", "aa").Should().Equal(new SearchMatchRange(0, 2), new SearchMatchRange(2, 2));
        // The key is "sss"; both key characters of ß come from one source character, so it is reported once.
        _Find("ßs", "s").Should().Equal(new SearchMatchRange(0, 1), new SearchMatchRange(1, 1));
        // The key is "aeae"; the only match of "ea" spans both source characters.
        _Find("ææ", "ea").Should().Equal(new SearchMatchRange(0, 2));
    }

    [Fact]
    public void should_find_every_occurrence_when_the_text_is_longer_than_the_stack_buffer()
    {
        var text = string.Join(' ', Enumerable.Repeat("أَحْمَد", 300));

        _Find(text, "احمد").Should().Equal(Enumerable.Range(0, 300).Select(static i => new SearchMatchRange(i * 8, 7)));
    }

    [Fact]
    public void should_find_matches_with_a_custom_rule_set()
    {
        var rules = new SearchRuleSetBuilder()
            .Output('a', 'z')
            .Map('e', 0x00E9)
            .Expand("ss", 0x00DF)
            .Delete('\u0301')
            .Build();

        rules.FindMatches("la cafe\u0301 straße", "café").Should().Equal(new SearchMatchRange(3, 5));
        rules.FindMatches("la cafe\u0301 straße", "strasse").Should().Equal(new SearchMatchRange(9, 6));
    }

    [Fact]
    public void should_throw_when_version_is_not_defined()
    {
        var act = () => ArabicSearchNormalizer.FindMatches(text: null, term: null, (ArabicSearchVersion)99);

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("version");
    }

    // The property that ties ranges to the database filter: a match exists exactly when the key contains the term's key.
    [Fact]
    public void should_agree_with_the_normalized_keys_for_any_text_and_term()
    {
        var random = new Random(20270101);
        const string pool = "اأبلهةﻻﷲæßsaeAE \u064E\u0651\u0640\u200F-!😀";
        var found = 0;
        var missed = 0;

        for (var i = 0; i < 50_000; i++)
        {
            var text = _RandomText(random, pool, maxLength: 16);
            var term = _RandomText(random, pool, maxLength: 4);
            var key = ArabicSearchNormalizer.Normalize(text, ArabicSearchVersion.V1);
            var termKey = ArabicSearchNormalizer.Normalize(term, ArabicSearchVersion.V1);
            var matches = _Find(text, term);
            var because = $"text '{text}' and term '{term}' (iteration {i})";

            var isMatch = termKey.Length > 0 && key.Contains(termKey, StringComparison.Ordinal);
            (matches.Count > 0).Should().Be(isMatch, because);
            _ = isMatch ? found++ : missed++;

            var previousEnd = 0;

            foreach (var match in matches)
            {
                match.Start.Should().BeGreaterThanOrEqualTo(previousEnd, because);
                match.Length.Should().BePositive(because);
                previousEnd = match.Start + match.Length;

                ArabicSearchNormalizer
                    .Normalize(text.Substring(match.Start, match.Length), ArabicSearchVersion.V1)
                    .Should()
                    .Contain(termKey, because);
            }
        }

        found.Should().BeGreaterThan(1_000);
        missed.Should().BeGreaterThan(1_000);
    }

    private static IReadOnlyList<SearchMatchRange> _Find(string? text, string? term) =>
        ArabicSearchNormalizer.FindMatches(text, term, ArabicSearchVersion.V1);

    private static string _RandomText(Random random, string pool, int maxLength) =>
        string.Create(random.Next(maxLength + 1), (random, pool), static (span, state) =>
        {
            foreach (ref var c in span)
            {
                c = state.pool[state.random.Next(state.pool.Length)];
            }
        });
}
