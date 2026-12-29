// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Xml;
using Headless.Primitives.Generator;

namespace Tests.Extensions;

public sealed class XmlReaderExtensionsTests
{
    [Fact]
    public void should_read_int_from_xml()
    {
        // given
        const string xml = "<value>123</value>";
        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader);
        reader.Read(); // move to element

        // when
        var result = reader.ReadElementContentAs<int>();

        // then
        result.Should().Be(123);
    }

    [Fact]
    public void should_read_decimal_from_xml()
    {
        // given
        const string xml = "<value>123.45</value>";
        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader);
        reader.Read(); // move to element

        // when
        var result = reader.ReadElementContentAs<decimal>();

        // then
        result.Should().Be(123.45m);
    }

    [Fact]
    public void should_read_guid_from_xml()
    {
        // given
        var expected = Guid.Parse("550e8400-e29b-41d4-a716-446655440000");
        var xml = $"<value>{expected}</value>";
        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader);
        reader.Read(); // move to element

        // when
        var result = reader.ReadElementContentAs<Guid>();

        // then
        result.Should().Be(expected);
    }

    [Fact]
    public void should_read_utc_datetime_from_xml_preserving_kind_and_precision()
    {
        // given
        var expected = new DateTime(2024, 1, 15, 10, 30, 45, 123, 456, DateTimeKind.Utc);
        var xml = $"<value>{expected.ToXmlString()}</value>";
        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader);
        reader.Read();

        // when
        var result = reader.ReadElementContentAs<DateTime>();

        // then
        result.Should().Be(expected);
        result.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public void should_read_timeonly_from_xml_preserving_precision()
    {
        // given
        var expected = new TimeOnly(14, 30, 45, 123, 456);
        var xml = $"<value>{expected.ToXmlString()}</value>";
        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader);
        reader.Read();

        // when
        var result = reader.ReadElementContentAs<TimeOnly>();

        // then
        result.Should().Be(expected);
    }

    [Fact]
    public void should_read_iso8601_timespan_from_xml()
    {
        // given
        var expected = new TimeSpan(2, 14, 30, 45, 123);
        var xml = $"<value>{expected.ToXmlString()}</value>";
        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader);
        reader.Read();

        // when
        var result = reader.ReadElementContentAs<TimeSpan>();

        // then
        result.Should().Be(expected);
    }
}
