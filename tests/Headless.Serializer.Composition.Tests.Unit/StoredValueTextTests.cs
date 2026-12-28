// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;

namespace Tests;

public sealed class StoredValueTextTests
{
    [Fact]
    public void should_write_a_string_as_it_is_and_every_other_type_as_json()
    {
        // given
        var options = JsonConstants.DefaultStorageJsonOptions;

        // when
        string?[] texts =
        [
            StoredValueText.Write("say \"hi\"", options),
            StoredValueText.Write(15, options),
            StoredValueText.Write(value: true, options),
            StoredValueText.Write<string[]>(["a", "b"], options),
            StoredValueText.Write<int?>(null, options),
            StoredValueText.Write<string?>(null, options),
        ];

        // then
        texts.Should().Equal("say \"hi\"", "15", "true", """["a","b"]""", null, null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("null")]
    public void should_find_no_number_in_a_text_that_holds_none(string? text)
    {
        _Read<int?>(text).Should().Be((false, null));
        _Read<int>(text).Should().Be((false, 0));
    }

    [Theory]
    [InlineData(null, false, null)]
    [InlineData("null", false, null)]
    [InlineData(" null ", false, null)]
    [InlineData("", true, false)]
    [InlineData("  ", true, false)]
    [InlineData("TRUE", true, true)]
    [InlineData(" false ", true, false)]
    public void should_tell_a_missing_nullable_boolean_from_a_blank_one(string? text, bool found, bool? value)
    {
        _Read<bool?>(text).Should().Be((found, value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("\"quoted\"")]
    public void should_read_any_text_as_a_string(string text)
    {
        _Read<string>(text).Should().Be((true, text));
    }

    [Fact]
    public void should_name_the_owner_and_carry_no_part_of_a_text_of_another_type()
    {
        // given
        Action[] reads =
        [
            () => _Read<int>("s3cret"),
            () => _Read<bool>("s3cret"),
            () => _Read<bool>("null"),
            () => _Read<Dictionary<string, int>>("""{"s3cret":"s3cret"}"""),
            () => _Read<QuotingValue>("\"s3cret\""),
        ];

        foreach (var read in reads)
        {
            // when
            var thrown = read.Should().Throw<InvalidOperationException>().Which;

            // then
            thrown.Message.Should().StartWith("The stored value of the setting 'Api.Key' is not a valid ");
            thrown.InnerException.Should().BeNull();
            thrown.ToString().Should().NotContain("s3cret");
        }
    }

    private static (bool Found, T? Value) _Read<T>(string? text)
    {
        var found = StoredValueText.TryRead<T>(
            text,
            JsonConstants.DefaultStorageJsonOptions,
            "setting",
            "Api.Key",
            out var value
        );

        return (found, value);
    }

    [JsonConverter(typeof(QuotingConverter))]
    private sealed record QuotingValue(string Text);

    private sealed class QuotingConverter : JsonConverter<QuotingValue>
    {
        public override QuotingValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            throw new FormatException($"'{reader.GetString()}' has the wrong format.");
        }

        public override void Write(Utf8JsonWriter writer, QuotingValue value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.Text);
        }
    }
}
