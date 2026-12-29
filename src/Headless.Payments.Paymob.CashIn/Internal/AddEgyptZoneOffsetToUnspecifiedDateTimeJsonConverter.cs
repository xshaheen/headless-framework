// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Payments.Paymob.CashIn.Internal;

internal sealed class AddEgyptZoneOffsetToUnspecifiedDateTimeJsonConverter : JsonConverter<DateTimeOffset>
{
    public static readonly TimeZoneInfo EgyptTimeZone = TimezoneConstants.EgyptTimeZone;

    public static bool TryParse(string? value, out DateTimeOffset result)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            result = default;
            return false;
        }

        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dateTime))
        {
            result = default;
            return false;
        }

        if (dateTime.Kind is DateTimeKind.Unspecified)
        {
            try
            {
                result = new DateTimeOffset(dateTime, EgyptTimeZone.GetUtcOffset(dateTime));
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                result = default;
                return false;
            }
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out result);
    }

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType is not JsonTokenType.String)
        {
            throw new JsonException($"Expected a string timestamp, got {reader.TokenType}.");
        }

        try
        {
            var dateTime = reader.GetDateTime();

            // If not have time zone offset, consider it cairo time.
            return dateTime.Kind is DateTimeKind.Unspecified
                ? new DateTimeOffset(dateTime, EgyptTimeZone.GetUtcOffset(dateTime))
                : reader.GetDateTimeOffset();
        }
        catch (Exception e) when (e is FormatException or ArgumentOutOfRangeException)
        {
            throw new JsonException("Timestamp is not a valid ISO-8601 Egypt or offset date-time.", e);
        }
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToOffset(TimeSpan.Zero));
    }
}
