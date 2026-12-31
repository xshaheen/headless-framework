// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text.RegularExpressions;
using Headless.Emails;

namespace Headless.DevInbox.Dashboard.Internal;

/// <summary>
/// Rewrites the <c>cid:</c> image references of a captured email's HTML into <c>data:</c> URIs of its kept image
/// attachments, so the sandboxed preview, which loads only <c>data:</c> images, shows them.
/// </summary>
/// <remarks>
/// A reference matches an attachment's <see cref="CapturedEmailAttachment.ContentId"/> first (trimming optional
/// surrounding angle brackets and ignoring case). When no attachment matches by Content-ID, it falls back to kept
/// attachments without a Content-ID whose file name equals the reference or the part before an <c>@</c> (the common
/// <c>name@domain</c> form), ignoring case. Only kept raster images inline: an SVG would carry script into the
/// document. An unmatched reference stays as it is and shows as a missing image.
/// </remarks>
internal static partial class CidImageInliner
{
    /// <summary>
    /// The most characters of <c>data:</c> URIs one preview generates. One email that repeats a large image many times
    /// would otherwise build one full copy per reference; references past the budget stay unresolved.
    /// </summary>
    public const int MaxInlineLength = 4 * 1024 * 1024;

    public static string Inline(string html, IReadOnlyList<CapturedEmailAttachment> attachments)
    {
        if (!html.Contains("cid:", StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }

        var images = new Dictionary<string, InlineImage?>(StringComparer.OrdinalIgnoreCase);
        var uris = new Dictionary<CapturedEmailAttachment, string>(ReferenceEqualityComparer.Instance);
        var remaining = MaxInlineLength;

        return _CidReference.Replace(html, match =>
        {
            var token = match.Groups["token"].Value;

            if (!images.TryGetValue(token, out var image))
            {
                image = _Resolve(token, attachments);
                images[token] = image;
            }

            // The length is known before encoding, so a reference past the budget never allocates its copy.
            if (image is not { } kept || kept.UriLength > remaining)
            {
                return match.Value;
            }

            if (!uris.TryGetValue(kept.Attachment, out var uri))
            {
                uri = $"data:{kept.Type};base64,{Convert.ToBase64String(kept.Content.Span)}";
                uris[kept.Attachment] = uri;
            }

            remaining -= uri.Length;

            return match.Groups["prefix"].Value + uri;
        });
    }

    private static InlineImage? _Resolve(string rawToken, IReadOnlyList<CapturedEmailAttachment> attachments)
    {
        var token = _DecodeCidToken(rawToken);
        var normalizedToken = _NormalizeContentId(token);

        if (normalizedToken is not null)
        {
            foreach (var attachment in attachments)
            {
                if (
                    _NormalizeContentId(attachment.ContentId) is { } contentId
                    && string.Equals(contentId, normalizedToken, StringComparison.OrdinalIgnoreCase)
                )
                {
                    // A Content-ID match is authoritative: an omitted or non-raster match must not fall through to an
                    // unrelated attachment whose file name happens to equal the token.
                    return _TryCreateInlineImage(attachment);
                }
            }
        }

        var at = token.IndexOf('@', StringComparison.Ordinal);
        var name = at > 0 ? token[..at] : token;

        foreach (var attachment in attachments)
        {
            if (
                _NormalizeContentId(attachment.ContentId) is not null
                || (
                    !string.Equals(attachment.FileName, token, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(attachment.FileName, name, StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                continue;
            }

            if (_TryCreateInlineImage(attachment) is { } image)
            {
                return image;
            }
        }

        return null;
    }

    private static string _DecodeCidToken(string rawToken)
    {
        var decoded = WebUtility.HtmlDecode(rawToken);

        if (!decoded.Contains('%', StringComparison.Ordinal))
        {
            return decoded;
        }

        try
        {
            return Uri.UnescapeDataString(decoded);
        }
        catch (UriFormatException)
        {
            return decoded;
        }
    }

    private static InlineImage? _TryCreateInlineImage(CapturedEmailAttachment attachment)
    {
        if (attachment.Content is not { } content)
        {
            return null;
        }

        var type = EmailAttachmentTypes.Resolve(attachment);

        if (!EmailAttachmentTypes.IsInlineImage(type))
        {
            return null;
        }

        var uriLength = (long)"data:".Length + type.Length + ";base64,".Length + (((long)content.Length + 2) / 3 * 4);

        return new InlineImage(attachment, type, content, uriLength);
    }

    private static string? _NormalizeContentId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var span = value.AsSpan().Trim();

        if (span.Length >= 2 && span[0] == '<' && span[^1] == '>')
        {
            span = span[1..^1].Trim();
        }

        return span.IsEmpty ? null : span.ToString();
    }

    private readonly record struct InlineImage(
        CapturedEmailAttachment Attachment,
        string Type,
        ReadOnlyMemory<byte> Content,
        long UriLength
    );

    [GeneratedRegex(
        """(?<prefix>\bsrc\s*=\s*["']?|url\(\s*["']?)cid:(?<token>[^"'\s)>]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: Timeout.Infinite
    )]
    private static partial Regex _CidReference { get; }
}
