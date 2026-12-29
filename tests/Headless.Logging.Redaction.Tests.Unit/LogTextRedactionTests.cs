// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Headless.Logging;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Tests;

public sealed partial class LogTextRedactionTests : TestBase
{
    private const string _NationalId = "29001011234567";

    [Fact]
    public void should_mask_a_matching_value_in_the_text_and_a_string_property()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogCitizen(logger, _NationalId, 3);

        // then: the shape is masked wherever it appears, and non-string values keep their type
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Citizen *** has 3 requests");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("NationalId", "***"));
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Count", 3));
    }

    [Fact]
    public void should_mask_a_value_baked_into_the_message_text()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when: an interpolated message has no hole, so only text scrubbing can reach the value
        LogRaw(logger, $"lookup failed for {_NationalId}");

        // then
        sink.Entries.Should().ContainSingle().Which.Text.Should().Be("lookup failed for ***");
    }

    [Fact]
    public void should_mask_a_matching_value_in_a_scope()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        using (logger.BeginScope(new Dictionary<string, object?>(StringComparer.Ordinal) { ["Citizen"] = _NationalId }))
        {
            LogRaw(logger, "inside");
        }

        // then
        sink.Scopes.Should()
            .ContainSingle()
            .Which.Should()
            .Contain(new KeyValuePair<string, object?>("Citizen", "***"));
    }

    [Fact]
    public void should_mask_a_non_string_value_under_a_template_rendering_provider()
    {
        // given: Serilog renders from the template and the property values, never from the formatter output
        var sink = new CollectingSink();
        using var serilog = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        // The container does not dispose an instance it was handed, so the test owns the factory.
        using var serilogFactory = new SerilogLoggerFactory(serilog);
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(serilogFactory);
        services.AddHeadlessRedaction(setup => setup.MaskText(_Pattern()));
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when: the id arrives as a number, as a string, and inside an object's text
        LogCitizenNumber(logger, 29001011234567L, 3);
        LogCitizen(logger, _NationalId, 3);
        LogCitizenObject(logger, new Citizen(_NationalId));

        // then: every rendering is masked, and a value that does not match keeps its type
        sink.Events.Select(e => e.RenderMessage(CultureInfo.InvariantCulture))
            .Should()
            .Equal("Citizen \"***\" has 3 requests", "Citizen \"***\" has 3 requests", "Citizen \"id=***\"");
        sink.Events[0].Properties["Count"].Should().BeEquivalentTo(new ScalarValue(3));
    }

    [Fact]
    public void should_mask_a_string_dictionary_scope_and_an_object_scope()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        using (logger.BeginScope(new Dictionary<string, string>(StringComparer.Ordinal) { ["Citizen"] = _NationalId }))
        using (logger.BeginScope(new Citizen(_NationalId)))
        {
            LogRaw(logger, "inside");
        }

        // then
        sink.Scopes.Should()
            .ContainSingle()
            .Which.Should()
            .Contain(new KeyValuePair<string, object?>("Citizen", "***"));
        sink.ScopeTexts.Should()
            .Contain("id=***")
            .And.NotContain(text => text.Contains(_NationalId, StringComparison.Ordinal));
    }

    [Fact]
    public void should_pass_an_entry_without_a_match_through_unchanged()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when: nothing in the text or the values matches, and the GUID and timestamp are not formatted to be scanned
        LogShipment(logger, 42, Guid.Empty, DateTimeOffset.UnixEpoch);

        // then: the provider receives the generator's own state, not a copy
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.StateType.Should().NotBe("ScrubbedState");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Order", 42));
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Tracking", Guid.Empty));
    }

    [Fact]
    public void should_scan_only_the_categories_and_levels_a_pattern_is_scoped_to()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static setup =>
            setup.MaskText(_Pattern(), scope: static scope =>
            {
                scope.MinimumLevel = LogLevel.Information;
                scope.Categories.Add("Payments");
            })
        );
        var factory = provider.GetRequiredService<ILoggerFactory>();
        var payments = factory.CreateLogger("payments.Refunds");
        var other = factory.CreateLogger("Orders");

        // when
        LogCitizen(payments, _NationalId, 1);
        LogCitizenDebug(payments, _NationalId);
        LogCitizen(other, _NationalId, 2);

        // then: the prefix matches regardless of case; a lower level and another category are not scanned
        sink.Entries.Select(e => e.Text)
            .Should()
            .Equal(
                "Citizen *** has 1 requests",
                $"Citizen {_NationalId} at debug",
                $"Citizen {_NationalId} has 2 requests"
            );
    }

    [Fact]
    public void should_mask_with_a_string_pattern_and_a_custom_redactor()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static setup =>
            setup.MaskText(@"\b\d{14}\b", "[id]").MaskText(new UpperCaseRedactor())
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogRaw(logger, $"lookup failed for {_NationalId}");

        // then: both run, in registration order
        sink.Entries.Should().ContainSingle().Which.Text.Should().Be("LOOKUP FAILED FOR [ID]");
    }

    [Fact]
    public void should_mask_with_a_redactor_registered_directly_in_the_container()
    {
        // given: a library that registers its own redactor without the builder
        using var sink = new CapturingProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(sink));
        services.AddSingleton<ILogTextRedactor, UpperCaseRedactor>();
        services.AddHeadlessRedaction();
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogRaw(logger, "quiet");

        // then
        sink.Entries.Should().ContainSingle().Which.Text.Should().Be("QUIET");
    }

    [Fact]
    public void should_replace_the_whole_text_when_the_pattern_times_out()
    {
        // given: a backtracking pattern that cannot finish within its timeout
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static setup =>
            setup.MaskText(
                new Regex("(?<run>a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(1)),
                replacement: "[masked]"
            )
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogRaw(logger, new string('a', 40_000) + "!");

        // then: a slow match fails closed instead of letting the text through
        sink.Entries.Should().ContainSingle().Which.Text.Should().Be("[masked]");
    }

    [Fact]
    public void should_throw_when_arguments_are_null()
    {
        var services = new ServiceCollection();

        var nullPattern = () => services.AddHeadlessRedaction(static setup => setup.MaskText((Regex)null!));
        var nullReplacement = () => services.AddHeadlessRedaction(static setup => setup.MaskText(_Pattern(), null!));
        var nullRedactor = () => services.AddHeadlessRedaction(static setup => setup.MaskText((ILogTextRedactor)null!));

        nullPattern.Should().Throw<ArgumentNullException>();
        nullReplacement.Should().Throw<ArgumentNullException>();
        nullRedactor.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_mask_an_exception_message_and_its_inner_exceptions_in_a_copy_of_the_same_type()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var original = _Thrown<InvalidOperationException>(() =>
            throw new InvalidOperationException(
                "lookup failed",
                _Thrown<FormatException>(() => throw new FormatException($"no citizen {_NationalId}"))
            )
        );
        original.Data["Order"] = 7;

        // when
        LogFailure(logger, original, 7);

        // then: error trackers still see the original type, its captured frames, and its data
        var copy = sink
            .Entries.Should()
            .ContainSingle()
            .Which.Exception.Should()
            .BeOfType<InvalidOperationException>()
            .Subject;
        copy.Should().NotBeSameAs(original);
        copy.Message.Should().Be("lookup failed");
        copy.StackTrace.Should().Be(original.StackTrace);
        copy.TargetSite.Should().BeSameAs(original.TargetSite);
        new StackTrace(copy).FrameCount.Should().BePositive();
        copy.Data["Order"].Should().Be(7);
        copy.ToString().Should().Be(original.ToString().Replace(_NationalId, "***", StringComparison.Ordinal));

        var inner = copy.InnerException.Should().BeOfType<FormatException>().Subject;
        inner.Should().NotBeSameAs(original.InnerException);
        inner.Message.Should().Be("no citizen ***");
        new StackTrace(inner).FrameCount.Should().BePositive();

        // the caught exception itself is left as it was
        original.InnerException!.Message.Should().Be($"no citizen {_NationalId}");
    }

    [Fact]
    public void should_mask_every_member_of_an_aggregate_exception_and_keep_the_ones_without_a_match()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var clean = new TimeoutException("timed out");
        var original = new AggregateException(
            new InvalidOperationException($"first {_NationalId}"),
            clean,
            new FormatException($"third {_NationalId}")
        );

        // when
        LogFailure(logger, original, 7);

        // then
        var copy = sink
            .Entries.Should()
            .ContainSingle()
            .Which.Exception.Should()
            .BeOfType<AggregateException>()
            .Subject;
        copy.Should().NotBeSameAs(original);
        copy.Message.Should().NotContain(_NationalId);
        copy.ToString().Should().NotContain(_NationalId).And.Contain(typeof(FormatException).FullName!);
        copy.InnerExceptions.Should().HaveCount(3);
        copy.InnerExceptions[0].Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("first ***");
        copy.InnerExceptions[1].Should().BeSameAs(clean);
        copy.InnerExceptions[2].Should().BeOfType<FormatException>().Which.Message.Should().Be("third ***");
        copy.InnerException.Should().BeSameAs(copy.InnerExceptions[0]);
        original.InnerExceptions[0].Message.Should().Be($"first {_NationalId}");
    }

    [Fact]
    public void should_pass_an_exception_without_a_match_through_as_the_same_object()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var original = new InvalidOperationException("lookup failed", new FormatException("bad input"));

        // when
        LogFailure(logger, original, 7);

        // then
        sink.Entries.Should().ContainSingle().Which.Exception.Should().BeSameAs(original);
    }

    [Fact]
    public void should_scan_only_exception_messages()
    {
        // given: one id only in a ToString override, another in an inner message
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var unscanned = new CitizenException("lookup failed", innerException: null);
        var scanned = new CitizenException("lookup failed", new FormatException(_NationalId));

        // when
        LogFailure(logger, unscanned, 7);
        LogFailure(logger, scanned, 8);

        // then: text only a ToString override adds is not looked for; the matching inner message is masked
        sink.Entries[0].Exception.Should().BeSameAs(unscanned);
        var copy = sink.Entries[1].Exception.Should().BeOfType<CitizenException>().Subject;
        copy.InnerException!.Message.Should().Be("***");
    }

    [Fact]
    public void should_fall_back_to_a_stand_in_when_a_subclass_builds_its_message_from_its_own_fields()
    {
        // given: the copy's own message field is masked, but the subclass renders the id from a field of its own
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var original = _Thrown<CitizenLookupException>(() => throw new CitizenLookupException(_NationalId));

        // when
        LogFailure(logger, original, 7);

        // then: the stand-in masks the message and the full text, and names the original type
        var redacted = sink
            .Entries.Should()
            .ContainSingle()
            .Which.Exception.Should()
            .BeOfType<RedactedException>()
            .Subject;
        redacted.OriginalTypeName.Should().Be(typeof(CitizenLookupException).FullName);
        redacted.Message.Should().Be("no citizen ***");
        redacted.StackTrace.Should().Be(original.StackTrace);
        redacted.ToString().Should().NotContain(_NationalId).And.Contain(typeof(CitizenLookupException).FullName!);
        redacted.ToString().Should().BeSameAs(redacted.ToString());
        redacted.Data.Should().BeSameAs(original.Data);
        redacted.InnerExceptions.Should().BeEmpty();
    }

    [Fact]
    public void should_mask_a_data_value_of_an_exception_whose_messages_match_nothing()
    {
        // given: clean messages, and the id only in Data, where enrichers write it as it is
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var original = _Thrown<InvalidOperationException>(() => throw new InvalidOperationException("lookup failed"));
        original.Data["Order"] = 7;
        original.Data["Citizen"] = $"citizen {_NationalId}";

        // when
        LogFailure(logger, original, 7);

        // then: a copy of the same type carries a masked dictionary in the original's order
        var copy = sink
            .Entries.Should()
            .ContainSingle()
            .Which.Exception.Should()
            .BeOfType<InvalidOperationException>()
            .Subject;
        copy.Should().NotBeSameAs(original);
        copy.Message.Should().Be("lookup failed");
        copy.StackTrace.Should().Be(original.StackTrace);
        copy.Data.Should().NotBeSameAs(original.Data);
        copy.Data.Keys.Cast<object>().Should().Equal("Order", "Citizen");
        copy.Data["Order"].Should().Be(7);
        copy.Data["Citizen"].Should().Be("citizen ***");

        // the caught exception's dictionary is left as it was
        original.Data["Citizen"].Should().Be($"citizen {_NationalId}");
    }

    [Fact]
    public void should_mask_the_data_of_a_stand_in()
    {
        // given: a subclass that forces the stand-in, with the id also in Data
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var original = _Thrown<CitizenLookupException>(() => throw new CitizenLookupException(_NationalId));
        original.Data["Citizen"] = 29001011234567L;

        // when
        LogFailure(logger, original, 7);

        // then
        var redacted = sink
            .Entries.Should()
            .ContainSingle()
            .Which.Exception.Should()
            .BeOfType<RedactedException>()
            .Subject;
        redacted.Data["Citizen"].Should().Be("***");
        original.Data["Citizen"].Should().Be(29001011234567L);
    }

    [Fact]
    public void should_leave_an_exception_untouched_when_no_text_redactor_is_registered()
    {
        // given: redaction without a text redactor, so loggers are not wrapped for text
        using var sink = new CapturingProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(sink));
        services.AddHeadlessRedaction();
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var original = new InvalidOperationException($"no citizen {_NationalId}");

        // when
        LogFailure(logger, original, 7);

        // then
        sink.Entries.Should().ContainSingle().Which.Exception.Should().BeSameAs(original);
    }

    [Fact]
    public void should_leave_an_exception_untouched_below_the_level_a_pattern_is_scoped_to()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static setup =>
            setup.MaskText(_Pattern(), scope: static scope => scope.MinimumLevel = LogLevel.Critical)
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var original = new InvalidOperationException($"no citizen {_NationalId}");

        // when: the failure is logged at Error, below the pattern's Critical scope
        LogFailure(logger, original, 7);

        // then
        sink.Entries.Should().ContainSingle().Which.Exception.Should().BeSameAs(original);
    }

    [Fact]
    public void should_mask_the_exception_a_template_rendering_provider_prints()
    {
        // given: Serilog prints the exception from the object it is handed
        var sink = new CollectingSink();
        using var serilog = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        using var serilogFactory = new SerilogLoggerFactory(serilog);
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(serilogFactory);
        services.AddHeadlessRedaction(setup => setup.MaskText(_Pattern()));
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogFailure(logger, new InvalidOperationException("lookup failed", new FormatException(_NationalId)), 7);

        // then
        var exception = sink.Events.Should().ContainSingle().Which.Exception;
        exception.Should().BeOfType<InvalidOperationException>();
        exception!.ToString().Should().NotContain(_NationalId).And.Contain("System.FormatException: ***");
    }

    [Fact]
    public void should_render_captured_exceptions_as_text_before_serilog_can_destructure_them()
    {
        var sink = new CollectingSink();
        using var serilog = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(new SerilogLoggerProvider(serilog)));
        services.AddHeadlessRedaction();
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var propertyReads = 0;
        var error = new CapturedException(() => propertyReads++);

        using (logger.BeginScope("Scope {@ScopeError}", error))
        {
#pragma warning disable CA1848, CA1873 // Exercise the template extension that gives Serilog its destructuring hints.
            logger.LogError(
                "Failed {@Error} {@Envelope} {@Batch}",
                error,
                new ExceptionEnvelope(error),
                new[] { error }
            );
#pragma warning restore CA1848, CA1873
        }

        var entry = sink.Events.Should().ContainSingle().Which;
        propertyReads.Should().Be(0);
        var text = error.ToString();
        entry.Properties["Error"].Should().BeEquivalentTo(new ScalarValue(text));
        entry
            .Properties["Envelope"]
            .Should()
            .BeEquivalentTo(new ScalarValue($"ExceptionEnvelope {{ Error = {text} }}"));
        entry.Properties["Batch"].Should().BeEquivalentTo(new ScalarValue(text));
        entry.Properties["ScopeError"].Should().BeEquivalentTo(new ScalarValue(text));
    }

    [Fact]
    public void should_format_a_clean_entry_only_once_for_struct_and_non_list_states()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var structFormats = 0;
        var plainFormats = 0;

        // when: clean struct property-list state and clean non-list state
        logger.Log(
            LogLevel.Information,
            default,
            new StructLogValues(("Count", 42), ("Amount", 19.95m)),
            exception: null,
            (_, _) =>
            {
                structFormats++;
                return "Order 42 total 19.95";
            }
        );
        logger.Log(LogLevel.Information, default, "plain state", exception: null, (s, _) =>
        {
            plainFormats++;
            return s;
        });

        // then: TextScrubbingLogger reuses the message it already rendered instead of formatting twice
        structFormats.Should().Be(1);
        plainFormats.Should().Be(1);
        sink.Entries.Select(e => e.Text).Should().Equal("Order 42 total 19.95", "plain state");
        sink.Entries[0].Properties.Should().Contain(new KeyValuePair<string, object?>("Count", 42));
    }

    [Fact]
    public void should_preserve_each_message_when_logging_reenters_synchronously()
    {
        // given: a provider that writes a nested log entry on the same thread while handling the outer one
        using var nestedSink = new ReentrantProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging =>
            logging.ClearProviders().AddProvider(nestedSink).SetMinimumLevel(LogLevel.Trace)
        );
        services.AddHeadlessRedaction(static builder => builder.MaskText(_Pattern()));
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        nestedSink.NestedLogger = logger;

        // when
        logger.Log(LogLevel.Information, default, new StructLogValues(("Kind", "outer")), null, (_, _) => "outer-msg");

        // then: inner and outer each see their own rendered text without clobbering the thread-local slot
        nestedSink.Messages.Should().Equal("inner-msg", "outer-msg");
    }

    [Fact]
    public void should_mask_struct_state_when_only_message_or_a_numeric_property_matches()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when: (1) only the rendered text matches, (2) a numeric property matches, (3) an oversized ISpanFormattable falls back
        logger.Log(LogLevel.Information, default, new StructLogValues(("Count", 7)), null, (_, _) =>
            $"raw {_NationalId}"
        );
        logger.Log(
            LogLevel.Information,
            default,
            new StructLogValues(("NationalId", 29001011234567L), ("Count", 7)),
            null,
            (_, _) => $"id {_NationalId}"
        );
        logger.Log(
            LogLevel.Information,
            default,
            new StructLogValues(("Big", new OversizedSpanValue(_NationalId))),
            null,
            (_, _) => "clean text"
        );

        // then
        sink.Entries.Should().HaveCount(3);
        sink.Entries[0].Text.Should().Be("raw ***");
        sink.Entries[0].Properties.Should().Contain(new KeyValuePair<string, object?>("Count", 7));
        sink.Entries[1].Properties.Should().Contain(new KeyValuePair<string, object?>("NationalId", "***"));
        sink.Entries[1].Properties.Should().Contain(new KeyValuePair<string, object?>("Count", 7));
        sink.Entries[2]
            .Properties.Should()
            .ContainSingle()
            .Which.Value.Should()
            .BeOfType<string>()
            .Which.Should()
            .NotContain(_NationalId);
    }

    private readonly struct StructLogValues(params (string Key, object? Value)[] values)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly KeyValuePair<string, object?>[] _values =
        [
            .. values.Select(static v => KeyValuePair.Create(v.Key, v.Value)),
        ];

        public int Count => _values.Length;

        public KeyValuePair<string, object?> this[int index] => _values[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)_values).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class OversizedSpanValue(string embeddedId) : ISpanFormattable
    {
        private readonly string _text = new string('x', 150) + " " + embeddedId;

        public string ToString(string? format, IFormatProvider? formatProvider) => _text;

        public bool TryFormat(
            Span<char> destination,
            out int charsWritten,
            ReadOnlySpan<char> format,
            IFormatProvider? provider
        )
        {
            if (_text.Length > destination.Length)
            {
                charsWritten = 0;
                return false;
            }

            _text.AsSpan().CopyTo(destination);
            charsWritten = _text.Length;
            return true;
        }
    }

    private sealed class ReentrantProvider : ILoggerProvider
    {
        private bool _reentered;

        public ILogger? NestedLogger { get; set; }

        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose() { }

        private sealed class Logger(ReentrantProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                if (!owner._reentered && owner.NestedLogger is not null)
                {
                    owner._reentered = true;
                    owner.NestedLogger.Log(
                        LogLevel.Information,
                        default,
                        new StructLogValues(("Kind", "inner")),
                        null,
                        (_, _) => "inner-msg"
                    );
                }

                owner.Messages.Add(formatter(state, exception));
            }
        }
    }

    [LoggerMessage(7, LogLevel.Error, "Order {Order} failed")]
    private static partial void LogFailure(ILogger logger, Exception exception, int order);

    [LoggerMessage(5, LogLevel.Information, "Order {Order} shipped as {Tracking} at {ShippedAt}")]
    private static partial void LogShipment(ILogger logger, int order, Guid tracking, DateTimeOffset shippedAt);

    [LoggerMessage(6, LogLevel.Debug, "Citizen {NationalId} at debug")]
    private static partial void LogCitizenDebug(ILogger logger, string nationalId);

    [LoggerMessage(1, LogLevel.Information, "Citizen {NationalId} has {Count} requests")]
    private static partial void LogCitizen(ILogger logger, string nationalId, int count);

    [LoggerMessage(3, LogLevel.Information, "Citizen {NationalId} has {Count} requests")]
    private static partial void LogCitizenNumber(ILogger logger, long nationalId, int count);

    [LoggerMessage(4, LogLevel.Information, "Citizen {Citizen}")]
    private static partial void LogCitizenObject(ILogger logger, Citizen citizen);

    [LoggerMessage(2, LogLevel.Information, "{Text}")]
    private static partial void LogRaw(ILogger logger, string text);

    // A thrown exception carries a stack trace, which the stand-in must keep.
    private static TException _Thrown<TException>(Action action)
        where TException : Exception => action.Should().Throw<TException>().Which;

    private static Regex _Pattern() => new(@"\b\d{14}\b", RegexOptions.None, TimeSpan.FromMilliseconds(200));

    private static ServiceProvider _Build(CapturingProvider sink, Action<HeadlessRedactionSetupBuilder>? setup = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(sink).SetMinimumLevel(LogLevel.Trace));
        services.AddHeadlessRedaction(setup ?? (static builder => builder.MaskText(_Pattern())));

        return services.BuildServiceProvider();
    }

    [Fact]
    public void should_contain_a_throwing_text_redactor_in_messages_scopes_and_exceptions()
    {
        // given: a throwing redactor followed by another redactor that must not be called once the first throws
        using var sink = new CapturingProvider();
        var secondCalls = 0;
        using var provider = _Build(sink, setup =>
            setup.MaskText(new ThrowingTextRedactor()).MaskText(new CountingTextRedactor(() => secondCalls++))
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var exception = new InvalidOperationException("raw secret");

        // when
        using (logger.BeginScope("raw scope secret"))
        {
            LogFailure(logger, exception, 7);
        }

        // then
        const string expected = "System.String (redaction failed: InvalidOperationException)";
        secondCalls.Should().Be(0);
        sink.ScopeTexts.Should().ContainSingle().Which.Should().Be(expected);
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be(expected);
        entry.Exception!.Message.Should().Be(expected);
        entry.Exception.Message.Should().NotContain("raw secret");
    }

    [Fact]
    public void should_contain_a_throwing_formatter_and_a_throwing_hole_when_a_pattern_is_registered()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when: a custom formatter throws, and a template has one throwing hole beside a pattern-matching value
        logger.Log(LogLevel.Information, default, "plain state", exception: null, static (_, _) =>
            throw new InvalidOperationException("formatter failed")
        );
#pragma warning disable CA1848, CA1873 // Exercise the formatted template path where one value throws during rendering.
        logger.LogInformation("Value {A} and {B}", new ThrowingValue(), _NationalId);
#pragma warning restore CA1848, CA1873

        // then: neither call fails and raw matching values are still scrubbed
        sink.Entries.Should().HaveCount(2);
        sink.Entries[0].Text.Should().Be("System.String (redaction failed: InvalidOperationException)");
        sink.Entries[1]
            .Text.Should()
            .Be("Microsoft.Extensions.Logging.FormattedLogValues (redaction failed: InvalidOperationException)");
        sink.Entries[1]
            .Properties.Should()
            .Contain(
                new KeyValuePair<string, object?>(
                    "A",
                    $"{typeof(ThrowingValue)} (redaction failed: InvalidOperationException)"
                )
            )
            .And.Contain(new KeyValuePair<string, object?>("B", "***"));
    }

    [Fact]
    public void should_mask_collections_buffers_and_dictionaries_in_properties_scopes_and_exception_data()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var cleanList = new List<string> { "safe" };
        var enumerations = 0;

        IEnumerable<string> lazy()
        {
            enumerations++;
            yield return _NationalId;
        }

        var query = lazy();
        var cyclic = new object?[1];
        cyclic[0] = cyclic;
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal) { ["Citizen"] = _NationalId };
        var ex = new InvalidOperationException("clean");
        ex.Data["Ids"] = new[] { _NationalId, "ok" };
        ex.Data["Numbers"] = new[] { 29001011234567L, 42L };
        ex.Data["Chars"] = _NationalId.ToCharArray();
        ex.Data["Dict"] = dict;
        ex.Data["Clean"] = cleanList;

        // when
        using (
            logger.BeginScope(
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Ids"] = new List<string> { _NationalId, "ok" },
                    ["Chars"] = _NationalId.ToCharArray(),
                    ["Clean"] = cleanList,
                }
            )
        )
        {
#pragma warning disable CA1848, CA1873 // Exercise structured properties with collections, buffers, dictionaries, and iterators.
            logger.LogError(
                ex,
                "Batch {Ids} {Numbers} {Chars} {Dict} {Nested} {Cyclic} {Query} {Clean}",
                new[] { _NationalId, "ok" },
                new[] { 29001011234567L, 42L },
                _NationalId.ToCharArray(),
                dict,
                new List<object?> { new List<string> { _NationalId } },
                cyclic,
                query,
                cleanList
            );
#pragma warning restore CA1848, CA1873
        }

        // then: properties, scope values, and Exception.Data are all masked; clean collection stays same instance
        var scope = sink.Scopes.Should().ContainSingle().Subject;
        scope
            .Single(p => string.Equals(p.Key, "Ids", StringComparison.Ordinal))
            .Value.Should()
            .BeOfType<string?[]>()
            .Which.Should()
            .Equal("***", "ok");
        scope.Single(p => string.Equals(p.Key, "Chars", StringComparison.Ordinal)).Value.Should().Be("***");
        scope.Single(p => string.Equals(p.Key, "Clean", StringComparison.Ordinal)).Value.Should().BeSameAs(cleanList);

        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry
            .Properties.Single(p => string.Equals(p.Key, "Ids", StringComparison.Ordinal))
            .Value.Should()
            .BeOfType<string?[]>()
            .Which.Should()
            .Equal("***", "ok");
        entry
            .Properties.Single(p => string.Equals(p.Key, "Numbers", StringComparison.Ordinal))
            .Value.Should()
            .BeOfType<object?[]>()
            .Which.Should()
            .Equal("***", 42L);
        entry.Properties.Single(p => string.Equals(p.Key, "Chars", StringComparison.Ordinal)).Value.Should().Be("***");
        entry
            .Properties.Single(p => string.Equals(p.Key, "Dict", StringComparison.Ordinal))
            .Value.Should()
            .BeOfType<string[]>()
            .Which.Should()
            .Equal("[Citizen, ***]");
        entry
            .Properties.Single(p => string.Equals(p.Key, "Nested", StringComparison.Ordinal))
            .Value.Should()
            .BeOfType<object?[]>()
            .Which.Single()
            .Should()
            .BeOfType<string?[]>()
            .Which.Should()
            .Equal("***");
        entry
            .Properties.Single(p => string.Equals(p.Key, "Cyclic", StringComparison.Ordinal))
            .Value.Should()
            .BeOfType<string?[]>()
            .Which.Should()
            .Equal(typeof(object?[]).ToString());
        entry
            .Properties.Single(p => string.Equals(p.Key, "Clean", StringComparison.Ordinal))
            .Value.Should()
            .BeSameAs(cleanList);

        entry.Exception!.Data["Ids"].Should().BeOfType<string?[]>().Which.Should().Equal("***", "ok");
        entry.Exception.Data["Numbers"].Should().BeOfType<object?[]>().Which.Should().Equal("***", 42L);
        entry.Exception.Data["Chars"].Should().Be("***");
        entry.Exception.Data["Dict"].Should().BeOfType<string[]>().Which.Should().Equal("[Citizen, ***]");
        entry.Exception.Data["Clean"].Should().BeSameAs(cleanList);

        // iterator property is not enumerated by ValueMasker (though FormattedLogValues.ToString enumerates it when rendering the message)
        enumerations.Should().Be(1);
    }

    [Fact]
    public void should_scrub_non_list_pair_states_objects_and_strings_even_when_the_message_did_not_match()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        static IEnumerable<KeyValuePair<string, object?>> pairIterator()
        {
            yield return new("Citizen", _NationalId);
        }

        var cleanDict = new Dictionary<string, object?>(StringComparer.Ordinal) { ["Order"] = 42 };
        var cleanObj = new Citizen("safe");

        // when: dictionaries, iterator, struct enumerable, object, string state, and clean guards with clean messages
        logger.Log(
            LogLevel.Information,
            default,
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["Citizen"] = _NationalId },
            exception: null,
            static (_, _) => "Order processed"
        );
        logger.Log(
            LogLevel.Information,
            default,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Citizen"] = _NationalId },
            exception: null,
            static (_, _) => "Order processed"
        );
        logger.Log(LogLevel.Information, default, pairIterator(), exception: null, static (_, _) => "Order processed");
        logger.Log(
            LogLevel.Information,
            default,
            new StructEnumerablePairs(_NationalId),
            exception: null,
            static (_, _) => "Order processed"
        );
        logger.Log(LogLevel.Information, default, new Citizen(_NationalId), exception: null, static (_, _) =>
            "Order processed"
        );
        logger.Log(LogLevel.Information, default, $"raw {_NationalId}", exception: null, static (_, _) =>
            "Order processed"
        );
        logger.Log(LogLevel.Information, default, cleanDict, exception: null, static (_, _) => "Order processed");
        logger.Log(LogLevel.Information, default, cleanObj, exception: null, static (_, _) => "Order processed");

        // then: every matching state is scrubbed even though the message was clean
        sink.Entries.Should().HaveCount(8);
        sink.Entries[0].Properties.Should().Contain(new KeyValuePair<string, object?>("Citizen", "***"));
        sink.Entries[1].Properties.Should().Contain(new KeyValuePair<string, object?>("Citizen", "***"));
        sink.Entries[2].Properties.Should().Contain(new KeyValuePair<string, object?>("Citizen", "***"));
        sink.Entries[3].Properties.Should().Contain(new KeyValuePair<string, object?>("Citizen", "***"));
        sink.Entries[4].State.Should().Be("id=***");
        sink.Entries[5].State.Should().Be("raw ***");

        // guards: clean dictionary and clean object reach the provider as the exact same instance
        sink.Entries[6].State.Should().BeSameAs(cleanDict);
        sink.Entries[7].State.Should().BeSameAs(cleanObj);
    }

    [Fact]
    public void should_scrub_rendered_scope_text_when_no_individual_scope_property_matched()
    {
        // given: patterns that only match across template+hole text or combined holes
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static setup =>
            setup.MaskText(@"Bearer\s+[A-Za-z0-9._-]+", "Bearer ***").MaskText(@"\b\d{16}\b")
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var customScope = new CustomTextScope("Bearer eyJhbGciOiJIUzI1NiJ9.secret", ("Kind", "auth"));
        var throwingScope = new ThrowingTextScope(("Kind", "broken"));
        var cleanScope = new CustomTextScope("clean scope", ("Kind", "clean"));

        // when
#pragma warning disable CA1848, CA1873 // Exercise formatted scopes and custom ToString scopes.
        using (logger.BeginScope("Bearer {Token}", "eyJhbGciOiJIUzI1NiJ9.secret"))
        using (logger.BeginScope("Card {Bin}{Last10}", "411111", "1111111111"))
        using (logger.BeginScope(customScope))
        using (logger.BeginScope(throwingScope))
        using (logger.BeginScope(cleanScope))
        {
            LogRaw(logger, "inside");
        }
#pragma warning restore CA1848, CA1873

        // then: rendered text is masked while values stay, throwing ToString becomes placeholder, clean stays same instance
        sink.ScopeTexts.Should()
            .Equal(
                "Bearer ***",
                "Card ***",
                "Bearer ***",
                $"{typeof(ThrowingTextScope)} (redaction failed: InvalidOperationException)",
                "clean scope"
            );
        sink.Scopes.Should()
            .Contain(scope =>
                scope.Any(p => string.Equals(p.Key, "Kind", StringComparison.Ordinal) && Equals(p.Value, "auth"))
            );
        sink.ScopeObjects.Should().Contain(scope => ReferenceEquals(scope, cleanScope));
    }

    [Fact]
    public void should_mask_a_collection_or_non_string_dictionary_used_directly_as_a_scope()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static setup => setup.MaskText(@"Bearer\s+[A-Za-z0-9._-]+", "Bearer ***"));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var dirtyList = new List<string> { "Bearer abc", "ok" };
        var cleanList = new List<string> { "safe", "ok" };
        var dirtyArray = new[] { "Bearer def", "ok" };
        var cleanArray = new[] { "safe", "ok" };
        var dirtyDict = new Dictionary<int, string> { [1] = "Bearer ghi" };
        var cleanDict = new Dictionary<int, string> { [1] = "safe" };

        // when
        using (logger.BeginScope(dirtyList))
        using (logger.BeginScope(cleanList))
        using (logger.BeginScope(dirtyArray))
        using (logger.BeginScope(cleanArray))
        using (logger.BeginScope(dirtyDict))
        using (logger.BeginScope(cleanDict))
        {
            LogRaw(logger, "inside");
        }

        // then
        sink.ScopeObjects.Should().HaveCount(6);
        sink.ScopeObjects[0].Should().BeOfType<string?[]>().Which.Should().Equal("Bearer ***", "ok");
        sink.ScopeObjects[1].Should().BeSameAs(cleanList);
        sink.ScopeObjects[2].Should().BeOfType<string?[]>().Which.Should().Equal("Bearer ***", "ok");
        sink.ScopeObjects[3].Should().BeSameAs(cleanArray);
        sink.ScopeObjects[4].Should().BeOfType<string[]>().Which.Should().Equal("[1, Bearer ***]");
        sink.ScopeObjects[5].Should().BeSameAs(cleanDict);
    }

    [Fact]
    public void should_scan_collections_with_custom_to_string_as_text_first_in_properties_and_scopes()
    {
        // given: a pattern that matches across JSON key and value in JsonObject.ToString(), plus a Bearer pattern
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static setup =>
            setup
                .MaskText(@"""password""\s*:\s*""[^""]*""", "\"password\": \"***\"")
                .MaskText(@"Bearer\s+[A-Za-z0-9._-]+", "Bearer ***")
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var jsonProp = new JsonObject { ["password"] = "s3cr3t", ["user"] = "alice" };
        var jsonScope = new JsonObject { ["password"] = "scope-secret" };
        var jsonList = new List<JsonObject> { new() { ["password"] = "list-secret" } };
        var headerValues = new StringValues(["Bearer abc", "ok"]);
        var cleanArray = new JsonArray("safe", "ok");

        // when
        using (logger.BeginScope(new Dictionary<string, object?>(StringComparer.Ordinal) { ["Payload"] = jsonScope }))
        {
#pragma warning disable CA1848, CA1873 // Exercise structured properties carrying JsonNode and StringValues collections.
            logger.LogInformation(
                "Received {Payload} {Batch} {Headers} {Clean}",
                jsonProp,
                jsonList,
                headerValues,
                cleanArray
            );
#pragma warning restore CA1848, CA1873
        }

        // then
        var scope = sink.Scopes.Should().ContainSingle().Subject;
        scope
            .Single(p => string.Equals(p.Key, "Payload", StringComparison.Ordinal))
            .Value.Should()
            .BeOfType<string>()
            .Which.Should()
            .Contain("\"password\": \"***\"")
            .And.NotContain("scope-secret");

        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry
            .Properties.Single(p => string.Equals(p.Key, "Payload", StringComparison.Ordinal))
            .Value.Should()
            .BeOfType<string>()
            .Which.Should()
            .Contain("\"password\": \"***\"")
            .And.NotContain("s3cr3t");
        entry
            .Properties.Single(p => string.Equals(p.Key, "Batch", StringComparison.Ordinal))
            .Value.Should()
            .BeOfType<string?[]>()
            .Which.Should()
            .ContainSingle()
            .Which.Should()
            .Contain("\"password\": \"***\"")
            .And.NotContain("list-secret");
        entry
            .Properties.Single(p => string.Equals(p.Key, "Headers", StringComparison.Ordinal))
            .Value.Should()
            .Be("Bearer ***,ok");
        entry
            .Properties.Single(p => string.Equals(p.Key, "Clean", StringComparison.Ordinal))
            .Value.Should()
            .BeSameAs(cleanArray);
    }

    private readonly struct StructEnumerablePairs(string citizen) : IEnumerable<KeyValuePair<string, object?>>
    {
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            yield return new("Citizen", citizen);
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class CustomTextScope(string text, params (string Key, object? Value)[] values)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly KeyValuePair<string, object?>[] _values =
        [
            .. values.Select(static v => new KeyValuePair<string, object?>(v.Key, v.Value)),
        ];

        public int Count => _values.Length;

        public KeyValuePair<string, object?> this[int index] => _values[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)_values).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => text;
    }

    private sealed class ThrowingTextScope(params (string Key, object? Value)[] values)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly KeyValuePair<string, object?>[] _values =
        [
            .. values.Select(static v => new KeyValuePair<string, object?>(v.Key, v.Value)),
        ];

        public int Count => _values.Length;

        public KeyValuePair<string, object?> this[int index] => _values[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)_values).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

