// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Serializer.Converters;

/// <summary>
/// Converts <see cref="DateTimeOffset"/> to and from Unix epoch seconds represented as a JSON number
/// or a numeric string. Fractional seconds are not preserved.
/// </summary>
public sealed class UnixTimeJsonConverter : JsonConverter<DateTimeOffset>
{
    private static readonly long _MinUnixTimeSeconds = DateTimeOffset.MinValue.ToUnixTimeSeconds();
    private static readonly long _MaxUnixTimeSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        long unixTime;

        if (reader.TokenType is JsonTokenType.Number)
        {
            if (!reader.TryGetInt64(out unixTime))
            {
                throw new JsonException("Invalid Unix timestamp.");
            }
        }
        else if (reader.TokenType is JsonTokenType.String)
        {
            if (!long.TryParse(reader.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out unixTime))
            {
                throw new JsonException("Invalid Unix timestamp.");
            }
        }
        else
        {
            throw new JsonException("Expected a number or numeric string for Unix timestamp.");
        }

        if (unixTime < _MinUnixTimeSeconds || unixTime > _MaxUnixTimeSeconds)
        {
            throw new JsonException("Unix timestamp is out of range.");
        }

        return DateTimeOffset.FromUnixTimeSeconds(unixTime);
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value.ToUnixTimeSeconds());
    }
}
