// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer.Converters;

namespace Tests.Converters;

public sealed class UnixTimeJsonConverterTests
{
    private readonly JsonSerializerOptions _jsonSerializerOptions = new()
    {
        Converters = { new UnixTimeJsonConverter() },
    };

    [Fact]
    public void should_successfully_read_valid_unix_timestamp_json_when_unix_time_converter()
    {
        // given
        const long unixTimestamp = 1631564345;
        var json = unixTimestamp.ToString(CultureInfo.InvariantCulture);

        // when
        var result = JsonSerializer.Deserialize<DateTimeOffset>(json, _jsonSerializerOptions);

        // then
        result.Should().Be(DateTimeOffset.FromUnixTimeSeconds(unixTimestamp));
    }

    [Fact]
    public void should_throw_exception_for_invalid_timestamp_json_when_unix_time_converter()
    {
        // given
        const string invalidJson = "invalid_timestamp";

        // when
        Action act = () => JsonSerializer.Deserialize<DateTimeOffset>(invalidJson, _jsonSerializerOptions);

        // then
        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void should_convert_date_time_offset_to_unix_timestamp_when_unix_time_converter()
    {
        // given
        var dateTimeOffset = new DateTimeOffset(2021, 9, 14, 9, 25, 45, TimeSpan.Zero);

        // when
        var json = JsonSerializer.Serialize(dateTimeOffset, _jsonSerializerOptions);

        // then
        json.Should().Be(dateTimeOffset.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void should_write_min_value_of_date_time_offset_when_unix_time_converter()
    {
        // given
        var dateTimeOffset = DateTimeOffset.MinValue;

        // when
        var json = JsonSerializer.Serialize(dateTimeOffset, _jsonSerializerOptions);

        // then
        json.Should().Be(dateTimeOffset.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void should_write_max_value_of_date_time_offset_when_unix_time_converter()
    {
        // given
        var dateTimeOffset = DateTimeOffset.MaxValue;

        // when
        var json = JsonSerializer.Serialize(dateTimeOffset, _jsonSerializerOptions);

        // then
        json.Should().Be(dateTimeOffset.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void should_handle_negative_timestamp_when_unix_time_converter()
    {
        // given
        const long negativeUnixTimestamp = -1;
        var json = negativeUnixTimestamp.ToString(CultureInfo.InvariantCulture);

        // when
        var result = JsonSerializer.Deserialize<DateTimeOffset>(json, _jsonSerializerOptions);

        // then
        result.Should().Be(DateTimeOffset.FromUnixTimeSeconds(negativeUnixTimestamp));
    }

    [Fact]
    public void should_throw_json_exception_on_non_number_values_when_unix_time_converter()
    {
        // given
        const string nonNumberJson = "\"Not a number\"";

        // when
        Action act = () => JsonSerializer.Deserialize<DateTimeOffset>(nonNumberJson, _jsonSerializerOptions);

        // then
        act.Should().Throw<JsonException>().Which.Message.Should().NotContain("Not a number");
    }

    [Theory]
    [InlineData("\"1631564345\"", 1631564345L)]
    [InlineData("\"-1\"", -1L)]
    [InlineData("\"-62135596800\"", -62135596800L)]
    [InlineData("\"253402300799\"", 253402300799L)]
    public void should_read_valid_numeric_string_timestamp_when_unix_time_converter(string json, long expectedUnixTime)
    {
        // when
        var result = JsonSerializer.Deserialize<DateTimeOffset>(json, _jsonSerializerOptions);

        // then
        result.Should().Be(DateTimeOffset.FromUnixTimeSeconds(expectedUnixTime));
    }

    [Theory]
    [InlineData("\"\"", "")]
    [InlineData("\"99999999999999999999999999\"", "99999999999999999999999999")]
    [InlineData("99999999999999999999999999", "99999999999999999999999999")]
    [InlineData("253402300800", "253402300800")]
    [InlineData("-62135596801", "-62135596801")]
    [InlineData("\"253402300800\"", "253402300800")]
    [InlineData("\"-62135596801\"", "-62135596801")]
    [InlineData("123.45", "123.45")]
    [InlineData("true", "true")]
    [InlineData("{}", "{}")]
    [InlineData("null", "null")]
    public void should_throw_json_exception_on_malformed_or_out_of_range_values_when_unix_time_converter(
        string json,
        string forbiddenFragment
    )
    {
        // when
        Action act = () => JsonSerializer.Deserialize<DateTimeOffset>(json, _jsonSerializerOptions);

        // then
        var exception = act.Should().Throw<JsonException>().Which;

        if (forbiddenFragment.Length > 0)
        {
            exception.Message.Should().NotContain(forbiddenFragment);
        }
    }
}
