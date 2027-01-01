// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using System.Text.RegularExpressions;
using RegexPatterns = Headless.RegexPatterns;

namespace Tests.Constants;

/// <summary>
/// Compares each pattern that left the backtracking engine, or was rewritten for it, with the backtracking pattern it
/// replaced: the same matches at the same places, with the same groups.
/// </summary>
public sealed class RegexPatternsEquivalenceTests
{
    private const int _LongRun = 300;

    // Digits and letters outside ASCII, and the two i's whose case folding depends on the culture.
    private static readonly string[] _NonAscii = ["\u0661", "\u00e9", "\u0130", "\u0131"];

    [Fact]
    public void should_match_as_the_backtracking_pattern_did_when_url()
    {
        _AssertSame(
            RegexPatterns.Url,
            @"^((https?|ftp|file):\/\/)?([0-9a-z\.-]+)\.([a-z\.]{2,6})[\/\w \.-]*\/?\z",
            RegexOptions.None,
            ["http://", "ftp://", "a", ".", "com", "/", " ", "-", "Z", "_", "\n"],
            maxTokens: 4,
            "https://www.example.com/a/b.html",
            $"{new string('a', _LongRun)}.com",
            $"example.com/{new string('a', _LongRun)}",
            $"example.com/{new string('a', _LongRun)}!",
            $"{new string('.', _LongRun)}!"
        );
    }

    [Fact]
    public void should_match_as_the_backtracking_pattern_did_when_file_path_url()
    {
        _AssertSame(
            RegexPatterns.FilePathUrl,
            @"^((\/|\\|\/\/|https?:\\\\|https?:\/\/)[a-z0-9 _@\-^!#$%&+={}.\/\\\[\]]+)+\.[a-z]+\z",
            RegexOptions.None,
            ["/", "\\", "http://", "https:\\\\", "a", ".", "png", " ", "[", "Z", "\n"],
            maxTokens: 4,
            "https://google.com/builder.example.com/2042/bundle_develop_us.localization_np12416_2042.zip",
            $"/{new string('a', _LongRun)}.png",
            $"/{new string('a', _LongRun)}"
        );
    }

    [Fact]
    public void should_match_as_the_backtracking_pattern_did_when_quotes()
    {
        _AssertSame(
            RegexPatterns.Quotes,
            "^\\s*['\"]+|['\"]+\\s*$",
            RegexOptions.None,
            ["'", "\"", " ", "\t", "\n", "a"],
            maxTokens: 5,
            $"{new string('\'', _LongRun)}a{new string('"', _LongRun)}",
            $"'{new string(' ', _LongRun)}a",
            $"a'{new string(' ', _LongRun)}\n"
        );
    }

    [Fact]
    public void should_match_as_the_backtracking_pattern_did_when_xml_tag()
    {
        _AssertSame(
            RegexPatterns.XmlTag,
            @"^<(?<1>[a-z1-6]+)[^<]*(?:>(.*)<\/\1>| *\/>)\z",
            RegexOptions.None,
            ["<", "</", ">", "/>", "a", "ab", "h1", " ", "\n"],
            maxTokens: 6,
            "<div class=\"a>b\">x<b>y</b></div>",
            "<br/>",
            "<br />",
            "<Div></Div>",
            $"<{new string('a', _LongRun)}></{new string('a', _LongRun)}>",
            $"<{new string('a', _LongRun)}></{new string('a', _LongRun)}b>",
            $"<p>{new string('x', _LongRun)}</p>"
        );
    }

    [Fact]
    public void should_match_as_the_backtracking_pattern_did_when_html_comments()
    {
        _AssertSame(
            RegexPatterns.HtmlComments,
            "<!--.*?-->",
            RegexOptions.None,
            ["<!--", "-->", "<", "-", ">", "a", "\n"],
            maxTokens: 5,
            $"a<!--{new string('-', _LongRun)}-->b<!-- c -->",
            string.Concat(Enumerable.Repeat("<!--", _LongRun))
        );
    }

    [Fact]
    public void should_match_as_the_backtracking_pattern_did_when_html_scripts()
    {
        _AssertSame(
            RegexPatterns.HtmlScripts,
            @"(?s)<script\b.*?(?:/>|</script\s*>)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            ["<script", "<SCRIPT", "</script", "</Script", "/>", ">", " ", "x", "\n"],
            maxTokens: 5,
            "a<script src='x'>if (a < b) { }</script >b<ScRiPt/>c",
            "<scr\u0130pt>x</scr\u0130pt>",
            $"<script>{new string('x', _LongRun)}</script{new string(' ', _LongRun)}>",
            string.Concat(Enumerable.Repeat("<script", _LongRun))
        );
    }

    [Fact]
    public void should_match_as_the_backtracking_pattern_did_when_html_styles()
    {
        _AssertSame(
            RegexPatterns.HtmlStyles,
            @"(?s)<style\b.*?(?:/>|</style\s*>)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            ["<style", "<STYLE", "</style", "</Style", "/>", ">", " ", "x", "\n"],
            maxTokens: 5,
            "a<style media='x'>b{}</style >c<StYlE/>d",
            $"<style>{new string('x', _LongRun)}</style{new string(' ', _LongRun)}>",
            string.Concat(Enumerable.Repeat("<style", _LongRun))
        );
    }

    private static void _AssertSame(
        Regex actual,
        string replacedPattern,
        RegexOptions options,
        string[] tokens,
        int maxTokens,
        params string[] inputs
    )
    {
        var replaced = new Regex(replacedPattern, options | RegexOptions.ExplicitCapture, Regex.InfiniteMatchTimeout);

        // Every sequence of the pattern's own parts, then each given input as it is, with a final line feed, and with
        // each character outside ASCII around it.
        var candidates = _Sequences(tokens, maxTokens)
            .Concat(inputs)
            .Concat(inputs.Select(static x => x + "\n"))
            .Concat(_NonAscii)
            .Concat(
                tokens.Concat(inputs).SelectMany(x => _NonAscii.SelectMany(c => new[] { c + x, x + c, x + c + x }))
            );

        var matched = 0;

        foreach (var input in candidates)
        {
            var expected = _Describe(replaced, input);

            if (!string.Equals(_Describe(actual, input), expected, StringComparison.Ordinal))
            {
                _Describe(actual, input).Should().Be(expected, "the input is {0}", input);
            }

            matched += expected.Length > 0 ? 1 : 0;
        }

        matched.Should().BePositive("inputs that match nothing compare nothing");
    }

    private static string _Describe(Regex regex, string input)
    {
        var description = new StringBuilder();

        foreach (Match match in regex.Matches(input))
        {
            foreach (var group in match.Groups.Values)
            {
                description.Append(
                    CultureInfo.InvariantCulture,
                    $"[{group.Name}:{group.Success}:{group.Index}:{group.Length}]"
                );
            }
        }

        return description.ToString();
    }

    private static IEnumerable<string> _Sequences(string[] tokens, int maxTokens)
    {
        List<string> current = [""];

        for (var length = 0; length <= maxTokens; length++)
        {
            foreach (var input in current)
            {
                yield return input;
            }

            if (length < maxTokens)
            {
                current = [.. current.SelectMany(prefix => tokens.Select(token => prefix + token))];
            }
        }
    }
}
