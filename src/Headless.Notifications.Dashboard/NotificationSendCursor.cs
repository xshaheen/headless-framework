// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using Headless.Checks;

namespace Headless.Notifications;

/// <summary>
/// The opaque cursor of the notification-send list: <c>v1.</c> and the base64url JSON pair
/// <c>[createdAtUtcRoundtripIso, id]</c> of the last send on the previous page, as the inspector's keyset needs it.
/// </summary>
internal static class NotificationSendCursor
{
    private const string _Prefix = "v1.";

    public static string Encode(NotificationLedgerPosition position)
    {
        Argument.IsNotNull(position);

        var json = JsonSerializer.SerializeToUtf8Bytes(
            [
                position.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                position.Id.ToString("D"),
            ],
            NotificationsDashboardJsonContext.Default.StringArray
        );

        return _Prefix + Base64Url.EncodeToString(json);
    }

    /// <summary>Reads a cursor <see cref="Encode"/> wrote; any other text is not a cursor.</summary>
    public static bool TryDecode(string value, [NotNullWhen(true)] out NotificationLedgerPosition? position)
    {
        position = null;

        if (!value.StartsWith(_Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var json = Base64Url.DecodeFromChars(value.AsSpan(_Prefix.Length));
            var parts = JsonSerializer.Deserialize(json, NotificationsDashboardJsonContext.Default.StringArray);

            if (
                parts is not [{ Length: > 0 } createdAtText, { Length: > 0 } idText]
                || !_HasExplicitOffset(createdAtText)
                || !DateTimeOffset.TryParseExact(
                    createdAtText,
                    "O",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var createdAt
                )
                || !Guid.TryParseExact(idText, "D", out var id)
                || id == Guid.Empty
            )
            {
                return false;
            }

            position = new NotificationLedgerPosition { CreatedAt = createdAt, Id = id };

            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // "O" accepts an offset-less DateTime string and binds it to TimeZoneInfo.Local; require an explicit Z or ±HH:MM
    // offset so cursor decoding never depends on the host's local time zone.
    private static bool _HasExplicitOffset(string value)
    {
        if (value[^1] == 'Z')
        {
            return true;
        }

        return value.Length >= 6 && value[^6] is '+' or '-' && value[^3] == ':';
    }
}
