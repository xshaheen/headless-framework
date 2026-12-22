// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Serializer.Converters;

[RequiresDynamicCode("Closes a converter over the enum at run time.")]
internal sealed class NamedEnumJsonFactory(EnumNaming naming) : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter)
            Activator.CreateInstance(
                typeof(NamedEnumJsonConverter<>).MakeGenericType(typeToConvert),
                naming.For(typeToConvert),
                options
            )!;
}

internal interface INamedEnumJsonConverter
{
    EnumNames Names { get; }
}

internal sealed class NamedEnumJsonConverter<TEnum> : JsonConverter<TEnum>, INamedEnumJsonConverter
    where TEnum : struct, Enum
{
    private readonly Dictionary<TEnum, JsonEncodedText> _encoded = [];

    public NamedEnumJsonConverter(EnumNames names, JsonSerializerOptions options)
    {
        Names = names;
        // The encoder belongs to these options. Only declared values have a bounded key space.
        foreach (var value in Enum.GetValues<TEnum>())
        {
            _encoded.TryAdd(value, JsonEncodedText.Encode(names.GetName(value)!, options.Encoder));
        }
    }

    public EnumNames Names { get; }

    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String ? _Parse(ref reader) : throw new JsonException();

    public override TEnum ReadAsPropertyName(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    ) => _Parse(ref reader);

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        if (_encoded.TryGetValue(value, out var text))
        {
            writer.WriteStringValue(text);
            return;
        }

        writer.WriteStringValue(Names.GetName(value) ?? throw new JsonException());
    }

    public override void WriteAsPropertyName(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
        writer.WritePropertyName(Names.GetName(value) ?? throw new JsonException());

    private TEnum _Parse(ref Utf8JsonReader reader)
    {
        Span<char> buffer = stackalloc char[128];
        ReadOnlySpan<char> text =
            (reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length) <= buffer.Length
                ? buffer[..reader.CopyString(buffer)]
                : reader.GetString().AsSpan();
        return Names.TryParse<TEnum>(text, out var value) ? value : throw new JsonException();
    }
}
