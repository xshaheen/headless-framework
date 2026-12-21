// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using Headless.Checks;

namespace Headless.HtmlRendering.Internal;

/// <summary>
/// Validates developer- or tenant-supplied CSS, direction, alignment, pixel, and URI values before they are emitted
/// into HTML <c>&lt;style&gt;</c> elements, inline <c>style</c> attributes, or <c>href</c> attributes.
/// </summary>
internal static class HtmlRenderingGuards
{
    private static readonly SearchValues<char> _ForbiddenCssValueChars = SearchValues.Create([
        ';',
        '{',
        '}',
        '(',
        ')',
        '<',
        '>',
        '\r',
        '\n',
    ]);

    public static string ValidateCssValue(string value, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(value, paramName);

        if (
            value.AsSpan().ContainsAny(_ForbiddenCssValueChars)
            || value.Contains("url(", StringComparison.OrdinalIgnoreCase)
            || value.Contains("expression(", StringComparison.OrdinalIgnoreCase)
            || value.Contains("</style", StringComparison.OrdinalIgnoreCase)
        )
        {
            throw new ArgumentException(
                $"Parameter '{paramName}' contains characters or constructs that are not permitted in a CSS value.",
                paramName
            );
        }

        return value;
    }

    public static string ValidateCssBlock(string css, string paramName)
    {
        Argument.IsNotNull(css, paramName);

        if (css.Contains("</style", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Parameter '{paramName}' must not contain a closing '</style' sequence.",
                paramName
            );
        }

        return css;
    }

    public static string ValidateDirection(string? dir, string fallback, string paramName)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return fallback;
        }

        var trimmed = dir.Trim();

        if (string.Equals(trimmed, "ltr", StringComparison.OrdinalIgnoreCase))
        {
            return "ltr";
        }

        if (string.Equals(trimmed, "rtl", StringComparison.OrdinalIgnoreCase))
        {
            return "rtl";
        }

        if (string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return "auto";
        }

        throw new ArgumentException($"Parameter '{paramName}' must be 'ltr', 'rtl', or 'auto'.", paramName);
    }

    public static string ValidateEmailAlign(string? align, bool isRightToLeft, string paramName)
    {
        if (string.IsNullOrWhiteSpace(align))
        {
            return isRightToLeft ? "right" : "left";
        }

        var trimmed = align.Trim();

        if (string.Equals(trimmed, "left", StringComparison.OrdinalIgnoreCase))
        {
            return "left";
        }

        if (string.Equals(trimmed, "center", StringComparison.OrdinalIgnoreCase))
        {
            return "center";
        }

        if (string.Equals(trimmed, "right", StringComparison.OrdinalIgnoreCase))
        {
            return "right";
        }

        throw new ArgumentException($"Parameter '{paramName}' must be 'left', 'center', or 'right'.", paramName);
    }

    public static string ValidateVerticalAlign(string? align, string paramName)
    {
        if (string.IsNullOrWhiteSpace(align))
        {
            return "top";
        }

        var trimmed = align.Trim();

        if (string.Equals(trimmed, "top", StringComparison.OrdinalIgnoreCase))
        {
            return "top";
        }

        if (string.Equals(trimmed, "middle", StringComparison.OrdinalIgnoreCase))
        {
            return "middle";
        }

        if (string.Equals(trimmed, "bottom", StringComparison.OrdinalIgnoreCase))
        {
            return "bottom";
        }

        throw new ArgumentException($"Parameter '{paramName}' must be 'top', 'middle', or 'bottom'.", paramName);
    }

    public static int ValidateHeadingLevel(int level, string paramName)
    {
        if (level is < 1 or > 4)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                level,
                $"Parameter '{paramName}' must be between 1 and 4."
            );
        }

        return level;
    }

    public static string ValidateImageSrc(string src, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(src, paramName);

        foreach (var ch in src)
        {
            if (ch is < (char)0x20 or (char)0x7F)
            {
                throw new ArgumentException(
                    $"Parameter '{paramName}' must not contain ASCII control characters.",
                    paramName
                );
            }
        }

        var trimmed = src.Trim();

        if (
            trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase)
        )
        {
            return trimmed;
        }

        if (
            Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, "cid", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            return trimmed;
        }

        throw new ArgumentException(
            $"Parameter '{paramName}' must be a valid 'https', 'http', or 'cid' URI, or a non-SVG 'data:image/' URI.",
            paramName
        );
    }

    public static string ValidateHref(string href, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(href, paramName);

        foreach (var ch in href)
        {
            if (ch is < (char)0x20 or (char)0x7F)
            {
                throw new ArgumentException(
                    $"Parameter '{paramName}' must not contain ASCII control characters.",
                    paramName
                );
            }
        }

        var trimmed = href.Trim();

        if (trimmed.StartsWith('#'))
        {
            return trimmed;
        }

        if (
            Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (
                string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeMailto, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, "tel", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            return trimmed;
        }

        throw new ArgumentException(
            $"Parameter '{paramName}' must be a valid 'http', 'https', 'mailto', or 'tel' URI, or a '#' fragment.",
            paramName
        );
    }

    public static string FormatPositivePx(int value, string paramName)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"Parameter '{paramName}' must be greater than 0.");
        }

        return value.ToString(CultureInfo.InvariantCulture);
    }

    public static string FormatNonNegativePx(int value, string paramName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value,
                $"Parameter '{paramName}' must be greater than or equal to 0."
            );
        }

        return value.ToString(CultureInfo.InvariantCulture);
    }
}
