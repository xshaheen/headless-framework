// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Buffers.Text;

namespace Headless.PushNotifications.WebPush.Internal;

/// <summary>Decodes base64url (and optionally standard base64) strings used by VAPID keys and push subscriptions.</summary>
internal static class WebPushBase64Url
{
    /// <summary>
    /// Decodes a strict base64url string (with optional trailing <c>=</c> padding) into raw bytes.
    /// Rejects standard base64 <c>+</c>/<c>/</c> characters, whitespace, and malformed padding.
    /// </summary>
    public static bool TryDecode(string? encoded, out byte[] bytes)
    {
        return _TryDecodeCore(encoded, allowStandardBase64: false, out bytes);
    }

    /// <summary>
    /// Decodes a browser subscription key encoded as base64url or standard base64 (with optional trailing <c>=</c>
    /// padding). Rejects whitespace, malformed padding, and any character outside the base64/base64url alphabets.
    /// </summary>
    public static bool TryDecodeTolerant(string? encoded, out byte[] bytes)
    {
        return _TryDecodeCore(encoded, allowStandardBase64: true, out bytes);
    }

    private static bool _TryDecodeCore(string? encoded, bool allowStandardBase64, out byte[] bytes)
    {
        if (string.IsNullOrEmpty(encoded))
        {
            bytes = [];

            return false;
        }

        // Browsers emit unpadded base64url (RFC 7515 / RFC 8291), while some tools include '=' padding or
        // standard base64 '+'/'/' characters. Strip at most two valid trailing '=' padding characters.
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

        // Base64Url.DecodeFromChars ignores whitespace; enforce strict alphabet membership before decoding.
        var hasStandardChars = false;

        foreach (var ch in unpadded)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            {
                continue;
            }

            if (allowStandardBase64 && ch is '+' or '/')
            {
                hasStandardChars = true;

                continue;
            }

            bytes = [];

            return false;
        }

        ReadOnlySpan<char> normalized = unpadded;
        char[]? rented = null;

        if (hasStandardChars)
        {
            rented = ArrayPool<char>.Shared.Rent(unpadded.Length);
            var target = rented.AsSpan(0, unpadded.Length);

            for (var i = 0; i < unpadded.Length; i++)
            {
                target[i] = unpadded[i] switch
                {
                    '+' => '-',
                    '/' => '_',
                    var c => c,
                };
            }

            normalized = target;
        }

        try
        {
            var maxLength = Base64Url.GetMaxDecodedLength(normalized.Length);
            var buffer = new byte[maxLength];

            var status = Base64Url.DecodeFromChars(normalized, buffer, out var charsConsumed, out var bytesWritten);

            if (status != OperationStatus.Done || charsConsumed != normalized.Length)
            {
                bytes = [];

                return false;
            }

            bytes = bytesWritten == buffer.Length ? buffer : buffer[..bytesWritten];

            return true;
        }
        finally
        {
            if (rented is not null)
            {
                Array.Clear(rented, 0, unpadded.Length);
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    public static string Encode(ReadOnlySpan<byte> bytes)
    {
        return Base64Url.EncodeToString(bytes);
    }
}
