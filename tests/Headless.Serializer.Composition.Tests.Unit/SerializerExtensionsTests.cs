// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using Headless.Serializer;

namespace Tests;

public sealed class SerializerExtensionsTests
{
    private readonly ISerializer _serializer = Substitute.For<ISerializer>();
    private readonly ITextSerializer _textSerializer = Substitute.For<ITextSerializer>();

    [Fact]
    public void should_serialize_to_bytes()
    {
        // given
        var obj = new TestClass { Name = "Test", Value = 42 };
        _serializer
            .When(s => s.Serialize(Arg.Any<TestClass>(), Arg.Any<IBufferWriter<byte>>()))
            .Do(c => c.Arg<IBufferWriter<byte>>().Write("{\"name\":\"Test\",\"value\":42}"u8));

        // when
        var result = _serializer.SerializeToBytes(obj);

        // then
        result.Should().NotBeNull();
        Encoding.UTF8.GetString(result!).Should().Be("{\"name\":\"Test\",\"value\":42}");
    }

    [Fact]
    public void should_serialize_to_bytes_return_null_when_value_is_null()
    {
        // when
        var result = _serializer.SerializeToBytes<TestClass>(null);

        // then
        result.Should().BeNull();
        _serializer.DidNotReceive().Serialize(Arg.Any<TestClass>(), Arg.Any<IBufferWriter<byte>>());
    }

    [Fact]
    public void should_serialize_to_string_for_text_serializer()
    {
        // given
        var obj = new TestClass { Name = "Test", Value = 42 };
        _textSerializer
            .When(s => s.Serialize(Arg.Any<TestClass>(), Arg.Any<IBufferWriter<byte>>()))
            .Do(c => c.Arg<IBufferWriter<byte>>().Write("{\"name\":\"Test\",\"value\":42}"u8));

        // when
        var result = _textSerializer.SerializeToString(obj);

        // then
        result.Should().NotBeNull();
        result.Should().Be("{\"name\":\"Test\",\"value\":42}");
    }

    [Fact]
    public void should_serialize_to_string_return_null_when_value_is_null()
    {
        // when
        var result = _textSerializer.SerializeToString<TestClass>(null);

        // then
        result.Should().BeNull();
    }

    [Fact]
    public void should_serialize_to_string_as_base64_for_binary_serializer()
    {
        // given
        var obj = new TestClass { Name = "Test", Value = 42 };
        byte[] binaryBytes = [0x01, 0x02, 0x03, 0x04];
        _serializer
            .When(s => s.Serialize(Arg.Any<TestClass>(), Arg.Any<IBufferWriter<byte>>()))
            .Do(c => c.Arg<IBufferWriter<byte>>().Write(binaryBytes));

        // when
        var result = _serializer.SerializeToString(obj);

        // then
        result.Should().NotBeNull();
        result.Should().Be(Convert.ToBase64String(binaryBytes));
    }

    [Fact]
    public void should_deserialize_from_string_for_text_serializer()
    {
        // given
        const string json = "{\"name\":\"Test\",\"value\":42}";
        var expected = new TestClass { Name = "Test", Value = 42 };
        _textSerializer.Deserialize<TestClass>(Arg.Any<ReadOnlyMemory<byte>>()).Returns(expected);

        // when
        var result = _textSerializer.Deserialize<TestClass>(json);

        // then
        result.Should().NotBeNull();
        result!.Name.Should().Be("Test");
        result.Value.Should().Be(42);
    }

    [Fact]
    public void should_deserialize_from_string_with_base64_for_binary_serializer()
    {
        // given
        var binaryBytes = new byte[] { 0x01, 0x02, 0x03, 0x04 };
        var base64 = Convert.ToBase64String(binaryBytes);
        var expected = new TestClass { Name = "Test", Value = 42 };
        _serializer.Deserialize<TestClass>(Arg.Any<ReadOnlyMemory<byte>>()).Returns(expected);

        // when
        var result = _serializer.Deserialize<TestClass>(base64);

        // then
        result.Should().NotBeNull();
        result!.Name.Should().Be("Test");
    }

    [Fact]
    public void should_deserialize_from_null_string_returns_default_without_touching_serializer()
    {
        // when
        var result = _serializer.Deserialize<TestClass>((string?)null);

        // then — a null payload short-circuits to default; the serializer is never invoked.
        result.Should().BeNull();
        _serializer.DidNotReceive().Deserialize<TestClass>(Arg.Any<ReadOnlyMemory<byte>>());
    }

    [Fact]
    public void should_pass_empty_sequence_when_memory_stream_is_positioned_past_length()
    {
        // given
        var recording = new RecordingSerializer();
        using var stream = new MemoryStream();
        stream.Write("{\"name\":\"Test\",\"value\":42}"u8);
        stream.TryGetBuffer(out _).Should().BeTrue();
        var pastEnd = stream.Length + 10;
        stream.Position = pastEnd;

        // when
        var genericResult = recording.Deserialize<TestClass>(stream);
        var genericBytes = recording.LastBytes;
#pragma warning disable CA2263 // Explicitly exercises the non-generic Type overload
        var typedResult = recording.Deserialize(stream, typeof(TestClass));
#pragma warning restore CA2263
        var typedBytes = recording.LastBytes;

        // then
        genericResult.Should().BeNull();
        genericBytes.Should().BeEmpty();
        typedResult.Should().BeNull();
        typedBytes.Should().BeEmpty();
        stream.Position.Should().Be(pastEnd);
    }

    [Fact]
    public void should_read_remaining_bytes_from_current_memory_stream_position()
    {
        // given
        var recording = new RecordingSerializer();
        using var stream = new MemoryStream();
        stream.Write("prefix{\"name\":\"Test\",\"value\":42}"u8);
        stream.TryGetBuffer(out _).Should().BeTrue();
        stream.Position = "prefix".Length;

        // when
        _ = recording.Deserialize<TestClass>(stream);

        // then
        Encoding.UTF8.GetString(recording.LastBytes).Should().Be("{\"name\":\"Test\",\"value\":42}");
        stream.Position.Should().Be(stream.Length);
    }

    private sealed class RecordingSerializer : ISerializer
    {
        public byte[] LastBytes { get; private set; } = [];

        public void Serialize<T>(T value, IBufferWriter<byte> output) => throw new NotSupportedException();

        public void Serialize(object? value, IBufferWriter<byte> output) => throw new NotSupportedException();

        public T? Deserialize<T>(ReadOnlyMemory<byte> data)
        {
            LastBytes = data.ToArray();
            return default;
        }

        public T? Deserialize<T>(in ReadOnlySequence<byte> data)
        {
            LastBytes = data.ToArray();
            return default;
        }

        public object? Deserialize(ReadOnlyMemory<byte> data, Type type)
        {
            LastBytes = data.ToArray();
            return null;
        }

        public object? Deserialize(in ReadOnlySequence<byte> data, Type type)
        {
            LastBytes = data.ToArray();
            return null;
        }
    }

    private sealed class TestClass
    {
        public required string Name { get; init; }

        public required int Value { get; init; }
    }
}
