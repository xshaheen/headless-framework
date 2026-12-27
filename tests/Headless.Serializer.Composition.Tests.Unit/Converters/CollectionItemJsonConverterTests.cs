// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer.Converters;

namespace Tests.Converters;

public sealed class CollectionItemJsonConverterTests
{
    private static readonly JsonSerializerOptions _IntArrayOptions = new()
    {
        Converters = { new CollectionItemJsonConverter<int[], IntArrayConverter>() },
    };

    private readonly JsonSerializerOptions _options;

    public CollectionItemJsonConverterTests()
    {
        _options = new JsonSerializerOptions();
        _options.Converters.Add(new CollectionItemJsonConverter<string, SampleConverter>());
    }

    [Fact]
    public void should_deserialize_valid_collection_when_json_collection_item_converter()
    {
        // given
        const string json = "[\"item1\", \"item2\", \"item3\"]";

        // when
        var result = JsonSerializer.Deserialize<IEnumerable<string>>(json, _options)?.ToList();

        // then
        result.Should().NotBeNull();
        result.Should().HaveCount(3);
        result.Should().ContainInOrder("item1", "item2", "item3");
    }

    [Fact]
    public void should_serialize_valid_collection_when_json_collection_item_converter()
    {
        // given
        var items = new List<string> { "item1", "item2", "item3" };

        // when
        var result = JsonSerializer.Serialize(items, _options);

        // then
        result.Should().Be("[\"item1\",\"item2\",\"item3\"]");
    }

    [Fact]
    public void should_return_null_for_null_json_when_json_collection_item_converter()
    {
        // given
        const string json = "null";

        // when
        var result = JsonSerializer.Deserialize<IEnumerable<string>>(json, _options);

        // then
        result.Should().BeNull();
    }

    [Fact]
    public void should_throw_on_invalid_json_when_json_collection_item_converter()
    {
        // given
        const string json = "[\"item1\", \"item2\", \"item3\"";

        // when
        Action act = () => JsonSerializer.Deserialize<IEnumerable<string>>(json, _options);

        // then
        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void should_serialize_empty_collection_when_json_collection_item_converter()
    {
        // given
        var items = new List<string>();

        // when
        var result = JsonSerializer.Serialize(items, _options);

        // then
        result.Should().Be("[]");
    }

    [Fact]
    public void should_deserialize_with_custom_object_converter_when_json_collection_item_converter()
    {
        // given
        const string json = "[{\"Name\":\"John\"}]";

        // when
        var result = JsonSerializer.Deserialize<IEnumerable<SampleType>>(json, _options)?.ToList();

        // then
        result.Should().NotBeNull();
        result.Should().ContainSingle();
        result[0].Name.Should().Be("John");
    }

    [Fact]
    public void should_handle_empty_collection_when_json_collection_item_converter()
    {
        // given
        const string json = "[]";

        // when
        var result = JsonSerializer.Deserialize<IEnumerable<string>>(json, _options)?.ToList();

        // then
        result.Should().NotBeNull();
        result.Should().BeEmpty();
    }

    [Fact]
    public void should_throw_json_exception_without_looping_on_empty_string_body()
    {
        // given
        var options = new JsonSerializerOptions
        {
            Converters = { new CollectionItemJsonConverter<string, BoundedStringConverter>() },
        };

        // when
        Action act = () => JsonSerializer.Deserialize<IEnumerable<string>>("\"\"", options);

        // then
        act.Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData("\"hello\"")]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("{}")]
    public void should_throw_json_exception_on_non_array_tokens(string json)
    {
        // given
        var options = new JsonSerializerOptions
        {
            Converters = { new CollectionItemJsonConverter<string, BoundedStringConverter>() },
        };

        // when
        Action act = () => JsonSerializer.Deserialize<IEnumerable<string>>(json, options);

        // then
        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void should_throw_json_exception_on_truncated_reader_without_end_array()
    {
        // given
        var converter = new CollectionItemJsonConverter<string, BoundedStringConverter>();
        var options = new JsonSerializerOptions();

        // when
        Action act = () =>
        {
            var reader = new Utf8JsonReader("[\"item1\""u8, isFinalBlock: false, state: default);
            reader.Read().Should().BeTrue();
            _ = converter.Read(ref reader, typeof(IEnumerable<string>), options);
        };

        // then
        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void should_deserialize_nested_arrays()
    {
        // given
        const string json = "[[1,2],[3]]";

        // when
        var result = JsonSerializer.Deserialize<IEnumerable<int[]>>(json, _IntArrayOptions)?.ToList();

        // then
        result.Should().NotBeNull();
        result.Should().HaveCount(2);
        result[0].Should().Equal(1, 2);
        result[1].Should().Equal(3);
    }

    [Fact]
    public void should_preserve_following_properties_in_enclosing_object()
    {
        // given
        const string validJson = "{\"Items\":[\"a\",\"b\"],\"After\":\"ok\"}";
        const string invalidJson = "{\"Items\":\"not-an-array\",\"After\":\"ok\"}";

        // when
        var valid = JsonSerializer.Deserialize<EnclosingModel>(validJson);
        Action invalid = () => JsonSerializer.Deserialize<EnclosingModel>(invalidJson);

        // then
        valid.Should().NotBeNull();
        valid.Items.Should().Equal("a", "b");
        valid.After.Should().Be("ok");
        invalid.Should().Throw<JsonException>();
    }

    private sealed class EnclosingModel
    {
        [JsonConverter(typeof(CollectionItemJsonConverter<string, BoundedStringConverter>))]
        public IEnumerable<string>? Items { get; init; }

        public string? After { get; init; }
    }

    private sealed class SampleType
    {
        public string? Name { get; init; }
    }

    [PublicAPI]
    private sealed class SampleConverter : JsonConverter<SampleType>
    {
        public override SampleType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);

            return new SampleType { Name = doc.RootElement.GetString() };
        }

        public override void Write(Utf8JsonWriter writer, SampleType value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.Name);
        }
    }

    [PublicAPI]
    private sealed class BoundedStringConverter : JsonConverter<string>
    {
        private int _reads;

        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (++_reads > 5)
            {
                throw new InvalidOperationException("Exceeded read bound.");
            }

            return reader.GetString()!;
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value);
        }
    }

    [PublicAPI]
    private sealed class IntArrayConverter : JsonConverter<int[]>
    {
        public override int[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType is not JsonTokenType.StartArray)
            {
                throw new JsonException("Expected StartArray.");
            }

            List<int> items = [];

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    return [.. items];
                }

                items.Add(reader.GetInt32());
            }

            throw new JsonException("Unexpected end of JSON.");
        }

        public override void Write(Utf8JsonWriter writer, int[] value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();

            foreach (var item in value)
            {
                writer.WriteNumberValue(item);
            }

            writer.WriteEndArray();
        }
    }
}
