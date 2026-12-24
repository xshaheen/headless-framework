// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;
using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

public sealed class ValueConverterTests : TestBase
{
    [Fact]
    public void should_round_trip_string_backed_identifiers()
    {
        var accountConverter = new AccountIdValueConverter();
        var userConverter = new UserIdValueConverter();

        var account = _RoundTrip(accountConverter, new AccountId("account-1"));
        var user = _RoundTrip(userConverter, new UserId("user-1"));

        account.Should().Be(new AccountId("account-1"));
        user.Should().Be(new UserId("user-1"));
    }

    [Fact]
    public void should_round_trip_numeric_primitives_without_losing_precision()
    {
        var amount = _RoundTrip(new MoneyAmountValueConverter(), new MoneyAmount(123.4567890123m));
        var month = _RoundTrip(new MonthValueConverter(), new Month(8));

        amount.Should().Be(new MoneyAmount(123.4567890123m));
        month.Should().Be(new Month(8));
    }

    [Fact]
    public void should_round_trip_reflection_based_json_values()
    {
        var converter = new JsonValueConverter<Payload>();
        var payload = new Payload("alpha", [1, 2, 3]);

        var result = _RoundTrip(converter, payload);

        result.Should().BeEquivalentTo(payload);
    }

    [Fact]
    public void should_round_trip_source_generated_json_values()
    {
        var converter = new JsonValueConverter<Payload, PayloadJsonContext>(PayloadJsonContext.Default.Payload);
        var payload = new Payload("alpha", [1, 2, 3]);

        var result = _RoundTrip(converter, payload);

        result.Should().BeEquivalentTo(payload);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{}")]
    public void should_read_empty_localized_text_storage_as_empty(string storedValue)
    {
        var fromProvider = new LocalizedTextValueConverter().ConvertFromProviderExpression.Compile();

        fromProvider(storedValue).Should().BeSameAs(LocalizedText.Empty);
    }

    [Fact]
    public void should_round_trip_localized_text()
    {
        var text = LocalizedText.Create(("en", "Book"), ("ar", "كتاب"));

        var result = _RoundTrip(new LocalizedTextValueConverter(), text);

        result.Equals(text).Should().BeTrue();
    }

    [Fact]
    public void localized_text_comparer_should_compare_by_value_and_snapshot_by_identity()
    {
        var comparer = new LocalizedTextValueComparer();
        var first = LocalizedText.Create(("en", "Book"), ("ar", "كتاب"));
        var same = LocalizedText.Create(("AR", "كتاب"), ("EN", "Book"));
        var changed = first.With("en", "Novel");
        var equals = comparer.EqualsExpression.Compile();
        var hash = comparer.HashCodeExpression.Compile();
        var snapshot = comparer.SnapshotExpression.Compile()(first);

        equals(first, same).Should().BeTrue();
        hash(first).Should().Be(hash(same));
        equals(first, changed).Should().BeFalse();
        snapshot.Should().BeSameAs(first);
    }

    [Fact]
    public void json_comparer_should_compare_by_serialized_content()
    {
        var comparer = new JsonValueComparer<Dictionary<string, object?>?>();
        var equals = comparer.EqualsExpression.Compile();
        var hash = comparer.HashCodeExpression.Compile();
        Dictionary<string, object?> first = new(StringComparer.Ordinal)
        {
            ["count"] = 3,
            ["tags"] = new List<string> { "a" },
        };
        Dictionary<string, object?> same = new(StringComparer.Ordinal)
        {
            ["count"] = 3,
            ["tags"] = new List<string> { "a" },
        };
        Dictionary<string, object?> changed = new(StringComparer.Ordinal)
        {
            ["count"] = 4,
            ["tags"] = new List<string> { "a" },
        };

        equals(first, same).Should().BeTrue();
        hash(first).Should().Be(hash(same));
        equals(first, changed).Should().BeFalse();
        equals(null, null).Should().BeTrue();
        equals(first, null).Should().BeFalse();
        equals(null, first).Should().BeFalse();
        hash(null).Should().Be(0);
    }

    [Fact]
    public void json_comparer_snapshot_should_be_a_deep_copy_that_detects_nested_in_place_edits()
    {
        var comparer = new JsonValueComparer<Dictionary<string, object?>?>();
        var tags = new List<string> { "a" };
        Dictionary<string, object?> current = new(StringComparer.Ordinal) { ["tags"] = tags };
        var snapshot = comparer.SnapshotExpression.Compile()(current);

        comparer.EqualsExpression.Compile()(current, snapshot).Should().BeTrue();

        tags.Add("b");

        snapshot.Should().NotBeSameAs(current);
        comparer.EqualsExpression.Compile()(current, snapshot).Should().BeFalse();
        comparer.SnapshotExpression.Compile()(null).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    public void should_read_empty_extra_properties_storage_as_an_empty_bag(string? storedValue)
    {
        var fromProvider = new ExtraPropertiesValueConverter().ConvertFromProviderExpression.Compile();

        fromProvider(storedValue!).Should().BeEmpty();
    }

    [Fact]
    public void should_round_trip_extra_properties_with_inferred_value_types()
    {
        ExtraProperties properties = new() { ["enabled"] = true, ["name"] = "alpha" };

        var result = _RoundTrip(new ExtraPropertiesValueConverter(), properties);

        result.Should().BeEquivalentTo(properties);
        result["enabled"].Should().BeOfType<bool>();
    }

    [Fact]
    public void extra_properties_comparer_should_detect_value_changes_and_create_an_independent_snapshot()
    {
        var comparer = new ExtraPropertiesValueComparer();
        ExtraProperties first = new() { ["name"] = "alpha" };
        ExtraProperties same = new() { ["name"] = "alpha" };
        ExtraProperties changed = new() { ["name"] = "beta" };
        var equals = comparer.EqualsExpression.Compile();
        var snapshot = comparer.SnapshotExpression.Compile()(first);

        equals(first, same).Should().BeTrue();
        equals(first, changed).Should().BeFalse();
        snapshot.Should().NotBeSameAs(first);
        snapshot["name"] = "changed";
        first["name"].Should().Be("alpha");
    }

    private static TModel _RoundTrip<TModel, TProvider>(
        Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<TModel, TProvider> converter,
        TModel value
    )
    {
        var stored = converter.ConvertToProviderExpression.Compile()(value);
        return converter.ConvertFromProviderExpression.Compile()(stored);
    }

    public sealed record Payload(string Name, int[] Values);
}

[JsonSerializable(typeof(ValueConverterTests.Payload))]
internal sealed partial class PayloadJsonContext : JsonSerializerContext;
