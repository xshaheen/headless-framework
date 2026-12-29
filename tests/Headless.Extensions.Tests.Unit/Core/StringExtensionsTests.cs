// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;

namespace Tests.Core;

public sealed class StringExtensionsTests(ITestOutputHelper output) : IDisposable
{
    // U+1F600 GRINNING FACE: a single code point encoded as the surrogate pair 😀 (two UTF-16 chars).
    private const string _Emoji = "😀";

    private readonly IDisposable _cultureScope = CultureHelper.Use("en-US");

    public void Dispose()
    {
        _cultureScope.Dispose();
    }

    [Fact]
    public static void should_allows_null_when_is_null_or_empty()
    {
        var result = ((string?)null).IsNullOrEmpty();
        result.Should().BeTrue();
        "".IsNullOrEmpty().Should().BeTrue();
        " ".IsNullOrEmpty().Should().BeFalse();
    }

    [Fact]
    public static void should_allows_null_when_is_null_or_white_space()
    {
        var result = ((string?)null).IsNullOrWhiteSpace();
        result.Should().BeTrue();
    }

    [Fact]
    public void null_if_empty_tests()
    {
        ((string?)null).NullIfEmpty().Should().BeNull();
        "".NullIfEmpty().Should().BeNull();
        "hi".NullIfEmpty().Should().Be("hi");
    }

    [Fact]
    public void null_if_white_space_tests()
    {
        ((string?)null).NullIfWhiteSpace().Should().BeNull();
        "".NullIfWhiteSpace().Should().BeNull();
        "\r\n".NullIfWhiteSpace().Should().BeNull();
        "hi".NullIfWhiteSpace().Should().Be("hi");
    }

    [Fact]
    public void normalize_line_endings_tests()
    {
        const string str = "This\r\n is a\r test \n string";

        var normalized = str.NormalizeLineEndings();
        var lines = normalized.SplitToLines();

        lines.Should().HaveCount(4);
    }

