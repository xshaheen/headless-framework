// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Mvc;

namespace Headless.Api;

public static class ControllerBaseExtensions
{
    /// <summary>
    /// Returns the appropriate action result for an unauthorized access attempt based on authentication state.
    /// Returns 403 Forbidden when the user is authenticated; returns 401 Unauthorized (challenge) when the user is not authenticated.
    /// </summary>
    /// <param name="controller">The controller handling the request.</param>
    /// <returns>A <see cref="ForbidResult"/> when the user is authenticated, or a <see cref="ChallengeResult"/> when not.</returns>
    public static ActionResult ChallengeOrForbid(this ControllerBase controller)
    {
        return _IsAuthenticated(controller.User) ? controller.Forbid() : controller.Challenge();
    }

    /// <summary>
    /// Returns the appropriate action result for an unauthorized access attempt, targeting the specified authentication schemes.
    /// Returns 403 Forbidden when the user is authenticated; returns 401 Unauthorized (challenge) when the user is not authenticated.
    /// </summary>
    /// <param name="controller">The controller handling the request.</param>
    /// <param name="authenticationSchemes">The authentication schemes to use for the challenge or forbid result.</param>
    /// <returns>A <see cref="ForbidResult"/> when the user is authenticated, or a <see cref="ChallengeResult"/> scoped to <paramref name="authenticationSchemes"/> when not.</returns>
    public static ActionResult ChallengeOrForbid(this ControllerBase controller, params string[] authenticationSchemes)
    {
        return _IsAuthenticated(controller.User)
            ? controller.Forbid(authenticationSchemes)
            : controller.Challenge(authenticationSchemes);
    }

    private static bool _IsAuthenticated(System.Security.Claims.ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return false;
        }

        foreach (var identity in principal.Identities)
        {
            if (identity.IsAuthenticated)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Creates a <see cref="LocalRedirectResult"/> that redirects to the specified local URL,
    /// optionally escaping the URL to a safe URI-component form.
    /// </summary>
    /// <param name="controller">The controller handling the request.</param>
    /// <param name="localUrl">The local URL to redirect to.</param>
    /// <param name="escapeUrl">When <see langword="true"/>, <paramref name="localUrl"/> is converted to URI-component form before redirecting.</param>
    /// <returns>A <see cref="LocalRedirectResult"/> targeting <paramref name="localUrl"/>.</returns>
    public static ActionResult LocalRedirect(this ControllerBase controller, string localUrl, bool escapeUrl)
    {
        if (!escapeUrl)
        {
            return controller.LocalRedirect(localUrl);
        }

        return controller.LocalRedirect(_EscapeRedirectUrl(localUrl));
    }

    /// <summary>
    /// Creates a <see cref="RedirectResult"/> that redirects to the specified URL,
    /// optionally escaping the URL to a safe URI-component form.
    /// </summary>
    /// <param name="controller">The controller handling the request.</param>
    /// <param name="url">The URL to redirect to.</param>
    /// <param name="escapeUrl">When <see langword="true"/>, <paramref name="url"/> is converted to URI-component form before redirecting.</param>
    /// <returns>A <see cref="RedirectResult"/> targeting <paramref name="url"/>.</returns>
    public static ActionResult Redirect(this ControllerBase controller, string url, bool escapeUrl)
    {
        if (!escapeUrl)
        {
            return controller.Redirect(url);
        }

        return controller.Redirect(_EscapeRedirectUrl(url));
    }

    private static string _EscapeRedirectUrl(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return url;
        }

        if (
            !url.StartsWith("//", StringComparison.Ordinal)
            && Uri.TryCreate(url, UriKind.RelativeOrAbsolute, out var uri)
            && uri.IsAbsoluteUri
            && (!uri.IsFile || url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        )
        {
            return uri.GetComponents(UriComponents.SerializationInfoString, UriFormat.UriEscaped);
        }

        return _EscapeRelativeUrl(url);
    }

    // Percent-encodes characters outside the RFC 3986 URI reference set while preserving valid %XX triplets so
    // already-escaped local/relative URLs and ASP.NET Core ~/ prefixes stay intact without double-escaping.
    private static string _EscapeRelativeUrl(string url)
    {
        StringBuilder? builder = null;
        Span<byte> utf8Buffer = stackalloc byte[4];
        var index = 0;

        while (index < url.Length)
        {
            var ch = url[index];

            if (
                ch == '%'
                && index + 2 < url.Length
                && _IsAsciiHexDigit(url[index + 1])
                && _IsAsciiHexDigit(url[index + 2])
            )
            {
                builder?.Append(url, index, 3);
                index += 3;
                continue;
            }

            if (_IsRfc3986UriChar(ch))
            {
                builder?.Append(ch);
                index++;
                continue;
            }

            if (builder is null)
            {
                builder = new StringBuilder(url.Length + 16);
                builder.Append(url, 0, index);
            }

            if (
                Rune.DecodeFromUtf16(url.AsSpan(index), out var rune, out var charsConsumed)
                == System.Buffers.OperationStatus.Done
            )
            {
                var written = rune.EncodeToUtf8(utf8Buffer);
                _AppendPercentEncoded(builder, utf8Buffer[..written]);
                index += charsConsumed;
            }
            else
            {
                var written = Rune.ReplacementChar.EncodeToUtf8(utf8Buffer);
                _AppendPercentEncoded(builder, utf8Buffer[..written]);
                index++;
            }
        }

        return builder is null ? url : builder.ToString();
    }

    private static bool _IsAsciiHexDigit(char ch) => char.IsAsciiHexDigit(ch);

    private static bool _IsRfc3986UriChar(char ch) =>
        char.IsAsciiLetterOrDigit(ch)
        || ch
            is '-'
                or '.'
                or '_'
                or '~'
                or ':'
                or '/'
                or '?'
                or '#'
                or '['
                or ']'
                or '@'
                or '!'
                or '$'
                or '&'
                or '\''
                or '('
                or ')'
                or '*'
                or '+'
                or ','
                or ';'
                or '=';

    private static void _AppendPercentEncoded(StringBuilder builder, ReadOnlySpan<byte> bytes)
    {
        const string hex = "0123456789ABCDEF";

        foreach (var b in bytes)
        {
            builder.Append('%');
            builder.Append(hex[b >> 4]);
            builder.Append(hex[b & 0xF]);
        }
    }
}