#pragma warning disable CA1065 // Fixture intentionally throws in ToString to verify scope text containment.
        public override string ToString() => throw new InvalidOperationException("scope text failed");
#pragma warning restore CA1065
    }

    private sealed class ThrowingTextRedactor : ILogTextRedactor
    {
        public string Redact(string text) => throw new InvalidOperationException("redactor failed");
    }

    private sealed class CountingTextRedactor(Action onCall) : ILogTextRedactor
    {
        public string Redact(string text)
        {
            onCall();
            return text;
        }
    }

    private sealed class ThrowingValue
    {
#pragma warning disable CA1065 // Fixture intentionally throws in ToString to verify log call containment.
        public override string ToString() => throw new InvalidOperationException("value failed");
#pragma warning restore CA1065
    }

    private sealed class UpperCaseRedactor : ILogTextRedactor
    {
        public string Redact(string text) => text.ToUpperInvariant();
    }

    private sealed class CitizenLookupException(string citizenId) : Exception
    {
        public override string Message => $"no citizen {citizenId}";
    }

    private sealed class CitizenException(string message, Exception? innerException)
        : Exception(message, innerException)
    {
        public override string ToString() => $"{base.ToString()} (citizen {_NationalId})";
    }

    private sealed class CapturedException(Action onRead) : Exception("The operation failed.")
    {
        [PrivateData]
        public string Detail
        {
            get
            {
                onRead();
                return "diagnostic detail";
            }
        }
    }

    private sealed record ExceptionEnvelope(CapturedException Error);

    private sealed record Citizen(string Id)
    {
        public override string ToString() => $"id={Id}";
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed record Entry(
        string Text,
        IReadOnlyList<KeyValuePair<string, object?>> Properties,
        string StateType,
        Exception? Exception,
        object? State = null
    );

    private sealed class CapturingProvider : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider? _scopes;

        public List<Entry> Entries { get; } = [];

        public List<IReadOnlyList<KeyValuePair<string, object?>>> Scopes { get; } = [];

        public List<string> ScopeTexts { get; } = [];

        public List<object?> ScopeObjects { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public void Dispose() { }

        private sealed class Logger(CapturingProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => owner._scopes?.Push(state);

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                    ? (IReadOnlyList<KeyValuePair<string, object?>>)
                        [.. values.Where(v => !string.Equals(v.Key, "{OriginalFormat}", StringComparison.Ordinal))]
                    : [];

                owner._scopes?.ForEachScope(
                    static (scope, owner) =>
                    {
                        owner.ScopeObjects.Add(scope);

                        if (scope is IEnumerable<KeyValuePair<string, object?>> values)
                        {
                            owner.Scopes.Add([.. values]);
                        }

                        if (scope?.ToString() is { } text)
                        {
                            owner.ScopeTexts.Add(text);
                        }
                    },
                    owner
                );

                owner.Entries.Add(
                    new Entry(
                        formatter(state, exception),
                        properties,
                        state?.GetType().Name ?? "null",
                        exception,
                        state
                    )
                );
            }
        }
    }
}
