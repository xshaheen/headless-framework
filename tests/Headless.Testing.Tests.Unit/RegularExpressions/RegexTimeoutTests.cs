// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests.RegularExpressions;

/// <summary>Keeps wall-clock match timeouts out of the framework's own regular expressions.</summary>
public sealed class RegexTimeoutTests : TestBase
{
    [Fact]
    public async Task should_find_no_unexplained_timeout_when_scanning_the_framework_sources()
    {
        // when
        var findings = new List<string>();

        foreach (var file in RepositoryFiles.Scan("src/**/*.cs"))
        {
            var source = await File.ReadAllTextAsync(RepositoryFiles.FullPath(file), AbortToken);
            findings.AddRange(RegexTimeoutScanner.Scan(source, AbortToken).Select(line => $"{file}:{line}"));
        }

        // then
        findings
            .Should()
            .BeEmpty(
                "a match timeout measures wall-clock time and fails valid input on a busy machine; make the pattern linear "
                    + "or RegexOptions.NonBacktracking and pass Timeout.Infinite or Regex.InfiniteMatchTimeout, or state why "
                    + "it needs a timeout in a '// regex-timeout: reason' comment above it"
            );
    }

    [Theory]
    [InlineData("[GeneratedRegex(\"a\")] private static partial Regex A { get; }")]
    [InlineData("[GeneratedRegex(\"a\", RegexOptions.None, 1000)] private static partial Regex A { get; }")]
    [InlineData(
        "[GeneratedRegex(\"a\", RegexOptions.None, RegexPatterns.MatchTimeoutMilliseconds)] partial Regex A();"
    )]
    [InlineData("[RegularExpression(\"a\")] public string A { get; set; }")]
    [InlineData("private readonly Regex _a = new Regex(\"a\");")]
    [InlineData("private readonly Regex _a = new(\"a\");")]
    [InlineData("private readonly Regex? _a = new(\"a\", RegexOptions.None, TimeSpan.FromSeconds(1));")]
    [InlineData("public static Regex A => field ??= new(\"a\");")]
    [InlineData("private readonly Lazy<Regex> _a = new(() => new(\"a\", RegexOptions.None));")]
    [InlineData("bool A(string x) => Regex.IsMatch(x, \"a\");")]
    [InlineData("bool A(string x) => System.Text.RegularExpressions.Regex.IsMatch(x, \"a\");")]
    [InlineData("string A(string x) => Regex.Replace(x, \"a\", \"b\", RegexOptions.None, TimeSpan.FromSeconds(1));")]
    [InlineData("A() { RuleFor(x => x.Name).Matches(\"a\"); }")]
    [InlineData("A() { RuleFor(x => x.Name).Matches($\"a{B}\"); }")]
    [InlineData("bool A(string x) => global::System.Text.RegularExpressions.Regex.IsMatch(x, \"a\");")]
    [InlineData("string A(string x) => Regex.Replace(x, \"a\", m => B(Timeout.Infinite));")]
    [InlineData("private readonly Regex _a = new(B(Timeout.Infinite), RegexOptions.None, TimeSpan.FromSeconds(1));")]
    [InlineData("Regex A(bool x) => new(\"a\", RegexOptions.None, x ? B : Regex.InfiniteMatchTimeout);")]
    [InlineData("Regex A() { return new(\"a\"); }")]
    [InlineData("static Regex A { get { return field ??= new(\"a\"); } }")]
    [InlineData("private readonly Regex _a; C() { _a = new(\"a\"); }")]
    [InlineData("A() { RuleFor(x => x.Name).Matches(\"a\" + \"b\"); }")]
    [InlineData("static void A<T>(IRuleBuilder<T, string> rule) { rule.Matches(\"a\"); }")]
    [InlineData("// regex-timeout:\nprivate readonly Regex _a = new(\"a\");")]
    public void should_report_when_a_pattern_has_a_stated_or_implied_timeout(string member)
    {
        RegexTimeoutScanner.Scan($"partial class C\n{{\n{member}\n}}", AbortToken).Should().ContainSingle();
    }

    [Theory]
    [InlineData("[GeneratedRegex(\"a\", RegexOptions.None, Timeout.Infinite)] private static partial Regex A { get; }")]
    [InlineData("private readonly Regex _a = new(\"a\", RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);")]
    [InlineData("Regex A(TimeSpan? x) => new Regex(\"a\", RegexOptions.None, x ?? Regex.InfiniteMatchTimeout);")]
    [InlineData("bool A(string x) => Regex.IsMatch(x, \"a\", RegexOptions.None, Regex.InfiniteMatchTimeout);")]
    [InlineData("string A(string x) => Regex.Escape(x);")]
    [InlineData("A() { RuleFor(x => x.Name).Matches(NamePattern); }")]
    [InlineData("// regex-timeout: the application supplies the pattern\nprivate readonly Regex _a = new(\"a\");")]
    [InlineData("void A()\n{\n// regex-timeout: the application supplies it\nvar a = new Regex(\"a\");\n}")]
    [InlineData("private readonly List<Regex> _a = new();")]
    [InlineData("private readonly Regex _a = new(\"a\", RegexOptions.None, Timeout.InfiniteTimeSpan);")]
    [InlineData("void A(Regex x) { _ = x.Matches(\"a\"); }")]
    [InlineData("bool A(string x) => SubjectFilter.Matches(\"a\", x);")]
    [InlineData("private readonly List<string> _a; C() { _a = new(); }")]
    public void should_not_report_when_a_pattern_has_no_timeout_or_a_stated_reason(string member)
    {
        RegexTimeoutScanner.Scan($"partial class C\n{{\n{member}\n}}", AbortToken).Should().BeEmpty();
    }
}
