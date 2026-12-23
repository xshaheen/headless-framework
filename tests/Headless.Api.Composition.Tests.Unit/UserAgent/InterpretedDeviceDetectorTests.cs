// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Globalization;
using System.Reflection;
using DeviceDetectorNET;
using Headless.Api;
using Headless.Testing.Tests;

namespace Tests.UserAgent;

public sealed class InterpretedDeviceDetectorTests : TestBase
{
    [Theory]
    [InlineData("botParsers")]
    [InlineData("clientParsers")]
    [InlineData("deviceParsers")]
    public void should_give_every_parser_of_the_library_the_shared_engine(string list)
    {
        // A parser left on the library's engine still answers right, so only its engine shows the lost start-up time.
        var parsers = (IEnumerable)
            typeof(DeviceDetector)
                .GetField(list, BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(new InterpretedDeviceDetector("agent"))!;

        parsers
            .Cast<object>()
            .Should()
            .NotBeEmpty()
            .And.AllSatisfy(parser =>
                parser
                    .GetType()
                    .GetMethod(nameof(DeviceDetector.GetRegexEngine))!
                    .Invoke(parser, parameters: null)
                    .Should()
                    .BeSameAs(InterpretedRegexEngine.Instance, "{0} has to use it", parser.GetType().Name)
            );
    }
}

public sealed class InterpretedRegexEngineTests : TestBase
{
    private readonly InterpretedRegexEngine _sut = InterpretedRegexEngine.Instance;

    [Theory]
    [InlineData("Mozilla WINDOWS", "windows", true)]
    [InlineData("Mozilla", "windows", false)]
    [InlineData("", ".*", false)]
    [InlineData(null, ".*", false)]
    public void should_match_without_regard_to_case_and_never_match_an_empty_input(
        string? input,
        string pattern,
        bool expected
    )
    {
        _sut.Match(input!, pattern).Should().Be(expected);
    }

    [Fact]
    public void should_return_every_group_of_every_match()
    {
        _sut.Matches("Chrome/120 Safari/537", @"(\w+)/(\d+)")
            .Should()
            .Equal("Chrome/120", "Chrome", "120", "Safari/537", "Safari", "537");
    }

    [Fact]
    public void should_leave_out_groups_equal_to_their_match()
    {
        _sut.MatchesUniq("Chrome/120 Edge", @"(\w+)/(\d+)|(Edge)").Should().Equal("Chrome", "120", "", "", "");
    }

    [Fact]
    public void should_replace_every_match()
    {
        _sut.Replace("Bravia TD", " td$", "").Should().Be("Bravia");
    }

    [Fact]
    public void should_ignore_the_culture_of_the_request_that_parses_a_pattern_first()
    {
        var culture = CultureInfo.CurrentCulture;

        try
        {
            // Turkish pairs "i" with "İ", so under its rules "iPhone15" and "IPHONE15" are different words.
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");

            _sut.Match("IPHONE15", "iphone15").Should().BeTrue();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }
}
