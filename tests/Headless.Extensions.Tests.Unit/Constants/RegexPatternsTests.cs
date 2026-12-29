// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;
using RegexPatterns = Headless.RegexPatterns;

namespace Tests.Constants;

public sealed class RegexPatternsTests
{
    // The product patterns time out after 100 ms of wall-clock time, which a CPU-starved test thread can pass on a
    // five-character input. The tests check what each pattern matches through an equivalent regex with no timeout;
    // should_bound_every_pattern_with_the_match_timeout keeps the product timeout itself under test.
    private static readonly ConcurrentDictionary<Regex, Regex> _UnboundedPatterns = new();

    private static Regex _Unbounded(Regex pattern)
    {
        return _UnboundedPatterns.GetOrAdd(pattern, static p => new Regex(
            p.ToString(),
            p.Options & ~RegexOptions.Compiled,
            Regex.InfiniteMatchTimeout
        ));
    }

    public static TheoryData<string> AllPatternNames =>
        [
            .. typeof(RegexPatterns)
                .GetProperties(BindingFlags.Public | BindingFlags.Static)
                .Where(static property => property.PropertyType == typeof(Regex))
                .Select(static property => property.Name),
        ];

    [Theory]
    [MemberData(nameof(AllPatternNames))]
    public void should_bound_every_pattern_with_the_match_timeout(string patternName)
    {
        // when
        var regex = (Regex)typeof(RegexPatterns).GetProperty(patternName)!.GetValue(null)!;

        // then
        regex.MatchTimeout.Should().Be(RegexPatterns.MatchTimeout);
    }

    [Theory]
    [InlineData("test@example.com", true)]
    [InlineData("invalid-email@", false)]
    [InlineData("user@domain.co.uk", true)]
    [InlineData("user@", false)]
    public void should_match_expected_results_when_email_address(string input, bool isMatch)
    {
        // given
        var result = _Unbounded(RegexPatterns.EmailAddress).IsMatch(input);

        // when
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("مرحبا", true)]
    [InlineData("ࢰ", true)] // Arabic Extended-A block (U+08A0-U+08FF), excluded by the previous en-dash bug
    [InlineData("hello", false)]
    public void arabic_characters_should_match_expected_results(string input, bool isMatch)
    {
        // given
        var result = _Unbounded(RegexPatterns.ArabicCharacters).IsMatch(input);

        // when
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("سلام", true)]
    [InlineData("world", false)]
    public void should_match_expected_results_when_rtl_characters(string input, bool isMatch)
    {
        // given
        var result = _Unbounded(RegexPatterns.RtlCharacters).IsMatch(input);

        // when
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("12345678901234", true)]
    [InlineData("123456", false)]
    [InlineData("1234567890123X", false)]
    public void should_match_expected_results_when_egyptian_national_id(string input, bool isMatch)
    {
        // given
        var result = _Unbounded(RegexPatterns.EgyptianNationalId).IsMatch(input);

        // when
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("   ", true)]
    [InlineData("text", false)]
    [InlineData("\t", true)]
    public void should_match_expected_results_when_spaces(string input, bool isMatch)
    {
        // given
        var result = _Unbounded(RegexPatterns.Spaces).IsMatch(input);

        // when
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("\u001A", true)]
    [InlineData("A", false)]
    public void should_match_expected_results_when_hidden_chars(string input, bool isMatch)
    {
        // given
        var result = _Unbounded(RegexPatterns.HiddenChars).IsMatch(input);

        // when
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("'Quoted Text'", true)]
    [InlineData("\"Another Quoted Text\"", true)]
    [InlineData("NoQuotes", false)]
    public void should_match_expected_results_when_quotes(string input, bool isMatch)
    {
        // given
        var result = _Unbounded(RegexPatterns.Quotes).IsMatch(input);

        // when
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("192.168.1.1", true)]
    [InlineData("256.256.256.256", false)]
    [InlineData("10.0.0.1", true)]
    public void should_match_expected_results_when_ip4(string input, bool isMatch)
    {
        // given
        var result = _Unbounded(RegexPatterns.Ip4).IsMatch(input);

        // when
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("2001:0db8:85a3:0000:0000:8a2e:0370:7334", true)]
    [InlineData("::1", true)]
    [InlineData("invalid-ip6", false)]
    public void should_match_expected_results_when_ip6(string input, bool isMatch)
    {
        // given
        var result = _Unbounded(RegexPatterns.Ip6).IsMatch(input);

        // when
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("255.255.255.255", true)]
    [InlineData("192.168.0.1", true)]
    [InlineData("99999", false)]
    public void should_match_expected_results_when_ip_address_range(string input, bool isMatch)
    {
        // when
        var result = _Unbounded(RegexPatterns.IpAddressRange).IsMatch(input);

        // then
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("123", true)]
    [InlineData("0", true)]
    [InlineData("-5", true)]
    [InlineData("-10", true)] // regression: negatives containing a 0 were previously rejected
    [InlineData("-100", true)]
    [InlineData("-90", true)]
    [InlineData("-0", true)]
    [InlineData("12.5", false)]
    [InlineData("abc", false)]
    [InlineData("", false)]
    [InlineData("-", false)]
    public void integer_number_should_match_expected_results(string input, bool isMatch)
    {
        // when
        var result = _Unbounded(RegexPatterns.IntegerNumber).IsMatch(input);

        // then
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("123", true)]
    [InlineData("0.5", true)]
    [InlineData("5,5", true)]
    [InlineData("-10", true)] // regression: negatives containing a 0 were previously rejected
    [InlineData("-0.5", true)] // regression
    [InlineData("-10.5", true)] // regression
    [InlineData("3.14", true)]
    [InlineData("5.", false)]
    [InlineData(".5", false)]
    [InlineData("abc", false)]
    [InlineData("", false)]
    public void decimal_number_should_match_expected_results(string input, bool isMatch)
    {
        // when
        var result = _Unbounded(RegexPatterns.DecimalNumber).IsMatch(input);

        // then
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("http://example.com/path/to/page", true)]
    [InlineData("example.com", true)]
    [InlineData("!!!", false)]
    public void should_match_expected_results_when_url(string input, bool isMatch)
    {
        // when
        var result = _Unbounded(RegexPatterns.Url).IsMatch(input);

        // then
        result.Should().Be(isMatch);
    }

