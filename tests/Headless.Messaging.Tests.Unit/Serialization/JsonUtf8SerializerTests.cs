// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;

namespace Tests.Serialization;

public sealed class JsonUtf8SerializerTests : TestBase
{
    private readonly JsonUtf8Serializer _serializer;

    public JsonUtf8SerializerTests()
    {
        var options = Options.Create(new MessagingOptions());
        _serializer = new JsonUtf8Serializer(options);
    }

    [Fact]
    public async Task should_serialize_message_to_utf8()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            { "headless-msg-id", "123" },
            { "headless-msg-name", "test.topic" },
        };
        var message = new Message(headers, new TestPayload { Name = "Test", Value = 42 });

        // when
        var transport = await _serializer.SerializeToTransportMessageAsync(message, AbortToken);

        // then
        transport.Headers.Should().BeSameAs(headers);
        transport.Body.Length.Should().BePositive();

        // verify it's valid JSON
        var json = Encoding.UTF8.GetString(transport.Body.Span);
        var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("Name").GetString().Should().Be("Test");
        doc.RootElement.GetProperty("Value").GetInt32().Should().Be(42);
    }

    [Fact]
    public async Task should_deserialize_utf8_to_message()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            { "headless-msg-id", "456" },
            { "headless-msg-name", "test.topic" },
        };
        var json = """{"Name":"Deserialized","Value":99}"""u8.ToArray();
        var transport = new TransportMessage(headers, json);

        // when
        var message = await _serializer.DeserializeAsync(transport, typeof(TestPayload), AbortToken);

        // then
        message.Headers.Should().BeSameAs(headers);
        message.Value.Should().NotBeNull();
        var payload = message.Value.Should().BeOfType<TestPayload>().Which;
        payload.Name.Should().Be("Deserialized");
        payload.Value.Should().Be(99);
    }

    [Fact]
    public async Task should_handle_null_message_value()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { { "headless-msg-id", "789" } };
        var message = new Message(headers, value: null);

        // when
        var transport = await _serializer.SerializeToTransportMessageAsync(message, AbortToken);

        // then
        transport.Headers.Should().BeSameAs(headers);
        transport.Body.Length.Should().Be(0);
    }

    [Fact]
    public async Task should_handle_empty_body_on_deserialize()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { { "headless-msg-id", "empty" } };
        var transport = new TransportMessage(headers, ReadOnlyMemory<byte>.Empty);

        // when
        var message = await _serializer.DeserializeAsync(transport, typeof(TestPayload), AbortToken);

        // then
        message.Headers.Should().BeSameAs(headers);
        message.Value.Should().BeNull();
    }

    [Fact]
    public async Task should_handle_null_value_type_on_deserialize()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal);
        var json = """{"Name":"Test"}"""u8.ToArray();
        var transport = new TransportMessage(headers, json);

        // when
        var message = await _serializer.DeserializeAsync(transport, valueType: null, cancellationToken: AbortToken);

        // then
        message.Value.Should().BeNull();
    }

    [Fact]
    public async Task should_preserve_message_headers()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            { "headless-msg-id", "preserve-test" },
            { "headless-msg-name", "test.topic" },
            { "headless-corr-id", "correlation-123" },
            { "custom-header", "custom-value" },
        };
        var message = new Message(headers, new TestPayload { Name = "RoundTrip" });

        // when - serialize then deserialize
        var transport = await _serializer.SerializeToTransportMessageAsync(message, AbortToken);
        var deserializedMessage = await _serializer.DeserializeAsync(transport, typeof(TestPayload), AbortToken);

        // then - headers should be preserved
        deserializedMessage.Headers.Should().ContainKey("headless-msg-id").WhoseValue.Should().Be("preserve-test");
        deserializedMessage.Headers.Should().ContainKey("headless-msg-name").WhoseValue.Should().Be("test.topic");
        deserializedMessage.Headers.Should().ContainKey("headless-corr-id").WhoseValue.Should().Be("correlation-123");
        deserializedMessage.Headers.Should().ContainKey("custom-header").WhoseValue.Should().Be("custom-value");
    }

    [Fact]
    public async Task should_honor_configured_json_options_for_transport_payload()
    {
        // given
        var options = new MessagingOptions();
        options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        var serializer = new JsonUtf8Serializer(Options.Create(options));
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { { "headless-msg-id", "json-options" } };
        var payload = new CompatibilityPayload { PublicApiName = "wire-contract", RetryCount = 3 };

        // when
        var transport = await serializer.SerializeToTransportMessageAsync(new Message(headers, payload), AbortToken);
        var json = Encoding.UTF8.GetString(transport.Body.Span);
        var inbound = new TransportMessage(headers, """{"public_api_name":"from-wire","retry_count":4}"""u8.ToArray());
        var deserialized = await serializer.DeserializeAsync(inbound, typeof(CompatibilityPayload), AbortToken);

        // then
        json.Should().Contain("\"public_api_name\"").And.Contain("\"retry_count\"");
        json.Should().NotContain("PublicApiName").And.NotContain("RetryCount");

        var result = deserialized.Value.Should().BeOfType<CompatibilityPayload>().Which;
        result.PublicApiName.Should().Be("from-wire");
        result.RetryCount.Should().Be(4);
    }

    [Fact]
    public void should_serialize_message_to_string()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { { "headless-msg-id", "string-test" } };
        var message = new Message(headers, new TestPayload { Name = "StringSerialize" });

        // when
        var json = _serializer.Serialize(message);

        // then
        json.Should().NotBeNullOrEmpty();
        var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("Headers").GetProperty("headless-msg-id").GetString().Should().Be("string-test");
    }

    [Fact]
    public void should_deserialize_message_from_string()
    {
        // given
        const string json = """
            {
                "Headers": { "headless-msg-id": "from-string" },
                "Value": { "Name": "FromString", "Value": 123 }
            }
            """;

        // when
        var message = _serializer.Deserialize(json);

        // then
        message.Should().NotBeNull();
        message!.Headers["headless-msg-id"].Should().Be("from-string");
        _serializer.IsJsonType(message.Value!).Should().BeTrue();
    }

    [Fact]
    public void should_deserialize_json_element()
    {
        // given
        const string json = """{"Name":"FromElement","Value":456}""";
        var doc = JsonDocument.Parse(json);
        var element = doc.RootElement.Clone();

        // when
        var result = _serializer.Deserialize(element, typeof(TestPayload));

        // then
        result.Should().NotBeNull();
        var payload = result.Should().BeOfType<TestPayload>().Which;
        payload.Name.Should().Be("FromElement");
        payload.Value.Should().Be(456);
    }

    [Fact]
    public void should_throw_for_non_json_element()
    {
        // given
        var notJsonElement = new { Name = "Test" };

        // when
        var act = () => _serializer.Deserialize(notJsonElement, typeof(TestPayload));

        // then
        act.Should().Throw<NotSupportedException>().WithMessage("*JsonElement*");
    }

    [Fact]
    public void should_identify_json_type()
    {
        // given
        const string json = """{"Name":"Test"}""";
        var doc = JsonDocument.Parse(json);
        var element = doc.RootElement.Clone();

        // when/then
        _serializer.IsJsonType(element).Should().BeTrue();
        _serializer.IsJsonType(new { Name = "Test" }).Should().BeFalse();
        _serializer.IsJsonType("string").Should().BeFalse();
        _serializer.IsJsonType(123).Should().BeFalse();
    }

    [Fact]
    public async Task should_handle_complex_nested_object()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal);
        var complexPayload = new ComplexPayload
        {
            Id = Guid.NewGuid(),
            Created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Nested = new NestedPayload { Items = ["a", "b", "c"] },
        };
        var message = new Message(headers, complexPayload);

        // when
        var transport = await _serializer.SerializeToTransportMessageAsync(message, AbortToken);
        var deserialized = await _serializer.DeserializeAsync(transport, typeof(ComplexPayload), AbortToken);

        // then
        deserialized.Value.Should().NotBeNull();
        var result = deserialized.Value.Should().BeOfType<ComplexPayload>().Which;
        result.Id.Should().Be(complexPayload.Id);
        result.Nested.Should().NotBeNull();
        result.Nested!.Items.Should().Equal("a", "b", "c");
    }

    [Fact]
    public async Task should_throw_when_serializing_null_message()
    {
        // given
        Message? message = null;

        // when
        var act = async () => await _serializer.SerializeToTransportMessageAsync(message!);

        // then
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_tolerate_unknown_fields_in_payload_body()
    {
        // given - a producer on a newer schema version adds a field this consumer does not know yet
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { { "headless-msg-id", "fwd-compat" } };
        var json = """{"Name":"Compat","Value":7,"FieldAddedInV2":{"nested":true}}"""u8.ToArray();
        var transport = new TransportMessage(headers, json);

        // when
        var message = await _serializer.DeserializeAsync(transport, typeof(TestPayload), AbortToken);

        // then - unknown members must be skipped, not rejected (rolling-deploy wire compatibility)
        var payload = message.Value.Should().BeOfType<TestPayload>().Which;
        payload.Name.Should().Be("Compat");
        payload.Value.Should().Be(7);
    }

    [Fact]
    public void should_tolerate_unknown_fields_in_message_envelope()
    {
        // given - an envelope from a newer producer carrying an extra top-level member
        const string json = """
            {
                "Headers": { "headless-msg-id": "envelope-compat" },
                "Value": { "Name": "FromWire", "Value": 5 },
                "FieldAddedInV2": 123
            }
            """;

        // when
        var message = _serializer.Deserialize(json);

        // then
        message.Should().NotBeNull();
        message!.Headers["headless-msg-id"].Should().Be("envelope-compat");
        message.Value.Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_store_the_same_envelope_as_a_full_serialization_when_reusing_the_transport_body(
        bool camelCase
    )
    {
        // given
        var options = new MessagingOptions();
        if (camelCase)
        {
            options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            options.JsonSerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
        }

        var serializer = new JsonUtf8Serializer(Options.Create(options));
        var message = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["headless-msg-id"] = "reuse",
                ["Optional"] = null,
            },
            new TestPayload { Name = "Reused", Value = 7 }
        );
        var transport = await serializer.SerializeToTransportMessageAsync(message, AbortToken);

        // when
        var content = serializer.Serialize(message, transport.Body);

        // then
        content.Should().Be(serializer.Serialize(message));
        var stored = serializer.Deserialize(content)!;
        stored.Headers["headless-msg-id"].Should().Be("reuse");
        var payload = serializer.Deserialize(stored.Value!, typeof(TestPayload)).Should().BeOfType<TestPayload>().Which;
        payload.Name.Should().Be("Reused");
        payload.Value.Should().Be(7);
    }

    [Fact]
    public async Task should_embed_the_received_body_as_it_is_when_the_value_was_deserialized_from_it()
    {
        // given - the producer wrote a member the consumer's type does not bind
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { ["headless-msg-id"] = "received" };
        var body = """{ "Name": "Wire", "Value": 3, "Extra": [1, 2] }"""u8.ToArray();
        var received = await _serializer.DeserializeAsync(
            new TransportMessage(headers, body),
            typeof(TestPayload),
            AbortToken
        );

        // when
        var content = _serializer.Serialize(received, body);

        // then
        var stored = _serializer.Deserialize(content)!;
        stored.Headers["headless-msg-id"].Should().Be("received");
        stored.Value.Should().BeOfType<JsonElement>().Which.GetRawText().Should().Be(Encoding.UTF8.GetString(body));
        var payload = _serializer
            .Deserialize(stored.Value!, typeof(TestPayload))
            .Should()
            .BeOfType<TestPayload>()
            .Which;
        payload.Name.Should().Be("Wire");
        payload.Value.Should().Be(3);
    }

    [Fact]
    public void should_serialize_the_value_when_the_body_is_not_one_strict_json_value()
    {
        // given - options that tolerate comments read such a body, but the stored envelope must stay strict JSON
        var options = new MessagingOptions();
        options.JsonSerializerOptions.ReadCommentHandling = JsonCommentHandling.Skip;
        var serializer = new JsonUtf8Serializer(Options.Create(options));
        var message = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["headless-msg-id"] = "commented" },
            new TestPayload { Name = "Commented", Value = 1 }
        );

        // when
        var content = serializer.Serialize(message, """{"Name":"Commented","Value":1} // note"""u8.ToArray());

        // then
        content.Should().Be(serializer.Serialize(message));
    }

    [Fact]
    public void should_serialize_the_envelope_when_there_is_no_value_or_no_body()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { ["headless-msg-id"] = "empty" };
        var withoutValue = new Message(headers, value: null);
        var withoutBody = new Message(headers, new TestPayload { Name = "NoBody", Value = 2 });

        // when / then
        _serializer.Serialize(withoutValue, "{}"u8.ToArray()).Should().Be(_serializer.Serialize(withoutValue));
        _serializer.Serialize(withoutBody, ReadOnlyMemory<byte>.Empty).Should().Be(_serializer.Serialize(withoutBody));
    }

    [Fact]
    public async Task should_serialize_the_value_when_the_type_resolver_cannot_describe_the_embedded_body()
    {
        // given - a resolver, such as a source-generated context, that knows only the consumer's own types
        var options = new MessagingOptions();
        options.JsonSerializerOptions.TypeInfoResolver = new HidingResolver(
            new DefaultJsonTypeInfoResolver(),
            typeof(JsonUtf8Serializer.SerializedJsonValue)
        );
        var serializer = new JsonUtf8Serializer(Options.Create(options));
        var message = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["headless-msg-id"] = "resolver" },
            new TestPayload { Name = "Resolver", Value = 4 }
        );
        var transport = await serializer.SerializeToTransportMessageAsync(message, AbortToken);

        // when
        var content = serializer.Serialize(message, transport.Body);

        // then
        content.Should().Be(serializer.Serialize(message));
    }

    [Fact]
    public async Task should_keep_the_type_discriminator_of_a_polymorphic_payload_in_the_body_and_the_stored_envelope()
    {
        // given — a payload whose declared contract is an abstract base, as a polymorphic publish or reply carries it
        var message = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["headless-msg-id"] = "polymorphic" },
            new StockShort(3)
        );

        // when — the transport body, the stored envelope that reuses it, and the full re-serialization a retry writes
        var transport = await _serializer.SerializeToTransportMessageAsync(message, AbortToken);
        var reused = _serializer.Serialize(message, transport.Body);
        var refreshed = _serializer.Serialize(message);

        // then — every form reads back as the subtype through the base contract
        var read = await _serializer.DeserializeAsync(transport, typeof(StockReservation), AbortToken);
        read.Value.Should().Be(new StockShort(3));
        foreach (var content in new[] { reused, refreshed })
        {
            var stored = _serializer.Deserialize(content)!;
            _serializer.Deserialize(stored.Value!, typeof(StockReservation)).Should().Be(new StockShort(3));
        }
    }

    [Fact]
    public async Task should_read_a_listed_subtype_back_under_its_own_contract_despite_its_discriminator()
    {
        // given — a subtype published as its own contract, so its consumer reads the concrete type
        var message = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["headless-msg-id"] = "concrete" },
            new StockShort(3)
        );

        // when
        var transport = await _serializer.SerializeToTransportMessageAsync(message, AbortToken);

        // then — the body still names the subtype, and a reader of the subtype skips that member
        Encoding.UTF8.GetString(transport.Body.Span).Should().StartWith("""{"$type":"short",""");
        var read = await _serializer.DeserializeAsync(transport, typeof(StockShort), AbortToken);
        read.Value.Should().Be(new StockShort(3));
    }

    [Fact]
    public async Task should_refuse_a_payload_whose_polymorphic_base_does_not_list_its_type()
    {
        // given — no reader of the base could name this subtype
        var message = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["headless-msg-id"] = "unlisted" },
            new StockOnHold("audit")
        );

        // when
        var act = async () => await _serializer.SerializeToTransportMessageAsync(message, AbortToken);

        // then
        await act.Should().ThrowAsync<NotSupportedException>();
    }

    [JsonDerivedType(typeof(StockReserved), "reserved")]
    [JsonDerivedType(typeof(StockShort), "short")]
    private abstract record StockReservation;

    private sealed record StockOnHold(string Reason) : StockReservation;

    private sealed record StockReserved(Guid ReservationId) : StockReservation;

    private sealed record StockShort(int Available) : StockReservation;

    private sealed class HidingResolver(IJsonTypeInfoResolver inner, Type hidden) : IJsonTypeInfoResolver
    {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            return type == hidden ? null : inner.GetTypeInfo(type, options);
        }
    }

    private sealed class TestPayload
    {
        public string? Name { get; init; }
        public int Value { get; init; }
    }

    private sealed class ComplexPayload
    {
        public Guid Id { get; init; }
        public DateTime Created { get; init; }
        public NestedPayload? Nested { get; init; }
    }

    private sealed class NestedPayload
    {
        public List<string> Items { get; init; } = [];
    }

    private sealed class CompatibilityPayload
    {
        public string? PublicApiName { get; init; }
        public int RetryCount { get; init; }
    }
}
