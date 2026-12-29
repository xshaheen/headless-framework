// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Payments.Paymob.CashIn.Internal;

/// <summary>
/// Reads a Paymob decimal amount that may arrive as a JSON number, numeric string, empty string, or <see langword="null"/>.
/// </summary>
internal sealed class NullableDecimalOrEmptyStringJsonConverter : JsonConverter<decimal?>
{
    public override decimal? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType is JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType is JsonTokenType.Number)
        {
            try
            {
                return reader.GetDecimal();
            }
            catch (FormatException e)
            {
                throw new JsonException("Decimal amount is out of range.", e);
            }
        }

        if (reader.TokenType is JsonTokenType.String)
        {
            var raw = reader.GetString();

            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }

            throw new JsonException($"Invalid decimal amount '{raw}'.");
        }

        throw new JsonException($"Expected a number, string, or null for a decimal amount, got {reader.TokenType}.");
    }

    public override void Write(Utf8JsonWriter writer, decimal? value, JsonSerializerOptions options)
    {
        if (value.HasValue)
        {
            writer.WriteNumberValue(value.Value);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}