    [Theory]
    [InlineData("<div>hello</div>", true)]
    [InlineData("<br/>", true)]
    [InlineData("plain text", false)]
    public void should_match_expected_results_when_xml_tag(string input, bool isMatch)
    {
        // when
        var result = _Unbounded(RegexPatterns.XmlTag).IsMatch(input);

        // then
        result.Should().Be(isMatch);
    }

    public static TheoryData<string, string> FullMatchPatternsWithValidInput =>
        new()
        {
            { nameof(RegexPatterns.EmailAddress), "test@example.com" },
            { nameof(RegexPatterns.EgyptianNationalId), "29001011234567" },
            { nameof(RegexPatterns.Ip4), "192.168.1.1" },
            { nameof(RegexPatterns.Ip6), "2001:db8::1" },
            { nameof(RegexPatterns.Ip), "192.168.1.1" },
            { nameof(RegexPatterns.Ip), "2001:db8::1" },
            { nameof(RegexPatterns.Url), "example.com" },
            { nameof(RegexPatterns.HttpUrl), "https://example.com" },
            { nameof(RegexPatterns.YoutubeVideoUrl), "https://youtu.be/abc" },
            { nameof(RegexPatterns.ZipCode), "12345" },
            { nameof(RegexPatterns.Username), "john_doe" },
            { nameof(RegexPatterns.Slug), "hello-world" },
            { nameof(RegexPatterns.XmlTag), "<div>hello</div>" },
            { nameof(RegexPatterns.FilePathUrl), "/builder/file.png" },
            { nameof(RegexPatterns.IntegerNumber), "123" },
            { nameof(RegexPatterns.DecimalNumber), "1.5" },
            { nameof(RegexPatterns.HexNumber), "#ffffff" },
            { nameof(RegexPatterns.Date), "01/01/2020" },
            { nameof(RegexPatterns.IpAddressRange), "10.0.0.1-20" },
        };

