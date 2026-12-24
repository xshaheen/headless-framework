// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;
using Headless.Serializer.Converters;

namespace Tests.Converters;

public sealed class ObjectToInferredTypesJsonConverterTests
{
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        Converters = { new ObjectToInferredTypesJsonConverter() },
    };

    [Fact]
    public void should_convert_valid_true_bool_successfully_when_object_to_types_converter()
    {
        // given
        const string json = "true";

        // when
        var result = JsonSerializer.Deserialize<object>(json, _jsonOptions);

        // then
        result.Should().Be(true);
    }

    [Fact]
    public void should_convert_valid_false_bool_successfully_when_object_to_types_converter()
    {
        // given
        const string json = "false";

        // when
        var result = JsonSerializer.Deserialize<object>(json, _jsonOptions);

        // then
        result.Should().Be(false);
    }

    [Fact]
    public void should_convert_valid_numerical_value_successfully_when_object_to_types_converter()
    {
        // given
        const string json = "42";

        // when
        var result = JsonSerializer.Deserialize<object>(json, _jsonOptions);

        // then
        result.Should().Be(42L);
    }

    [Fact]
    public void should_convert_non_integer_number_to_decimal_when_object_to_types_converter()
    {
        // given
        const string json = "42.5";

        // when
        var result = JsonSerializer.Deserialize<object>(json, _jsonOptions);

        // then
        result.Should().Be(42.5m);
    }

    [Fact]
    public void should_keep_every_digit_of_a_decimal_when_object_to_types_converter()
    {
        // given
        const string json = "12345678901234567.89";

        // when
        var result = JsonSerializer.Deserialize<object>(json, _jsonOptions);

        // then
        result.Should().Be(12345678901234567.89m);
    }

    [Theory]
    [InlineData("1.5e300", 1.5e300)]
    [InlineData("1.234e-27", 1.234e-27)]
    [InlineData("5e-324", 5e-324)]
    public void should_fall_back_to_double_when_decimal_cannot_hold_the_number(string json, double expected)
    {
        // when
        var result = JsonSerializer.Deserialize<object>(json, _jsonOptions);

        // then
        result.Should().BeOfType<double>().Which.Should().Be(expected);
    }

    [Fact]
    public void should_keep_date_like_string_as_string_when_object_to_types_converter()
    {
        // given - JSON has no date type, so a string that happens to look like a date stays the string it was
        const string json = "\"2024-01-01T12:00:00\"";

        // when
        var result = JsonSerializer.Deserialize<object>(json, _jsonOptions);

        // then
        result.Should().Be("2024-01-01T12:00:00");
    }

    [Fact]
    public void should_convert_valid_string_value_successfully_when_object_to_types_converter()
    {
        // given
        const string json = "\"hello world\"";

        // when
        var result = JsonSerializer.Deserialize<string>(json, _jsonOptions);

        // then
        result.Should().Be("hello world");
    }

    [Fact]
    public void should_convert_valid_object_type_successfully_when_object_to_types_converter()
    {
        // given
        const string json = "{\"property\": \"value\"}";

        // when
        var result = JsonSerializer.Deserialize<object?>(json, _jsonOptions);

        // then
        result.Should().NotBeNull();
        result.Should().BeOfType<JsonElement>();
        ((JsonElement)result!).GetProperty("property").GetString().Should().Be("value");
    }

    [Fact]
    public void should_convert_valid_array_type_to_standalone_json_element_when_object_to_types_converter()
    {
        // given
        const string json = """[{"id":1,"tags":["a","b"]},{"id":2,"tags":[]}]""";

        // when
        var result = JsonSerializer.Deserialize<object?>(json, _jsonOptions);

        // then
        var element = result.Should().BeOfType<JsonElement>().Subject;
        element.ValueKind.Should().Be(JsonValueKind.Array);
        element.GetArrayLength().Should().Be(2);
        element[0].GetProperty("id").GetInt32().Should().Be(1);
        element[0].GetProperty("tags")[1].GetString().Should().Be("b");
    }

    [Fact]
    public void should_throw_when_object_to_types_converter_trying_to_convert_invalid_json()
    {
        // given
        const string json = "{ this is invalid JSON ";

        // when
        Action act = () => JsonSerializer.Deserialize<object>(json, _jsonOptions);

        // then
        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void should_write_null_when_object_to_types_converter_reading_null_object()
    {
        // given
        object? value = null;

        // when
        var json = JsonSerializer.Serialize(value, _jsonOptions);

        // then
        json.Should().Be("null");
    }

    [Fact]
    public void should_write_valid_object_types_successfully_when_object_to_types_converter()
    {
        // given
        var value = new { Name = "Test", Age = 30 };

        // when
        var json = JsonSerializer.Serialize(value, _jsonOptions);

        // then
        json.Should().Contain("\"Name\":\"Test\"");
        json.Should().Contain("\"Age\":30");
    }

    [Fact]
    public void should_write_the_type_discriminator_when_the_value_is_a_listed_subtype_of_a_polymorphic_base()
    {
        // given — a value typed as object, whose runtime type the base lists
        object value = new PriceFound(42m);

        // when
        var json = JsonSerializer.Serialize(value, _jsonOptions);

        // then — the discriminator is what lets a reader of the base type pick the subtype
        json.Should().Be("""{"$type":"found","Price":42}""");
        JsonSerializer.Deserialize<PriceLookup>(json, _jsonOptions).Should().Be(new PriceFound(42m));
    }

    [Fact]
    public void should_write_the_type_discriminator_when_the_polymorphic_base_is_an_interface()
    {
        // given
        object value = new Circle(2);

        // when
        var json = JsonSerializer.Serialize(value, _jsonOptions);

        // then
        json.Should().Be("""{"$type":"circle","Radius":2}""");
    }

    [Fact]
    public void should_write_the_type_discriminator_of_a_polymorphic_value_held_by_an_object_member()
    {
        // given
        var value = new Holder(new PriceNotFound("sku-1"));

        // when
        var json = JsonSerializer.Serialize(value, _jsonOptions);

        // then
        json.Should().Be("""{"Value":{"$type":"not-found","Sku":"sku-1"}}""");
    }

    [Fact]
    public void should_write_a_non_polymorphic_value_without_a_discriminator()
    {
        // given
        object value = new Holder("plain");

        // when
        var json = JsonSerializer.Serialize(value, _jsonOptions);

        // then
        json.Should().Be("""{"Value":"plain"}""");
    }

    [Fact]
    public void should_write_an_empty_object_when_the_value_is_a_bare_object()
    {
        // given
        var value = new object();

        // when
        var json = JsonSerializer.Serialize(value, _jsonOptions);

        // then
        json.Should().Be("{}");
    }

    [Fact]
    public void should_refuse_a_subtype_its_polymorphic_base_does_not_list()
    {
        // given — a subtype of a listed subtype, which the base cannot name on read
        object value = new DiscountedPriceFound(40m, 10m);

        // when
        var act = () => JsonSerializer.Serialize(value, _jsonOptions);

        // then — refused on write, rather than stored in a form no reader of the base can read back
        act.Should().Throw<NotSupportedException>();
    }

    [JsonDerivedType(typeof(PriceFound), "found")]
    [JsonDerivedType(typeof(PriceNotFound), "not-found")]
    private abstract record PriceLookup;

    private record PriceFound(decimal Price) : PriceLookup;

    private sealed record DiscountedPriceFound(decimal Price, decimal Discount) : PriceFound(Price);

    private sealed record PriceNotFound(string Sku) : PriceLookup;

    [JsonDerivedType(typeof(Circle), "circle")]
    private interface IShape;

    private sealed record Circle(int Radius) : IShape;

    private sealed record Holder(object Value);
}
