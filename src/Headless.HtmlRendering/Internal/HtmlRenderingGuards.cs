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
        '\\',
        '\r',
        '\n',
    ]);

    public static string ValidateCssValue(string value, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(value, paramName);

        var openQuote = '\0';
        foreach (var ch in value)
        {
            if (ch is < (char)0x20 or (char)0x7F)
            {
                throw new ArgumentException(
                    $"Parameter '{paramName}' must not contain ASCII control characters.",
                    paramName
                );
            }

            if (openQuote == '\0')
            {
                if (ch is '\'' or '"')
                {
                    openQuote = ch;
                }
            }
            else if (ch == openQuote)
            {
                openQuote = '\0';
            }
        }

        if (openQuote != '\0')
        {
            throw new ArgumentException($"Parameter '{paramName}' contains an unbalanced quote.", paramName);
        }

        if (
            value.AsSpan().ContainsAny(_ForbiddenCssValueChars)
            || value.Contains("/*", StringComparison.Ordinal)
            || value.Contains("*/", StringComparison.Ordinal)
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

    public static string? ValidateEmailAlign(string? align, string resolvedDirection, string paramName)
    {
        if (string.IsNullOrWhiteSpace(align))
        {
            if (string.Equals(resolvedDirection, "auto", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return string.Equals(resolvedDirection, "rtl", StringComparison.OrdinalIgnoreCase) ? "right" : "left";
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

    public static string FormatDirectionAndAlignCss(string resolvedDirection, string? resolvedAlign)
    {
        var hasDirection = !string.Equals(resolvedDirection, "auto", StringComparison.OrdinalIgnoreCase);
        var hasAlign = !string.IsNullOrEmpty(resolvedAlign);

        return (hasDirection, hasAlign) switch
        {
            (true, true) => $"direction:{resolvedDirection};text-align:{resolvedAlign};",
            (true, false) => $"direction:{resolvedDirection};",
            (false, true) => $"text-align:{resolvedAlign};",
            (false, false) => string.Empty,
        };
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

    private static readonly SearchValues<char> _ForbiddenFontNameChars = SearchValues.Create([
        ';',
        '{',
        '}',
        '(',
        ')',
        '<',
        '>',
        '\'',
        '"',
        '\\',
        '\r',
        '\n',
    ]);

    public static int ValidateHeadingLevel(int level, string paramName)
    {
        return Argument.IsInclusiveBetween(level, 1, 6, argumentParamName: paramName);
    }

    public static int ValidateFontWeight(int weight, string paramName)
    {
        return Argument.IsInclusiveBetween(weight, 100, 900, argumentParamName: paramName);
    }

    public static string ValidateLineHeight(double lineHeight, string paramName)
    {
        if (double.IsNaN(lineHeight) || double.IsInfinity(lineHeight) || lineHeight <= 0 || lineHeight > 5)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                lineHeight,
                $"Parameter '{paramName}' must be a finite number greater than 0 and at most 5."
            );
        }

        return lineHeight.ToString("0.###", CultureInfo.InvariantCulture);
    }

    public static string ValidateDividerStyle(string? style, string paramName)
    {
        if (string.IsNullOrWhiteSpace(style))
        {
            return "solid";
        }

        var trimmed = style.Trim();

        if (string.Equals(trimmed, "solid", StringComparison.OrdinalIgnoreCase))
        {
            return "solid";
        }

        if (string.Equals(trimmed, "dashed", StringComparison.OrdinalIgnoreCase))
        {
            return "dashed";
        }

        if (string.Equals(trimmed, "dotted", StringComparison.OrdinalIgnoreCase))
        {
            return "dotted";
        }

        throw new ArgumentException($"Parameter '{paramName}' must be 'solid', 'dashed', or 'dotted'.", paramName);
    }

    public static string ValidateLinkTarget(string? target, string paramName)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return "_blank";
        }

        var trimmed = target.Trim();

        if (string.Equals(trimmed, "_blank", StringComparison.OrdinalIgnoreCase))
        {
            return "_blank";
        }

        if (string.Equals(trimmed, "_self", StringComparison.OrdinalIgnoreCase))
        {
            return "_self";
        }

        if (string.Equals(trimmed, "_parent", StringComparison.OrdinalIgnoreCase))
        {
            return "_parent";
        }

        if (string.Equals(trimmed, "_top", StringComparison.OrdinalIgnoreCase))
        {
            return "_top";
        }

        throw new ArgumentException(
            $"Parameter '{paramName}' must be '_blank', '_self', '_parent', or '_top'.",
            paramName
        );
    }

    public static string ValidateFontFamilyName(string fontFamily, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(fontFamily, paramName);

        var trimmed = fontFamily.Trim();

        foreach (var ch in trimmed)
        {
            if (ch is < (char)0x20 or (char)0x7F)
            {
                throw new ArgumentException(
                    $"Parameter '{paramName}' must not contain ASCII control characters.",
                    paramName
                );
            }
        }

        if (
            trimmed.AsSpan().ContainsAny(_ForbiddenFontNameChars)
            || trimmed.Contains("/*", StringComparison.Ordinal)
            || trimmed.Contains("*/", StringComparison.Ordinal)
            || trimmed.Contains("url(", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("expression(", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("</style", StringComparison.OrdinalIgnoreCase)
        )
        {
            throw new ArgumentException(
                $"Parameter '{paramName}' contains characters that are not permitted in a font family name.",
                paramName
            );
        }

        return trimmed;
    }

    public static string ExtractFirstFontFamily(string fallbackStack, string paramName)
    {
        var comma = fallbackStack.IndexOf(',', StringComparison.Ordinal);
        var first = (comma >= 0 ? fallbackStack[..comma] : fallbackStack).Trim().Trim('\'', '"');

        return ValidateFontFamilyName(first, paramName);
    }

    public static string ValidateFontStyle(string? style, string paramName)
    {
        if (string.IsNullOrWhiteSpace(style))
        {
            return "normal";
        }

        var trimmed = style.Trim();

        if (string.Equals(trimmed, "normal", StringComparison.OrdinalIgnoreCase))
        {
            return "normal";
        }

        if (string.Equals(trimmed, "italic", StringComparison.OrdinalIgnoreCase))
        {
            return "italic";
        }

        if (string.Equals(trimmed, "oblique", StringComparison.OrdinalIgnoreCase))
        {
            return "oblique";
        }

        throw new ArgumentException($"Parameter '{paramName}' must be 'normal', 'italic', or 'oblique'.", paramName);
    }

    public static string ValidateCssFontWeight(string? weight, string paramName)
    {
        if (string.IsNullOrWhiteSpace(weight))
        {
            return "400";
        }

        var trimmed = weight.Trim();

        if (
            string.Equals(trimmed, "normal", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "bold", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "lighter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "bolder", StringComparison.OrdinalIgnoreCase)
        )
        {
            return trimmed.ToLowerInvariant();
        }

        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (
            parts.Length == 1
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var single)
            && single is >= 1 and <= 1000
        )
        {
            return single.ToString(CultureInfo.InvariantCulture);
        }

        if (
            parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var min)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var max)
            && min is >= 1 and <= 1000
            && max is >= 1 and <= 1000
            && min <= max
        )
        {
            return $"{min.ToString(CultureInfo.InvariantCulture)} {max.ToString(CultureInfo.InvariantCulture)}";
        }

        throw new ArgumentException(
            $"Parameter '{paramName}' must be 'normal', 'bold', 'lighter', 'bolder', an integer between 1 and 1000, or a variable weight range such as '100 900'.",
            paramName
        );
    }

    public static string ValidateFontFormat(string format, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(format, paramName);

        var trimmed = format.Trim();

        if (string.Equals(trimmed, "woff2", StringComparison.OrdinalIgnoreCase))
        {
            return "woff2";
        }

        if (string.Equals(trimmed, "woff", StringComparison.OrdinalIgnoreCase))
        {
            return "woff";
        }

        if (string.Equals(trimmed, "truetype", StringComparison.OrdinalIgnoreCase))
        {
            return "truetype";
        }

        if (string.Equals(trimmed, "opentype", StringComparison.OrdinalIgnoreCase))
        {
            return "opentype";
        }

        if (string.Equals(trimmed, "embedded-opentype", StringComparison.OrdinalIgnoreCase))
        {
            return "embedded-opentype";
        }

        if (string.Equals(trimmed, "svg", StringComparison.OrdinalIgnoreCase))
        {
            return "svg";
        }

        throw new ArgumentException(
            $"Parameter '{paramName}' must be 'woff2', 'woff', 'truetype', 'opentype', 'embedded-opentype', or 'svg'.",
            paramName
        );
    }

    public static string ValidateWebFontUrl(string url, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(url, paramName);

        foreach (var ch in url)
        {
            if (ch is <= (char)0x20 or (char)0x7F or '\'' or '"' or '(' or ')' or '\\' or '<' or '>')
            {
                throw new ArgumentException(
                    $"Parameter '{paramName}' contains characters that are not permitted in a CSS url(...).",
                    paramName
                );
            }
        }

        if (url.Contains("</style", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Parameter '{paramName}' must not contain a closing '</style' sequence.",
                paramName
            );
        }

        if (
            Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            return url;
        }

        throw new ArgumentException($"Parameter '{paramName}' must be a valid 'https' or 'http' URL.", paramName);
    }

    public static string FormatPaddingCss(
        int defaultPx,
        int? verticalPx,
        int? horizontalPx,
        string defaultParam,
        string verticalParam,
        string horizontalParam
    )
    {
        var basePx = FormatNonNegativePx(defaultPx, defaultParam);

        if (!verticalPx.HasValue && !horizontalPx.HasValue)
        {
            return $"{basePx}px";
        }

        var v = verticalPx.HasValue ? FormatNonNegativePx(verticalPx.Value, verticalParam) : basePx;
        var h = horizontalPx.HasValue ? FormatNonNegativePx(horizontalPx.Value, horizontalParam) : basePx;

        return string.Equals(v, h, StringComparison.Ordinal) ? $"{v}px" : $"{v}px {h}px";
    }

    public static string FormatVerticalMarginCss(
        int defaultPx,
        int? topPx,
        int? bottomPx,
        string defaultParam,
        string topParam,
        string bottomParam
    )
    {
        var basePx = FormatNonNegativePx(defaultPx, defaultParam);

        if (!topPx.HasValue && !bottomPx.HasValue)
        {
            return $"{basePx}px 0";
        }

        var t = topPx.HasValue ? FormatNonNegativePx(topPx.Value, topParam) : basePx;
        var b = bottomPx.HasValue ? FormatNonNegativePx(bottomPx.Value, bottomParam) : basePx;

        return string.Equals(t, b, StringComparison.Ordinal) ? $"{t}px 0" : $"{t}px 0 {b}px 0";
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

        if (trimmed.StartsWith('#', StringComparison.Ordinal))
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
