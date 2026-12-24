// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// AOT-safe <see cref="System.Text.Json"/> converter that serializes <see cref="LocalizedText"/> as a flat JSON object
/// (<c>{"ar":"...","en":"..."}</c>) with deterministic sorted culture keys, omits blank or null values on read, and
/// rejects duplicate or malformed culture keys.
/// </summary>
[PublicAPI]
public sealed class LocalizedTextJsonConverter : JsonConverter<LocalizedText>
{
    /// <inheritdoc/>
    public override LocalizedText? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return ReadCore(ref reader);
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, LocalizedText value, JsonSerializerOptions options)
    {
        value.WriteTo(writer);
    }

    internal static LocalizedText? ReadCore(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException($"Expected a JSON object for LocalizedText, found {reader.TokenType}.");
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return LocalizedText.FromNormalizedDictionary(map);
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException($"Expected a JSON property name for LocalizedText, found {reader.TokenType}.");
            }

            var rawKey = reader.GetString();

            if (!LocalizedText.TryNormalizeCultureKey(rawKey, out var normalizedKey))
            {
                throw new JsonException($"Invalid BCP-47 culture key '{rawKey}' in LocalizedText.");
            }

            if (!seen.Add(normalizedKey))
            {
                throw new JsonException($"Duplicate culture key '{normalizedKey}' in LocalizedText.");
            }

            if (!reader.Read())
            {
                throw new JsonException("Unexpected end of JSON while reading LocalizedText value.");
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.Null:
                    break;
                case JsonTokenType.String:
                    var text = reader.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        map[normalizedKey] = text;
                    }

                    break;
                default:
                    throw new JsonException(
                        $"Expected a string or null value for culture '{normalizedKey}' in LocalizedText, found {reader.TokenType}."
                    );
            }
        }

        throw new JsonException("Unexpected end of JSON while reading LocalizedText object.");
    }
}
