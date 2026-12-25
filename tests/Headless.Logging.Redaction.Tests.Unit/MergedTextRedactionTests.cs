// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Logging;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class MergedTextRedactionTests : TestBase
{
    private const string _Secret = "ABCDEF";

    [Theory]
    [InlineData("ABCD", "CDEF")]
    [InlineData("CDEF", "ABCD")]
    public void should_mask_the_whole_union_when_two_matches_overlap(string first, string second)
    {
        using var provider = _Build(setup => setup.MaskText([_Pattern(first), _Pattern(second)]));

        _Mask(provider, $"id {_Secret}!").Should().Be("id ***!");
    }

    [Theory]
    [InlineData("ABCD", "CDEF", "***EF")]
    [InlineData("CDEF", "ABCD", "AB***")]
    public void should_keep_separate_patterns_sequential(string first, string second, string expected)
    {
        using var provider = _Build(setup => setup.MaskText(first).MaskText(second));

        _Mask(provider, _Secret).Should().Be(expected);
    }

    [Theory]
    [InlineData("nested", "ABCDEF", "CD", "")]
    [InlineData("nested, same start", "AB", "ABCDEF", "")]
    [InlineData("nested, then an overlap past the inner end", "ABCDE", "BC", "EF")]
    [InlineData("identical", "ABCDEF", "ABCDEF", "ABCDEF")]
    [InlineData("chained", "ABC", "CDE", "EF")]
    [InlineData("chained, out of order", "EF", "ABC", "CDE")]
    public void should_replace_a_union_once(string because, string first, string second, string third)
    {
        // given: an empty pattern matches only empty ranges, which mask nothing
        using var provider = _Build(setup => setup.MaskText([_Pattern(first), _Pattern(second), _Pattern(third)]));

        _Mask(provider, $"<{_Secret}>").Should().Be("<***>", because);
    }

    [Fact]
    public void should_keep_the_text_between_disjoint_matches()
    {
        using var provider = _Build(static setup =>
            setup.MaskText([_Pattern("CDEF"), _Pattern(@"\d+"), _Pattern("ABCD")], "[x]")
        );

        _Mask(provider, "1 then ABCDEF and 22 end").Should().Be("[x] then [x] and [x] end");
    }

    [Fact]
    public void should_replace_touching_matches_separately()
    {
        using var provider = _Build(static setup => setup.MaskText([_Pattern("DEF"), _Pattern("ABC")]));

        _Mask(provider, _Secret).Should().Be("******");
    }

    [Fact]
    public void should_use_the_replacement_as_literal_text()
    {
        using var provider = _Build(static setup => setup.MaskText([_Pattern("(AB)CDEF")], "$1"));

        _Mask(provider, _Secret).Should().Be("$1");
    }

    [Fact]
    public void should_read_a_range_counted_from_the_end()
    {
        using var provider = _Build(static setup => setup.MaskText([new RangeScanner(^4..)]));

        _Mask(provider, "card 4242").Should().Be("card ***");
    }

    [Fact]
    public void should_run_a_group_as_one_step_among_the_sequential_redactors()
    {
        // given: the first step hides the start of the group's match, and the last one reads the group's output
        using var provider = _Build(static setup =>
            setup.MaskText("AB", "<1>").MaskText([_Pattern("ABCD"), _Pattern("CDEF")], "<2>").MaskText("<2>", "<3>")
        );

        _Mask(provider, _Secret).Should().Be("<1><3>");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_withhold_the_whole_text_when_a_scanner_throws(bool throwsFirst)
    {
        // given: the exception message quotes the text, as a careless scanner's might
        ILogTextScanner failing = new ThrowingScanner();
        ILogTextScanner working = _Pattern("ABCD");
        using var provider = _Build(setup => setup.MaskText(throwsFirst ? [failing, working] : [working, failing]));

        _Mask(provider, _Secret).Should().Be("System.String (redaction failed: FormatException)");
    }

    [Theory]
    [InlineData(4, 7)]
    [InlineData(7, 8)]
    [InlineData(3, 2)]
    public void should_withhold_the_whole_text_when_a_range_does_not_fit_it(int start, int end)
    {
        using var provider = _Build(setup => setup.MaskText([_Pattern("AB"), new RangeScanner(start..end)]));

        _Mask(provider, _Secret).Should().Be("System.String (redaction failed: ArgumentOutOfRangeException)");
    }

    [Fact]
    public void should_withhold_the_whole_text_when_a_scanner_returns_null()
    {
        using var provider = _Build(static setup => setup.MaskText([new NullScanner()]));

        _Mask(provider, _Secret).Should().Be("System.String (redaction failed: NullReferenceException)");
    }

    [Fact]
    public void should_replace_the_whole_text_when_a_pattern_times_out()
    {
        // given: a backtracking pattern that cannot finish within its timeout
        var slow = new Regex("(?<run>a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(1));
        using var provider = _Build(setup => setup.MaskText([new RegexLogTextScanner(slow)], "[masked]"));

        _Mask(provider, new string('a', 40_000) + "!").Should().Be("[masked]");
    }

    [Fact]
    public void should_propagate_running_out_of_memory()
    {
        using var provider = _Build(static setup => setup.MaskText([new OutOfMemoryScanner()]));

        var act = () => _Mask(provider, _Secret);

        act.Should().Throw<OutOfMemoryException>();
    }

    [Fact]
    public void should_mask_numbers_and_withhold_one_whose_scan_fails()
    {
        // given
        using var working = _Build(static setup => setup.MaskText([_Pattern("1234"), _Pattern("3456")]));
        using var failing = _Build(static setup => setup.MaskText([new ThrowingScanner()]));

        // then
        working.GetRequiredService<LogTextMasker>().MaskValue(123456).Should().Be("***");
        working.GetRequiredService<LogTextMasker>().MaskValue(42).Should().Be(42);
        failing
            .GetRequiredService<LogTextMasker>()
            .MaskValue(123456)
            .Should()
            .Be("System.String (redaction failed: FormatException)");
    }

    [Fact]
    public void should_mask_a_log_entry_and_its_exception_within_the_scope()
    {
        // given
        using var sink = new RecordingProvider();
        using var provider = _Build(
            static setup =>
                setup.MaskText([_Pattern("ABCD"), _Pattern("CDEF")], scope: static scope =>
                    scope.MinimumLevel = LogLevel.Warning
                ),
            sink
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        _Log(logger, LogLevel.Information, _Secret);
        _Log(logger, LogLevel.Error, _Secret);

        // then
        sink.Entries.Should().Equal(($"value {_Secret}", $"failed {_Secret}"), ("value ***", "failed ***"));
    }

    [Fact]
    public void should_still_log_without_the_value_when_a_scanner_throws()
    {
        // given
        using var sink = new RecordingProvider();
        using var provider = _Build(static setup => setup.MaskText([new ThrowingScanner()]), sink);

        // when
        _Log(provider.GetRequiredService<ILoggerFactory>().CreateLogger("App"), LogLevel.Error, _Secret);

        // then
        const string withheld = "System.String (redaction failed: FormatException)";
        sink.Entries.Should().ContainSingle().Which.Should().Be((withheld, withheld));
    }

    [Fact]
    public void should_not_allocate_when_nothing_matches()
    {
        // given: the calls warmed up once, so only the per-entry cost is measured
        using var provider = _Build(static setup => setup.MaskText([_Pattern("ABCD"), _Pattern("CDEF")]));
        var masker = provider.GetRequiredService<LogTextMasker>();
        const string text = "nothing to mask in this message";
        object number = 42;
        masker.Mask(text);
        masker.MaskValue(number);

        // when
        var before = GC.GetAllocatedBytesForCurrentThread();
        var masked = masker.Mask(text);
        var value = masker.MaskValue(number);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // then
        masked.Should().BeSameAs(text);
        value.Should().BeSameAs(number);
        allocated.Should().Be(0);
    }

    [Fact]
    public void should_reject_invalid_arguments()
    {
        var services = new ServiceCollection();

        var nullGroup = () => services.AddHeadlessRedaction(s => s.MaskText((IEnumerable<ILogTextScanner>)null!));
        var nullReplacement = () => services.AddHeadlessRedaction(s => s.MaskText([_Pattern("A")], null!));
        var emptyGroup = () => services.AddHeadlessRedaction(s => s.MaskText([]));
        var nullScanner = () => services.AddHeadlessRedaction(s => s.MaskText([_Pattern("A"), null!]));
        var nullPattern = () => new RegexLogTextScanner(null!);

        nullGroup.Should().Throw<ArgumentNullException>();
        nullReplacement.Should().Throw<ArgumentNullException>();
        emptyGroup.Should().Throw<ArgumentException>().WithParameterName("scanners");
        nullScanner.Should().Throw<ArgumentException>().WithParameterName("scanners");
        nullPattern.Should().Throw<ArgumentNullException>();
    }

    private static RegexLogTextScanner _Pattern(string pattern) =>
        new(new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5)));

    private static string _Mask(ServiceProvider provider, string text) =>
        provider.GetRequiredService<LogTextMasker>().Mask(text);

    private static void _Log(ILogger logger, LogLevel level, string value) =>
        logger.Log(
            level,
            default,
            $"value {value}",
            new InvalidOperationException($"failed {value}"),
            static (state, _) => state
        );

    private static ServiceProvider _Build(Action<HeadlessRedactionSetupBuilder> setup, ILoggerProvider? sink = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            if (sink is not null)
            {
                logging.AddProvider(sink);
            }
        });
        services.AddHeadlessRedaction(setup);

        return services.BuildServiceProvider();
    }

    private sealed class RangeScanner(Range range) : ILogTextScanner
    {
        public IReadOnlyList<Range> Scan(ReadOnlySpan<char> text) => [range];
    }

    private sealed class NullScanner : ILogTextScanner
    {
        public IReadOnlyList<Range> Scan(ReadOnlySpan<char> text) => null!;
    }

    private sealed class ThrowingScanner : ILogTextScanner
    {
        public IReadOnlyList<Range> Scan(ReadOnlySpan<char> text) => throw new FormatException($"cannot scan {text}");
    }

    private sealed class OutOfMemoryScanner : ILogTextScanner
    {
#pragma warning disable CA2201, MA0012 // The test proves this one failure is not swallowed, so it has to raise it.
        public IReadOnlyList<Range> Scan(ReadOnlySpan<char> text) => throw new OutOfMemoryException();
#pragma warning restore CA2201, MA0012
    }

    private sealed class RecordingProvider : ILoggerProvider, ILogger
    {
        public List<(string Text, string? Error)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Entries.Add((formatter(state, exception), exception?.Message));

        public void Dispose() { }
    }
}
