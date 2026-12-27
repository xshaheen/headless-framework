// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Search;
using Headless.Testing.Tests;

namespace Tests;

public sealed class SearchRuleSetBuilderTests : TestBase
{
    [Fact]
    public void should_build_and_normalize_using_custom_latin_rule_set()
    {
        var rules = _CreateLatinRules();

        rules.Normalize(null).Should().BeNull();
        rules.Normalize("!!!").Should().BeEmpty();
        rules.Normalize("  Café   Crème!  ").Should().Be("cafe creme");
        rules.Normalize("Straße & Cœur").Should().Be("strasse coeur");
        // Combining acute accent (U+0301) is deleted without splitting the word.
        rules.Normalize("Cafe\u0301").Should().Be("cafe");
        // Idempotent on normalized output.
        rules.Normalize(rules.Normalize("Café-Straße")).Should().Be("cafe strasse");
    }

    [Fact]
    public void should_normalize_inputs_longer_than_stack_buffer_threshold()
    {
        var rules = _CreateLatinRules();
        var longInput = new string('ß', 600);

        var normalized = rules.Normalize(longInput);

        normalized.Should().HaveLength(1200);
        normalized.Should().Be(new string('s', 1200));
    }

    [Fact]
    public void should_reject_building_without_any_output_alphabet_characters()
    {
        var act = () => new SearchRuleSetBuilder().Build();

        act.Should().Throw<InvalidOperationException>().WithMessage("*OutputAlphabet*");
    }

    [Theory]
    [InlineData('\0')]
    [InlineData('\t')]
    [InlineData(' ')]
    [InlineData('%')]
    [InlineData('_')]
    [InlineData('\\')]
    [InlineData('\uD800')]
    [InlineData('\uDFFF')]
    [InlineData('\u0085')]
    public void should_reject_invalid_characters_in_output_alphabet(char invalid)
    {
        var act = () => new SearchRuleSetBuilder().Output(invalid);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_like_metacharacters_in_output_range()
    {
        var act = () => new SearchRuleSetBuilder().Output('!', '~');

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData('\0')]
    [InlineData('\uD800')]
    [InlineData('\uDBFF')]
    [InlineData('\uDC00')]
    [InlineData('\uDFFF')]
    public void should_reject_nul_and_surrogates_in_mapping_expansion_and_deletion_rules(char invalid)
    {
        var mapChar = () => new SearchRuleSetBuilder().Output('a').Map(invalid, 'a');
        var mapSpan = () => new SearchRuleSetBuilder().Output('a').Map('a', invalid);
        var mapRange = () => new SearchRuleSetBuilder().Output('a').MapRange('a', invalid, invalid);
        var expand = () => new SearchRuleSetBuilder().Output('a').Expand("a", invalid);
        var deleteChar = () => new SearchRuleSetBuilder().Output('a').Delete(invalid);
        var deleteRange = () => new SearchRuleSetBuilder().Output('a').Delete(invalid, invalid);

        mapChar.Should().Throw<ArgumentException>();
        mapSpan.Should().Throw<ArgumentException>();
        mapRange.Should().Throw<ArgumentException>();
        expand.Should().Throw<ArgumentException>();
        deleteChar.Should().Throw<ArgumentException>();
        deleteRange.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_ranges_spanning_utf16_surrogates()
    {
        var outputRange = () => new SearchRuleSetBuilder().Output(0xD7FF, 0xE000);
        var mapRange = () => new SearchRuleSetBuilder().Output('a').MapRange('a', 0xD7FF, 0xE000);
        var deleteRange = () => new SearchRuleSetBuilder().Output('a').Delete(0xD7FF, 0xE000);

        outputRange.Should().Throw<ArgumentException>();
        mapRange.Should().Throw<ArgumentException>();
        deleteRange.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_mapping_or_expansion_target_outside_output_alphabet()
    {
        var mapAct = () => new SearchRuleSetBuilder().Output('a').Map('A', 'b');
        var mapSpanAct = () => new SearchRuleSetBuilder().Output('a').Map('b', 'B');
        var mapRangeAct = () => new SearchRuleSetBuilder().Output('a').MapRange('b', 'B', 'C');
        var expandAct = () => new SearchRuleSetBuilder().Output('a').Expand("ab", 'æ');
        var emptyExpandAct = () => new SearchRuleSetBuilder().Output('a').Expand("", 'æ');

        mapAct.Should().Throw<ArgumentException>().WithParameterName("target");
        mapSpanAct.Should().Throw<ArgumentException>().WithParameterName("target");
        mapRangeAct.Should().Throw<ArgumentException>().WithParameterName("target");
        expandAct.Should().Throw<ArgumentException>().WithParameterName("target");
        emptyExpandAct.Should().Throw<ArgumentException>().WithParameterName("target");
    }

    [Fact]
    public void should_reject_duplicate_character_assignments()
    {
        var dupOutput = () => new SearchRuleSetBuilder().Output('a').Output('a');
        var dupMap = () => new SearchRuleSetBuilder().Output('a').Map('A', 'a').Map('A', 'a');
        var mapThenDelete = () => new SearchRuleSetBuilder().Output('a').Map('A', 'a').Delete('A');
        var outputThenExpand = () => new SearchRuleSetBuilder().Output('a').Expand("a", 'a');

        dupOutput.Should().Throw<ArgumentException>();
        dupMap.Should().Throw<ArgumentException>();
        mapThenDelete.Should().Throw<ArgumentException>();
        outputThenExpand.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_out_of_range_or_inverted_code_point_ranges()
    {
        var inverted = () => new SearchRuleSetBuilder().Output('z', 'a');
        var negative = () => new SearchRuleSetBuilder().Output(-1, 'a');
        var aboveBmp = () => new SearchRuleSetBuilder().Delete(0x10000, 0x10001);

        inverted.Should().Throw<ArgumentOutOfRangeException>();
        negative.Should().Throw<ArgumentOutOfRangeException>();
        aboveBmp.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static SearchRuleSet _CreateLatinRules()
    {
        var builder = new SearchRuleSetBuilder().Output('0', '9').Output('a', 'z');

        for (var c = 'A'; c <= 'Z'; c++)
        {
            builder.Map(c, (char)(c + 0x20));
        }

        return builder
            .MapRange('e', 0x00C8, 0x00CB)
            .MapRange('e', 0x00E8, 0x00EB)
            .Map('e', 0x0112, 0x0113)
            .Expand("ss", 0x00DF)
            .Expand("oe", 0x0152, 0x0153)
            .Delete(0x0300, 0x036F)
            .Build();
    }
}
