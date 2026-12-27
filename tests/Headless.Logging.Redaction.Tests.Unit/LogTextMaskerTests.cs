// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Mail;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Headless.Hosting;
using Headless.Logging;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Tests;

public sealed class LogTextMaskerTests : TestBase
{
    private const string _NationalId = "29001011234567";

    private static readonly FieldInfo _DataField = typeof(Exception).GetField(
        "_data",
        BindingFlags.NonPublic | BindingFlags.Instance
    )!;

    [Fact]
    public void should_apply_a_pattern_whatever_log_scope_it_was_registered_with()
    {
        // given: a pattern scoped to one category and a high level, which a span or an error tracker does not have
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b", scope: static scope =>
            {
                scope.MinimumLevel = LogLevel.Critical;
                scope.Categories.Add("Payments");
            }));
        var masker = provider.GetRequiredService<LogTextMasker>();

        // when
        var text = masker.Mask($"no citizen {_NationalId}");

        // then
        masker.IsEnabled.Should().BeTrue();
        text.Should().Be("no citizen ***");
    }

    [Fact]
    public void should_mask_values_the_way_log_properties_are_masked()
    {
        // given
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();

        // then: a number renders to the id and is masked; values that cannot hold one keep their type
        masker.MaskValue(29001011234567L).Should().Be("***");
        masker.MaskValue(42).Should().Be(42);
        masker.MaskValue(Guid.Empty).Should().Be(Guid.Empty);
        masker.MaskValue(null).Should().BeNull();
    }

    [Fact]
    public void should_return_a_placeholder_for_a_value_whose_text_throws()
    {
        // given
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();

        // when
        var masked = masker.MaskValue(new UnprintableValue());

        // then: the value is withheld rather than passed on unscanned
        masked.Should().Be($"{typeof(UnprintableValue)} (redaction failed: InvalidOperationException)");
    }

    [Fact]
    public void should_mask_a_numeric_data_value_without_changing_the_original()
    {
        // given: an id held as a long, with messages that match nothing
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();
        var original = new InvalidOperationException("lookup failed");
        original.Data["Citizen"] = 29001011234567L;
        original.Data["Order"] = 42;
        original.Data["Tracking"] = Guid.Empty;
        original.Data["Retried"] = true;

        // when
        var masked = masker.Mask(original);

        // then: the long is masked; a short number, a GUID, and a boolean pass through with their own types
        masked.Should().NotBeSameAs(original).And.BeOfType<InvalidOperationException>();
        masked.Data["Citizen"].Should().Be("***");
        masked.Data["Order"].Should().Be(42);
        masked.Data["Tracking"].Should().Be(Guid.Empty);
        masked.Data["Retried"].Should().Be(true);
        original.Data["Citizen"].Should().Be(29001011234567L);
    }

    [Fact]
    public void should_return_the_exception_itself_when_neither_messages_nor_data_match()
    {
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();
        var original = new InvalidOperationException("lookup failed");
        original.Data["Order"] = 42;
        original.Data["Retried"] = true;

        masker.Mask(original).Should().BeSameAs(original);
    }

    [Fact]
    public void should_not_create_the_data_container_of_an_exception_that_has_none()
    {
        // given: an exception nothing has read Data from
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();
        var original = new InvalidOperationException("lookup failed", new FormatException("bad input"));

        // when
        var masked = masker.Mask(original);

        // then: masking left both containers uncreated
        masked.Should().BeSameAs(original);
        _DataField.GetValue(original).Should().BeNull();
        _DataField.GetValue(original.InnerException).Should().BeNull();
    }

    [Fact]
    public void should_mask_data_held_by_a_type_that_overrides_data()
    {
        // given: a type that keeps its entries in a dictionary of its own
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();
        var original = new OwnDataException();
        original.Data["Citizen"] = 29001011234567L;

        // when
        var masked = masker.Mask(original);

        // then
        masked.Should().NotBeSameAs(original);
        masked.Data["Citizen"].Should().Be("***");
        original.Data["Citizen"].Should().Be(29001011234567L);
    }

    [Fact]
    public void should_mask_the_stack_trace_text_of_a_masked_copy()
    {
        // given: a rethrown exception whose remote trace carries the id its message also names
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();
        var original = ExceptionDispatchInfo.SetRemoteStackTrace(
            new InvalidOperationException($"no citizen {_NationalId}"),
            $"   at Registry.Find(String id = {_NationalId})"
        );

        // when
        var masked = masker.Mask(original);

        // then: the copy keeps the type, and neither its trace nor its full text carries the id
        masked.Should().BeOfType<InvalidOperationException>().And.NotBeSameAs(original);
        masked.StackTrace.Should().Contain("Registry.Find").And.NotContain(_NationalId);
        masked.ToString().Should().NotContain(_NationalId);
        original.StackTrace.Should().Contain(_NationalId);
    }

    [Fact]
    public void should_keep_the_stack_trace_of_a_masked_copy_when_it_holds_no_match()
    {
        // given: a thrown exception whose message matches and whose frames do not
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();
        var original = _Thrown($"no citizen {_NationalId}");

        // when
        var masked = masker.Mask(original);

        // then
        masked.Should().BeOfType<InvalidOperationException>();
        masked.StackTrace.Should().Be(original.StackTrace);
        new StackTrace(masked).FrameCount.Should().BePositive();
    }

    [Fact]
    public void should_fall_back_when_a_type_builds_its_stack_trace_itself()
    {
        // given: a type whose StackTrace override returns text a copy cannot rewrite
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();
        var original = new OwnStackTraceException($"no citizen {_NationalId}", $"   at Registry.Find({_NationalId})");

        // when
        var masked = masker.Mask(original);

        // then
        var redacted = masked.Should().BeOfType<RedactedException>().Subject;
        redacted.OriginalTypeName.Should().Be(typeof(OwnStackTraceException).FullName);
        redacted.StackTrace.Should().Be("   at Registry.Find(***)");
    }

    [Fact]
    public void should_return_its_arguments_when_no_text_redactor_is_registered()
    {
        // given
        using var provider = _Build(setup: null);
        var masker = provider.GetRequiredService<LogTextMasker>();
        var exception = new InvalidOperationException($"no citizen {_NationalId}");

        // then
        masker.IsEnabled.Should().BeFalse();
        masker.Mask($"no citizen {_NationalId}").Should().Be($"no citizen {_NationalId}");
        masker.Mask(exception).Should().BeSameAs(exception);
        masker.MaskValue(29001011234567L).Should().Be(29001011234567L);
    }

    [Fact]
    public void should_register_the_masker_under_the_hosting_contract()
    {
        // given: a feature that resolves the Hosting contract instead of referencing this package
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));

        // when
        var contract = provider.GetService<ILogTextMasker>();

        // then
        contract.Should().BeSameAs(provider.GetRequiredService<LogTextMasker>());
        contract!.Mask($"no citizen {_NationalId}").Should().Be("no citizen ***");
    }

    [Fact]
    public void should_include_a_redactor_registered_directly_in_the_container()
    {
        // given: a library that registers its own redactor without the builder
        var services = new ServiceCollection();
        services.AddSingleton<ILogTextRedactor, UpperCaseRedactor>();
        services.AddHeadlessRedaction();
        using var provider = services.BuildServiceProvider();

        // when
        var text = provider.GetRequiredService<LogTextMasker>().Mask("quiet");

        // then
        text.Should().Be("QUIET");
    }

    [Fact]
    public void should_throw_when_arguments_are_null()
    {
        using var provider = _Build(setup: null);
        var masker = provider.GetRequiredService<LogTextMasker>();

        var nullText = () => masker.Mask((string)null!);
        var nullException = () => masker.Mask((Exception)null!);

        nullText.Should().Throw<ArgumentNullException>();
        nullException.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_mask_collections_buffers_dictionaries_nested_and_cyclic_values_without_enumerating_iterators()
    {
        // given
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();
        var cleanList = new List<string> { "safe", "ok" };
        var bytes = System.Text.Encoding.ASCII.GetBytes(_NationalId);
        var cyclic = new object?[1];
        cyclic[0] = cyclic;
        var enumerations = 0;

        IEnumerable<string> lazy()
        {
            enumerations++;
            yield return _NationalId;
        }

        var query = lazy();

        var nested = new List<object?>
        {
            new List<string> { _NationalId, "ok" },
        };
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Citizen"] = _NationalId,
            ["Nested"] = new[] { _NationalId, "ok" },
            ["Order"] = 42,
        };
        var cleanDict = new Dictionary<string, object?>(StringComparer.Ordinal) { ["Order"] = 42 };

        // build a collection nested past depth 8
        object deep = new[] { "leaf" };
        for (var i = 0; i < 9; i++)
        {
            deep = new[] { deep };
        }

        // when / then: string[], List<string>, long[], char[], byte[], dictionary, nested, deep, cyclic, iterator, clean
        masker.MaskValue(new[] { _NationalId, "ok" }).Should().BeOfType<string?[]>().Which.Should().Equal("***", "ok");
        masker
            .MaskValue(new List<string> { _NationalId, "ok" })
            .Should()
            .BeOfType<string?[]>()
            .Which.Should()
            .Equal("***", "ok");
        masker
            .MaskValue(new[] { 29001011234567L, 42L })
            .Should()
            .BeOfType<object?[]>()
            .Which.Should()
            .Equal("***", 42L);
        masker.MaskValue(_NationalId.ToCharArray()).Should().Be("***");
        masker.MaskValue(bytes).Should().BeSameAs(bytes);
        masker
            .MaskValue(dict)
            .Should()
            .BeOfType<string[]>()
            .Which.Should()
            .Equal("[Citizen, ***]", "[Nested, ***, ok]", "[Order, 42]");
        masker.MaskValue(cleanDict).Should().BeSameAs(cleanDict);

        var maskedNested = masker.MaskValue(nested).Should().BeOfType<object?[]>().Subject;
        maskedNested.Should().ContainSingle().Which.Should().BeOfType<string?[]>().Which.Should().Equal("***", "ok");

        object? leaf = masker.MaskValue(deep);
        for (var i = 0; i < 8; i++)
        {
            leaf = leaf.Should().BeOfType<object?[]>().Subject.Should().ContainSingle().Subject;
        }

        leaf.Should().BeOfType<string?[]>().Which.Should().Equal(typeof(string[]).ToString());

        var maskedCyclic = masker.MaskValue(cyclic).Should().BeOfType<string?[]>().Subject;
        maskedCyclic.Should().Equal(typeof(object?[]).ToString());

        masker.MaskValue(query).Should().BeSameAs(query);
        enumerations.Should().Be(0);
        masker.MaskValue(cleanList).Should().BeSameAs(cleanList);

        // also verify through Exception.Data
        var original = new InvalidOperationException("clean");
        original.Data["Ids"] = new[] { _NationalId, "ok" };
        original.Data["Chars"] = _NationalId.ToCharArray();
        var maskedException = masker.Mask(original);
        maskedException.Should().NotBeSameAs(original);
        maskedException.Data["Ids"].Should().BeOfType<string?[]>().Which.Should().Equal("***", "ok");
        maskedException.Data["Chars"].Should().Be("***");
    }

    [Fact]
    public void should_contain_a_throwing_text_redactor_in_mask_string_and_keep_value_type_in_mask_value()
    {
        // given: a throwing redactor followed by another that must not run after the throw
        var secondCalls = 0;
        using var provider = _Build(setup =>
            setup.MaskText(new ThrowingRedactor()).MaskText(new CountingRedactor(() => secondCalls++))
        );
        var masker = provider.GetRequiredService<LogTextMasker>();

        // when
        var maskedText = masker.Mask("raw secret");
        var maskedLong = masker.MaskValue(29001011234567L);

        // then
        secondCalls.Should().Be(0);
        maskedText.Should().Be("System.String (redaction failed: InvalidOperationException)");
        maskedLong.Should().Be("System.Int64 (redaction failed: InvalidOperationException)");
    }

    [Fact]
    public void should_scan_collections_with_custom_to_string_as_text_first_in_mask_value()
    {
        // given
        using var provider = _Build(static setup =>
            setup
                .MaskText(@"""password""\s*:\s*""[^""]*""", "\"password\": \"***\"")
                .MaskText(@"Bearer\s+[A-Za-z0-9._-]+", "Bearer ***")
        );
        var masker = provider.GetRequiredService<LogTextMasker>();
        var json = new JsonObject { ["password"] = "s3cr3t", ["user"] = "alice" };
        var jsonList = new List<JsonObject> { new() { ["password"] = "nested-secret" } };
        var headerValues = new StringValues(["Bearer abc", "ok"]);
        var cleanArray = new JsonArray("safe", "ok");

        // when / then
        masker
            .MaskValue(json)
            .Should()
            .BeOfType<string>()
            .Which.Should()
            .Contain("\"password\": \"***\"")
            .And.NotContain("s3cr3t");
        masker
            .MaskValue(jsonList)
            .Should()
            .BeOfType<string?[]>()
            .Which.Should()
            .ContainSingle()
            .Which.Should()
            .Contain("\"password\": \"***\"")
            .And.NotContain("nested-secret");
        masker.MaskValue(headerValues).Should().Be("Bearer ***,ok");
        masker.MaskValue(cleanArray).Should().BeSameAs(cleanArray);
    }

    [Fact]
    public void should_mask_non_idictionary_pair_collections_including_nested_string_arrays()
    {
        // given: a custom IReadOnlyDictionary (not implementing IDictionary) and a List<KeyValuePair<string, object?>>
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();
        var dirtyObjectDict = new ReadOnlyPairsDictionary<object?>([new("Ids", new[] { _NationalId, "ok" })]);
        var cleanObjectDict = new ReadOnlyPairsDictionary<object?>([new("Ids", new[] { "safe", "ok" })]);
        var dirtyTypedDict = new ReadOnlyPairsDictionary<string[]>([new("Ids", [_NationalId, "ok"])]);
        var cleanTypedDict = new ReadOnlyPairsDictionary<string[]>([new("Ids", ["safe", "ok"])]);
        var dirtyList = new List<KeyValuePair<string, object?>> { new("Ids", new[] { _NationalId, "ok" }) };
        var cleanList = new List<KeyValuePair<string, object?>> { new("Ids", new[] { "safe", "ok" }) };

        // when / then
        masker.MaskValue(dirtyObjectDict).Should().BeOfType<string[]>().Which.Should().Equal("[Ids, ***, ok]");
        masker.MaskValue(cleanObjectDict).Should().BeSameAs(cleanObjectDict);
        masker.MaskValue(dirtyTypedDict).Should().BeOfType<string[]>().Which.Should().Equal("[Ids, ***, ok]");
        masker.MaskValue(cleanTypedDict).Should().BeSameAs(cleanTypedDict);
        masker.MaskValue(dirtyList).Should().BeOfType<string[]>().Which.Should().Equal("[Ids, ***, ok]");
        masker.MaskValue(cleanList).Should().BeSameAs(cleanList);
    }

    [Fact]
    public void should_mask_arrays_whose_list_indexer_throws()
    {
        // given: the non-generic list indexer of a matrix, and of an array that does not start at zero, throws
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();
        var cleanMatrix = Array.CreateInstance(typeof(int), 2, 2);
        var dirtyMatrix = Array.CreateInstance(typeof(string), 1, 2);
        dirtyMatrix.SetValue(_NationalId, 0, 0);
        dirtyMatrix.SetValue("ok", 0, 1);
        var dirtyOffset = Array.CreateInstance(typeof(string), [2], [5]);
        dirtyOffset.SetValue("ok", 5);
        dirtyOffset.SetValue(_NationalId, 6);

        // when / then
        masker.MaskValue(cleanMatrix).Should().BeSameAs(cleanMatrix);
        masker.MaskValue(dirtyMatrix).Should().BeOfType<string?[]>().Which.Should().Equal("***", "ok");
        masker.MaskValue(dirtyOffset).Should().BeOfType<string?[]>().Which.Should().Equal("ok", "***");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_return_framework_collections_that_hold_no_match_unchanged(bool scansSpans)
    {
        // given: a pattern can scan a span; a redactor of the application's own only takes strings
        using var provider = _Build(setup =>
        {
            if (scansSpans)
            {
                setup.MaskText(@"\b\d{14}\b");
            }
            else
            {
                setup.MaskText(new CountingRedactor(static () => { }));
            }
        });
        var masker = provider.GetRequiredService<LogTextMasker>();
        string[] names = ["safe", "ok"];
        var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["safe"] = 1, ["ok"] = 2 };
        var table = new Hashtable(StringComparer.Ordinal) { ["safe"] = 1, ["ok"] = null };
        object[] collections =
        [
            new ArraySegment<string>(names),
            new BitArray(4),
            new ConcurrentBag<string>(names),
            new ConcurrentDictionary<string, int>(counts, StringComparer.Ordinal),
            new ConcurrentQueue<string>(names),
            counts,
            counts.Keys,
            counts.Values,
            counts.ToFrozenDictionary(StringComparer.Ordinal),
            names.ToFrozenSet(StringComparer.Ordinal),
            new HashSet<string>(names, StringComparer.Ordinal),
            table,
            table.Keys,
            ImmutableArray.Create(names),
            ImmutableDictionary.CreateRange(StringComparer.Ordinal, counts),
            ImmutableList.Create(names),
            new JsonArray("safe", "ok"),
            new JsonObject { ["safe"] = "ok" },
            new LinkedList<string>(names),
            new ListDictionary { ["safe"] = 1 },
            new MailAddressCollection { "ok@example.test" },
            new NameValueCollection(StringComparer.Ordinal) { ["safe"] = "ok" },
            new Queue<string>(names),
            new ReadOnlyCollection<string>(names),
            new ReadOnlyDictionary<string, int>(counts),
            new SortedDictionary<string, int>(counts, StringComparer.Ordinal),
            new SortedList<string, int>(counts, StringComparer.Ordinal),
            new Stack<string>(names),
            new StringValues(names),
            new WebHeaderCollection { ["X-Safe"] = "ok" },
        ];

        // when
        var changed = collections
            .Where(collection => !ReferenceEquals(masker.MaskValue(collection), collection))
            .Select(static collection => collection.GetType());

        // then
        changed.Should().BeEmpty();
    }

    private sealed class ReadOnlyPairsDictionary<TValue>(KeyValuePair<string, TValue>[] entries)
        : IReadOnlyDictionary<string, TValue>
    {
        public TValue this[string key] => entries.First(e => string.Equals(e.Key, key, StringComparison.Ordinal)).Value;

        public IEnumerable<string> Keys => entries.Select(static e => e.Key);

        public IEnumerable<TValue> Values => entries.Select(static e => e.Value);

        public int Count => entries.Length;

        public bool ContainsKey(string key) => entries.Any(e => string.Equals(e.Key, key, StringComparison.Ordinal));

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out TValue value)
        {
            foreach (var entry in entries)
            {
                if (string.Equals(entry.Key, key, StringComparison.Ordinal))
                {
                    value = entry.Value;
                    return true;
                }
            }

            value = default!;
            return false;
        }

        public IEnumerator<KeyValuePair<string, TValue>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, TValue>>)entries).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class ThrowingRedactor : ILogTextRedactor
    {
        public string Redact(string text) => throw new InvalidOperationException("redactor failed");
    }

    private sealed class CountingRedactor(Action onCall) : ILogTextRedactor
    {
        public string Redact(string text)
        {
            onCall();
            return text;
        }
    }

    private static ServiceProvider _Build(Action<HeadlessRedactionSetupBuilder>? setup)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessRedaction(setup);

        return services.BuildServiceProvider();
    }

    private sealed class UnprintableValue
    {
#pragma warning disable CA1065 // The fixture is a broken type on purpose: the test proves its throwing ToString is withheld.
        public override string ToString() => throw new InvalidOperationException("The value cannot be printed.");
#pragma warning restore CA1065
    }

    private sealed class UpperCaseRedactor : ILogTextRedactor
    {
        public string Redact(string text) => text.ToUpperInvariant();
    }

    private sealed class OwnStackTraceException(string message, string stackTrace) : Exception(message)
    {
        public override string StackTrace => stackTrace;
    }

    private static InvalidOperationException _Thrown(string message)
    {
        try
        {
            throw new InvalidOperationException(message);
        }
        catch (InvalidOperationException e)
        {
            return e;
        }
    }

    private sealed class OwnDataException() : Exception("lookup failed")
    {
        private readonly Hashtable _entries = [];

        public override IDictionary Data => _entries;
    }

    [Fact]
    public void should_contain_throwing_exception_message_data_stack_trace_and_to_string_per_chain_node()
    {
        // given
        using var provider = _Build(static setup => setup.MaskText(@"\b\d{14}\b"));
        var masker = provider.GetRequiredService<LogTextMasker>();

        var directThrowing = new ThrowingMessageException(new InvalidOperationException("hidden inner"));
        var outerWithThrowingInner = new InvalidOperationException("outer message", new ThrowingMessageException());
        var healthyMember = new FormatException("healthy member");
        var aggregate = new AggregateException("batch failed", healthyMember, new ThrowingMessageException());
        var throwingData = new ThrowingDataException();
        var throwingPrint = new OwnMessageThrowingPrintException($"secret {_NationalId}");

        // when
        var maskedDirect = masker.Mask(directThrowing);
        var maskedOuter = masker.Mask(outerWithThrowingInner);
        var maskedAggregate = masker.Mask(aggregate);
        var maskedData = masker.Mask(throwingData);
        var maskedPrint = masker.Mask(throwingPrint);

        // then: each unreadable node becomes a standalone RedactedException while healthy siblings keep their text
        var directPlaceholder = $"{typeof(ThrowingMessageException)} (redaction failed: InvalidOperationException)";
        var directRedacted = maskedDirect.Should().BeOfType<RedactedException>().Subject;
        directRedacted.OriginalTypeName.Should().Be(typeof(ThrowingMessageException).FullName);
        directRedacted.Message.Should().Be(directPlaceholder);
        directRedacted.InnerExceptions.Should().BeEmpty();
        directRedacted.Data.Count.Should().Be(0);
        directRedacted.StackTrace.Should().BeNull();
        directRedacted.ToString().Should().Contain(directPlaceholder);

        maskedOuter.Should().BeOfType<InvalidOperationException>();
        maskedOuter.Message.Should().Be("outer message");
        var innerRedacted = maskedOuter.InnerException.Should().BeOfType<RedactedException>().Subject;
        innerRedacted.Message.Should().Be(directPlaceholder);
        innerRedacted.InnerExceptions.Should().BeEmpty();
        innerRedacted.Data.Count.Should().Be(0);

        var aggCopy = maskedAggregate.Should().BeOfType<AggregateException>().Subject;
        aggCopy.InnerExceptions.Should().HaveCount(2);
        aggCopy.InnerExceptions[0].Should().BeSameAs(healthyMember);
        aggCopy.InnerExceptions[0].Message.Should().Be("healthy member");
        var failedMember = aggCopy.InnerExceptions[1].Should().BeOfType<RedactedException>().Subject;
        failedMember.Message.Should().Be(directPlaceholder);
        failedMember.InnerExceptions.Should().BeEmpty();
        failedMember.Data.Count.Should().Be(0);

        var dataPlaceholder = $"{typeof(ThrowingDataException)} (redaction failed: InvalidOperationException)";
        var dataRedacted = maskedData.Should().BeOfType<RedactedException>().Subject;
        dataRedacted.OriginalTypeName.Should().Be(typeof(ThrowingDataException).FullName);
        dataRedacted.Message.Should().Be(dataPlaceholder);
        dataRedacted.InnerExceptions.Should().BeEmpty();
        dataRedacted.Data.Count.Should().Be(0);

        var printPlaceholder =
            $"{typeof(OwnMessageThrowingPrintException)} (redaction failed: InvalidOperationException)";
        var printRedacted = maskedPrint.Should().BeOfType<RedactedException>().Subject;
        printRedacted.Message.Should().Be("secret ***");
        printRedacted.StackTrace.Should().Be(printPlaceholder);
        printRedacted.ToString().Should().Be(printPlaceholder);
    }

    private sealed class ThrowingMessageException(Exception? inner = null) : Exception(null, inner)
    {
        public override string Message => throw new InvalidOperationException("message failed");
    }

    private sealed class ThrowingDataException() : Exception("clean message")
    {
        public override IDictionary Data => throw new InvalidOperationException("data failed");
    }

    private sealed class OwnMessageThrowingPrintException(string message) : Exception
    {
        public override string Message => message;

        public override string StackTrace => throw new InvalidOperationException("stack trace failed");

        public override string ToString() => throw new InvalidOperationException("to string failed");
    }
}