    [Fact]
    public void should_reject_unanchored_prefix_when_file_path_url()
    {
        _Unbounded(RegexPatterns.FilePathUrl).IsMatch("junk /builder/file.png").Should().BeFalse();
        _Unbounded(RegexPatterns.FilePathUrl).IsMatch("/builder/file.png").Should().BeTrue();
    }

    [Theory]
    [InlineData(nameof(RegexPatterns.IpAddressRange), "١٩٢.١٦٨.١.١/٢٤")]
    [InlineData(nameof(RegexPatterns.Date), "2٥/12/20٢٦")]
    [InlineData(nameof(RegexPatterns.Ip), "::ffff:192.168.1.١")]
    [InlineData(nameof(RegexPatterns.Url), "١٢٣.com")]
    public void should_reject_non_ascii_digits_in_ascii_patterns(string patternName, string nonAsciiDigitInput)
    {
        // given
        var regex = _Unbounded((Regex)typeof(RegexPatterns).GetProperty(patternName)!.GetValue(null)!);

        // when / then
        regex.IsMatch(nonAsciiDigitInput).Should().BeFalse();
    }

    [Theory]
    [InlineData("<script>alert(1)</script>", true)]
    [InlineData("<SCRIPT>alert(1)</SCRIPT>", true)]
    [InlineData("<Script>alert(1)</Script>", true)]
    [InlineData("<script>alert(1)</script >", true)]
    [InlineData("<SCRIPT src='x' />", true)]
    [InlineData("<scripture>hello</scripture>", false)]
    public void should_match_html_scripts_case_insensitively_and_with_closing_tag_whitespace(string input, bool isMatch)
    {
        _Unbounded(RegexPatterns.HtmlScripts).IsMatch(input).Should().Be(isMatch);
    }

    [Theory]
    [InlineData("<style>body{}</style>", true)]
    [InlineData("<STYLE>body{}</STYLE>", true)]
    [InlineData("<Style>body{}</Style >", true)]
    [InlineData("<STYLE />", true)]
    [InlineData("<stylesheet>x</stylesheet>", false)]
    public void should_match_html_styles_case_insensitively_and_with_closing_tag_whitespace(string input, bool isMatch)
    {
        _Unbounded(RegexPatterns.HtmlStyles).IsMatch(input).Should().Be(isMatch);
    }

    [Theory]
    [MemberData(nameof(FullMatchPatternsWithValidInput))]
    public void should_reject_trailing_line_feed_when_full_match_pattern(string patternName, string validInput)
    {
        // given - in .NET, '$' also matches before a final line feed, so a value that ends in one would pass
        var regex = _Unbounded((Regex)typeof(RegexPatterns).GetProperty(patternName)!.GetValue(null)!);

        // when
        var acceptsValid = regex.IsMatch(validInput);
        var acceptsTrailingLineFeed = regex.IsMatch(validInput + "\n");

        // then
        acceptsValid.Should().BeTrue();
        acceptsTrailingLineFeed.Should().BeFalse();
    }

    [Theory]
    [InlineData("audit")]
    [InlineData("_schema1")]
    public void should_reject_trailing_line_feed_when_storage_identifier(string identifier)
    {
        // when / then
        Headless.StorageIdentifier.PostgreSql.IdentifierPattern.IsMatch(identifier).Should().BeTrue();
        Headless.StorageIdentifier.PostgreSql.IdentifierPattern.IsMatch(identifier + "\n").Should().BeFalse();
        Headless.StorageIdentifier.SqlServer.IdentifierPattern.IsMatch(identifier).Should().BeTrue();
        Headless.StorageIdentifier.SqlServer.IdentifierPattern.IsMatch(identifier + "\n").Should().BeFalse();
    }
}
