// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails;
using Microsoft.Net.Http.Headers;

namespace Headless.DevInbox.Dashboard.Internal;

/// <summary>The media type of a captured attachment, as the real MIME converter would send it.</summary>
internal static class EmailAttachmentTypes
{
    /// <summary>
    /// The attachment's captured content type when the caller gave one, else the type its file name implies, reduced
    /// to a validated lower-case media type without parameters. Malformed or wildcard values fall back to
    /// <see cref="EmailAttachmentContentType.Default"/>.
    /// </summary>
    public static string Resolve(CapturedEmailAttachment attachment)
    {
        var type = string.IsNullOrWhiteSpace(attachment.ContentType)
            ? string.IsNullOrEmpty(attachment.FileName)
                ? EmailAttachmentContentType.Default
                : EmailAttachmentContentType.Resolve(attachment.FileName)
            : attachment.ContentType;

        var separator = type.IndexOf(';', StringComparison.Ordinal);
        var media = (separator < 0 ? type : type[..separator]).Trim();

        if (
            media.Length == 0
            || !MediaTypeHeaderValue.TryParse(media, out var parsed)
            || parsed.MatchesAllTypes
            || parsed.MatchesAllSubTypes
            || parsed.MediaType.Value is not { Length: > 0 } validMediaType
        )
        {
            return EmailAttachmentContentType.Default;
        }

#pragma warning disable CA1308 // False positive: media types are case-insensitive, and the checks below compare the lower-case form.
        return validMediaType.ToLowerInvariant();
#pragma warning restore CA1308
    }

    /// <summary>
    /// Whether a preview may inline an attachment of <paramref name="mediaType"/> as a <c>data:</c> image: an
    /// explicit allowlist of safe raster media types only, excluding SVG and unvalidated types.
    /// </summary>
    public static bool IsInlineImage(string mediaType) =>
        mediaType
            is "image/png"
                or "image/jpeg"
                or "image/gif"
                or "image/webp"
                or "image/avif"
                or "image/bmp"
                or "image/apng"
                or "image/x-icon"
                or "image/vnd.microsoft.icon";

    /// <summary>
    /// The content type a download serves for <paramref name="mediaType"/>. A captured type is caller-supplied, so an
    /// HTML, XML, SVG, or script type is served as opaque bytes: opened in the browser, it would run in the dashboard's
    /// origin.
    /// </summary>
    public static string Served(string mediaType) =>
        mediaType.Contains("html", StringComparison.Ordinal)
        || mediaType.Contains("xml", StringComparison.Ordinal)
        || mediaType.Contains("svg", StringComparison.Ordinal)
        || mediaType.Contains("script", StringComparison.Ordinal)
        || string.Equals(mediaType, "text/xsl", StringComparison.Ordinal)
            ? EmailAttachmentContentType.Default
            : mediaType;
}
