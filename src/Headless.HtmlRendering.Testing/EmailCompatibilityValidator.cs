// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Text;
using Headless.Checks;
using Headless.HtmlRendering.Internal;

namespace Headless.HtmlRendering.Testing;

/// <summary>
/// Offline, zero-dependency email-client compatibility validator for rendered email HTML in unit and snapshot tests.
/// </summary>
/// <remarks>
/// Catches common email-client defects including Gmail's 102 KB message clip limit, unsupported elements
/// (<c>&lt;script&gt;</c>, <c>&lt;iframe&gt;</c>, <c>&lt;form&gt;</c>, <c>&lt;svg&gt;</c>, etc.), unsupported CSS
/// layout properties (<c>display: flex/grid</c>, <c>position: fixed/sticky/absolute/relative</c>), CSS custom
/// properties (<c>var(--...)</c>, <c>--prop:</c>), Windows Outlook unsupported color functions (<c>hsl()</c>,
/// <c>hsla()</c>, <c>oklch()</c>, <c>oklab()</c>), missing <c>&lt;img alt&gt;</c> attributes, unsafe or insecure URLs,
/// external stylesheets, and missing <c>dir</c>/<c>lang</c> attributes on full HTML documents.
/// </remarks>
[PublicAPI]
public static class EmailCompatibilityValidator
{
    private static readonly FrozenSet<string> _UnsupportedElements = FrozenSet.ToFrozenSet(
        ["applet", "audio", "canvas", "embed", "form", "iframe", "object", "script", "video"],
        StringComparer.Ordinal
    );

    private static readonly FrozenSet<string> _UnsupportedDisplayValues = FrozenSet.ToFrozenSet(
        ["flex", "grid", "inline-flex", "inline-grid"],
        StringComparer.OrdinalIgnoreCase
    );

    private static readonly FrozenSet<string> _UnsupportedPositionValues = FrozenSet.ToFrozenSet(
        ["absolute", "fixed", "relative", "sticky"],
        StringComparer.OrdinalIgnoreCase
    );

    private static readonly string[] _UnsupportedColorFunctions = ["hsl(", "hsla(", "oklch(", "oklab("];