    [Fact]
    public void ensure_ends_with_tests()
    {
        // Expected use-cases
        "Test".EnsureEndsWith('!').Should().Be("Test!");
        "Test!".EnsureEndsWith('!').Should().Be("Test!");
        @"C:\test\folderName".EnsureEndsWith('\\').Should().Be(@"C:\test\folderName\");
        @"C:\test\folderName\".EnsureEndsWith('\\').Should().Be(@"C:\test\folderName\");
        "Sarı".EnsureEndsWith('ı').Should().Be("Sarı");

        // Case differences
        "Egypt".EnsureEndsWith('T').Should().Be("EgyptT");
    }

    [Fact]
    public void ensure_ends_with_culture_specific_tests()
    {
        using (CultureHelper.Use("tr-TR"))
        {
            "Kırmızı".EnsureEndsWith('I', StringComparison.CurrentCultureIgnoreCase).Should().Be("Kırmızı");
        }
    }

    [Fact]
    public void ensure_starts_with_tests()
    {
        // Expected use-cases
        "Test".EnsureStartsWith('~').Should().Be("~Test");
        "~Test".EnsureStartsWith('~').Should().Be("~Test");

        // Case differences
        "Egypt".EnsureStartsWith('t').Should().Be("tEgypt");
        "Egypt".EnsureStartsWith('e').Should().Be("eEgypt");
        "Egypt".EnsureStartsWith('e', StringComparison.OrdinalIgnoreCase).Should().Be("Egypt");
    }

    [Fact]
    public void remove_postfix_tests()
    {
        // null case
        const string? nullValue = null;

        nullValue.RemovePrefix(StringComparison.Ordinal, "Test").Should().BeNull();

        // Simple case
        "MyTestAppService".RemovePostfix(StringComparison.Ordinal, "AppService").Should().Be("MyTest");
        "MyTestAppService".RemovePostfix(StringComparison.Ordinal, "Service").Should().Be("MyTestApp");

        // Multiple postfix (orders of postfixes are important)
        "MyTestAppService".RemovePostfix(StringComparison.Ordinal, "AppService", "Service").Should().Be("MyTest");
        "MyTestAppService".RemovePostfix(StringComparison.Ordinal, "Service", "AppService").Should().Be("MyTestApp");

        // Ignore case
        "TestString".RemovePostfix(StringComparison.OrdinalIgnoreCase, "string").Should().Be("Test");

        // Unmatched case
        "MyTestAppService".RemovePostfix(StringComparison.Ordinal, "Unmatched").Should().Be("MyTestAppService");

        // Empty (non-null) input stays empty rather than becoming null (honors [NotNullIfNotNull])
        "".RemovePostfix(StringComparison.Ordinal, "x").Should().Be("");
        "".RemovePostfix('x').Should().Be("");

        // Single character
        "path/".RemovePostfix('/').Should().Be("path");
        "path".RemovePostfix('/').Should().Be("path");
    }

    [Fact]
    public void remove_prefix_tests()
    {
        "Home.Index".RemovePrefix(StringComparison.Ordinal, "NotMatchedPostfix").Should().Be("Home.Index");
        "Home.About".RemovePrefix(StringComparison.Ordinal, "Home.").Should().Be("About");

        //Ignore case
        "Https://google.com".RemovePrefix(StringComparison.OrdinalIgnoreCase, "https://").Should().Be("google.com");

        // Empty (non-null) input stays empty rather than becoming null
        "".RemovePrefix(StringComparison.Ordinal, "x").Should().Be("");
    }

    [Fact]
    public void truncate_end_tests()
    {
        const string str = "This is a test string";
        const string? nullValue = null;

        str.TruncateEnd(7).Should().Be("This is");
        str.TruncateEnd(0).Should().Be("");
        str.TruncateEnd(100).Should().Be(str);

        nullValue.TruncateEnd(5).Should().Be(null);
    }

    [Fact]
    public void truncate_end_with_postfix_overload_tests()
    {
        const string str = "This is a test string";
        const string? nullValue = null;

        str.TruncateEnd(3, "...").Should().Be("...");
        str.TruncateEnd(12, "...").Should().Be("This is a...");
        str.TruncateEnd(0, "...").Should().Be("");
        str.TruncateEnd(100, "...").Should().Be(str);
        str.TruncateEnd(str.Length, "...").Should().Be(str);
        str.TruncateEnd(2, "...").Should().Be("..");

        nullValue.TruncateEnd(5).Should().Be(null);

        str.TruncateEnd(3, "~").Should().Be("Th~");
        str.TruncateEnd(12, "~").Should().Be("This is a t~");
        str.TruncateEnd(0, "~").Should().Be("");
        str.TruncateEnd(100, "~").Should().Be(str);

        nullValue.TruncateEnd(5, "~").Should().Be(null);
    }

    [Fact]
    public void one_space_tests()
    {
        "   ".OneSpace().Should().Be(" ");
        "\n\n\n".OneSpace().Should().Be(" ");
        "This\r\n is a\r test \n string".OneSpace().Should().Be("This is a test string");
    }

    [Fact]
    public void nth_index_of_tests()
    {
        const string str = "This is a test string";

        str.NthIndexOf('i', 0).Should().Be(-1);
        str.NthIndexOf('i', 1).Should().Be(2);
        str.NthIndexOf('i', 2).Should().Be(5);
        str.NthIndexOf('i', 3).Should().Be(18);
        str.NthIndexOf('i', 4).Should().Be(-1);
    }

    [Theory]
    [InlineData("")]
    [InlineData("MyStringİ")]
    public void get_bytes_tests(string str)
    {
        var bytes = str.GetBytes();
        bytes.Should().NotBeNull();
        bytes.Should().HaveCountGreaterThanOrEqualTo(str.Length);
        Encoding.UTF8.GetString(bytes).Should().Be(str);
    }

    [Theory]
    [InlineData("")]
    [InlineData("MyString")]
    public void get_bytes_with_encoding_tests(string str)
    {
        var bytes = str.GetBytes(Encoding.ASCII);
        bytes.Should().NotBeNull();
        bytes.Should().HaveCountGreaterThanOrEqualTo(str.Length);
        Encoding.ASCII.GetString(bytes).Should().Be(str);
    }

    [Fact]
    public void to_enum_tests()
    {
        "MyValue1".ToEnum<MyEnum>().Should().Be(MyEnum.MyValue1);
        "MyValue2".ToEnum<MyEnum>().Should().Be(MyEnum.MyValue2);
    }

    private enum MyEnum
    {
        MyValue1,
        MyValue2,
    }

    [Theory]
    // arabic
    [InlineData("آ", "ا")] // Alef With Madda Above
    [InlineData("إ", "ا")] // Alef With Hamza Below
    [InlineData("أ", "ا")] // Alef With Hamza Above
    [InlineData("ء", "ء")]
    [InlineData(" محمود ", " محمود ")]
    [InlineData("يمني", "يمني")] // ي is preserved
    [InlineData("ىمنى", "ىمنى")] // ى is preserved
    [InlineData("شاطئ", "شاطي")]
    [InlineData("لؤ", "لو")]
    [InlineData("بسم الله الرحمن الرحيم", "بسم الله الرحمن الرحيم")]
    [InlineData("بِسْمِ اللَّهِ الرَّحْمَنِ الرَّحِيمِ", "بسم الله الرحمن الرحيم")]
    [InlineData("بِسْمِ اللَّـهِ الرَّحْمَـٰنِ الرَّحِيمِ", "بسم اللـه الرحمـن الرحيم")]
    // latin
    [InlineData("m", "m")]
    [InlineData("123", "123")]
    [InlineData(" Mahmoud 17 ", " Mahmoud 17 ")]
    [InlineData(" crème brûlée", " creme brulee")]
    // white-space
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData(" ", " ")]
    [InlineData("  ", "  ")]
    public void RemoveAccentCharacters_tests(string? value, string? expected)
    {
        // when
        var result = value.RemoveAccentCharacters();

        output.WriteLine($"result   =>{result}");
        output.WriteLine($"expected =>{expected}");

        // then
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("ValueWithoutAttributes", "Value without attributes")]
    [InlineData("orderLineItem", "Order line item")]
    [InlineData("HTMLParser", "HTML parser")]
    [InlineData("IOStream", "IO stream")]
    [InlineData("snake_case_name", "Snake case name")]
    [InlineData("kebab-case-name", "Kebab case name")]
    [InlineData("Value1", "Value 1")]
    [InlineData("Id", "Id")]
    [InlineData("API", "API")]
    public void should_split_identifier_into_sentence_when_to_sentence(string input, string expected)
    {
        // when
        var result = input.ToSentence();

        // then
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void should_return_input_when_to_sentence_input_is_null_or_empty(string? input)
    {
        // when
        var result = input.ToSentence();

        // then
        result.Should().Be(input);
    }

    [Theory]
    [InlineData("Customer.FirstName", "customer.firstName")]
    [InlineData("Customers[0].FirstName", "customers[0].firstName")]
    [InlineData("OrderDetails.Product.UnitPrice", "orderDetails.product.unitPrice")]
    [InlineData("ID", "iD")]
    [InlineData("A", "a")]
    [InlineData("a.B", "a.b")]
    [InlineData(".a", "a")]
    [InlineData("a.", "a.")]
    [InlineData("XML", "xML")]
    [InlineData("", "")]
    [InlineData("AlreadyCamelCase", "alreadyCamelCase")]
    [InlineData("User_Name", "user_Name")]
    [InlineData("user.Profile.HOME_ADDRESS", "user.profile.hOME_ADDRESS")]
    public void CamelizePropertyPath_ShouldCorrectlyConvertToCamelCase(string input, string expected)
    {
        // when
        var result = input.CamelizePropertyPath();

        // then
        result.Should().Be(expected);
    }

    [Fact]
    public void should_return_null_when_camelize_property_path_with_null_input()
    {
        // given
        const string? input = null;

        // when
        var result = input.CamelizePropertyPath();

        // then
        result.Should().BeNull();
    }

    // Regression: empty path segments (consecutive, leading, or trailing dots) previously threw
    // IndexOutOfRangeException because the first char of an empty segment was indexed.
    [Theory]
    [InlineData("A..B", "a..b")]
    [InlineData("Trailing.", "trailing.")]
    [InlineData(".Leading", "leading")]
    public void should_not_throw_when_camelize_property_path_with_empty_segments(string input, string expected)
    {
        // when
        var result = input.CamelizePropertyPath();

        // then
        result.Should().Be(expected);
    }

    // Regression: slicing at a UTF-16 index must not split a surrogate pair into a lone surrogate.
    [Fact]
    public void should_not_split_surrogate_pairs_when_truncate_end()
    {
        const string input = "ab" + _Emoji + "cd"; // 6 UTF-16 chars: a, b, high, low, c, d

        // Cut at index 3 would orphan the high surrogate, so it backs off to 2.
        input.TruncateEnd(3).Should().Be("ab");

        // Cut at index 4 falls on a code-point boundary, keeping the whole emoji.
        input.TruncateEnd(4).Should().Be("ab" + _Emoji);
    }

    [Fact]
    public void should_not_split_surrogate_pairs_when_truncate_end_with_suffix()
    {
        const string input = "ab" + _Emoji + "cd"; // 6 UTF-16 chars

        // cut = maxLength(4) - suffix(1) = 3 would orphan the high surrogate, so it backs off to 2.
        input.TruncateEnd(4, "_").Should().Be("ab_");
    }

    [Fact]
    public void should_not_split_surrogate_pairs_when_truncate_start()
    {
        const string input = "ab" + _Emoji + "cd"; // 6 UTF-16 chars

        // Keeping the last 3 chars would start on the orphaned low surrogate, so the start advances by one.
        input.TruncateStart(3).Should().Be("cd");

        // Keeping the last 4 chars starts on a code-point boundary, keeping the whole emoji.
        input.TruncateStart(4).Should().Be(_Emoji + "cd");

        input.TruncateStart(0).Should().Be("");
    }

    [Theory]
    [InlineData("192.168.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    public void should_accept_valid_addresses_when_is_ip4(string value)
    {
        value.IsIp4().Should().BeTrue();
    }

    [Theory]
    // Regression: NumberStyles.None must reject a leading sign and surrounding whitespace per octet.
    [InlineData("+1.2.3.4")]
    [InlineData("1.2.3.+4")]
    [InlineData(" 1.2.3.4")]
    [InlineData("1.2.3.4 ")]
    [InlineData("1. 2.3.4")]
    // Structurally invalid.
    [InlineData("256.1.1.1")]
    [InlineData("1.2.3")]
    [InlineData("1.2.3.4.5")]
    [InlineData("abc")]
    [InlineData("")]
    public void IsIp4_should_reject_invalid_addresses(string value)
    {
        value.IsIp4().Should().BeFalse();
    }

    [Fact]
    public void remove_character_tests()
    {
        "a-b-c".RemoveCharacter('-').Should().Be("abc");
        // Absent character returns the input unchanged.
        "abc".RemoveCharacter('-').Should().Be("abc");
        ((string?)null).RemoveCharacter('-').Should().BeNull();
    }

    [Fact]
    public void remove_characters_tests()
    {
        "a-b_c".RemoveCharacters('-', '_').Should().Be("abc");
        // Absent characters return the input unchanged.
        "abc".RemoveCharacters('-', '_').Should().Be("abc");
        // Empty separator set strips whitespace (mirrors string.Split).
        "a b\tc".RemoveCharacters().Should().Be("abc");
        ((string?)null).RemoveCharacters('-').Should().BeNull();
        ((string?)null).RemoveCharacters().Should().BeNull();
    }

    [Fact]
    public void should_return_input_unchanged_when_normalize_line_endings_no_line_breaks()
    {
        const string input = "no line breaks here";

        input.NormalizeLineEndings().Should().Be(input);
    }

    [Fact]
    public void should_normalize_a_break_at_either_end_when_normalize_line_endings()
    {
        "\r\na\r".NormalizeLineEndings().Should().Be($"{Environment.NewLine}a{Environment.NewLine}");
    }

    [Fact]
    public void should_normalize_all_break_styles_when_normalize_line_endings()
    {
        const string input = "a\r\nb\rc\nd";

        var expected = string.Join(Environment.NewLine, "a", "b", "c", "d");

        input.NormalizeLineEndings().Should().Be(expected);
    }

    [Theory]
    [InlineData("device-token-123", 8, "device-t***")]
    [InlineData("abcdefgh", 8, "***")]
    [InlineData("abc", 8, "***")]
    [InlineData("", 0, "***")]
    [InlineData("secret", 0, "***")]
    public void should_keep_the_prefix_and_mask_the_rest_when_mask_end(string input, int visibleLength, string expected)
    {
        input.MaskEnd(visibleLength).Should().Be(expected);
    }

    [Fact]
    public void should_return_null_and_use_custom_mask_when_mask_end()
    {
        ((string?)null).MaskEnd(4).Should().BeNull();
        "0123456789".MaskEnd(4, "[redacted]").Should().Be("0123[redacted]");
    }

    [Fact]
    public void should_not_split_a_surrogate_pair_when_mask_end()
    {
        // The cut at 3 lands between the emoji's two chars, so the prefix backs off to the two letters.
        var masked = ("ab" + _Emoji + "cdef").MaskEnd(3);

        masked.Should().Be("ab***");
    }

    [Fact]
    public void should_throw_when_mask_end_visible_length_is_negative()
    {
        var act = () => "value".MaskEnd(-1);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_keep_empty_string_non_null_when_remove_prefix_char_overloads()
    {
        "".RemovePrefix('/').Should().Be("");
        "".RemovePrefix('/', '\\').Should().Be("");
        ((string?)null).RemovePrefix('/').Should().BeNull();
        ((string?)null).RemovePrefix('/', '\\').Should().BeNull();
        "/path".RemovePrefix('/').Should().Be("path");
        "\\path".RemovePrefix('/', '\\').Should().Be("path");
    }

    [Fact]
    public void should_handle_culture_sensitive_length_changing_matches_and_empty_candidates_when_remove_prefix_and_postfix()
    {
        // Culture-sensitive length-changing matches (composed U+00E9 length 1 vs decomposed e + U+0301 length 2)
#pragma warning disable RS0030 // Explicitly tests culture-sensitive Unicode collation matching.
        "é".RemovePostfix(StringComparison.InvariantCulture, "e\u0301").Should().Be("");
        "é".RemovePrefix(StringComparison.InvariantCulture, "e\u0301").Should().Be("");
        "É".RemovePostfix(StringComparison.InvariantCultureIgnoreCase, "e\u0301").Should().Be("");
        "cafe\u0301".RemovePostfix(StringComparison.InvariantCulture, "é").Should().Be("caf");
        "e\u0301x".RemovePrefix(StringComparison.InvariantCulture, "é").Should().Be("x");
#pragma warning restore RS0030

        // Empty candidates must be skipped so later candidates still match
        "foo.txt".RemovePostfix(StringComparison.Ordinal, "", ".txt").Should().Be("foo");
        "pre_foo".RemovePrefix(StringComparison.Ordinal, "", "pre_").Should().Be("foo");
    }

    [Fact]
    public void should_preserve_surrogate_pairs_and_strip_c1_controls_and_lone_surrogates_when_remove_hidden_chars()
    {
        "Hello 😀".RemoveHiddenChars().Should().Be("Hello 😀");
        "a\u0085b\u007Fc\u0000d\te\nf\rg".RemoveHiddenChars().Should().Be("abcd\te\nf\rg");
        $"a\uD800b\uDC00c\uFFFE\uFFFFd{_Emoji}".RemoveHiddenChars().Should().Be($"abcd{_Emoji}");
        FluentActions.Invoking(() => ((string)null!).RemoveHiddenChars()).Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData("010.0.0.1")]
    [InlineData("001.002.003.004")]
    [InlineData("0000000000.0.0.1")]
    [InlineData("1.00.3.4")]
    public void should_reject_leading_zero_octets_when_is_ip4(string value)
    {
        value.IsIp4().Should().BeFalse();
    }

    [Theory]
    [InlineData("999")]
    [InlineData("-1")]
    [InlineData("1")]
    [InlineData("Monday, Tuesday")]
    [InlineData("")]
    public void should_reject_numeric_or_combined_values_when_to_enum(string value)
    {
        FluentActions.Invoking(() => value.ToEnum<DayOfWeek>()).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_not_split_surrogate_pairs_in_suffix_and_should_guard_arguments_when_truncating_and_normalizing()
    {
        "hello world".TruncateEnd(1, "🔥").Should().Be("");
        "hello world".TruncateEnd(2, "…🔥").Should().Be("…");
        "hello world".TruncateEnd(2, "🔥").Should().Be("🔥");

        FluentActions.Invoking(() => "hello".TruncateEnd(2, null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => ((string?)null).TruncateEnd(-1)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => "".TruncateEnd(-1, "...")).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => "hello".TruncateStart(-1)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => ((string)null!).NormalizeLineEndings()).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_use_invariant_culture_when_try_parse_without_format_provider()
    {
        using (CultureHelper.Use("de-DE"))
        {
            "1.5".TryParse<decimal>(out var value).Should().BeTrue();
            value.Should().Be(1.5m);
        }
    }

    [Fact]
    public void should_remove_every_mark_when_remove_invisible_formatting_marks()
    {
        const string marks =
            "\u061C\u200B\u200C\u200D\u200E\u200F\u202A\u202B\u202C\u202D\u202E\u2060\u2066\u2067\u2068\u2069\uFEFF";

        var result = ("a" + marks + "b" + marks).RemoveInvisibleFormattingMarks();

        result.Should().Be("ab");
    }

    [Fact]
    public void should_return_same_instance_when_remove_invisible_formatting_marks_finds_none()
    {
        // The soft hyphen and U+06DD are in Unicode category Format but are not in the removed set.
        const string input = "a b\u00AD\u06DD" + _Emoji;

        var result = input.RemoveInvisibleFormattingMarks();

        result.Should().BeSameAs(input);
    }
}
