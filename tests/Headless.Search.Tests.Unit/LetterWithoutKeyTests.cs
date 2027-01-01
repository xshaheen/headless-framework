// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Search;
using Headless.Testing.Tests;

namespace Tests;

public sealed class LetterWithoutKeyTests : TestBase
{
    [Theory]
    [InlineData("咖啡 250g")]
    [InlineData("Кофе")]
    [InlineData("قهوة 咖啡")]
    [InlineData("250 µg")]
    // A letter outside the basic plane: a CJK ideograph, and an Arabic mathematical letter V1 does not fold.
    [InlineData("250g \U00020000")]
    [InlineData("\U0001EE00")]
    // An emoji before the letter does not hide it.
    [InlineData("☕😀咖")]
    public void should_report_a_letter_the_key_leaves_out(string text)
    {
        ArabicSearchNormalizer.HasLetterWithoutKey(text, ArabicSearchVersion.V1).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\n")]
    [InlineData("قهـــوَة")]
    [InlineData("Café, 250g!")]
    [InlineData("C++")]
    [InlineData("☕")]
    [InlineData("😀 أحمد")]
    [InlineData("ﻻ ﷲ Straße")]
    [InlineData("२५०")]
    public void should_report_nothing_when_every_letter_has_a_rule(string? text)
    {
        ArabicSearchNormalizer.HasLetterWithoutKey(text, ArabicSearchVersion.V1).Should().BeFalse();
    }

    // Composed here, not in attribute data: an unpaired surrogate does not survive assembly metadata.
    [Theory]
    [InlineData(0xD83D)]
    [InlineData(0xDE00)]
    public void should_skip_an_unpaired_surrogate_and_still_read_what_follows(int codeUnit)
    {
        var surrogate = (char)codeUnit;
        var rules = ArabicSearchRuleSet.V1.Rules;

        rules.HasLetterWithoutKey($"{surrogate}").Should().BeFalse();
        rules.HasLetterWithoutKey($"a{surrogate}b").Should().BeFalse();
        rules.HasLetterWithoutKey($"a{surrogate}").Should().BeFalse();
        rules.HasLetterWithoutKey($"{surrogate}咖").Should().BeTrue();
        rules.HasLetterWithoutKey($"{surrogate}\U00020000").Should().BeTrue();
    }

    [Fact]
    public void should_agree_with_the_key_of_every_unicode_character_alone()
    {
        var rules = ArabicSearchRuleSet.V1;
        var deletions = rules.Deletions.ToHashSet();
        var mismatches = new List<string>();

        for (var codePoint = 0; codePoint <= 0x10FFFF; codePoint++)
        {
            if (!Rune.TryCreate(codePoint, out var rune))
            {
                continue;
            }

            var text = rune.ToString();
            var isDeleted = rune.IsBmp && deletions.Contains((char)codePoint);
            var hasKey = rules.Rules.Normalize(text).Length > 0;
            var expected = Rune.IsLetter(rune) && !hasKey && !isDeleted;

            if (rules.Rules.HasLetterWithoutKey(text) != expected)
            {
                mismatches.Add($"U+{codePoint:X4}");
            }
        }

        mismatches.Should().BeEmpty();
    }

    [Fact]
    public void should_follow_the_rules_of_a_custom_rule_set()
    {
        var rules = new SearchRuleSetBuilder().Output('a', 'z').Map('Q', 'q').Expand("ss", 'ß').Delete('ʼ').Build();

        rules.HasLetterWithoutKey("qQßʼ 1!").Should().BeFalse();
        rules.HasLetterWithoutKey("aB").Should().BeTrue();
        rules.HasLetterWithoutKey("قهوة").Should().BeTrue();
    }

    [Fact]
    public void should_allocate_nothing()
    {
        var text = string.Concat(Enumerable.Repeat("قهوة Café 😀 250g! ", 500));
        var rules = ArabicSearchRuleSet.V1.Rules;
        rules.HasLetterWithoutKey(text);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var found = rules.HasLetterWithoutKey(text);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        found.Should().BeFalse();
        allocated.Should().Be(0);
    }

    [Fact]
    public void should_reject_an_undefined_version_even_for_null_text()
    {
        var act = () => ArabicSearchNormalizer.HasLetterWithoutKey(null, (ArabicSearchVersion)999);

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("version");
    }
}