    /// <summary>
    /// Validates <paramref name="html"/> against email-client compatibility rules and returns a structured report.
    /// </summary>
    /// <param name="html">The rendered email HTML string to inspect.</param>
    /// <param name="options">Optional validation settings; defaults to <see cref="EmailCompatibilityOptions.Default"/>.</param>
    /// <returns>An <see cref="EmailCompatibilityReport"/> detailing any errors and warnings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="html"/> is <see langword="null"/>.</exception>
    [Pure]
    public static EmailCompatibilityReport Validate(string html, EmailCompatibilityOptions? options = null)
    {
        Argument.IsNotNull(html);

        var resolvedOptions = options ?? EmailCompatibilityOptions.Default;
        var byteCount = Encoding.UTF8.GetByteCount(html);
        var issues = new List<EmailCompatibilityIssue>();

        _CheckByteSize(byteCount, resolvedOptions, issues);

        var tokens = HtmlTokenizer.Tokenize(html);
        HtmlToken? htmlTag = null;
        var inStyleElement = false;
        var styleLine = 1;

        foreach (var token in tokens)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.StartTag:
                    if (token.Value is "html" && htmlTag is null)
                    {
                        htmlTag = token;
                    }

                    if (token.Value is "style" && !token.IsSelfClosing)
                    {
                        inStyleElement = true;
                        styleLine = token.Line;
                    }

                    _ValidateStartTag(token, resolvedOptions, issues);
                    break;

                case HtmlTokenKind.EndTag:
                    if (token.Value is "style")
                    {
                        inStyleElement = false;
                    }
                    break;

                case HtmlTokenKind.Text:
                    if (inStyleElement)
                    {
                        _ValidateStylesheet(token.Value, styleLine, resolvedOptions, issues);
                    }
                    break;

                case HtmlTokenKind.Comment:
                case HtmlTokenKind.Doctype:
                    break;
            }
        }

        if (htmlTag is { } rootHtml)
        {
            _ValidateDocumentRoot(rootHtml, resolvedOptions, issues);
        }

        var errors = new List<EmailCompatibilityIssue>();
        var warnings = new List<EmailCompatibilityIssue>();

        foreach (var issue in issues)
        {
            if (issue.Severity == EmailCompatibilitySeverity.Error)
            {
                errors.Add(issue);
            }
            else
            {
                warnings.Add(issue);
            }
        }

        return new EmailCompatibilityReport
        {
            HtmlByteCount = byteCount,
            Issues = issues,
            Errors = errors,
            Warnings = warnings,
        };
    }

    /// <summary>
    /// Validates <paramref name="html"/> and throws <see cref="EmailCompatibilityException"/> if any errors (or
    /// warnings when <paramref name="failOnWarnings"/> is <see langword="true"/>) are found.
    /// </summary>
    /// <param name="html">The rendered email HTML string to inspect.</param>
    /// <param name="options">Optional validation settings; defaults to <see cref="EmailCompatibilityOptions.Default"/>.</param>
    /// <param name="failOnWarnings">When <see langword="true"/>, warnings also fail the assertion.</param>
    /// <returns>The passing <see cref="EmailCompatibilityReport"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="html"/> is <see langword="null"/>.</exception>
    /// <exception cref="EmailCompatibilityException">One or more failing compatibility issues were found.</exception>
    public static EmailCompatibilityReport AssertCompatible(
        string html,
        EmailCompatibilityOptions? options = null,
        bool failOnWarnings = false
    )
    {
        var report = Validate(html, options);
        report.AssertCompatible(failOnWarnings);
        return report;
    }

    private static void _CheckByteSize(
        int byteCount,
        EmailCompatibilityOptions options,
        List<EmailCompatibilityIssue> issues
    )
    {
        if (options.MaxHtmlBytes > 0 && byteCount > options.MaxHtmlBytes)
        {
            _AddIssue(
                issues,
                options,
                "EMAIL001",
                EmailCompatibilitySeverity.Error,
                $"Rendered HTML size ({byteCount.ToString(CultureInfo.InvariantCulture)} bytes) exceeds the {options.MaxHtmlBytes.ToString(CultureInfo.InvariantCulture)}-byte limit (Gmail clips messages larger than 102 KB)."
            );
        }
        else if (options.WarnHtmlBytes > 0 && byteCount > options.WarnHtmlBytes)
        {
            _AddIssue(
                issues,
                options,
                "EMAIL002",
                EmailCompatibilitySeverity.Warning,
                $"Rendered HTML size ({byteCount.ToString(CultureInfo.InvariantCulture)} bytes) exceeds the {options.WarnHtmlBytes.ToString(CultureInfo.InvariantCulture)}-byte warning threshold and is approaching Gmail's 102 KB clip limit."
            );
        }
    }

    private static void _ValidateStartTag(
        HtmlToken token,
        EmailCompatibilityOptions options,
        List<EmailCompatibilityIssue> issues
    )
    {
        var tag = token.Value;

        if (_UnsupportedElements.Contains(tag))
        {
            _AddIssue(
                issues,
                options,
                "EMAIL003",
                EmailCompatibilitySeverity.Error,
                $"Element '<{tag}>' is stripped or blocked by major email clients.",
                token.Line,
                $"<{tag}>"
            );
        }
        else if (tag is "svg")
        {
            _AddIssue(
                issues,
                options,
                "EMAIL004",
                EmailCompatibilitySeverity.Error,
                "Inline '<svg>' is stripped by Gmail, Outlook, and Yahoo Mail; use a raster '<img>' instead.",
                token.Line,
                "<svg>"
            );
        }
        else if (tag is "link")
        {
            var rel = _GetAttributeValue(token.Attributes, "rel");
            if (rel is not null && _ContainsTokenIgnoreCase(rel, "stylesheet"))
            {
                _AddIssue(
                    issues,
                    options,
                    "EMAIL014",
                    EmailCompatibilitySeverity.Warning,
                    "External '<link rel=\"stylesheet\">' is ignored or stripped by Gmail and Outlook; inline critical styles or embed a '<style>' block.",
                    token.Line,
                    "<link rel=\"stylesheet\">"
                );
            }
        }
        else if (tag is "a")
        {
            var href = _GetAttributeValue(token.Attributes, "href");
            if (href is not null)
            {
                _ValidateLinkHref(href, token.Line, options, issues);
            }
        }
        else if (tag is "img")
        {
            _ValidateImageTag(token, options, issues);
        }

        var style = _GetAttributeValue(token.Attributes, "style");
        if (!string.IsNullOrWhiteSpace(style))
        {
            _ValidateCssDeclarations(style, token.Line, options, issues);
        }
    }

    private static void _ValidateLinkHref(
        string rawHref,
        int line,
        EmailCompatibilityOptions options,
        List<EmailCompatibilityIssue> issues
    )
    {
        if (_HasControlChars(rawHref))
        {
            _AddIssue(
                issues,
                options,
                "EMAIL005",
                EmailCompatibilitySeverity.Error,
                "Anchor 'href' contains ASCII control characters.",
                line,
                _TruncateSnippet(rawHref.Trim())
            );
            return;
        }

        var trimmed = rawHref.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('#', StringComparison.Ordinal))
        {
            return;
        }

        if (_TryGetScheme(trimmed, out var scheme))
        {
            if (
                string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase)
                || string.Equals(scheme, "mailto", StringComparison.OrdinalIgnoreCase)
                || string.Equals(scheme, "tel", StringComparison.OrdinalIgnoreCase)
            )
            {
                return;
            }

            if (string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase))
            {
                if (!options.AllowHttpUrls)
                {
                    _AddIssue(
                        issues,
                        options,
                        "EMAIL006",
                        EmailCompatibilitySeverity.Warning,
                        "Anchor uses insecure 'http://' URL; prefer 'https://' for email links.",
                        line,
                        _TruncateSnippet(trimmed)
                    );
                }

                return;
            }

            _AddIssue(
                issues,
                options,
                "EMAIL005",
                EmailCompatibilitySeverity.Error,
                $"Anchor uses unsafe or unsupported URL scheme '{scheme}:'.",
                line,
                _TruncateSnippet(trimmed)
            );
        }
    }

    private static void _ValidateImageTag(
        HtmlToken token,
        EmailCompatibilityOptions options,
        List<EmailCompatibilityIssue> issues
    )
    {
        if (options.RequireImageAlt && !_HasAttribute(token.Attributes, "alt"))
        {
            _AddIssue(
                issues,
                options,
                "EMAIL007",
                EmailCompatibilitySeverity.Error,
                "Image '<img>' is missing an 'alt' attribute (use alt=\"\" for purely decorative images).",
                token.Line,
                _GetAttributeValue(token.Attributes, "src") is { Length: > 0 } srcSnippet
                    ? _TruncateSnippet(srcSnippet)
                    : "<img>"
            );
        }

        var rawSrc = _GetAttributeValue(token.Attributes, "src");
        if (string.IsNullOrEmpty(rawSrc))
        {
            return;
        }

        if (_HasControlChars(rawSrc))
        {
            _AddIssue(
                issues,
                options,
                "EMAIL005",
                EmailCompatibilitySeverity.Error,
                "Image 'src' contains ASCII control characters.",
                token.Line,
                _TruncateSnippet(rawSrc.Trim())
            );
            return;
        }

        var src = rawSrc.Trim();
        if (src.Length == 0)
        {
            return;
        }

        if (_TryGetScheme(src, out var scheme))
        {
            if (string.Equals(scheme, "data", StringComparison.OrdinalIgnoreCase))
            {
                if (!src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                {
                    _AddIssue(
                        issues,
                        options,
                        "EMAIL005",
                        EmailCompatibilitySeverity.Error,
                        "Image 'src' uses a non-image 'data:' URI.",
                        token.Line,
                        _TruncateSnippet(src)
                    );
                }
                else
                {
                    _AddIssue(
                        issues,
                        options,
                        "EMAIL008",
                        EmailCompatibilitySeverity.Warning,
                        "Image uses a 'data:' URI, which Gmail strips; host the image over 'https://' or attach it via 'cid:'.",
                        token.Line,
                        _TruncateSnippet(src)
                    );
                }

                return;
            }

            if (string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase))
            {
                if (!options.AllowHttpUrls)
                {
                    _AddIssue(
                        issues,
                        options,
                        "EMAIL006",
                        EmailCompatibilitySeverity.Warning,
                        "Image uses insecure 'http://' URL; prefer 'https://' for remote images.",
                        token.Line,
                        _TruncateSnippet(src)
                    );
                }
            }
            else if (
                !string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(scheme, "cid", StringComparison.OrdinalIgnoreCase)
            )
            {
                _AddIssue(
                    issues,
                    options,
                    "EMAIL005",
                    EmailCompatibilitySeverity.Error,
                    $"Image uses unsafe or unsupported URL scheme '{scheme}:'.",
                    token.Line,
                    _TruncateSnippet(src)
                );
                return;
            }
        }

        if (_HasSvgExtension(src))
        {
            _AddIssue(
                issues,
                options,
                "EMAIL008",
                EmailCompatibilitySeverity.Warning,
                "Image references an '.svg' file, which Gmail, Outlook, and Yahoo Mail block; use PNG, JPEG, or GIF.",
                token.Line,
                _TruncateSnippet(src)
            );
        }
    }

    private static void _ValidateDocumentRoot(
        HtmlToken htmlTag,
        EmailCompatibilityOptions options,
        List<EmailCompatibilityIssue> issues
    )
    {
        if (options.RequireDocumentDirection)
        {
            var dir = _GetAttributeValue(htmlTag.Attributes, "dir")?.Trim();
            if (
                !string.Equals(dir, "ltr", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(dir, "rtl", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(dir, "auto", StringComparison.OrdinalIgnoreCase)
            )
            {
                _AddIssue(
                    issues,
                    options,
                    "EMAIL012",
                    EmailCompatibilitySeverity.Warning,
                    "Document '<html>' element is missing a valid 'dir' attribute ('ltr', 'rtl', or 'auto').",
                    htmlTag.Line,
                    "<html>"
                );
            }
        }

        if (options.RequireDocumentLanguage)
        {
            var lang = _GetAttributeValue(htmlTag.Attributes, "lang");
            if (string.IsNullOrWhiteSpace(lang))
            {
                _AddIssue(
                    issues,
                    options,
                    "EMAIL013",
                    EmailCompatibilitySeverity.Warning,
                    "Document '<html>' element is missing a non-empty 'lang' attribute.",
                    htmlTag.Line,
                    "<html>"
                );
            }
        }
    }

    private static void _ValidateStylesheet(
        string css,
        int baseLine,
        EmailCompatibilityOptions options,
        List<EmailCompatibilityIssue> issues
    )
    {
        var stripped = _StripCssComments(css);
        var blockStart = -1;
        var blockLine = baseLine;
        var currentLine = baseLine;

        for (var i = 0; i < stripped.Length; i++)
        {
            var ch = stripped[i];
            if (ch == '\n')
            {
                currentLine++;
                continue;
            }

            if (ch == '{')
            {
                blockStart = i + 1;
                blockLine = currentLine;
            }
            else if (ch == '}' && blockStart >= 0)
            {
                var blockContent = stripped[blockStart..i];
                _ValidateCssDeclarations(blockContent, blockLine, options, issues);
                blockStart = -1;
            }
        }
    }

    private static void _ValidateCssDeclarations(
        string declarations,
        int line,
        EmailCompatibilityOptions options,
        List<EmailCompatibilityIssue> issues
    )
    {
        var stripped = _StripCssComments(declarations);

        foreach (var raw in stripped.Split(';'))
        {
            var colon = raw.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var property = raw[..colon].Trim();
            var value = raw[(colon + 1)..].Trim();

            if (property.Length == 0 || value.Length == 0)
            {
                continue;
            }

            if (property.StartsWith("--", StringComparison.Ordinal))
            {
                _AddIssue(
                    issues,
                    options,
                    "EMAIL010",
                    EmailCompatibilitySeverity.Error,
                    $"CSS custom property '{property}' is unsupported in Outlook and stripped by Gmail.",
                    line,
                    _TruncateSnippet($"{property}: {value}")
                );
                continue;
            }

            if (string.Equals(property, "display", StringComparison.OrdinalIgnoreCase))
            {
                var keyword = _ExtractFirstCssToken(value);
                if (_UnsupportedDisplayValues.Contains(keyword))
                {
                    _AddIssue(
                        issues,
                        options,
                        "EMAIL009",
                        EmailCompatibilitySeverity.Error,
                        $"CSS 'display: {keyword}' is unsupported in Outlook and breaks across email clients; use table-based layout instead.",
                        line,
                        _TruncateSnippet($"{property}: {value}")
                    );
                }
            }
            else if (string.Equals(property, "position", StringComparison.OrdinalIgnoreCase))
            {
                var keyword = _ExtractFirstCssToken(value);
                if (_UnsupportedPositionValues.Contains(keyword))
                {
                    _AddIssue(
                        issues,
                        options,
                        "EMAIL009",
                        EmailCompatibilitySeverity.Error,
                        $"CSS 'position: {keyword}' is stripped or ignored by Gmail and Outlook.",
                        line,
                        _TruncateSnippet($"{property}: {value}")
                    );
                }
            }

            if (_ContainsCssFunction(value, "var("))
            {
                _AddIssue(
                    issues,
                    options,
                    "EMAIL010",
                    EmailCompatibilitySeverity.Error,
                    "CSS 'var(...)' custom property references are unsupported in Outlook and stripped by Gmail.",
                    line,
                    _TruncateSnippet($"{property}: {value}")
                );
            }

            foreach (var colorFunction in _UnsupportedColorFunctions)
            {
                if (_ContainsCssFunction(value, colorFunction))
                {
                    _AddIssue(
                        issues,
                        options,
                        "EMAIL011",
                        EmailCompatibilitySeverity.Warning,
                        $"CSS color function '{colorFunction})' is silently dropped by Windows Outlook; prefer hex or 'rgb()'.",
                        line,
                        _TruncateSnippet($"{property}: {value}")
                    );
                    break;
                }
            }
        }
    }

    private static string _StripCssComments(string css)
    {
        if (!css.Contains("/*", StringComparison.Ordinal))
        {
            return css;
        }

        var sb = new StringBuilder(css.Length);
        var i = 0;

        while (i < css.Length)
        {
            if (i + 1 < css.Length && css[i] == '/' && css[i + 1] == '*')
            {
                var end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    break;
                }

                // Preserve line breaks inside removed comments so reported line numbers stay accurate.
                for (var j = i + 2; j < end; j++)
                {
                    if (css[j] == '\n')
                    {
                        sb.Append('\n');
                    }
                }

                i = end + 2;
                continue;
            }

            sb.Append(css[i]);
            i++;
        }

        return sb.ToString();
    }

    private static bool _ContainsCssFunction(string value, string functionPrefix)
    {
        var searchIndex = 0;

        while (searchIndex < value.Length)
        {
            var found = value.IndexOf(functionPrefix, searchIndex, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }

            if (found == 0 || !_IsCssIdentifierChar(value[found - 1]))
            {
                return true;
            }

            searchIndex = found + functionPrefix.Length;
        }

        return false;
    }

    private static bool _IsCssIdentifierChar(char ch) =>
        ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_';

    private static string _ExtractFirstCssToken(string value)
    {
        var end = 0;
        while (end < value.Length && !char.IsWhiteSpace(value[end]) && value[end] != '!')
        {
            end++;
        }

        return value[..end];
    }

    private static bool _HasAttribute(IReadOnlyList<HtmlAttribute> attributes, string name)
    {
        foreach (var attribute in attributes)
        {
            if (string.Equals(attribute.Name, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string? _GetAttributeValue(IReadOnlyList<HtmlAttribute> attributes, string name)
    {
        foreach (var attribute in attributes)
        {
            if (string.Equals(attribute.Name, name, StringComparison.Ordinal))
            {
                return attribute.DecodedValue;
            }
        }

        return null;
    }

    private static bool _ContainsTokenIgnoreCase(string attributeValue, string expectedToken)
    {
        foreach (var token in attributeValue.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(token, expectedToken, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool _HasControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (ch is < (char)0x20 or (char)0x7F)
            {
                return true;
            }
        }

        return false;
    }

    private static bool _TryGetScheme(string url, out string scheme)
    {
        var colon = url.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0)
        {
            scheme = string.Empty;
            return false;
        }

        for (var i = 0; i < colon; i++)
        {
            var ch = url[i];
            var valid =
                i == 0
                    ? ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')
                    : ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '+' or '-' or '.';

            if (!valid)
            {
                scheme = string.Empty;
                return false;
            }
        }

        scheme = url[..colon];
        return true;
    }

    private static bool _HasSvgExtension(string url)
    {
        var cutIndex = url.IndexOfAny(['?', '#']);
        var path = cutIndex >= 0 ? url[..cutIndex] : url;
        return path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
    }

    private static string _TruncateSnippet(string text) =>
        text.Length <= 80 ? text : string.Concat(text.AsSpan(0, 77), "...");

    private static void _AddIssue(
        List<EmailCompatibilityIssue> issues,
        EmailCompatibilityOptions options,
        string code,
        EmailCompatibilitySeverity severity,
        string message,
        int? line = null,
        string? snippet = null
    )
    {
        if (options.IgnoredCodes is not null && options.IgnoredCodes.Contains(code))
        {
            return;
        }

        issues.Add(
            new EmailCompatibilityIssue
            {
                Code = code,
                Severity = severity,
                Message = message,
                Line = line,
                Snippet = snippet,
            }
        );
    }
}
