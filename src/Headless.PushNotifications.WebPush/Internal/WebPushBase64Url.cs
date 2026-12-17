// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Buffers.Text;

namespace Headless.PushNotifications.WebPush.Internal;

/// <summary>Decodes base64url strings used by VAPID keys and browser push subscriptions.</summary>
internal static class WebPushBase64Url
{
    /// <summary>
    /// Decodes a base64url string (with optional trailing <c>=</c> padding) into raw bytes.
    /// Rejects standard base64 <c>+</c>/<c>/</c> characters, whitespace, and malformed padding.
    /// </summary>
    public static bool TryDecode(string? encoded, out byte[] bytes)
    {
        if (string.IsNullOrEmpty(encoded))
        {
            bytes = [];

            return false;
        }

        // Browsers emit unpadded base64url (RFC 7515 / RFC 8291), while some tools include '=' padding.
        // Strip at most two valid trailing '=' padding characters after verifying no whitespace or non-base64url chars.
        var span = encoded.AsSpan();
        var padCount = 0;

        while (padCount < span.Length && span[span.Length - 1 - padCount] == '=')
        {
            padCount++;
        }

        if (padCount > 2)
        {
            bytes = [];

            return false;
        }

        if (padCount > 0 && span.Length % 4 != 0)
        {
            bytes = [];

            return false;
        }

        var unpadded = span[..(span.Length - padCount)];

        if (unpadded.IsEmpty || unpadded.Length % 4 == 1)
        {
            bytes = [];

            return false;
        }

        // Base64Url.DecodeFromChars ignores whitespace; enforce strict RFC 4648 §5 base64url alphabet.
        foreach (var ch in unpadded)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_')
            {
                bytes = [];

                return false;
            }
        }

        var maxLength = Base64Url.GetMaxDecodedLength(unpadded.Length);
        var buffer = new byte[maxLength];

        var status = Base64Url.DecodeFromChars(unpadded, buffer, out var charsConsumed, out var bytesWritten);

        if (status != OperationStatus.Done || charsConsumed != unpadded.Length)
        {
            bytes = [];

            return false;
        }

        bytes = bytesWritten == buffer.Length ? buffer : buffer[..bytesWritten];

        return true;
    }

    public static string Encode(ReadOnlySpan<byte> bytes)
    {
        return Base64Url.EncodeToString(bytes);
    }
}
