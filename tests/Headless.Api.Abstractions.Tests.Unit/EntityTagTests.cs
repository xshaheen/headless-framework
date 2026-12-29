// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Api;
using Headless.Testing.Tests;

namespace Tests;

public sealed class EntityTagTests : TestBase
{
    [Fact]
    public void should_round_trip_binary_tokens()
    {
        byte[] token = [0, 1, 2, 3, 4, 250, 255];

        var entityTag = EntityTag.FromBytes(token);

        entityTag.HeaderValue.Should().Be("\"AAECAwT6/w==\"");
        entityTag.IsWeak.Should().BeFalse();
        entityTag.TryGetBytes(out var actual).Should().BeTrue();
        actual.Should().Equal(token);
    }

    [Fact]
    public void should_encode_uint_versions_in_network_byte_order()
    {
        var entityTag = EntityTag.FromUInt32(0x01020304);

        entityTag.HeaderValue.Should().Be("\"AQIDBA==\"");
        entityTag.TryGetUInt32(out var actual).Should().BeTrue();
        actual.Should().Be(0x01020304);
    }

    [Theory]
    [InlineData("\"revision-42\"", false, "revision-42")]
    [InlineData("W/\"revision-42\"", true, "revision-42")]
    [InlineData("\"!#~\"", false, "!#~")]
    public void should_parse_valid_entity_tags(string value, bool isWeak, string opaqueValue)
    {
        var parsed = EntityTag.TryParse(value, out var entityTag);

        parsed.Should().BeTrue();
        entityTag.Should().NotBeNull();
        entityTag!.HeaderValue.Should().Be(value);
        entityTag.IsWeak.Should().Be(isWeak);
        entityTag.OpaqueValue.Should().Be(opaqueValue);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("*")]
    [InlineData("revision-42")]
    [InlineData("\"one\", \"two\"")]
    [InlineData("\"v1 v2\"")]
    [InlineData("\"v1\tv2\"")]
    [InlineData("\"v1\\\"v2\"")]
    [InlineData("\"v1\r\nX-Bad: 1\"")]
    [InlineData("\"v1\"\r\n")]
    [InlineData("\"v1\u007F\"")]
    [InlineData("\"v1\0v2\"")]
    [InlineData("\"v1é\"")]
    [InlineData("w/\"v1\"")]
    [InlineData("W/ \"v1\"")]
    public void should_reject_values_that_are_not_single_entity_tags(string? value)
    {
        EntityTag.TryParse(value, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("v1\r\nX-Bad: 1")]
    [InlineData("v1\0v2")]
    [InlineData("v1\u007F")]
    [InlineData("v1 v2")]
    [InlineData("v1\tv2")]
    [InlineData("v1\"v2")]
    [InlineData("v1\\\"v2")]
    [InlineData("v1é")]
    public void should_reject_invalid_opaque_values_when_creating_entity_tags(string opaqueValue)
    {
        var strong = () => EntityTag.CreateStrong(opaqueValue);
        var weak = () => EntityTag.CreateWeak(opaqueValue);

        strong.Should().Throw<ArgumentException>();
        weak.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_not_add_entity_tag_metadata_to_serialized_response_bodies()
    {
        var response = new EntityTaggedResponse("order-42", EntityTag.CreateStrong("revision-7"));

        var json = JsonSerializer.Serialize(response);

        json.Should().Be("{\"Id\":\"order-42\"}");
    }

    private sealed class EntityTaggedResponse(string id, EntityTag entityTag) : IHasEntityTag
    {
        public string Id { get; } = id;

        public EntityTag GetEntityTag() => entityTag;
    }
}
