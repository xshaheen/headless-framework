// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Emails;

/// <summary>
/// Normalizes inline attachment Content-IDs across email providers.
/// </summary>
internal static class EmailAttachmentContentId
{
    /// <summary>
    /// Trims surrounding whitespace and optional RFC 2392 angle brackets (<c>&lt;logo&gt;</c> -&gt; <c>logo</c>)
    /// so every provider receives a consistent bare Content-ID.
    /// </summary>
    public static string? Normalize(string? contentId)
    {
        if (string.IsNullOrWhiteSpace(contentId))
        {
            return null;
        }

        var span = contentId.AsSpan().Trim();

        if (span.Length >= 2 && span[0] == '<' && span[^1] == '>')
        {
            span = span[1..^1].Trim();
        }

        return span.IsEmpty ? null : span.ToString();
    }
}
