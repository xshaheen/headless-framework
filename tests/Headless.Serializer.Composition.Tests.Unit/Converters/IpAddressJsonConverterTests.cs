// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Serializer.Converters;

namespace Tests.Converters;

public sealed class IpAddressJsonConverterTests
{
    private readonly JsonSerializerOptions _options = new() { Converters = { new IpAddressJsonConverter() } };

    [Fact]
    public void should_return_valid_ip_object_when_ip_json_converter_reading_valid_ip_json()
    {
        // given
        const string json = "\"192.168.1.1\"";

        // when
        var result = JsonSerializer.Deserialize<IPAddress?>(json, _options);

        // then
        result.Should().Be(IPAddress.Parse("192.168.1.1"));
    }

    [Fact]
    public void should_return_null_ip_object_when_ip_json_converter_reading_null_json_string()
    {
        // given
        const string json = "null";

        // when
        var result = JsonSerializer.Deserialize<IPAddress?>(json, _options);

        // then
        result.Should().BeNull();
    }

    [Fact]
    public void should_write_valid_ip_string_json_when_ip_json_converter_writing_valid_ip()
    {
        // given
        var ip = IPAddress.Parse("192.168.1.1");

        // when
        var result = JsonSerializer.Serialize(ip, _options);

        // then
        result.Should().Be("\"192.168.1.1\"");
    }

    [Fact]
    public void should_write_null_json_string_when_ip_json_converter_writing_null_ip_object()
    {
        // given
        IPAddress? ip = null;

        // when
        var result = JsonSerializer.Serialize(ip, _options);

        // then
        result.Should().Be("null");
    }

    [Fact]
    public void should_throw_when_ip_json_converter_reading_invalid_ip_json_string()
    {
        // given
        const string json = "\"999.999.999.999\"";

        // when
        Action act = () => JsonSerializer.Deserialize<IPAddress?>(json, _options);

        // then
        act.Should().Throw<JsonException>().Which.Message.Should().NotContain("999.999.999.999");
    }

    [Fact]
    public void should_throw_when_ip_json_converter_reading_empty_json_string()
    {
        // given
        const string json = "\"\"";

        // when
        Action act = () => JsonSerializer.Deserialize<IPAddress?>(json, _options);

        // then
        act.Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("{}")]
    public void should_throw_json_exception_when_ip_json_converter_reading_non_string_token(string json)
    {
        // when
        Action act = () => JsonSerializer.Deserialize<IPAddress?>(json, _options);

        // then
        act.Should().Throw<JsonException>();
    }
}
