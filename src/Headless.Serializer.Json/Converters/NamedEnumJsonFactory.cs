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

internal sealed class NamedEnumJsonConverter<TEnum>(EnumNames names, JsonSerializerOptions options)
    : JsonConverter<TEnum>,
        INamedEnumJsonConverter
    where TEnum : struct, Enum
{
    // The encoder belongs to these options. Only declared values have a bounded key space.
    private readonly JsonEncodedText[] _encoded =
    [
        .. names.CanonicalNames.Select(name => JsonEncodedText.Encode(name, options.Encoder)),
    ];

    public EnumNames Names { get; } = names;

    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String ? _Parse(ref reader) : throw new JsonException();

    public override TEnum ReadAsPropertyName(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    ) => _Parse(ref reader);

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        if (Names.IndexOf(value) is >= 0 and var index)
        {
            writer.WriteStringValue(_encoded[index]);
            return;
        }

        writer.WriteStringValue(Names.GetName(value) ?? throw new JsonException());
    }

    public override void WriteAsPropertyName(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
        writer.WritePropertyName(Names.GetName(value) ?? throw new JsonException());

    private TEnum _Parse(ref Utf8JsonReader reader)
    {
        if (
            !reader.HasValueSequence
            && !reader.ValueIsEscaped
            && Names.TryReadUtf8<TEnum>(reader.ValueSpan, out var declared)
        )
        {
            return declared;
        }

        Span<char> buffer = stackalloc char[128];
        ReadOnlySpan<char> text =
            (reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length) <= buffer.Length
                ? buffer[..reader.CopyString(buffer)]
                : reader.GetString().AsSpan();
        return Names.TryParse<TEnum>(text, out var value) ? value : throw new JsonException();
    }
}
